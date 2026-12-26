using Imperial2030.Server.Engine;
using Imperial2030.Server.Models;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using System.Text;
using System.Threading;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Imperial2030.Server.Services.Bots.Strategies;

public class RlTrainingPauseException : Exception { }

public class RLBotStrategy : BotStrategyBase
{
    public override string Name { get; }
    public static AsyncLocal<int?> TrainingActionOverride = new AsyncLocal<int?>();

    /// <summary>
    /// The player <see cref="TrainingActionOverride"/> is the answer of - the trainee. Without it every RL
    /// strategy in the same call read the trainee's answer: an older RL opponent asked a battle or Swiss Bank
    /// question ahead of the trainee answered with the trainee's action. Unset means any player (tests).
    /// </summary>
    public static AsyncLocal<Guid?> TrainingOverridePlayer = new AsyncLocal<Guid?>();

    public static int? TrainingOverrideFor(Player player)
        => TrainingActionOverride.Value is int action && (TrainingOverridePlayer.Value is not Guid id || id == player.Id) ? action : null;
    public static bool IsTraining = false;
    public float Temperature { get; set; } = 0.1f;

    public override bool DetermineHostility(bool hasEnemy, bool isForeignHome)
    {
        if (!hasEnemy && !isForeignHome) return false;
        return true; // RL bot should always blockade/attack if possible, like it did before
    }

    /// <summary>The trainee of a training game: its decisions come from Python, never from this class.</summary>
    private static bool IsTrainingAgent(Game game, Player player)
        => IsTraining && game.Name != null && game.Name.StartsWith("RL_Training_") && player.BotName != null && player.BotName.EndsWith("Agent");

    /// <summary>
    /// Asked by the policy when it was trained with the question (RL-6 onward); an older model keeps
    /// <see cref="DetermineHostility"/>, always hostile, which is what it learned with.
    /// </summary>
    public override bool DecideHostility(Game game, Unit unit, string targetId, Player controller, bool hasEnemy, bool isForeignHome)
    {
        if (!hasEnemy && !isForeignHome) return false;
        if (TrainingOverrideFor(controller) is int answer) return answer != FriendlyAction;
        if (IsTrainingAgent(game, controller)) throw new RlTrainingPauseException();
        if (_onnxSession == null || GetModelActionOutputSize() < HostilityActionsEnd) return DetermineHostility(hasEnemy, isForeignHome);

        var mask = new bool[TotalActionSize];
        mask[HostileAction] = true;
        mask[FriendlyAction] = true;
        var context = new RLDecisionContext(RLDecision.Hostility, SelectedTerritory: unit.TerritoryId,
            HostilityTarget: targetId, HostilityStay: targetId == unit.TerritoryId);
        return GetActionFromOnnx(game, controller, mask, context) == HostileAction;
    }

    /// <summary>Asked by the policy from RL-6 on; an older model keeps the base rule (force if it holds a bond).</summary>
    public override bool ShouldForceSwissBankStop(Game game, Player responder, Nation nation)
    {
        if (TrainingOverrideFor(responder) is int answer) return answer == SwissBankForceAction;
        if (IsTrainingAgent(game, responder)) throw new RlTrainingPauseException();
        if (_onnxSession == null || GetModelActionOutputSize() < SwissBankActionsEnd) return base.ShouldForceSwissBankStop(game, responder, nation);

        var mask = new bool[TotalActionSize];
        mask[SwissBankForceAction] = true;
        mask[SwissBankPassAction] = true;
        return GetActionFromOnnx(game, responder, mask, new RLDecisionContext(RLDecision.SwissBank, SwissBankNation: nation)) == SwissBankForceAction;
    }

    /// <summary>
    /// Asked by the policy from RL-6 on. An older model never trades in: its bond mask only offers bonds it
    /// can pay for outright, so the answer is always to pay in full.
    /// </summary>
    public override Bond? ChooseTradeIn(Game game, Player actor, Bond bond, List<Bond> candidates)
    {
        if (candidates.Count == 0) return null;
        // In training the trainee's trade-in is its own step (TcpTrainingServer), never asked here.
        if (TrainingOverrideFor(actor).HasValue || IsTrainingAgent(game, actor) || _onnxSession == null || GetModelActionOutputSize() < TradeInActionsEnd)
        {
            return base.ChooseTradeIn(game, actor, bond, candidates);
        }

        int action = GetActionFromOnnx(game, actor, TradeInMask(actor, bond, candidates), new RLDecisionContext(RLDecision.TradeIn, TradeInBond: bond.Id));
        if (action < TradeInActionBase || action >= TradeInActionsEnd) return null;
        int cost = RLStateEncoder.BondCosts[action - TradeInActionBase];
        return candidates.FirstOrDefault(b => b.Cost == cost);
    }

    public static int InvalidActionCount = 0;
    public static int TotalActionCount = 0;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, InferenceSession> _sessionCache = new();
    private InferenceSession? _onnxSession;

    public static readonly int StateSize = RLStateEncoder.Size;

    // Base action space (0-63): 0-5=Rondel distance, 6=unused, 7=Fight, 8=Retreat, 9-62=BuyBond, 63=Pass
    public const int FightAction = 7;
    public const int RetreatAction = 8;
    public const int BondActionBase = 9;
    public const int BondActionEnd = 63;

    // Factory destruction decision (asked after a hostile move stacks 3+ armies on an undefended foreign factory)
    public const int FactoryDestroyAction = 189;
    public const int FactoryKeepAction = 190;

    // Import decision: asked once per unit while on the Import rondel slot, up to MaxImportUnits times.
    // ImportPlaceActionBase + (homeSlotIndex * 2) + (0=Army, 1=Fleet), homeSlotIndex in [0,3] over the
    // nation's 4 home territories ordered by Id (same ordering used elsewhere for per-nation home-territory encoding).
    public const int MaxImportUnits = GameConstants.MaxImportUnits;
    public const int ImportStopAction = 191;
    public const int ImportPlaceActionBase = 192;
    public const int ImportPlaceActionCount = 8;

    // Factory build decision: asked once while on the Factory rondel slot. FactoryBuildActionBase + homeSlotIndex,
    // homeSlotIndex in [0,3] over the nation's 4 home territories ordered by Id (same convention as Import).
    public const int FactorySkipAction = 200;
    public const int FactoryBuildActionBase = 201;
    public const int FactoryBuildActionCount = 4;

    /// <summary>The action space every model up to RL-5 was trained with (0-204).</summary>
    public const int LegacyActionSize = 205;

    // Appended for RL-6 (rule #17: only ever after the existing layout). A model whose output is narrower
    // than a decision's range end never sees that decision; it gets the behavior it was trained with.

    // First placement (p.6 "placed on any space"): actions 0-5 reach spaces 1-6 from an unplaced marker;
    // these reach the other two.
    public const int PlaceOnTaxationAction = 205;
    public const int PlaceOnManeuver2Action = 206;
    public const int FirstPlacementActionsEnd = 207;

    // Hostile or friendly entry / posture (p.10).
    public const int HostileAction = 207;
    public const int FriendlyAction = 208;
    public const int HostilityActionsEnd = 209;

    // A Swiss Bank forcing a nation to stop on Investor (p.12).
    public const int SwissBankForceAction = 209;
    public const int SwissBankPassAction = 210;
    public const int SwissBankActionsEnd = 211;

    // Bond trade-in (p.11): after choosing a bond, which of the agent's lower bonds of that nation to
    // return - none, or the one costing BondCosts[k], k in 0..7.
    public const int NoTradeInAction = 211;
    public const int TradeInActionBase = 212;
    public const int TradeInActionCount = 8;
    public const int TradeInActionsEnd = 220;

    public const int TotalActionSize = 220;

    /// <summary>
    /// The space a rondel action puts the marker on, or null for an action that is not a rondel move.
    /// Actions 0-5 move 1-6 spaces (from space 0 when the marker is not placed yet, which reaches spaces
    /// 1-6); the two placement actions reach the remaining spaces on a first placement.
    /// </summary>
    public static int? RondelTargetSlot(int? position, int action)
    {
        if (action >= 0 && action < RondelData.MaxMoveDistance) return ((position ?? 0) + action + 1) % RondelData.SlotCount;
        if (position == null && action == PlaceOnTaxationAction) return RondelData.TaxationSlot;
        if (position == null && action == PlaceOnManeuver2Action) return RondelData.ManeuverSlot2;
        return null;
    }

    /// <summary>The trade-in question's mask: none (if the bond is affordable outright) or one of the candidates.</summary>
    public static bool[] TradeInMask(Player actor, Bond bond, List<Bond> candidates)
    {
        var mask = new bool[TotalActionSize];
        if (actor.Cash >= bond.Cost) mask[NoTradeInAction] = true;
        foreach (var candidate in candidates)
        {
            int k = Array.IndexOf(RLStateEncoder.BondCosts, candidate.Cost);
            if (k >= 0 && k < TradeInActionCount) mask[TradeInActionBase + k] = true;
        }
        return mask;
    }

    /// <summary>
    /// Investor mask: pass, or any unowned bond the actor can pay for - outright, or (when
    /// <paramref name="withTradeIns"/>) by returning one of its lower bonds of the same nation.
    /// </summary>
    public static void FillInvestorMask(Game game, Player actor, bool[] mask, bool withTradeIns)
    {
        mask[63] = true; // Pass
        for (int nIdx = 0; nIdx < RLStateEncoder.Nations.Length; nIdx++)
        {
            for (int cIdx = 0; cIdx < RLStateEncoder.BondCosts.Length; cIdx++)
            {
                var n = RLStateEncoder.Nations[nIdx];
                var c = RLStateEncoder.BondCosts[cIdx];
                var bond = game.Bonds.FirstOrDefault(b => b.Nation == n && b.Cost == c);
                if (bond == null || bond.HolderId != null) continue;
                if (actor.Cash >= c || (withTradeIns && InvestorEngine.TradeInCandidates(game, actor, bond).Count > 0))
                {
                    mask[9 + nIdx * 9 + cIdx] = true;
                }
            }
        }
    }

    // Fixed ordered territory lists for map encoding
    public static readonly string[] HomeProvinceIds = new[]
    {
        "Moscow", "Vladivostok", "Murmansk", "Novosibirsk",
        "Beijing", "Shanghai", "Chongqing", "Urumqi",
        "NewDelhi", "Mumbai", "Kolkata", "Chennai",
        "Brasilia", "RioDeJaneiro", "Manaus", "Fortaleza",
        "NewYork", "SanFrancisco", "NewOrleans", "Chicago",
        "Berlin", "London", "Paris", "Rome"
    };

    public static readonly string[] NeutralLandIds = new[]
    {
        "Ukraine", "Korea", "Mongolia", "Kazakhstan",
        "Japan", "Turkey", "Guinea", "Quebec", "Mexico",
        "Colombia", "Afghanistan", "Alaska", "Canada", "Peru",
        "Argentina", "Iran", "North-Africa", "Nigeria", "Congo",
        "South-Africa", "East-Africa", "NearEast", "Indochina",
        "Indonesia", "Philippines", "Australia", "NewZealand"
    };

    public static readonly string[] SeaZoneIds = new[]
    {
        "MediterraneanSea", "NorthAtlantic", "GulfOfGuinea",
        "NorthPacific", "SouthPacific", "SouthAtlantic",
        "CaribbeanSea", "SeaOfJapan", "ChinaSea",
        "TasmanSea", "IndianOcean"
    };

    public static readonly string[] AllManeuverTerritories = HomeProvinceIds.Concat(NeutralLandIds).Concat(SeaZoneIds).ToArray();

    private readonly ILogger _logger;

    /// <summary>Resolved ONNX model file path loaded by this strategy (null when no model is loaded). Exposed for tests.</summary>
    internal string? LoadedModelPath { get; private set; }

    /// <summary>
    /// True for generations trained with personal-cash shortfall enabled (RL-11+). Legacy models
    /// (RL-5..RL-10) use <see cref="BotStrategyBase"/>'s conservative 1M-2M shortfall heuristic so
    /// they do not burn 3M-5M of personal VP cash late-game on uncalibrated builds.
    /// </summary>
    public bool UsesLearnedPersonalShortfall
    {
        get
        {
            string effective = BotTypeCatalog.ResolveEffectiveBotType(Name);
            return BotTypeCatalog.TryParseGeneration(effective, out int gen)
                && gen >= FirstLearnedPersonalShortfallGeneration;
        }
    }

    public override bool CanUsePersonalCashForFactory(Game game, NationState ns, Player controller)
        => UsesLearnedPersonalShortfall || base.CanUsePersonalCashForFactory(game, ns, controller);

    public override bool CanUsePersonalCashForNextImport(Game game, NationState ns, Player controller, int personalSpentSoFar)
        => UsesLearnedPersonalShortfall || base.CanUsePersonalCashForNextImport(game, ns, controller, personalSpentSoFar);

    // logger and modelDirectory are optional: this strategy is constructed by bot-type name
    // (BotService.GetStrategy), not resolved from DI, so callers without them default to a no-op
    // sink and AppContext.BaseDirectory.
    public RLBotStrategy(string botType = GameConstants.BestRlBotType, ILogger? logger = null, string? modelDirectory = null)
    {
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        Name = botType;
        try
        {
            string basePath = modelDirectory ?? AppContext.BaseDirectory;
            string? onnxPath = ResolveModelPath(botType, basePath);

            if (onnxPath != null && File.Exists(onnxPath))
            {
                string loadedFilename = Path.GetFileName(onnxPath);
                _onnxSession = _sessionCache.GetOrAdd(onnxPath, path =>
                {
                    // Default SessionOptions let ONNX Runtime fan a single inference call out across every
                    // logical core. That's fine in isolation, but during training the C# server handles several
                    // concurrent game sessions at once (one per parallel training env), each independently
                    // wanting every opponent bot's inference to use all cores — the outer (session-level)
                    // concurrency is already the real source of parallelism here, so per-call fan-out just
                    // means N sessions all fighting over the same cores. Capping both to 1 keeps each inference
                    // call single-threaded and lets the OS scheduler cleanly give each concurrent session its
                    // own core instead of oversubscribing.
                    // Disable the persistent CPU BFCArena so burst concurrency across many live games
                    // releases temporary inference buffers back to the OS instead of retaining hundreds
                    // of megabytes of native RAM inside small container memory limits (e.g., 1.5 GiB).
                    var options = new Microsoft.ML.OnnxRuntime.SessionOptions
                    {
                        IntraOpNumThreads = 1,
                        InterOpNumThreads = 1,
                        EnableCpuMemArena = false
                    };
                    var session = new InferenceSession(path, options);
                    _logger.LogInformation("Loaded ONNX model: {ModelFilename}", loadedFilename);
                    return session;
                });
                LoadedModelPath = onnxPath;
            }
            else
            {
                _logger.LogWarning("ONNX model {ModelFilename} not found in {BasePath} (and no {BestAlias} fallback available). Inference will be disabled.",
                    $"{botType}.onnx", basePath, GameConstants.BestRlBotType);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading ONNX model for {BotType}", botType);
        }
    }

    private string? ResolveModelPath(string botType, string basePath)
    {
        if (botType.Equals(GameConstants.BestRlBotType, StringComparison.OrdinalIgnoreCase))
        {
            return BotTypeCatalog.ResolveBestRlModelPath(basePath);
        }

        string requestedFilename = $"{botType}.onnx";
        string requestedPath = Path.Combine(basePath, requestedFilename);
        if (File.Exists(requestedPath))
        {
            return requestedPath;
        }

        // If an in-progress game references an RL model that is no longer deployed on this server
        // (e.g. removed "RL" or "RL-7"), fall back to RL-Best so the game can continue with real
        // neural-network play instead of dropping to random valid actions. Non-RL synthetic test
        // names (e.g. "StateVectorParity-NoModel") intentionally skip the fallback.
        if (botType.StartsWith("RL", StringComparison.OrdinalIgnoreCase))
        {
            string? fallbackPath = BotTypeCatalog.ResolveBestRlModelPath(basePath);
            if (fallbackPath != null)
            {
                _logger.LogWarning(
                    "ONNX model {RequestedModel} not found at {RequestedPath}; falling back to {BestAlias} ({FallbackModel}).",
                    requestedFilename, requestedPath, GameConstants.BestRlBotType, Path.GetFileName(fallbackPath));
                return fallbackPath;
            }
        }

        return null;
    }

    private float[]? _lastState = null;
    private int _cachedAction = -1;
    // The rondel decision _cachedAction answers. BotService scores every space in turn (ScoreRondelSlot
    // once per space); the model is asked once per decision, and the state is not re-encoded per space.
    private (Game? Game, Nation Nation, int? Position, int Turn) _rondelDecision;
    private int? _modelActionOutputSize;

    // Older exported models (e.g. RL-2.onnx) predate the Destroy/Keep Factory actions and only
    // output logits for the original action space. Detect that from the ONNX graph's static output
    // shape so we never index past the end of the model's actual output tensor.
    private int GetModelActionOutputSize()
    {
        if (_modelActionOutputSize.HasValue) return _modelActionOutputSize.Value;

        if (_onnxSession == null)
        {
            _modelActionOutputSize = 0;
            return 0;
        }

        try
        {
            var dims = _onnxSession.OutputMetadata.Values.First().Dimensions;
            _modelActionOutputSize = (dims.Length > 1 && dims[1] > 0) ? dims[1] : int.MaxValue;
        }
        catch
        {
            _modelActionOutputSize = int.MaxValue; // Unknown/dynamic shape: assume it's safe
        }

        return _modelActionOutputSize.Value;
    }

    private int? _modelInputSize;

    // Older exported models predate later additions to the state vector (e.g. the per-nation interest-owed
    // features) and expect a narrower input than the current encoding produces. Detect that from the ONNX
    // graph's static input shape — feeding a mismatched-width tensor doesn't throw cleanly in all cases, it
    // can leave the caller's bot turn stuck mid-task, so this must be checked before every inference call.
    private int GetModelInputSize()
    {
        if (_modelInputSize.HasValue) return _modelInputSize.Value;

        if (_onnxSession == null)
        {
            _modelInputSize = 0;
            return 0;
        }

        try
        {
            var dims = _onnxSession.InputMetadata.Values.First().Dimensions;
            _modelInputSize = (dims.Length > 1 && dims[1] > 0) ? dims[1] : int.MaxValue;
        }
        catch
        {
            _modelInputSize = int.MaxValue; // Unknown/dynamic shape: assume it's safe
        }

        return _modelInputSize.Value;
    }

    private bool IsSameState(float[] s1, float[] s2)
    {
        if (s1 == null || s2 == null || s1.Length != s2.Length) return false;
        for (int i = 0; i < s1.Length; i++)
            if (Math.Abs(s1[i] - s2[i]) > 0.0001f) return false;
        return true;
    }

    public override double ScoreRondelSlot(int slot, Game game, NationState ns, Player controller, int factories, int units)
    {
        if (TrainingOverrideFor(controller) is int answer)
        {
            _cachedAction = answer;
        }
        else if (IsTraining && game.Name != null && game.Name.StartsWith("RL_Training_") && controller.BotName != null && controller.BotName.EndsWith("Agent"))
        {
            // If we are training but have no override, we need to pause the C# game loop and wait for Python.
            // Only pause if this player is the primary agent being trained.
            throw new RlTrainingPauseException();
        }
        else
        {
            var decision = (game, ns.Nation, ns.RondelPosition, game.TurnCount);
            if (!ReferenceEquals(decision.game, _rondelDecision.Game) || decision.Nation != _rondelDecision.Nation
                || decision.RondelPosition != _rondelDecision.Position || decision.TurnCount != _rondelDecision.Turn)
            {
                _rondelDecision = decision;
                _lastState = null; // _cachedAction is now a rondel answer; a bond decision must not reuse it
                var context = new RLDecisionContext(ns.RondelPosition.HasValue ? RLDecision.Rondel : RLDecision.FirstPlacement);
                var state = GetStateVector(game, controller, context);
                var mask = GetActionMask(game, controller.Id);
                _cachedAction = GetActionFromOnnx(game, controller, mask, context, state);
            }
        }

        // Actions 0-5 move 1-6 spaces; the placement actions reach the rest on a first placement.
        int targetSlot = RondelTargetSlot(ns.RondelPosition, _cachedAction)
                         ?? ((ns.RondelPosition ?? 0) + _cachedAction + 1) % RondelData.SlotCount;

        if (slot == targetSlot)
        {
            return 1000; // Force this choice
        }
        return -1000; // Don't pick this
    }

    /// <summary>The observation for this question (<see cref="RLStateEncoder"/>, shared with training). A test seam.</summary>
    internal virtual float[] GetStateVector(Game game, Player rlPlayer, RLDecisionContext context)
        => RLStateEncoder.Encode(game, rlPlayer, context);

    public override bool RetreatFromBattle(Game game, PendingBattle battle)
    {
        // The defender actually being asked. The first in the queue is not necessarily this bot's: a
        // human defender ahead of it stays in the queue until they answer, and reading the first one
        // asked the model from that human's seat.
        var defNationToResolve = battle.RespondingNation ?? game.PendingBattleDefenders.FirstOrDefault();
        if (!game.PendingBattleDefenders.Contains(defNationToResolve)) return false;

        var controllerId = game.NationStates.First(ns => ns.Nation == defNationToResolve).ControllerId;
        var controller = game.Players.First(p => p.Id == controllerId);

        if (TrainingOverrideFor(controller) is int answer)
        {
            // One answer, one defending nation: another of the trainee's nations defending in the same
            // battle is asked separately (HandleBotBattleResponse reaches it next and the trainee pauses).
            TrainingActionOverride.Value = null;
            return answer == RetreatAction;
        }
        else if (IsTraining && game.Name != null && game.Name.StartsWith("RL_Training_") && controller.BotName != null && controller.BotName.EndsWith("Agent"))
        {
            throw new RlTrainingPauseException();
        }

        var mask = GetActionMask(game, controller.Id);
        int action = GetActionFromOnnx(game, controller, mask, new RLDecisionContext(RLDecision.Battle, BattleDefender: defNationToResolve));
        return action == RetreatAction;
    }

    public override bool ShouldDestroyFactory(Game game, Nation nation, string territoryId, Player controller)
    {
        if (TrainingOverrideFor(controller) is int answer)
        {
            return answer == FactoryDestroyAction;
        }
        else if (IsTraining && game.Name != null && game.Name.StartsWith("RL_Training_") && controller.BotName != null && controller.BotName.EndsWith("Agent"))
        {
            throw new RlTrainingPauseException();
        }

        // Models exported before this decision existed don't have logits for it; fall back to the heuristic.
        if (GetModelActionOutputSize() < LegacyActionSize)
        {
            return base.ShouldDestroyFactory(game, nation, territoryId, controller);
        }

        bool[] mask = new bool[TotalActionSize];
        mask[FactoryDestroyAction] = true;
        mask[FactoryKeepAction] = true;

        // No territory in the "selected unit" slot: training asks this question after the move that set
        // it up has cleared the selection (TcpTrainingServer), so every trained model has only ever seen
        // it empty here. Passing the factory's territory put a feature in front of the model that, in all
        // its training, meant "the unit being moved".
        int action = GetActionFromOnnx(game, controller, mask, new RLDecisionContext(RLDecision.FactoryDestroy));
        return action == FactoryDestroyAction;
    }

    /// <summary>
    /// The import question as training asks it, for one unit on the board as it is now: Stop, or
    /// Army/Fleet in one of the nation's home cities (by Id order - the action-space layout, rule #17),
    /// with per-slot legality the engine's.
    /// </summary>
    internal static bool[] ImportMask(Game game, NationState ns, List<Territory> homeTerritories, out bool anyPlaceable)
    {
        bool[] mask = new bool[TotalActionSize];
        mask[ImportStopAction] = true;
        anyPlaceable = false;
        var orderedHome = homeTerritories.OrderBy(t => t.Id).ToList();
        for (int slotIdx = 0; slotIdx < orderedHome.Count && slotIdx < 4; slotIdx++)
        {
            // Allow every engine-legal home-province placement (including armies in LightBlue port
            // cities such as London, which connects to Europe's rail network via Paris).
            if (ImportEngine.CanPlace(game, ns.Nation, orderedHome[slotIdx].Id, UnitType.Army)) { mask[ImportPlaceActionBase + slotIdx * 2] = true; anyPlaceable = true; }
            if (ImportEngine.CanPlace(game, ns.Nation, orderedHome[slotIdx].Id, UnitType.Fleet)) { mask[ImportPlaceActionBase + slotIdx * 2 + 1] = true; anyPlaceable = true; }
        }
        return mask;
    }

    public override (UnitType Type, string TerritoryId)? ChooseNextImport(Game game, NationState ns, int remaining, List<Territory> homeTerritories)
    {
        var controller = game.Players.First(p => p.Id == ns.ControllerId);

        // During training, TcpTrainingServer handles Import directly step-by-step (see BotService.BotImport's early return).
        if (IsTraining && game.Name != null && game.Name.StartsWith("RL_Training_") && controller.BotName != null && controller.BotName.EndsWith("Agent"))
        {
            throw new RlTrainingPauseException();
        }

        // Models exported before this decision existed don't have logits for it; fall back to the heuristic
        // planner (base.ChooseImports directly - this class's ChooseImports would come straight back here).
        if (GetModelActionOutputSize() < LegacyActionSize)
        {
            var plan = base.ChooseImports(game, ns, remaining, homeTerritories);
            return plan.Count > 0 ? plan[0] : null;
        }

        var mask = ImportMask(game, ns, homeTerritories, out bool anyPlaceable);
        if (!anyPlaceable) return null;

        int action = GetActionFromOnnx(game, controller, mask, new RLDecisionContext(RLDecision.Import));
        if (action < ImportPlaceActionBase || action >= ImportPlaceActionBase + ImportPlaceActionCount) return null; // Stop (or invalid)

        var orderedHome = homeTerritories.OrderBy(t => t.Id).ToList();
        int idx = action - ImportPlaceActionBase;
        int chosenSlot = idx / 2;
        if (chosenSlot >= orderedHome.Count) return null;
        return ((idx % 2 == 0) ? UnitType.Army : UnitType.Fleet, orderedHome[chosenSlot].Id);
    }

    /// <summary>
    /// The policy decides one unit at a time on the live board (<see cref="ChooseNextImport"/>); a plan
    /// for several cannot be made from one board, so this answers with at most the first unit.
    /// </summary>
    public override List<(UnitType Type, string TerritoryId)> ChooseImports(Game game, NationState ns, int maxImport, List<Territory> homeTerritories)
    {
        var next = maxImport > 0 ? ChooseNextImport(game, ns, maxImport, homeTerritories) : null;
        return next == null ? new List<(UnitType Type, string TerritoryId)>() : new List<(UnitType Type, string TerritoryId)> { next.Value };
    }

    public override string? ChooseCityForFactory(Game game, Nation nation, List<Territory> validCities)
    {
        var ns = game.NationStates.First(n => n.Nation == nation);
        var controller = game.Players.First(p => p.Id == ns.ControllerId);

        // During training, TcpTrainingServer handles this directly (see BotService.BotBuildFactory's early return).
        if (IsTraining && game.Name != null && game.Name.StartsWith("RL_Training_") && controller.BotName != null && controller.BotName.EndsWith("Agent"))
        {
            throw new RlTrainingPauseException();
        }

        // Models exported before this decision existed don't have logits for it; fall back to the heuristic.
        if (GetModelActionOutputSize() < LegacyActionSize)
        {
            return base.ChooseCityForFactory(game, nation, validCities);
        }

        var orderedHome = TerritoryData.AllTerritories.Where(t => t.Nation == nation).OrderBy(t => t.Id).ToList();
        var validIds = validCities.Select(c => c.Id).ToHashSet();

        bool[] mask = new bool[TotalActionSize];
        mask[FactorySkipAction] = true;
        for (int slotIdx = 0; slotIdx < orderedHome.Count && slotIdx < FactoryBuildActionCount; slotIdx++)
        {
            if (validIds.Contains(orderedHome[slotIdx].Id)) mask[FactoryBuildActionBase + slotIdx] = true;
        }

        int action = GetActionFromOnnx(game, controller, mask, new RLDecisionContext(RLDecision.FactoryBuild));
        if (action < FactoryBuildActionBase || action >= FactoryBuildActionBase + FactoryBuildActionCount) return null; // Skip (or invalid)

        int chosenSlot = action - FactoryBuildActionBase;
        return chosenSlot < orderedHome.Count ? orderedHome[chosenSlot].Id : null;
    }

    /// <summary>
    /// The policy's answer for the unit being asked about, kept for the scoring calls that follow within
    /// the same question. Keyed by the turn and the unit's position as well as the unit: keyed by the
    /// unit alone and never cleared, a nation with a single army replayed the previous maneuver's answer
    /// in the next one without asking the model at all.
    /// </summary>
    private ThreadLocal<(Guid UnitId, int Turn, string TerritoryId, int ChosenAction)?> _maneuverCache = new();

    /// <summary>
    /// The maneuver question as training asks it, for one unit: end the phase now (63, the remaining
    /// units stay), keep this unit where it is (126), or one of the destinations the engine allows -
    /// fleets by <see cref="ManeuverEngine.FleetDestinationRefusal"/>, armies by
    /// <see cref="Imperial2030.Server.Helpers.ManeuverHelper.GetAllReachableArmyDestinations"/>, the same
    /// legality <c>BotService.BotManeuver</c> offers and <c>TcpTrainingServer</c> masks with.
    /// </summary>
    internal static bool[] ManeuverMask(Game game, Unit unit, Player controller)
    {
        bool[] mask = new bool[189];
        mask[63] = true;  // End the phase
        mask[126] = true; // Do Not Move

        IEnumerable<string> destinations = unit.UnitType == UnitType.Fleet
            ? (MapConnectivity.Adjacency.TryGetValue(unit.TerritoryId, out var neighbors) ? neighbors : Enumerable.Empty<string>())
                .Where(n => ManeuverEngine.FleetDestinationRefusal(game, unit, n, controller) == null)
            : Imperial2030.Server.Helpers.ManeuverHelper.GetAllReachableArmyDestinations(game, unit.TerritoryId, unit.Nation).Select(d => d.TerritoryId);

        foreach (var dest in destinations)
        {
            int mIdx = Array.IndexOf(AllManeuverTerritories, dest);
            if (mIdx >= 0) mask[127 + mIdx] = true;
        }
        return mask;
    }

    /// <summary>The policy's answer for <paramref name="unit"/>, asked once per unit and cached for the scoring calls that follow.</summary>
    private int ManeuverAction(Game game, Unit unit, Player controller)
    {
        var cache = _maneuverCache.Value;
        if (cache is not { } cached
            || cached.UnitId != unit.Id || cached.Turn != game.TurnCount || cached.TerritoryId != unit.TerritoryId)
        {
            cached = (unit.Id, game.TurnCount, unit.TerritoryId,
                      GetActionFromOnnx(game, controller, ManeuverMask(game, unit, controller),
                          new RLDecisionContext(RLDecision.ManeuverMove, SelectedTerritory: unit.TerritoryId)));
            _maneuverCache.Value = cached;
        }
        return cached.ChosenAction;
    }

    public override bool EndsManeuverPhaseEarly(Game game, Unit nextUnit, Player controller)
        => _onnxSession != null && ManeuverAction(game, nextUnit, controller) == 63;

    public override double ScoreManeuverDestination(Game game, Unit unit, string destinationId, Player controller)
    {
        if (_onnxSession == null)
        {
            return base.ScoreManeuverDestination(game, unit, destinationId, controller);
        }

        int chosenAction = ManeuverAction(game, unit, controller);

        int thisAction = 126;
        if (destinationId != unit.TerritoryId)
        {
            int idx = Array.IndexOf(AllManeuverTerritories, destinationId);
            if (idx >= 0) thisAction = 127 + idx;
        }

        return thisAction == chosenAction ? 1000 : -1000;
    }

    public override Bond? ChooseBondToBuy(Game game, Player actor, List<Nation> controlledNations, List<Bond> availableBonds)
    {
        if (TrainingOverrideFor(actor) is int answer)
        {
            _cachedAction = answer;
        }
        else if (IsTraining && game.Name != null && game.Name.StartsWith("RL_Training_") && actor.BotName != null && actor.BotName.EndsWith("Agent"))
        {
            throw new RlTrainingPauseException();
        }
        else
        {
            var context = new RLDecisionContext(RLDecision.Bond);
            var state = GetStateVector(game, actor, context);
            if (!IsSameState(state, _lastState))
            {
                _lastState = state;
                _rondelDecision = default; // _cachedAction is now a bond answer
                var mask = GetActionMask(game, actor.Id);
                _cachedAction = GetActionFromOnnx(game, actor, mask, context, state);
            }
        }

        if (_cachedAction == 63) return null; // Pass
        if (_cachedAction >= 9 && _cachedAction <= 62)
        {
            int bondIdx = _cachedAction - 9;
            int nationIdx = bondIdx / 9;
            int costIdx = bondIdx % 9;
            var imperial2030Nations = new[] { Nation.Russia, Nation.China, Nation.India, Nation.Brazil, Nation.USA, Nation.Europe };
            var bondCosts = new[] { 2, 4, 6, 9, 12, 16, 20, 25, 30 };

            var targetNation = imperial2030Nations[nationIdx];
            var targetCost = bondCosts[costIdx];

            return availableBonds.FirstOrDefault(b => b.Nation == targetNation && b.Cost == targetCost);
        }
        return null;
    }

    private int GetActionFromOnnx(Game game, Player controller, bool[] actionMask, RLDecisionContext context, float[]? state = null)
    {
        state ??= GetStateVector(game, controller, context);

        if (_onnxSession == null)
        {
            // Fallback to random if no model is loaded at all
            var validIndices = actionMask.Select((val, idx) => new { val, idx }).Where(x => x.val).Select(x => x.idx).ToList();
            if (validIndices.Count == 0) return 0;
            return validIndices[Random.Shared.Next(validIndices.Count)];
        }

        int modelInputSize = GetModelInputSize();
        if (modelInputSize != state.Length)
        {
            if (modelInputSize > 0 && modelInputSize < state.Length)
            {
                // Older model trained on a shorter state vector. Every new field is appended, never spliced in
                // (see RLStateEncoder), so the model's own input size is
                // always an exact prefix of the current vector — truncating reproduces precisely what it was
                // trained on, with no loss of information on anything it actually knows about. This is what
                // keeps older exported models fully playable at unchanged strength as the state vector grows.
                state = state[..modelInputSize];
            }
            else
            {
                // Model expects a shape we can't safely reconstruct a prefix for (larger than the current
                // vector, or an unreadable/dynamic shape) — fall back to random rather than risk a shape
                // mismatch at inference time.
                var validIndices = actionMask.Select((val, idx) => new { val, idx }).Where(x => x.val).Select(x => x.idx).ToList();
                if (validIndices.Count == 0) return 0;
                return validIndices[Random.Shared.Next(validIndices.Count)];
            }
        }

        // Create Tensor
        var inputTensor = new DenseTensor<float>(state, new[] { 1, state.Length });
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input", inputTensor)
        };

        // Run Inference
        using var results = _onnxSession.Run(inputs);
        var output = results.First().AsTensor<float>();

        // Apply Mask & Action Selection. Only the model's own outputs are read: an older model's output
        // is narrower than today's action space, and its masks never enable anything past it.
        int outputWidth = Math.Min(actionMask.Length, output.Dimensions[1]);
        int bestAction = -1;

        if (Temperature <= 0.001f)
        {
            float maxLogit = float.MinValue;
            for (int j = 0; j < outputWidth; j++)
            {
                if (actionMask[j])
                {
                    if (output[0, j] > maxLogit)
                    {
                        maxLogit = output[0, j];
                        bestAction = j;
                    }
                }
            }
        }
        else
        {
            var validLogits = new List<(int Index, float Logit)>();
            for (int j = 0; j < outputWidth; j++)
            {
                if (actionMask[j]) validLogits.Add((j, output[0, j]));
            }

            if (validLogits.Count > 0)
            {
                float maxValidLogit = validLogits.Max(x => x.Logit);
                var exps = validLogits.Select(x => (float)Math.Exp((x.Logit - maxValidLogit) / Temperature)).ToList();
                float sumExp = exps.Sum();
                float randomVal = (float)Random.Shared.NextDouble() * sumExp;

                float cumulative = 0;
                for (int i = 0; i < validLogits.Count; i++)
                {
                    cumulative += exps[i];
                    if (randomVal <= cumulative)
                    {
                        bestAction = validLogits[i].Index;
                        break;
                    }
                }
                if (bestAction == -1) bestAction = validLogits.Last().Index;
            }
        }

        TotalActionCount++;
        if (bestAction < 0 || bestAction >= actionMask.Length || !actionMask[bestAction])
        {
            InvalidActionCount++;
            var validIndices = actionMask.Select((val, idx) => new { val, idx }).Where(x => x.val).Select(x => x.idx).ToList();
            return validIndices.Count > 0 ? validIndices[0] : 0;
        }

        return bestAction;
    }

    private bool[] GetActionMask(Game game, Guid rlPlayerId)
    {
        int outputs = GetModelActionOutputSize();
        bool[] mask = new bool[outputs >= TotalActionSize ? TotalActionSize : 64];

        var rlPlayer = game.Players.FirstOrDefault(p => p.Id == rlPlayerId);
        if (rlPlayer == null) return mask;

        if (game.PendingBattleDefenders.Any())
        {
            bool rlIsDefender = game.PendingBattleDefenders.Any(def =>
                game.NationStates.Any(ns => ns.Nation == def && ns.ControllerId == rlPlayerId));

            if (rlIsDefender)
            {
                mask[FightAction] = true;
                mask[RetreatAction] = true;
                return mask;
            }
        }

        if (game.IsInvestorTurn)
        {
            // A bond reachable only through a trade-in is offered only to a model that can answer the
            // trade-in question that follows (ChooseTradeIn).
            FillInvestorMask(game, rlPlayer, mask, withTradeIns: outputs >= TradeInActionsEnd);
            return mask;
        }

        var ns = game.NationStates.FirstOrDefault(n => n.Nation == game.CurrentTurnNation);
        if (ns == null || ns.ControllerId != rlPlayerId) return mask;

        FillRondelMask(game, ns, rlPlayer, mask, outputs, UsesLearnedPersonalShortfall);
        return mask;
    }

    internal static void FillRondelMask(Game game, NationState ns, Player rlPlayer, bool[] mask, int outputs, bool allowFullShortfall = false)
    {
        int currentPos = ns.RondelPosition ?? 0;
        bool anyUnmasked = false;

        for (int dist = 1; dist <= RondelData.MaxMoveDistance; dist++)
        {
            int targetSlot = (currentPos + dist) % RondelData.SlotCount;
            int moveCost = RondelData.GetMoveCost(ns.RondelPosition, targetSlot, ns.Power);
            bool legal = IsSlotValid(ns, rlPlayer, targetSlot);
            if (legal && !ShouldMaskRondelSlot(game, ns, targetSlot, moveCost, allowFullShortfall))
            {
                mask[dist - 1] = true;
                anyUnmasked = true;
            }
        }

        // First placement may be on any space (p.6), and costs nothing.
        if (ns.RondelPosition == null && outputs >= FirstPlacementActionsEnd)
        {
            if (!ShouldMaskRondelSlot(game, ns, RondelData.TaxationSlot, 0, allowFullShortfall))
            {
                mask[PlaceOnTaxationAction] = true;
                anyUnmasked = true;
            }
            if (!ShouldMaskRondelSlot(game, ns, RondelData.ManeuverSlot2, 0, allowFullShortfall))
            {
                mask[PlaceOnManeuver2Action] = true;
                anyUnmasked = true;
            }
        }

        // Fallback: if every affordable slot was filtered out, re-enable all affordable legal slots.
        if (!anyUnmasked)
        {
            for (int dist = 1; dist <= RondelData.MaxMoveDistance; dist++)
            {
                int targetSlot = (currentPos + dist) % RondelData.SlotCount;
                mask[dist - 1] = IsSlotValid(ns, rlPlayer, targetSlot);
            }
            if (ns.RondelPosition == null && outputs >= FirstPlacementActionsEnd)
            {
                mask[PlaceOnTaxationAction] = true;
                mask[PlaceOnManeuver2Action] = true;
            }
        }

        mask[RondelData.MaxMoveDistance] = false; // Action 6 is unused for Rondel (moving 7 spaces is illegal in Imperial 2030)

        // Failsafe: if no actions are somehow valid, just force action 0 (move 1 space)
        bool anyFirstPlacement = outputs >= FirstPlacementActionsEnd
            && (mask[PlaceOnTaxationAction] || mask[PlaceOnManeuver2Action]);
        if (!mask.Take(RondelData.MaxMoveDistance).Any(m => m) && !anyFirstPlacement)
        {
            mask[0] = true;
        }
    }

    internal static bool ShouldMaskRondelSlot(Game game, NationState ns, int targetSlot, int moveCost, bool allowFullShortfall = false)
    {
        if (ns.RondelPosition is int fromSlot)
        {
            // Never pay extra to reach the farther of two identical spaces (Prod1/Prod2 or Man1/Man2)
            // when the nearer twin is reachable and cheaper (e.g. Factory -> Prod2 for 4M when Prod1 is free).
            if (TcpTrainingServer.PaidForTheFartherTwinSlot(fromSlot, targetSlot, ns.Power))
                return true;

            bool crossesInvestor = CrossesInvestorSlot(fromSlot, targetSlot);
            if (!crossesInvestor && IsRondelSlotEffectivelyWasted(game, ns, targetSlot, moveCost, allowFullShortfall))
            {
                // Never pay personal cash to land on a dead slot that doesn't even cross Investor,
                // and never land on a dead Factory/Import slot without crossing Investor.
                if (moveCost > 0 || targetSlot == RondelData.FactorySlot || targetSlot == RondelData.ImportSlot)
                    return true;
            }
        }
        else if (IsRondelSlotEffectivelyWasted(game, ns, targetSlot, moveCost, allowFullShortfall)
            && (targetSlot == RondelData.FactorySlot || targetSlot == RondelData.ImportSlot))
        {
            return true;
        }

        return false;
    }

    private static bool IsRondelSlotEffectivelyWasted(Game game, NationState ns, int targetSlot, int moveCost, bool allowFullShortfall)
    {
        if (allowFullShortfall)
        {
            return RLStateEncoder.IsWastedRondelSpace(game, ns, targetSlot, moveCost, allowFullShortfall: true);
        }

        // Legacy RL-5..RL-10: allow small 1M-2M personal-cash shortfalls via BotStrategyBase's
        // heuristic so they can take high-EV builds/urgent defense without burning 3M-5M late-game.
        var ctrl = game.Players.FirstOrDefault(p => p.Id == ns.ControllerId);
        if (ctrl != null && targetSlot == RondelData.FactorySlot && ns.Treasury < GameConstants.FactoryCost)
        {
            if (CanFundFactoryWithPersonalShortfall(game, ns, ctrl, moveCost)
                && Engine.FactoryEngine.BuildableCities(game, ns.Nation).Any())
            {
                return false;
            }
            return true;
        }
        if (ctrl != null && targetSlot == RondelData.ImportSlot && ns.Treasury < GameConstants.ImportUnitCost)
        {
            return !CanFundNextImportWithPersonalShortfall(game, ns, ctrl, personalSpentSoFar: 0, moveCost);
        }

        return RLStateEncoder.IsWastedRondelSpace(game, ns, targetSlot);
    }

    private static bool CrossesInvestorSlot(int fromSlot, int targetSlot)
    {
        if (targetSlot == RondelData.InvestorSlot) return false;
        int dist = RondelData.GetMoveDistance(fromSlot, targetSlot);
        for (int i = 1; i < dist; i++)
        {
            if ((fromSlot + i) % RondelData.SlotCount == RondelData.InvestorSlot)
                return true;
        }
        return false;
    }

    private static bool IsSlotValid(NationState ns, Player rlPlayer, int targetSlot)
    {
        if (ns.RondelPosition.HasValue && ns.RondelPosition.Value == targetSlot) return false;

        int moveCost = RondelData.GetMoveCost(ns.RondelPosition, targetSlot, ns.Power);
        return rlPlayer.Cash >= moveCost;
    }
}
