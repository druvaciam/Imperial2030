using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Imperial2030.Server.Data;
using Imperial2030.Server.Engine;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services.Bots.Strategies;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Imperial2030.Server.Helpers;
using Microsoft.Extensions.Configuration;

namespace Imperial2030.Server.Services;

public class TcpTrainingServer : BackgroundService
{
    private readonly BotService _botService;
    private readonly ILogger<TcpTrainingServer> _logger;

    // Concurrent because multiple training envs (e.g. SubprocVecEnv workers) each hold their own TCP
    // connection to this server and can Reset/Step in parallel, all hitting this dictionary concurrently.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, TrainingSession> _sessions = new();

    /// <summary>
    /// The port the Python training env connects to. 5295 unless <c>Training:Port</c> says otherwise
    /// (so <c>Training__Port=5296</c> in the environment, or the same key in appsettings) - a smoke run
    /// can then use its own server while a real training run keeps 5295.
    /// </summary>
    public const int DefaultPort = 5295;

    public int Port { get; }

    public TcpTrainingServer(BotService botService, ILogger<TcpTrainingServer> logger, IConfiguration? configuration = null)
    {
        _botService = botService;
        _logger = logger;
        Port = configuration?.GetValue<int?>("Training:Port") ?? DefaultPort;
    }

    public class TrainingSession
    {
        public Game Game { get; set; } = default!;
        public Guid RLPlayerId { get; set; }
        public string? ManeuverSelectedTerritoryId { get; set; } // Non-null when in Stage 2
        public string? PendingFactoryDestructionTerritoryId { get; set; } // Non-null while awaiting a Destroy/Keep decision
        // Territories already asked about this turn (destroyed or kept). Nothing about the board changes when
        // the agent chooses Keep, so re-scanning for candidates without this would re-offer the exact same
        // territory forever — this cap ensures each qualifying stack is asked at most once per turn.
        public HashSet<string> DecidedFactoryDestructionTerritoriesThisTurn { get; set; } = new();
        /// <summary>
        /// The nation that landed on the Factory slot THIS TURN and still owes a build/skip decision, or
        /// null. Set by the rondel move, cleared when the decision is made or the turn moves on. Kept as
        /// session state on purpose: RondelPosition persists across turns and HasBuiltThisTurn is cleared
        /// every turn, so deriving "decision owed" from those two would say yes on every later turn too.
        /// </summary>
        public Nation? FactoryDecisionOwedBy { get; set; }

        public int? PendingImportRemaining { get; set; } // Non-null while stepping through an Import decision sequence

        /// <summary>
        /// The nation whose turn the Import sequence belongs to, set by the rondel move like
        /// <see cref="FactoryDecisionOwedBy"/>. The sequence is dropped if the turn moves on without it
        /// finishing (a government change in an Investor turn a Swiss Bank's forced stop opened hands the
        /// nation to a bot).
        /// </summary>
        public Nation? ImportSequenceNation { get; set; }
        /// <summary>
        /// Units placed so far by the current step-by-step Import sequence: its count feeds the
        /// wasted-import-with-money penalty, its contents are what ImportEngine.CompleteImport logs.
        /// </summary>
        public List<(UnitType UnitType, string TerritoryId)> ImportPlacedThisSequence { get; set; } = new();
        public int ImportPersonalSpentThisSequence { get; set; }

        /// <summary>
        /// Board-position baseline for the RL-controlled nation's current Maneuver. Set on arriving on
        /// either Maneuver rondel slot and cleared only after the complete phase, including battles,
        /// territory control, and factory-destruction decisions, has resolved.
        /// </summary>
        public ManeuverOutcomeSnapshot? ManeuverOutcome { get; set; }

        /// <summary>
        /// Multiplier applied to every shaping term before it is folded into the reward, set per episode
        /// by the trainer (see train.py's CurriculumCallback). 1.0 reproduces the historical behaviour, so
        /// a client that never sends it - including any older imperial_env.py - is unaffected.
        /// </summary>
        public float ShapingScale { get; set; } = 1.0f;

        /// <summary>
        /// An ADDITIONAL multiplier on the two Factory penalties only (the wasted-Factory rondel penalty
        /// and the avoidable-skip penalty), on top of <see cref="ShapingScale"/>.
        ///
        /// Exists because the Factory slot is uniquely trap-shaped. A nation has four home cities and can
        /// hold at most one factory in each (Imperial-2030-Rules.pdf p.7, "Only one factory may be built in
        /// each city"), two of which are already built at setup (p.4) - so the USUAL number of builds
        /// available across a game is two, after which landing on the slot does nothing and is penalised.
        /// Not a limit: three armies can destroy a foreign factory (p.11), which frees that city to be
        /// built in again - GetFactoryBuildOptions gates only on !HasFactory, so the engine allows the
        /// rebuild. It is rare rather than impossible (one destruction across the 260-move exported game),
        /// which is enough to make the slot mostly-dead late without ever being reliably dead.
        ///
        /// An agent that has not yet discovered what a factory pays back sees only the dead landings and
        /// learns to avoid the slot outright - measured at 0.30 factories built per nation-stint for RL-3
        /// against the 1.54 the heuristic bots manage (Tests/RLPerNationBehaviourTests). Holding this at 0
        /// early lets the payoff be discovered first, then ramps it back to 1.
        /// </summary>
        public float FactoryPenaltyScale { get; set; } = 1.0f;

        public int TotalSessionSteps { get; set; } = 0;
        public int LastTurnCount { get; set; } = -1;
        public int ConsecutiveSameTurnSteps { get; set; } = 0;

        /// <summary>
        /// PPO's discount, sent by the trainer. The score estimate enters the reward as potential-based
        /// shaping, gamma * Phi(next) - Phi(now), which needs the same gamma the returns are computed with.
        /// </summary>
        public float Gamma { get; set; } = DefaultGamma;

        /// <summary>
        /// A move or stay whose posture the agent is being asked next (p.10: hostile or friendly). Armed by
        /// the destination step that needs the answer, cleared by the step that gives it.
        /// </summary>
        public PendingHostilityChoice? PendingHostility { get; set; }

        /// <summary>
        /// A bond the agent chose to buy while it holds lower bonds of that nation it could return
        /// (p.11). Armed by the bond step, cleared by the trade-in step that completes the purchase.
        /// </summary>
        public Guid? PendingTradeInBondId { get; set; }

        /// <summary>Return the game with the final step (TcpRequest.RecordGame).</summary>
        public bool RecordGame { get; set; }
    }

    /// <summary>The unit, and where it is going - its own territory when it stays.</summary>
    public sealed record PendingHostilityChoice(Guid UnitId, string TargetId, bool Stay);

    /// <summary>The discount train.py trains with; used when a client does not send one.</summary>
    public const float DefaultGamma = 0.995f;

    public const int MinPlayers = 2;
    public const int MaxPlayers = 6;

    public sealed class ManeuverOutcomeSnapshot
    {
        public Nation Nation { get; set; }
        public int TurnCount { get; set; }
        public float InitialStrategicPotential { get; set; }
        public bool AnyUnitChangedTerritory { get; set; }
        public bool DirectEventOccurred { get; set; }
    }

    public class TcpRequest
    {
        [JsonPropertyName("command")]
        public string Command { get; set; } = ""; // "reset" or "step"

        [JsonPropertyName("sessionId")]
        public string SessionId { get; set; } = "";

        [JsonPropertyName("action")]
        public int Action { get; set; }

        [JsonPropertyName("botType")]
        public string? BotType { get; set; }

        [JsonPropertyName("opponents")]
        public List<string>? Opponents { get; set; }

        // Curriculum knobs, sent on "reset". Nullable on purpose: absent means "keep the default of 1.0",
        // so an older Python client that does not know about them trains exactly as it did before.
        [JsonPropertyName("shapingScale")]
        public float? ShapingScale { get; set; }

        [JsonPropertyName("factoryPenaltyScale")]
        public float? FactoryPenaltyScale { get; set; }

        /// <summary>PPO's gamma, for the potential-based score shaping (see TrainingSession.Gamma).</summary>
        [JsonPropertyName("gamma")]
        public float? Gamma { get; set; }

        /// <summary>Players in this episode's game, agent included (2-6; default 6).</summary>
        [JsonPropertyName("playerCount")]
        public int? PlayerCount { get; set; }

        /// <summary>
        /// Return this episode's game, importable, on the step that ends it (StepResponse.GameExport).
        /// train.py asks for it on one evaluation game, so the evaluation can be watched as a replay.
        /// </summary>
        [JsonPropertyName("recordGame")]
        public bool? RecordGame { get; set; }
    }

    public class ResetResponse
    {
        [JsonPropertyName("sessionId")]
        public string SessionId { get; set; } = "";

        [JsonPropertyName("state")]
        public float[] State { get; set; } = Array.Empty<float>();

        [JsonPropertyName("actionMask")]
        public bool[] ActionMask { get; set; } = Array.Empty<bool>();

        // The shapes the Python env should declare. Reported rather than hardcoded on both sides, so an
        // appended state float (rule #17) cannot leave the env declaring a stale width.
        [JsonPropertyName("stateSize")]
        public int StateSize { get; set; } = RLBotStrategy.StateSize;

        [JsonPropertyName("actionSize")]
        public int ActionSize { get; set; } = RLBotStrategy.TotalActionSize;
    }

    public class StepResponse
    {
        [JsonPropertyName("state")]
        public float[] State { get; set; } = Array.Empty<float>();

        [JsonPropertyName("reward")]
        public float Reward { get; set; }

        [JsonPropertyName("done")]
        public bool Done { get; set; }

        [JsonPropertyName("actionMask")]
        public bool[] ActionMask { get; set; } = Array.Empty<bool>();

        /// <summary>
        /// Set on the step that ends the game, absent otherwise: the agent's real score minus the best
        /// other player's (Game.CalculateScore - no shaping, no dense estimate), and whether it won under
        /// the rulebook's ranking, ties included. The trainer picks its best checkpoint from these rather
        /// than from the shaped reward, which changes meaning as the curriculum moves on.
        /// </summary>
        [JsonPropertyName("finalMargin")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public float? FinalMargin { get; set; }

        [JsonPropertyName("won")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Won { get; set; }

        /// <summary>
        /// The finished game as the game's Import reads it (GameExportBuilder), only when the reset asked
        /// for it (TcpRequest.RecordGame) and only on the step that ends the game.
        /// </summary>
        [JsonPropertyName("gameExport")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? GameExport { get; set; }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, Port);
        listener.Start();
        _logger.LogInformation($"TcpTrainingServer listening on 127.0.0.1:{Port}");

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stoppingToken);
                _ = HandleClientAsync(client, stoppingToken); // Fire and forget
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            listener.Stop();
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken stoppingToken)
    {
        using (client)
        using (var networkStream = client.GetStream())
        using (var reader = new StreamReader(networkStream))
        using (var writer = new StreamWriter(networkStream) { AutoFlush = true })
        {
            _logger.LogInformation("RL Client connected");
            string? currentSessionId = null;
            try
            {
                while (!stoppingToken.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(stoppingToken);
                    if (line == null) break; // Client disconnected

                    var req = JsonSerializer.Deserialize<TcpRequest>(line);
                    if (req == null) continue;

                    if (req.Command == "reset")
                    {
                        var res = await HandleResetAsync(req);
                        currentSessionId = res.SessionId;
                        await writer.WriteLineAsync(JsonSerializer.Serialize(res));
                    }
                    else if (req.Command == "step")
                    {
                        currentSessionId = req.SessionId;
                        var res = await HandleStepAsync(req);
                        if (res != null)
                        {
                            await writer.WriteLineAsync(JsonSerializer.Serialize(res));
                        }
                        else
                        {
                            await writer.WriteLineAsync("{}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling RL client");
            }
            finally
            {
                // If the connection drops mid-episode (crash, killed Python worker, any of the disconnects
                // this session has been debugging) before the game reaches GameStatus.Finished, the normal
                // cleanup path near the end of HandleStepAsync never runs. Without this, the orphaned
                // TrainingSession (its whole in-memory Game graph) and that game's RLBotStrategy cache
                // entries would leak for the life of the server process. TryRemove is a safe no-op if the
                // session already cleaned itself up normally (the common case).
                if (currentSessionId != null && _sessions.TryRemove(currentSessionId, out var orphanedSession))
                {
                    _botService.ClearStrategyCache(orphanedSession.Game.Players);
                    _logger.LogWarning($"[RL DIAGNOSTIC] Cleaned up orphaned training session {currentSessionId} on disconnect (game never reached Finished).");
                }
            }
            _logger.LogInformation("RL Client disconnected");
        }
    }

    private async Task<ResetResponse> HandleResetAsync(TcpRequest req)
    {
        // 1. Create a quick, isolated game in the DB
        var gameId = Guid.NewGuid();
        var game = new Game
        {
            Id = gameId,
            Name = "RL_Training_" + gameId.ToString().Substring(0, 4),
            Status = GameStatus.InProgress,
            CurrentTurnNation = Nation.Russia
        };

        var opponentsList = req.Opponents != null && req.Opponents.Any() ? req.Opponents.ToArray() : new[] { "Random", "Default" };
        var rng = new Random();
        var players = new List<Player>();
        int playerCount = Math.Clamp(req.PlayerCount ?? MaxPlayers, MinPlayers, MaxPlayers);
        for (int i = 0; i < playerCount; i++)
        {
            var p = new Player { Id = Guid.NewGuid(), GameId = gameId, UserId = null, IsBot = true, BotName = $"Bot {i}", Cash = 2 };
            if (i > 0)
            {
                p.BotType = opponentsList[rng.Next(opponentsList.Length)];
                p.BotName = $"{p.BotType} Bot {i}";
            }
            players.Add(p);
        }
        var rlPlayer = players[0];
        rlPlayer.BotName = string.IsNullOrEmpty(req.BotType) ? "RLAgent" : $"{req.BotType}Agent"; // We will control player 0
        rlPlayer.BotType = string.IsNullOrEmpty(req.BotType) ? "RL" : req.BotType;

        RLBotStrategy.IsTraining = true;
        game.Players = players;
        game.ActingPlayerId = rlPlayer.Id; // Starts acting

        // Set up like a real game (GamesController.StartGame): the deal, governments, investor card, cash,
        // and the StartGame entry with the roster/setup snapshot - without it a halted session's export
        // is unimportable and so unreplayable, exactly when someone most wants to watch it back.
        var started = GameLifecycle.Start(null, game, forcedDistribution: null, GameConstants.SystemPlayerName);
        if (!started.Ok) throw new InvalidOperationException($"Training game set-up failed: {started.Error}");

        var sessionId = Guid.NewGuid().ToString();
        // Curriculum values arrive per episode rather than once per connection, so a schedule can move
        // while a long-lived SubprocVecEnv worker keeps the same socket open. Clamped because they come
        // off the wire: a negative scale would invert every penalty into a reward.
        _sessions[sessionId] = new TrainingSession
        {
            Game = game,
            RLPlayerId = rlPlayer.Id,
            ShapingScale = Math.Clamp(req.ShapingScale ?? 1.0f, 0f, 10f),
            FactoryPenaltyScale = Math.Clamp(req.FactoryPenaltyScale ?? 1.0f, 0f, 10f),
            Gamma = Math.Clamp(req.Gamma ?? DefaultGamma, 0f, 1f),
            RecordGame = req.RecordGame ?? false,
        };

        // Start the episode at the agent's first decision. Set-up gives the first turn to the first
        // governed nation, usually an opponent's: returned as it was, the position had an all-false
        // mask, the trainer sampled a meaningless action for it, and the step after was paid for the
        // opponents' turns.
        _botService.SkipDelays = true;
        await AdvanceUntilRLTurn(game, rlPlayer.Id);

        var state = GetStateVector(game, _sessions[sessionId]);
        var mask = GetActionMask(game, _sessions[sessionId]);

        return new ResetResponse { SessionId = sessionId, State = state, ActionMask = mask };
    }

    private async Task TryPlayBotTurnAsync(Game game)
    {
        if (game.IsInvestorTurn && game.ActingPlayerId.HasValue)
        {
            var actor = game.Players.FirstOrDefault(p => p.Id == game.ActingPlayerId);
            if (actor != null && actor.IsBot)
            {
                try
                {
                    await _botService.BotInvestorAction(null, game, actor);
                }
                catch (Bots.Strategies.RlTrainingPauseException)
                {
                    return; // Pause loop so RL Python env can fetch state
                }
            }
        }
        else if (game.PendingBattleDefenders.Any())
        {
            try
            {
                await _botService.HandleBotBattleResponse(null, game);
            }
            catch (Bots.Strategies.RlTrainingPauseException)
            {
                return; // Pause loop so RL Python env can fetch state
            }
        }
        else if (game.PendingSwissBankForceNation != null)
        {
            var botResponders = game.PendingSwissBankResponders
                .Select(id => game.Players.FirstOrDefault(p => p.Id == id))
                .Where(p => p != null && p.IsBot)
                .ToList();

            if (botResponders.Any())
            {
                try
                {
                    await _botService.HandleBotSwissBankResponse(null, game, botResponders);
                }
                catch (Bots.Strategies.RlTrainingPauseException)
                {
                    return;
                }
            }
        }
        else
        {
            var nationState = game.NationStates.FirstOrDefault(ns => ns.Nation == game.CurrentTurnNation);
            if (nationState?.ControllerId != null)
            {
                var controller = game.Players.First(p => p.Id == nationState.ControllerId);
                if (controller != null && controller.IsBot)
                {
                    try
                    {
                        await _botService.ExecuteBotTurn(null, game, nationState, controller);
                    }
                    catch (Bots.Strategies.RlTrainingPauseException)
                    {
                        // Pause the game loop so the Training Controller can fetch the next action from Python
                        return;
                    }
                }
            }
        }
    }

    private async Task<StepResponse?> HandleStepAsync(TcpRequest req)
    {
        if (!_sessions.TryGetValue(req.SessionId, out var session)) return null;
        var game = session.Game;
        if (game == null) return null;

        // A Maneuver snapshot is valid for exactly one nation turn. Normal completion clears it below;
        // this guard handles episode end or any defensive recovery path that moved the turn on first.
        if (session.ManeuverOutcome is { } staleManeuver
            && (game.Status != GameStatus.InProgress
                || staleManeuver.Nation != game.CurrentTurnNation
                || staleManeuver.TurnCount != game.TurnCount))
        {
            session.ManeuverOutcome = null;
        }

        session.TotalSessionSteps++;
        if (session.LastTurnCount == game.TurnCount)
        {
            session.ConsecutiveSameTurnSteps++;
        }
        else
        {
            session.LastTurnCount = game.TurnCount;
            session.ConsecutiveSameTurnSteps = 0;
        }

        // Halting throws on purpose. A session that hits either limit is a BUG whose cause is not yet
        // known, and swallowing it - ending the episode quietly so training carries on - would hide the
        // thing that needs fixing. It stays loud until somebody explains why a game ran 30x its normal
        // length. The state dumped below is what that explanation will be built from.
        var haltReason = SessionHaltReason(session.TotalSessionSteps, session.ConsecutiveSameTurnSteps);
        if (haltReason != null)
        {
            // Dump enough state to identify the CAUSE. The first occurrence logged only the step count,
            // which said a game ran long and nothing about why - no power points, no phase, no pending
            // battle. A game ends when a nation reaches 25 power (Imperial-2030-Rules.pdf p.12), so the
            // power column is the first thing to read: all six sitting low means nobody is taxing, which
            // is a very different bug from one nation stuck mid-phase.
            var powers = string.Join(", ", game.NationStates
                .OrderBy(n => n.Nation)
                .Select(n => $"{n.Nation}={n.Power}pp/{n.Treasury}M/{game.Units.Count(u => u.Nation == n.Nation)}u"));

            // Player CASH, not just nation treasuries. Those are different things and only one of them is
            // the player's: p.7 says treasuries are "held in trust" and may not be spent personally, while
            // cash buys bonds and is half the final score. Dumping only treasuries made it impossible to
            // answer "did the agent run out of money?" from a halt - it had to be reconstructed from the
            // action log afterwards, which showed the opposite of what the treasury column suggested.
            var cash = string.Join(", ", game.Players
                .OrderByDescending(pl => pl.Cash)
                .Select(pl => $"{pl.BotName ?? GameConstants.SystemPlayerName}={pl.Cash}M/{game.Bonds.Count(b => b.HolderId == pl.Id)}bonds"));

            _logger.LogError(
                $"[RL DIAGNOSTIC] Session {req.SessionId} {haltReason}. " +
                $"STATE: turn #{game.TurnCount} {game.CurrentTurnNation}, " +
                $"phase={game.CurrentManeuverPhase}, investorTurn={game.IsInvestorTurn}, " +
                $"pendingBattle={(game.PendingBattleDefenders.Any() ? $"{game.PendingBattleTerritoryId} vs {string.Join("/", game.PendingBattleDefenders)}" : "none")}, " +
                $"pendingSwissBank={game.PendingSwissBankForceNation?.ToString() ?? "none"}, " +
                $"consecutiveSameTurn={session.ConsecutiveSameTurnSteps}, factories={game.TerritoryStates.Count(t => t.HasFactory)}. " +
                $"NATIONS: {powers}. PLAYERS: {cash}");

            // The state line above is ONE FRAME. It cannot say whether power was still climbing or had
            // plateaued hundreds of turns earlier, and reading a trajectory out of a single snapshot is
            // how the first analysis of this went wrong. Export the whole game so it can be replayed and
            // the trajectory actually looked at - same GameExportDto shape ExportGame produces, so it
            // imports through the existing endpoint with no special handling.
            TryExportStuckGame(game, req.SessionId);

            throw new InvalidOperationException($"Game session {req.SessionId} {haltReason}. Halting stuck session.");
        }

        var player = game.Players.First(p => p.Id == session.RLPlayerId);
        string rlPlayerName = player.BotName ?? "Bot";

        float prevVP = CalculateRelativeVP(game, session.RLPlayerId);
        int preActionCount = game.Actions.Count;

        // Snapshot pre-turn state to detect wasted actions
        var preNs = game.NationStates.FirstOrDefault(n => n.Nation == game.CurrentTurnNation);
        int? preTreasury = preNs?.Treasury;
        int? preRondelPos = preNs?.RondelPosition;
        // What Taxation would pay the acting nation right now. Taken here, not at the end of the step:
        // by then the move, its action and every opponent's turn have happened, and flags, factories and
        // blockades - all of which the figure is derived from - may have moved on.
        var preTaxPreview = preNs == null ? default : Helpers.TaxationHelper.PreviewTaxation(game, preNs);
        int preTaxPowerGain = preNs == null
            ? 0
            : Math.Min(preTaxPreview.ExpectedPowerGain, Math.Max(0, GameConstants.MaxPowerPoints - preNs.Power));
        int preTaxBonus = preNs == null ? 0 : preTaxPreview.ExpectedBonus;
        bool preTaxPowerBenefitsController = preNs != null && PowerBenefitsController(game, preNs.Nation, session.RLPlayerId);
        int preInvestorNetCashDelta = preNs == null ? 0 : Helpers.InvestorHelper.PreviewInterestPayment(game, preNs, player).NetControllerCashDelta;
        bool preWinningGameEndingTaxation = preNs != null && Helpers.TaxationHelper.IsProjectedWinningGameEndingTaxation(game, preNs, player);
        bool wasRondelTurn = !game.IsInvestorTurn && !game.PendingBattleDefenders.Any()
                             && preNs != null && preNs.ControllerId == session.RLPlayerId;

        int preFlags = 0;
        int preHostilesInHome = 0;
        // Whether Production / Maneuver could do anything, judged on the board the agent moved on. The
        // reward used to judge them on the board after the move: after Production had already built the
        // units (a nation producing its last army read as "at the cap, wasted") and after every opponent
        // had played (a unit lost on an opponent's turn turned the agent's Maneuver into "no units").
        bool preProductionWasted = false;
        bool preManeuverWasted = false;
        // Factory too: a Swiss Bank forcing the stop lets opponents play before the penalty is judged.
        bool preFactoryWasted = false;
        bool preAllFactoriesBuilt = false;
        int expectedTaxBonus = 0;
        int expectedTaxTreasuryGain = 0;
        int expectedTaxPowerGain = 0;
        bool isTaxationAction = false;

        if (preNs != null && preNs.ControllerId == session.RLPlayerId)
        {
            preFlags = game.TerritoryStates.Count(t => t.Controller == preNs.Nation);
            var homeTerritories = TerritoryData.AllTerritories.Where(t => t.Nation == preNs.Nation).Select(t => t.Id).ToHashSet();
            preHostilesInHome = game.Units.Count(u => homeTerritories.Contains(u.TerritoryId) && u.Nation != preNs.Nation && u.IsHostile);
            preProductionWasted = IsWastedRondelSpace(game, preNs, RondelData.ProductionSlot1);
            preManeuverWasted = IsWastedRondelSpace(game, preNs, RondelData.ManeuverSlot1);
            preFactoryWasted = IsWastedRondelSpace(game, preNs, RondelData.FactorySlot, moveCost: 0, allowFullShortfall: true);
            preAllFactoriesBuilt = TerritoryData.AllTerritories
                .Where(t => t.Nation == preNs.Nation && t.CityType != CityType.None)
                .All(city => game.TerritoryStates.Any(t => t.TerritoryId == city.Id && t.HasFactory));

            if (wasRondelTurn && RLBotStrategy.RondelTargetSlot(preRondelPos, req.Action) is int taxTargetSlot)
            {
                if (taxTargetSlot == RondelData.TaxationSlot)
                {
                    isTaxationAction = true;
                    expectedTaxBonus = preTaxBonus;
                    expectedTaxTreasuryGain = preTaxPreview.ExpectedTreasuryGain;
                    expectedTaxPowerGain = preTaxPowerGain;
                }
            }
        }

        var preUnitCounts = game.Units.GroupBy(u => u.Nation).ToDictionary(g => g.Key, g => g.Count());
        var preFactoryCounts = game.TerritoryStates.Where(t => TerritoryData.AllTerritories.First(x => x.Id == t.TerritoryId).Nation.HasValue).GroupBy(t => TerritoryData.AllTerritories.First(x => x.Id == t.TerritoryId).Nation).ToDictionary(g => g.Key, g => g.Where(t => t.HasFactory).Count());
        var preOccupiedFactories = game.TerritoryStates.Where(t => t.HasFactory).ToDictionary(
            t => t.TerritoryId,
            t => game.Units.Any(u => u.TerritoryId == t.TerritoryId && u.Nation != TerritoryData.AllTerritories.FirstOrDefault(x => x.Id == t.TerritoryId)?.Nation && u.IsHostile)
        );
        var shaping = new ShapingReward();

        bool wasImportAction = false;
        bool wasFactoryBuildAction = false;
        ManeuverOutcomeSnapshot? completedManeuver = null;
        float completedManeuverPotential = 0f;

        void MarkDirectManeuverEvent(Nation actingNation)
        {
            var snapshot = completedManeuver ?? session.ManeuverOutcome;
            if (snapshot?.Nation == actingNation) snapshot.DirectEventOccurred = true;
        }

        // The flag is scoped to one turn of one nation. If the turn has moved on without it resolving
        // (a bot turn played inside AdvanceUntilRLTurn, a battle interposing, an episode reset), drop it
        // rather than let it fire on some later turn of that nation.
        if (session.FactoryDecisionOwedBy.HasValue && session.FactoryDecisionOwedBy != game.CurrentTurnNation)
        {
            session.FactoryDecisionOwedBy = null;
        }
        // Same for an Import sequence the turn moved past.
        if (session.PendingImportRemaining.HasValue && session.ImportSequenceNation != game.CurrentTurnNation)
        {
            session.PendingImportRemaining = null;
            session.ImportSequenceNation = null;
            session.ImportPlacedThisSequence = new();
            session.ImportPersonalSpentThisSequence = 0;
        }

        var factoryBuildNs = game.NationStates.FirstOrDefault(n => n.Nation == game.CurrentTurnNation);
        bool isFactoryBuildPending = IsFactoryDecisionPending(session, factoryBuildNs, session.RLPlayerId);

        if (isFactoryBuildPending)
        {
            wasFactoryBuildAction = true;
            var ns = factoryBuildNs!;
            // Evaluated BEFORE the build below mutates Treasury/HasFactory — afterwards a successful build
            // has already spent the money and filled the city, so the same check would misreport what was
            // available at decision time (and would read the post-build treasury against the
            // factory-plus-import threshold, mis-tiering the penalty as well).
            float skipPenalty = AvoidableFactorySkipPenaltyFor(game, ns);
            bool built = false;

            if (req.Action >= RLBotStrategy.FactoryBuildActionBase && req.Action < RLBotStrategy.FactoryBuildActionBase + RLBotStrategy.FactoryBuildActionCount && TreasuryFundingRules.CanAfford(ns.Treasury, player.Cash, FactoryCost))
            {
                int slotIndex = req.Action - RLBotStrategy.FactoryBuildActionBase;
                var (orderedHome, canBuild) = GetFactoryBuildOptions(game, ns);

                if (slotIndex < orderedHome.Count && canBuild[slotIndex])
                {
                    var cityId = orderedHome[slotIndex].Id;
                    var build = FactoryEngine.BuildFactory(null, game, cityId);
                    if (!build.Ok)
                    {
                        // The mask said this slot was legal; the engine disagreeing is a bug in the mask.
                        throw new InvalidOperationException($"Training step: mask allowed a factory in {cityId} for {ns.Nation} but the engine refused: {build.Error}");
                    }

                    // Immediate reward for growing production capacity. Without this, the only reward signal for
                    // a new factory comes from the dense VP term's factoryScore, discounted by Power/5 — which is
                    // near-zero early game (when Power is low) i.e. exactly when this decision matters most. That
                    // starves the agent of any timely feedback for investing, so it tends to under-build and just
                    // cycle Taxation/Investor instead. This is deliberately unconditional (unlike the destroy/occupy
                    // rewards below, which only pay out when it visibly hurts a specific leading rival) — growth is
                    // valuable to the acting nation on its own merits, not contingent on comparing to a rival's interest.
                    // Sized to be comparable to the "wasted Factory action" penalty below (-8 base), not dwarfed by
                    // it — a +5/-15+ asymmetry taught the agent to just never visit the Factory slot at all, which
                    // showed up empirically as RL-3 building zero factories in 4 of 6 worst-loss test games while
                    // every single opponent bot built at least one in all 6 (see the RL-3 worst-loss export
                    // investigation). The goal here is a fair expected value for attempting under uncertainty, not
                    // eliminating the penalty for genuinely wasted attempts.
                    shaping.Add(FactoryBuildReward);
                    built = true;
                    _logger.LogInformation($"[RL REWARD] Built factory in {cityId} for {ns.Nation}. Reward: +{FactoryBuildReward}");
                }
            }

            // Landed on Factory, could build, chose not to. The skip action is always unmasked (with no
            // buildable city the mask would otherwise be empty), and the wasted-Factory penalty on the
            // rondel move only fires when the nation COULDN'T build - so this is the only cost of skipping.
            // The reduced tier applies when the treasury could not have covered a factory AND a full
            // Import: the skip may then be saving for imports rather than wasting the turn.
            if (!built && skipPenalty > 0f)
            {
                shaping.Add(-(skipPenalty * session.FactoryPenaltyScale));
                bool savingForImport = skipPenalty == ReducedFactorySkipPenalty;
                _logger.LogWarning(
                    $"[RL PENALTY] {ns.Nation} skipped an available factory build (treasury {ns.Treasury}M" +
                    (savingForImport ? ", too little to also fund a full import" : "") +
                    $"). Penalty: -{skipPenalty}");
            }

            ns.HasBuiltThisTurn = true; // Resolved either way (built, or explicitly/implicitly skipped)
            session.FactoryDecisionOwedBy = null;
        }
        else if (IsImportSequencePending(session, game))
        {
            wasImportAction = true;
            var ns = game.NationStates.First(n => n.Nation == game.CurrentTurnNation);

            if (req.Action >= RLBotStrategy.ImportPlaceActionBase && req.Action < RLBotStrategy.ImportPlaceActionBase + RLBotStrategy.ImportPlaceActionCount && session.PendingImportRemaining > 0)
            {
                int idx = req.Action - RLBotStrategy.ImportPlaceActionBase;
                int slotIndex = idx / 2;
                var unitType = (idx % 2 == 0) ? UnitType.Army : UnitType.Fleet;
                // The ORDER is the action-space layout (ImportPlaceActionBase + index * 2) and must not change - rule #17.
                var orderedHome = TerritoryData.AllTerritories.Where(t => t.Nation == ns.Nation).OrderBy(t => t.Id).ToList();

                if (slotIndex < orderedHome.Count && ImportEngine.CanPlace(game, ns.Nation, orderedHome[slotIndex].Id, unitType))
                {
                    var territoryId = orderedHome[slotIndex].Id;
                    bool usesPersonal = ns.Treasury < GameConstants.ImportUnitCost;
                    var place = ImportEngine.PlaceOne(null, game, territoryId, unitType);
                    if (!place.Ok)
                    {
                        // The mask said this placement was legal; the engine disagreeing is a bug in the mask.
                        throw new InvalidOperationException($"Training step: mask allowed importing a {unitType} to {territoryId} for {ns.Nation} but the engine refused: {place.Error}");
                    }
                    if (usesPersonal) session.ImportPersonalSpentThisSequence += GameConstants.ImportUnitCost;
                    session.PendingImportRemaining--;
                    session.ImportPlacedThisSequence.Add((unitType, territoryId));
                }

                if (session.PendingImportRemaining <= 0)
                {
                    ImportEngine.CompleteImport(null, game, session.ImportPlacedThisSequence, session.ImportPersonalSpentThisSequence);
                    session.PendingImportRemaining = null;
                    session.ImportSequenceNation = null;
                    session.ImportPersonalSpentThisSequence = 0;
                }
            }
            else
            {
                // Stop action, or an invalid/unrecognized action for this stage — finalize either way.
                // This is the only path that can resolve the sequence with nothing placed (the "ran out of
                // remaining slots" branch above can only be reached right after a successful placement), and
                // the sequence only ever starts when funds >= 1 (see where PendingImportRemaining is set),
                // so reaching here with zero placed unambiguously means affordable Import got wasted entirely.
                if (session.ImportPlacedThisSequence.Count == 0 && ns.Treasury >= GameConstants.ImportUnitCost)
                {
                    _logger.LogWarning($"[RL PENALTY] Wasted Import action by {ns.Nation}. Had money but imported 0 units.");
                    shaping.Add(-7.0f);
                }
                ImportEngine.CompleteImport(null, game, session.ImportPlacedThisSequence, session.ImportPersonalSpentThisSequence);
                session.PendingImportRemaining = null;
                session.ImportSequenceNation = null;
                session.ImportPersonalSpentThisSequence = 0;
            }
        }
        else if (session.PendingHostility is { } posture && !game.IsInvestorTurn)
        {
            // The answer to the posture question the destination step asked (p.10).
            session.PendingHostility = null;
            bool hostile = req.Action == RLBotStrategy.HostileAction;
            var unit = game.Units.FirstOrDefault(u => u.Id == posture.UnitId)
                       ?? throw new InvalidOperationException($"Training step: the unit whose posture was asked ({posture.UnitId}) is gone.");
            if (posture.Stay)
            {
                var stay = ManeuverEngine.StayInPosture(null, game, unit.Id, _ => hostile);
                if (!stay.Ok) throw new InvalidOperationException($"Training step: could not keep {unit.Nation}'s {unit.UnitType} in {unit.TerritoryId}: {stay.Error}");
            }
            else
            {
                MoveTraineeUnit(game, session, player, unit, posture.TargetId, hostile);
            }
            session.ManeuverSelectedTerritoryId = null;
        }
        else if (session.PendingTradeInBondId is Guid pendingBondId && game.IsInvestorTurn)
        {
            // The answer to the trade-in question the bond step asked (p.11): pay in full, or return one of
            // the agent's lower bonds of the nation and pay the difference.
            session.PendingTradeInBondId = null;
            var bond = game.Bonds.First(b => b.Id == pendingBondId);
            Bond? tradeIn = null;
            if (req.Action >= RLBotStrategy.TradeInActionBase && req.Action < RLBotStrategy.TradeInActionsEnd)
            {
                int returnedCost = RLStateEncoder.BondCosts[req.Action - RLBotStrategy.TradeInActionBase];
                tradeIn = InvestorEngine.TradeInCandidates(game, player, bond).FirstOrDefault(b => b.Cost == returnedCost);
            }
            var bought = InvestorEngine.Buy(null, game, bond.Id, tradeIn?.Id);
            if (!bought.Ok)
            {
                // The mask offered only what the engine accepts; a refusal is a bug in the mask.
                throw new InvalidOperationException($"Training step: mask allowed buying {bond.Nation} {bond.Cost}M (trade-in {tradeIn?.Cost.ToString() ?? "none"}) but the engine refused: {bought.Error}");
            }
        }
        else if (game.IsInvestorTurn && game.ActingPlayerId == session.RLPlayerId
                 && req.Action >= RLBotStrategy.BondActionBase && req.Action < RLBotStrategy.BondActionEnd
                 && BondForAction(game, req.Action) is { } chosenBond
                 && InvestorEngine.TradeInCandidates(game, player, chosenBond).Count > 0)
        {
            // A bond the agent holds lower bonds of the same nation for: ask which one to return, if any,
            // before buying (the next step).
            session.PendingTradeInBondId = chosenBond.Id;
        }
        else if (session.PendingFactoryDestructionTerritoryId != null && !game.IsInvestorTurn)
        {
            // Resolve a pending Destroy/Keep decision for a factory currently held under siege
            var pendingTerritoryId = session.PendingFactoryDestructionTerritoryId;
            session.PendingFactoryDestructionTerritoryId = null;
            session.DecidedFactoryDestructionTerritoriesThisTurn.Add(pendingTerritoryId);

            if (req.Action == RLBotStrategy.FactoryDestroyAction)
            {
                var destroyed = ManeuverEngine.DestroyFactory(null, game, pendingTerritoryId);
                if (!destroyed.Ok)
                {
                    // The territory came from FactoryDestructionCandidates; the engine disagreeing is a bug there.
                    throw new InvalidOperationException($"Training step: could not destroy the factory in {pendingTerritoryId}: {destroyed.Error}");
                }
            }

            // More stacks may still be awaiting a decision (e.g. multiple sieges resolved in the same move).
            // Excludes anything already decided this turn — Keep doesn't change the board, so the same
            // territory would otherwise keep re-qualifying and get re-offered forever.
            session.PendingFactoryDestructionTerritoryId = ManeuverEngine
                .FactoryDestructionCandidates(game, game.CurrentTurnNation, player)
                .FirstOrDefault(t => !session.DecidedFactoryDestructionTerritoriesThisTurn.Contains(t));
        }
        // Action 63 is both "pass investment" and "end maneuver phase"; with an Investor turn open it is
        // the former and belongs to the base-actions branch below.
        else if (req.Action == 63 && game.CurrentManeuverPhase != ManeuverPhase.None && !game.IsInvestorTurn)
        {
            // End the phase: the remaining units stay where they are, flags are placed (p.10, step 3).
            var ended = ManeuverEngine.EndPhase(null, game);
            if (!ended.Ok) throw new InvalidOperationException($"Training step: mask allowed ending {game.CurrentTurnNation}'s {game.CurrentManeuverPhase} phase but the engine refused: {ended.Error}");

            session.ManeuverSelectedTerritoryId = null;
        }
        else if (req.Action >= 64 && req.Action <= 125 && !game.IsInvestorTurn)
        {
            // Stage 1: Select Unit Territory
            int idx = req.Action - 64;
            if (idx >= 0 && idx < RLBotStrategy.AllManeuverTerritories.Length)
            {
                session.ManeuverSelectedTerritoryId = RLBotStrategy.AllManeuverTerritories[idx];
            }
        }
        else if (req.Action >= 126 && req.Action <= 188 && !game.IsInvestorTurn)
        {
            // Stage 2: Select Destination
            var unitType = game.CurrentManeuverPhase == ManeuverPhase.Fleets ? UnitType.Fleet : UnitType.Army;
            var unit = game.Units.FirstOrDefault(u => u.TerritoryId == session.ManeuverSelectedTerritoryId && u.UnitType == unitType && u.Nation == game.CurrentTurnNation && !u.HasMoved);

            if (unit != null)
            {
                int destIdx = req.Action - 127;
                string? target = req.Action != 126 && destIdx >= 0 && destIdx < RLBotStrategy.AllManeuverTerritories.Length
                    ? RLBotStrategy.AllManeuverTerritories[destIdx]
                    : null;

                var friendlyNations = ManeuverEngine.FriendlyNations(game, player, unit.Nation);
                if (target == null || target == unit.TerritoryId)
                {
                    // "Do Not Move" (126), or a destination that is where the unit already stands - the same
                    // posture-and-stay a live game makes (BotService.BotStayAndDecideHostility). A unit at home
                    // lies down. One lying in a foreign home province may stand up there (p.10) - and, with
                    // foreign units present, start the battle it would start in play: that is asked next.
                    if (ManeuverEngine.StayAsksPosture(game, unit, unit.Nation, friendlyNations))
                    {
                        session.PendingHostility = new PendingHostilityChoice(unit.Id, unit.TerritoryId, Stay: true);
                    }
                    else
                    {
                        var stay = ManeuverEngine.StayInPosture(null, game, unit.Id, _ => false);
                        if (!stay.Ok) throw new InvalidOperationException($"Training step: could not keep {unit.Nation}'s {unitType} in {unit.TerritoryId}: {stay.Error}");
                    }
                }
                else
                {
                    bool hasEnemy = game.Units.Any(u => u.TerritoryId == target && !friendlyNations.Contains(u.Nation));
                    var def = TerritoryData.AllTerritories.FirstOrDefault(t => t.Id == target);
                    bool isForeignHome = def != null && def.Nation.HasValue && !friendlyNations.Contains(def.Nation.Value);

                    // p.10 leaves the posture to the mover where foreign units are, or in a foreign home
                    // province - except a nation's last unoccupied factory province, entered peacefully only,
                    // and its own home province, where foreign units are always fought (ManeuverEngine.MoveArmy).
                    bool ownHome = def?.Nation == unit.Nation;
                    if ((hasEnemy || isForeignHome) && !ownHome && !ManeuverEngine.MustEnterPeacefully(game, unit.Nation, target, unit.Id))
                    {
                        session.PendingHostility = new PendingHostilityChoice(unit.Id, target, Stay: false);
                    }
                    else
                    {
                        MoveTraineeUnit(game, session, player, unit, target, hostile: ownHome && hasEnemy);
                    }
                }
            }
            // The posture question is about this unit: it stays selected until that is answered.
            if (session.PendingHostility == null) session.ManeuverSelectedTerritoryId = null;
        }
        else
        {
            // Base actions: rondel moves and placements, battle answers, bonds and pass, Swiss Bank answers.
            bool isInvestorTurn = game.IsInvestorTurn;

            RLBotStrategy.TrainingActionOverride.Value = req.Action;
            RLBotStrategy.TrainingOverridePlayer.Value = session.RLPlayerId;
            _botService.SkipDelays = true;
            await TryPlayBotTurnAsync(game);
            RLBotStrategy.TrainingActionOverride.Value = null;
            RLBotStrategy.TrainingOverridePlayer.Value = null;

            // BotService initializes the actual rondel phase before its RL training early-return. At that
            // point no maneuver unit has moved yet, so this is the whole-phase positional baseline. This
            // also covers a Maneuver reached after an Investor pass-through finishes.
            var maneuverNs = game.NationStates.FirstOrDefault(n => n.Nation == game.CurrentTurnNation);
            if (game.CurrentManeuverPhase != ManeuverPhase.None
                && maneuverNs?.ControllerId == session.RLPlayerId
                && maneuverNs.RondelPosition is int maneuverSlot)
            {
                TryArmManeuverOutcome(session, game, maneuverNs.Nation, maneuverSlot);
            }

            // A rondel move that landed on Factory owes a build/skip decision on the NEXT step, for this
            // turn only (see IsFactoryDecisionPending). Set only on the step that made the move: a later
            // investor step of the same turn must not reset a sequence that is waiting for the phase to clear.
            var postFactoryNs = game.NationStates.FirstOrDefault(n => n.Nation == game.CurrentTurnNation);
            if (!isInvestorTurn && postFactoryNs != null && postFactoryNs.ControllerId == session.RLPlayerId
                && LandedThisTurn(postFactoryNs, RondelData.FactorySlot) && !postFactoryNs.HasBuiltThisTurn)
            {
                session.FactoryDecisionOwedBy = postFactoryNs.Nation;
            }

            // A rondel move that landed on Import starts the step-by-step Import decision sequence
            // (BotService.BotImport is a no-op for RL during training; see its early return).
            var postMoveNs = game.NationStates.FirstOrDefault(n => n.Nation == game.CurrentTurnNation);
            if (!isInvestorTurn && postMoveNs != null && postMoveNs.ControllerId == session.RLPlayerId && LandedThisTurn(postMoveNs, RondelData.ImportSlot) && !postMoveNs.HasImportedThisTurn)
            {
                wasImportAction = true;
                int totalImportFunds = postMoveNs.Treasury + player.Cash;
                if (totalImportFunds >= GameConstants.ImportUnitCost)
                {
                    session.PendingImportRemaining = Math.Min(RLBotStrategy.MaxImportUnits, totalImportFunds);
                    session.ImportSequenceNation = postMoveNs.Nation;
                    session.ImportPlacedThisSequence = new();
                    session.ImportPersonalSpentThisSequence = 0;
                }
                else
                {
                    // Nothing to import; nothing to decide. Logged so the game log says why the turn did nothing.
                    GameLogger.LogImportNotAfforded(null, game, postMoveNs.Nation, player.BotName ?? "Bot");
                    postMoveNs.HasImportedThisTurn = true;
                }
            }

            // No shaping for the bond decision itself: what a bond is worth reaches the agent through the
            // score (potential-based, below) and the final result. A flat bonus for buying in any nation
            // above power 5 paid for buying, whatever the bond was worth.
        }

        OfferFactoryDestruction(game, session, player);

        // A phase with nothing left that can move ends by itself, as it does for the endpoint and the
        // bot - the engine places the flags and logs it. Not while a battle is being answered.
        if (game.CurrentManeuverPhase != ManeuverPhase.None && !game.PendingBattleDefenders.Any() && session.PendingHostility == null)
        {
            ManeuverEngine.TryAutoAdvanceManeuver(null, game, game.CurrentTurnNation);
        }

        // Stage 1 (explicit "which unit" selection, actions 64-125) is no longer used for training: which unit
        // moves next barely matters strategically and asking for it doubled the number of steps per maneuver
        // phase. Auto-pick the next unmoved unit here instead, and go straight to asking for its destination.
        // The 64-125 action range and its dispatch/mask handling are left in place for backward compatibility
        // (inference never used Stage 1 either — BotManeuver iterates units directly).
        if (game.CurrentManeuverPhase != ManeuverPhase.None && session.ManeuverSelectedTerritoryId == null && session.PendingHostility == null)
        {
            var autoSelectUnitType = game.CurrentManeuverPhase == ManeuverPhase.Fleets ? UnitType.Fleet : UnitType.Army;
            // A unit with nowhere to go is not asked about; it stays, and the phase ends by itself once
            // nothing that can move is left (ManeuverEngine.TryAutoAdvanceManeuver above).
            var nextUnit = game.Units.FirstOrDefault(u => u.Nation == game.CurrentTurnNation && u.UnitType == autoSelectUnitType && !u.HasMoved
                && ManeuverEngine.CanMove(game, u, player));
            if (nextUnit != null)
            {
                session.ManeuverSelectedTerritoryId = nextUnit.TerritoryId;
            }
        }

        // Finalize only after the WHOLE Maneuver is resolved. A last-unit move can leave a battle or a
        // factory decision pending even though CurrentManeuverPhase is already None; those continuations
        // belong to this same Maneuver and must affect its post-position and direct-event record.
        if (game.Status == GameStatus.InProgress && IsManeuverOutcomeReady(session, game))
        {
            ManeuverEngine.UpdateTerritoryControl(null, game);
            var snapshot = session.ManeuverOutcome!;
            completedManeuver = snapshot;
            var completedNationState = game.NationStates.First(state => state.Nation == snapshot.Nation);
            completedManeuverPotential = CalculateManeuverStrategicPotential(
                game,
                snapshot.Nation,
                completedNationState.ControllerId);
            EndTrainingTurn(game);
            session.DecidedFactoryDestructionTerritoriesThisTurn.Clear();
        }

        // Same for the step-by-step Import decision sequence, once it's fully resolved
        if (wasImportAction && !session.PendingImportRemaining.HasValue && MayRondelActionEndTheTurn(game))
        {
            EndTrainingTurn(game);
        }

        // Same for the Factory build decision, which always resolves in a single step
        if (wasFactoryBuildAction && MayRondelActionEndTheTurn(game))
        {
            EndTrainingTurn(game);
        }

        // Calculate destruction explicit rewards before AdvanceUntilRLTurn (so we don't reward for other bots' actions)
        foreach (Nation nation in Enum.GetValues(typeof(Nation)))
        {
            int preCount = preUnitCounts.ContainsKey(nation) ? preUnitCounts[nation] : 0;
            int postCount = game.Units.Count(u => u.Nation == nation);
            if (postCount < preCount)
            {
                var maneuverSnapshot = completedManeuver ?? session.ManeuverOutcome;
                var destroyedNationState = game.NationStates.FirstOrDefault(state => state.Nation == nation);
                if (maneuverSnapshot != null
                    && nation != maneuverSnapshot.Nation
                    && destroyedNationState?.ControllerId != session.RLPlayerId)
                {
                    MarkDirectManeuverEvent(maneuverSnapshot.Nation);
                }

                var rlInterest = game.Bonds.Where(b => b.Nation == nation && b.HolderId == session.RLPlayerId).Sum(b => b.Interest);
                var leaderInterest = game.Players.Select(p => game.Bonds.Where(b => b.Nation == nation && b.HolderId == p.Id).Sum(b => b.Interest)).DefaultIfEmpty(0).Max();

                if (leaderInterest >= 2 * rlInterest && leaderInterest > 0)
                {
                    shaping.Add(EnemyUnitDestroyedReward * (preCount - postCount));
                    //_logger.LogInformation($"[RL REWARD] Destroyed unit of {nation}. +{1.0f * (preCount - postCount)}");
                }
            }
        }

        var postFactoryCounts = game.TerritoryStates.Where(t => TerritoryData.AllTerritories.First(x => x.Id == t.TerritoryId).Nation.HasValue).GroupBy(t => TerritoryData.AllTerritories.First(x => x.Id == t.TerritoryId).Nation).ToDictionary(g => g.Key, g => g.Where(t => t.HasFactory).Count());
        if (postFactoryCounts.Values.Sum() < preFactoryCounts.Values.Sum())
        {
            foreach (Nation nation in Enum.GetValues(typeof(Nation)))
            {
                int preCount = preFactoryCounts.ContainsKey(nation) ? preFactoryCounts[nation] : 0;
                int postCount = postFactoryCounts.ContainsKey(nation) ? postFactoryCounts[nation] : 0;
                if (postCount < preCount)
                {
                    var maneuverSnapshot = completedManeuver ?? session.ManeuverOutcome;
                    if (maneuverSnapshot != null && nation != maneuverSnapshot.Nation)
                    {
                        MarkDirectManeuverEvent(maneuverSnapshot.Nation);
                    }

                    var rlInterest = game.Bonds.Where(b => b.Nation == nation && b.HolderId == session.RLPlayerId).Sum(b => b.Interest);
                    var leaderInterest = game.Players.Select(p => game.Bonds.Where(b => b.Nation == nation && b.HolderId == p.Id).Sum(b => b.Interest)).DefaultIfEmpty(0).Max();

                    if (leaderInterest >= 2 * rlInterest && leaderInterest > 0)
                    {
                        shaping.Add(EnemyFactoryDestroyedReward * (preCount - postCount));
                        _logger.LogInformation($"[RL REWARD] Destroyed factory of {nation}. +{EnemyFactoryDestroyedReward * (preCount - postCount)}");
                    }
                }
            }
        }

        foreach (var kvp in preOccupiedFactories)
        {
            bool wasOccupied = kvp.Value;
            var tId = kvp.Key;
            var def = TerritoryData.AllTerritories.FirstOrDefault(x => x.Id == tId);
            if (def != null && def.Nation.HasValue)
            {
                bool isOccupiedNow = game.Units.Any(u => u.TerritoryId == tId && u.Nation != def.Nation && u.IsHostile);
                if (!wasOccupied && isOccupiedNow)
                {
                    var occupyingUnit = game.Units.FirstOrDefault(u => u.TerritoryId == tId && u.Nation != def.Nation && u.IsHostile);
                    var occupyingNs = game.NationStates.FirstOrDefault(n => n.Nation == occupyingUnit?.Nation);
                    if (occupyingNs != null && occupyingNs.ControllerId == session.RLPlayerId)
                    {
                        var nation = def.Nation.Value;
                        var rlInterest = game.Bonds.Where(b => b.Nation == nation && b.HolderId == session.RLPlayerId).Sum(b => b.Interest);
                        var leaderInterest = game.Players.Select(p => game.Bonds.Where(b => b.Nation == nation && b.HolderId == p.Id).Sum(b => b.Interest)).DefaultIfEmpty(0).Max();

                        if (leaderInterest >= 2 * rlInterest && leaderInterest > 0)
                        {
                            shaping.Add(EnemyFactoryOccupiedReward);
                            //_logger.LogInformation($"[RL REWARD] Occupied factory of {nation}. +2.0f");
                        }

                        MarkDirectManeuverEvent(occupyingNs.Nation);
                    }
                }
            }
        }

        // Flags held and hostile armies at home as the agent's own move left them - before the opponents
        // take their turns. Counted after them, an opponent walking out of the agent's home was paid as
        // home relief (+15) and an opponent taking a flag cancelled the one the agent had just placed.
        int ownFlags = preNs == null ? 0 : game.TerritoryStates.Count(t => t.Controller == preNs.Nation);
        int ownHostilesInHome = 0;
        if (preNs != null)
        {
            var ownHome = TerritoryData.AllTerritories.Where(t => t.Nation == preNs.Nation).Select(t => t.Id).ToHashSet();
            ownHostilesInHome = game.Units.Count(u => ownHome.Contains(u.TerritoryId) && u.Nation != preNs.Nation && u.IsHostile);
        }

        bool done = await AdvanceUntilRLTurn(game, session.RLPlayerId);
        if (!done) OfferFactoryDestruction(game, session, player); // a battle the defenders just settled

        float newVP = CalculateRelativeVP(game, session.RLPlayerId);
        // The score estimate is guidance, not the goal: potential-based shaping (Ng et al. 1999), zero on
        // the final step, so it cannot change which play is best - only the real result below decides
        // that. Paid as the plain difference, the estimate's final value stayed in the return, and the
        // estimate counts a bond at no less than 90% of its price however weak its nation is.
        // Shaping is accumulated in `shaping` and folded in ONCE, at the single point below, after every
        // shaping term has been computed - ShapingReward throws on a term added after that.
        float reward = PotentialShaping(prevVP, newVP, session.Gamma, game.Status == GameStatus.Finished);

        if (preNs != null && preNs.ControllerId == session.RLPlayerId)
        {
            int postFlags = ownFlags;
            int postHostilesInHome = ownHostilesInHome;

            if (postFlags > preFlags)
            {
                shaping.Add((postFlags - preFlags) * FlagPlacementReward);
                MarkDirectManeuverEvent(preNs.Nation);
                //_logger.LogInformation($"[RL REWARD] Flag placed by {preNs.Nation}. +{(postFlags - preFlags) * 1.0f}");
            }
            if (postHostilesInHome < preHostilesInHome)
            {
                shaping.Add((preHostilesInHome - postHostilesInHome) * HomeReliefReward);
                MarkDirectManeuverEvent(preNs.Nation);
                //_logger.LogInformation($"[RL REWARD] Hostiles cleared from home by {preNs.Nation}. +{(preHostilesInHome - postHostilesInHome) * 5.0f}");
            }

            if (isTaxationAction)
            {
                shaping.Add(ComputeTaxationReward(
                    expectedTaxPowerGain,
                    expectedTaxBonus,
                    expectedTaxTreasuryGain,
                    preTaxPowerBenefitsController));
            }
        }

        // Apply Investor penalties based on recorded actions
        for (int i = preActionCount; i < game.Actions.Count; i++)
        {
            var action = game.Actions.ElementAt(i);
            if (action.ActionType == "Investor" && action.PlayerName == rlPlayerName && !string.IsNullOrEmpty(action.Metadata))
            {
                try
                {
                    var meta = System.Text.Json.JsonSerializer.Deserialize<Imperial2030.Shared.Models.InvestorMetadata>(action.Metadata, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (meta != null)
                    {
                        if (meta.PersonalContribution > 0)
                        {
                            float penalty = MathF.Min(80.0f, MathF.Max(25.0f, meta.PersonalContribution.Value * 10.0f));
                            shaping.Add(-penalty); // Heavy penalty for paying out of pocket
                            _logger.LogWarning($"[RL PENALTY] {rlPlayerName} personally contributed {meta.PersonalContribution}M to interest. Penalty: -{penalty}");
                        }
                        if (meta.MissedInterest == true)
                        {
                            shaping.Add(-20.0f); // Heavy penalty for missing own interest
                            _logger.LogWarning($"[RL PENALTY] {rlPlayerName} missed interest payment due to empty treasury. Penalty: -20");
                        }
                    }
                }
                catch { }
            }
        }

        // Penalty for wasted Rondel turns (e.g., picking Factory with no money)
        // Rondel slots: 0=Taxation, 1=Factory, 2=Production, 3=Maneuver, 4=Investor, 5=Import, 6=Production, 7=Maneuver
        // A nation's first placement is judged too (it used to be skipped for want of a previous position):
        // the action maps from space 0 exactly as the move itself does, and a placement costs nothing.
        if (wasRondelTurn && RLBotStrategy.RondelTargetSlot(preRondelPos, req.Action) is int targetSlot)
        {
            int fromSlot = preRondelPos ?? 0;
            int dist = RondelData.GetMoveDistance(fromSlot, targetSlot);
            int moveCost = preNs == null ? 0 : RondelData.GetMoveCost(preRondelPos, targetSlot, preNs.Power);
            bool moveCostAlreadyPenalized = false;

            // Heavy penalty for paying to reach the farther of the two identical spaces.
            if (preRondelPos.HasValue && PaidForTheFartherTwinSlot(preRondelPos.Value, targetSlot, preNs?.Power ?? 0))
            {
                _logger.LogWarning($"[RL PENALTY] {preNs?.Nation} paid for a long move ({dist} steps) to {RondelData.GetSlotName(targetSlot)}, skipping the closer one of the pair. Cost: {moveCost}M");
                shaping.Add(-FartherTwinSlotPenalty);
                moveCostAlreadyPenalized = true;
            }

            // Factory (slot 1) wasted: not enough combined treasury + cash after move OR no valid cities to build in
            if (targetSlot == RondelData.FactorySlot && preNs != null)
            {
                // Judged on the board the agent moved on (snapshotted above), like Production and Maneuver.
                // player.Cash here already reflects any rondel moveCost paid on this step.
                bool noMoney = preTreasury.HasValue && !TreasuryFundingRules.CanAfford(preTreasury.Value, player.Cash, FactoryCost);
                if (preFactoryWasted || noMoney)
                {
                    bool allBuilt = preAllFactoriesBuilt;
                    bool blocked = !noMoney && !allBuilt;
                    _logger.LogWarning($"[RL PENALTY] Wasted Factory action by {preNs.Nation}. NoMoney: {noMoney}, AllBuilt: {allBuilt}, Blocked: {blocked}, Cost: {moveCost}M");
                    // Halved from -15/-10 (was up to -25 before any moveCost) so a single wasted attempt doesn't
                    // outweigh two-plus successful builds at +10 above — the prior magnitude taught the agent to
                    // just avoid the Factory slot outright rather than learn when it's actually worth the risk.
                    // moveCost's own penalty is untouched: that reflects real in-game money lost on the move, not
                    // an RL-specific shaping choice, so it stays proportional to the actual waste.
                    // Scaled by the session curriculum (see TrainingSession.FactoryPenaltyScale): early in a
                    // run this is held at 0 so the agent can discover what a factory pays back before it
                    // learns to fear the slot. Both halves scale together - they punish the same decision.
                    shaping.Add(-(WastedFactoryActionPenalty + (allBuilt ? AllFactoriesBuiltPenalty : 0f))
                                * session.FactoryPenaltyScale);
                    shaping.Add(-(moveCost * 10.0f)); // Extra penalty for wasting money on useless move
                    moveCostAlreadyPenalized = true;
                }
            }
            if (preRondelPos.HasValue
                && preTaxPowerBenefitsController
                && SkippedValuableTaxation(preRondelPos.Value, targetSlot, preTaxPowerGain))
            {
                float skipPenalty = ComputeSkippedTaxationPenalty(preTaxPowerGain, preTaxBonus);
                _logger.LogWarning($"[RL PENALTY] {preNs?.Nation} walked past a Taxation worth {preTaxPowerGain} power (+{preTaxBonus}M bonus) to reach {RondelData.GetSlotName(targetSlot)}. Penalty: -{skipPenalty}");
                shaping.Add(-skipPenalty);
            }
            if (targetSlot == RondelData.ImportSlot && preTreasury.HasValue && !TreasuryFundingRules.CanAfford(preTreasury.Value, player.Cash, GameConstants.ImportUnitCost))
            {
                _logger.LogWarning($"[RL PENALTY] Wasted Import action by {preNs?.Nation}. Treasury + cash < 1, Cost: {moveCost}M");
                shaping.Add(-7.0f);
                shaping.Add(-(moveCost * 10.0f));
                moveCostAlreadyPenalized = true;
            }
            // Production (slot 2 or 6) wasted: no existing factory can currently produce. Note that
            // blockade alone can NEVER fully explain this: the game engine forbids hostile entry into a
            // nation's last unoccupied factory (ManeuverController's "Cannot enter the last unoccupied
            // factory hostilely" check), so at least one factory always stays unblockaded whenever the
            // nation has any factory at all. So a fully wasted turn always requires that every currently
            // unblockaded factory's unit type (army/fleet) is already at the nation's max cap — blockade
            // can only ever narrow which *other* factories are unavailable when 2+ exist, never eliminate
            // the last one. Production itself is free, so this isn't about affordability.
            if (RondelData.IsProductionSlot(targetSlot) && preNs != null)
            {
                bool canProduceAnything = !preProductionWasted;
                if (!canProduceAnything)
                {
                    _logger.LogWarning($"[RL PENALTY] Wasted Production action by {preNs.Nation}. No factory can produce (blockaded or at max unit cap). Cost: {moveCost}M");
                    shaping.Add(-10.0f);
                    shaping.Add(-(moveCost * 10.0f));
                    moveCostAlreadyPenalized = true;
                }
            }
            // Maneuver (slot 3 or 7) with 0 units = wasted turn
            if (RondelData.IsManeuverSlot(targetSlot) && preNs != null)
            {
                bool hasUnits = !preManeuverWasted;
                if (!hasUnits)
                {
                    if (targetSlot == RondelData.ManeuverSlot2 && dist >= 3)
                    {
                        _logger.LogWarning($"[RL PENALTY] Strategic positioning to Maneuver 2 by {preNs.Nation}. No units, but getting closer to Tax. Cost: {moveCost}M");
                        shaping.Add(-2.0f);
                    }
                    else
                    {
                        _logger.LogWarning($"[RL PENALTY] Wasted Maneuver action by {preNs.Nation}. No units to move, Cost: {moveCost}M");
                        shaping.Add(-10.0f);
                    }
                    shaping.Add(-(moveCost * 10.0f));
                    moveCostAlreadyPenalized = true;
                }
            }

            if (moveCost > 0)
            {
                int directCashReturn = targetSlot switch
                {
                    RondelData.TaxationSlot => preTaxBonus,
                    RondelData.InvestorSlot => preInvestorNetCashDelta,
                    _ => 0
                };
                float paidMovePenalty = ComputePaidRondelMovePenalty(
                    moveCost,
                    directCashReturn,
                    targetSlot == RondelData.TaxationSlot && preWinningGameEndingTaxation,
                    moveCostAlreadyPenalized);
                if (paidMovePenalty > 0f)
                {
                    _logger.LogWarning($"[RL PENALTY] {preNs?.Nation} paid {moveCost}M (direct cash return {directCashReturn}M) to move {dist} steps to {RondelData.GetSlotName(targetSlot)}. Penalty: -{paidMovePenalty}");
                    shaping.Add(-paidMovePenalty);
                }
            }
        }

        if (completedManeuver != null)
        {
            float maneuverOutcomeReward = CompleteManeuverOutcome(session, completedManeuverPotential);
            shaping.Add(maneuverOutcomeReward);
            if (maneuverOutcomeReward > 0f)
            {
                _logger.LogInformation(
                    $"[RL REWARD] {completedManeuver.Nation} completed Maneuver with a better strategic position. " +
                    $"Potential: {completedManeuver.InitialStrategicPotential:F2} -> {completedManeuverPotential:F2}. " +
                    $"Reward: +{maneuverOutcomeReward:F2}");
            }
            else if (maneuverOutcomeReward < 0f)
            {
                _logger.LogWarning(
                    $"[RL PENALTY] {completedManeuver.Nation} completed Maneuver with no useful net result. " +
                    $"Potential: {completedManeuver.InitialStrategicPotential:F2} -> {completedManeuverPotential:F2}. " +
                    $"Penalty: {maneuverOutcomeReward:F2}");
            }
        }

        // The single fold point. Everything above this line is shaping; the terminal signal below is the
        // actual objective and is deliberately NOT scaled - decaying shaping must make it relatively
        // STRONGER, not weaker.
        reward += shaping.Fold(session.ShapingScale);

        var allScores = game.Players.Select(p => new { p.Id, Score = game.CalculateScore(p.Id) }).ToList();
        float maxOfOthersScore = allScores.Where(s => s.Id != session.RLPlayerId).Max(s => s.Score);
        float rlScore = allScores.First(s => s.Id == session.RLPlayerId).Score;

        if (game.Status == GameStatus.Finished)
        {
            var winnerPlayer = game.GetRankedPlayers().First();
            var winner = allScores.First(s => s.Id == winnerPlayer.Id);
            string winnerName = winnerPlayer.Id == session.RLPlayerId ? $"{winnerPlayer.BotName ?? "RL"} (RL)" : (winnerPlayer.BotName ?? "Bot");

            _logger.LogInformation($"Finished! Winner: {winnerName} (score {winner.Score}). RL player scored {rlScore} and max of others score is {maxOfOthersScore}, intermediate score: {newVP}, reward: {reward}");

            bool rankedFirst = game.GetRankedPlayers().FirstOrDefault()?.Id == session.RLPlayerId;
            reward += TerminalReward(rlScore - maxOfOthersScore, rankedFirst);

            _logger.LogInformation($"Final reward is {reward}, game players: {string.Join(", ", game.Players.Select(p => p.BotType))}");

            var stateResponse = GetStateVector(game, session);

            session.ManeuverOutcome = null;
            _sessions.TryRemove(req.SessionId, out _);
            _botService.ClearStrategyCache(game.Players);
            return new StepResponse
            {
                State = stateResponse, Reward = reward, Done = true, ActionMask = new bool[RLBotStrategy.TotalActionSize],
                FinalMargin = rlScore - maxOfOthersScore,
                Won = rankedFirst,
                GameExport = session.RecordGame ? GameExportBuilder.ToJson(game) : null
            };
        }

        return new StepResponse { State = GetStateVector(game, session), Reward = reward, Done = false, ActionMask = GetActionMask(game, session) };
    }

    /// <summary>
    /// Ends the RL agent's turn through the engine. A rejection means the step handler's own "the turn is
    /// finished" condition disagrees with the engine's - a bug to surface, not to advance past.
    /// </summary>
    private static void EndTrainingTurn(Game game)
    {
        var result = TurnEngine.EndTurn(null, game);
        if (!result.Ok)
        {
            throw new InvalidOperationException($"Training step tried to end {game.CurrentTurnNation}'s turn but the engine refused: {result.Error}");
        }
    }

    private async Task<bool> AdvanceUntilRLTurn(Game g, Guid rlPlayerId)
    {
        int safety = 0;
        while (safety++ < 1000)
        {
            if (g == null || g.Status == GameStatus.Finished) return true;

            if (g.IsInvestorTurn && g.ActingPlayerId == rlPlayerId) return false;

            // A Swiss Bank question (p.12) or a battle answer (p.10) waits for the agent only once it is the
            // agent's turn to answer. The ones ahead of it answer first (TryPlayBotTurnAsync, which stops
            // when it reaches the agent): one that forces the stop or fights settles the question, and the
            // agent's answer would change nothing.
            if (IsSwissBankQuestionFor(g, rlPlayerId)
                && g.PendingSwissBankResponders.FirstOrDefault(id => g.Players.Any(p => p.Id == id && p.IsBot)) == rlPlayerId)
                return false;

            if (g.PendingBattleDefenders.Any())
            {
                // Ungoverned defenders ahead answer without a decision (BotService.HandleBotBattleResponse).
                var nextAsked = g.PendingBattleDefenders
                    .Select(def => g.NationStates.FirstOrDefault(ns => ns.Nation == def)?.ControllerId)
                    .FirstOrDefault(id => id != null);
                if (nextAsked == rlPlayerId) return false;
            }
            else if (!g.IsInvestorTurn)
            {
                var ns = g.NationStates.FirstOrDefault(n => n.Nation == g.CurrentTurnNation);
                if (ns != null && ns.ControllerId == rlPlayerId) return false;
            }

            try
            {
                await TryPlayBotTurnAsync(g);
            }
            catch (Bots.Strategies.RlTrainingPauseException) { throw; }
            catch (Exception ex)
            {
                // Every call here is for an OPPONENT bot's decision, never the RL agent's own (the loop
                // only reaches this line when the "it's the RL player's turn" exit checks above are false).
                // Log rich context before it propagates and kills this TCP session/SubprocVecEnv worker, so
                // an exact repro (bot type, nation, decision point) is available on the next occurrence
                // instead of just a stack trace pointing at what may be a JIT-collapsed frame.
                var actingNs = g.NationStates.FirstOrDefault(n => n.Nation == g.CurrentTurnNation);
                var actingPlayer = g.Players.FirstOrDefault(p => p.Id == (g.ActingPlayerId ?? actingNs?.ControllerId));
                _logger.LogError(ex, $"[RL DIAGNOSTIC] Opponent bot turn resolution threw. Nation={g.CurrentTurnNation}, ActingPlayerId={g.ActingPlayerId}, BotName={actingPlayer?.BotName}, BotType={actingPlayer?.BotType}, IsInvestorTurn={g.IsInvestorTurn}, PendingBattle={g.PendingBattleDefenders.Any()}, PendingSwissBankForce={g.PendingSwissBankForceNation}");
                throw;
            }
        }
        return true;
    }

    private float CalculateRelativeVP(Game game, Guid playerId)
    {
        var allScores = game.Players.Select(p => new { p.Id, Score = CalculateVP(game, p.Id, useDense: true) }).ToList();
        float myScore = allScores.First(s => s.Id == playerId).Score;
        float maxOtherScore = allScores.Where(s => s.Id != playerId).Max(s => s.Score);
        return myScore - maxOtherScore;
    }

    private float CalculateVP(Game game, Guid playerId, bool useDense = true)
    {
        var player = game.Players.FirstOrDefault(p => p.Id == playerId);
        if (player == null) return 0;

        float score = player.Cash * .9f;

        var bonds = game.Bonds.Where(b => b.HolderId == playerId).ToList();
        foreach (var bond in bonds)
        {
            var nation = game.NationStates.FirstOrDefault(n => n.Nation == bond.Nation);
            if (nation != null)
            {
                if (useDense)
                {
                    var homeTerritories = TerritoryData.AllTerritories.Where(t => t.Nation == nation.Nation).Select(t => t.Id).ToList();
                    float factoryScore = 0;
                    int unoccupiedFactoryCount = 0;

                    foreach (var terrId in homeTerritories)
                    {
                        var ts = game.TerritoryStates.FirstOrDefault(t => t.TerritoryId == terrId);
                        bool isOccupied = game.Units.Any(u => u.TerritoryId == terrId && u.Nation != nation.Nation && u.IsHostile);

                        if (ts != null && ts.HasFactory)
                        {
                            if (isOccupied) factoryScore += 0.02f; // Suppressed factory
                            else { factoryScore += 0.2f; unoccupiedFactoryCount++; } // Healthy factory
                        }
                        else
                        {
                            if (isOccupied) factoryScore -= 0.1f; // Enemy blocking factory building
                        }
                    }

                    int flagCount = game.TerritoryStates.Count(t => t.Controller == nation.Nation);
                    int unitCount = game.Units.Count(u => u.Nation == nation.Nation);
                    // Only reward units up to what the nation's economy can actually sustain (mirrors the
                    // taxation revenue formula: 2M/unoccupied factory + 1M/flag), hard-capped at the nation's
                    // real maximum unit count (armies + fleets, always 16 per NationData). Without this,
                    // raw unit count was a free, uncapped reward for stockpiling idle units regardless of
                    // whether they were ever used (real CalculateScore doesn't count units at all).
                    int maxUnitCount = NationData.GetMaxArmies(nation.Nation) + NationData.GetMaxFleets(nation.Nation);
                    int sustainableUnitCapacity = Math.Min(maxUnitCount, unoccupiedFactoryCount * 2 + flagCount);
                    int usefulUnitCount = Math.Min(unitCount, sustainableUnitCapacity);

                    float denseFactor = (nation.Power / 5.0f);

                    // Floor denseFactor at the bond's own breakeven point against what it cost (matching the
                    // Cash * 0.9f weight above), so a freshly bought bond in a low-Power nation the agent
                    // doesn't control registers as roughly reward-neutral instead of a large instant loss (cash
                    // spent now, ~0 credited back because Power/5 rounds to 0 below Power 5). Without this, the
                    // dense per-step shaping actively taught the agent that investing was bad, regardless of
                    // whether it was actually a good trade — see the RL-3 worst-loss export investigation. Once
                    // the nation's real Power/5 factor grows past this floor, it takes over as normal.
                    if (bond.Interest > 0)
                    {
                        float purchaseBreakevenFactor = (bond.Cost * 0.9f) / bond.Interest;
                        denseFactor = Math.Max(denseFactor, purchaseBreakevenFactor);
                    }

                    if (nation.ControllerId == playerId)
                    {
                        float flagValue = 0.02f;
                        int distanceToTax = (RondelData.SlotCount - (nation.RondelPosition ?? 0)) % RondelData.SlotCount;
                        if (distanceToTax == 0) distanceToTax = RondelData.SlotCount; // If currently on Taxation, it's 8 steps away
                        if (distanceToTax <= RondelData.FreeMoveDistance) flagValue = 0.04f; // More valuable when close to tax

                        denseFactor += factoryScore
                                     + (flagCount * flagValue)
                                     + (usefulUnitCount * 0.01f)
                                     + (nation.Treasury * 0.005f);
                    }

                    score += bond.Interest * denseFactor;
                }
                else
                {
                    score = game.CalculateScore(playerId);
                    break;
                }
            }
        }

        return score;
    }

    /// <summary>
    /// Whether landing on <paramref name="targetSlot"/> would waste the turn: the space's action cannot do
    /// anything for this nation from the position as it stands. Lifted verbatim out of the state vector's
    /// per-move preview loop, so the warning flag the policy is shown and the reward that judges the move
    /// are one definition and cannot drift apart.
    /// </summary>
    public static bool IsWastedRondelSpace(Game game, NationState actingNs, int targetSlot, int moveCost = 0, bool allowFullShortfall = false)
        => RLStateEncoder.IsWastedRondelSpace(game, actingNs, targetSlot, moveCost, allowFullShortfall);

    /// <summary>
    /// The question the agent is being asked now, and what it is about - the same context the live strategy
    /// passes for the same question (RLBotStrategy), so the observation is the one the model will get in play.
    /// The order is the order the step handler resolves pending decisions in.
    /// </summary>
    internal static RLDecisionContext DecisionContext(Game game, TrainingSession session)
    {
        var rlPlayerId = session.RLPlayerId;
        if (game.Status != GameStatus.InProgress) return default;

        if (session.PendingFactoryDestructionTerritoryId != null && !game.IsInvestorTurn)
            return new RLDecisionContext(RLDecision.FactoryDestroy);

        var ns = game.NationStates.FirstOrDefault(n => n.Nation == game.CurrentTurnNation);
        if (ns != null && IsFactoryDecisionPending(session, ns, rlPlayerId))
            return new RLDecisionContext(RLDecision.FactoryBuild);

        if (IsImportSequencePending(session, game))
            return new RLDecisionContext(RLDecision.Import);

        if (session.PendingHostility is { } posture && !game.IsInvestorTurn)
            return new RLDecisionContext(RLDecision.Hostility, SelectedTerritory: session.ManeuverSelectedTerritoryId,
                HostilityTarget: posture.TargetId, HostilityStay: posture.Stay);

        foreach (var defender in game.PendingBattleDefenders)
        {
            if (game.NationStates.Any(n => n.Nation == defender && n.ControllerId == rlPlayerId))
                return new RLDecisionContext(RLDecision.Battle, BattleDefender: defender);
        }

        if (game.IsInvestorTurn)
        {
            return session.PendingTradeInBondId is Guid bondId
                ? new RLDecisionContext(RLDecision.TradeIn, TradeInBond: bondId)
                : new RLDecisionContext(RLDecision.Bond);
        }

        if (IsSwissBankQuestionFor(game, rlPlayerId))
            return new RLDecisionContext(RLDecision.SwissBank, SwissBankNation: game.PendingSwissBankForceNation);

        if (ns == null || ns.ControllerId != rlPlayerId) return default;

        if (game.CurrentManeuverPhase != ManeuverPhase.None)
            return new RLDecisionContext(RLDecision.ManeuverMove, SelectedTerritory: session.ManeuverSelectedTerritoryId);

        return new RLDecisionContext(ns.RondelPosition.HasValue ? RLDecision.Rondel : RLDecision.FirstPlacement);
    }

    /// <summary>Whether a Swiss Bank question is waiting on the agent (p.12), outside an Investor turn and a battle.</summary>
    public static bool IsSwissBankQuestionFor(Game game, Guid playerId)
        => game.PendingSwissBankForceNation != null
           && !game.IsInvestorTurn
           && !game.PendingBattleDefenders.Any()
           && game.PendingSwissBankResponders.Contains(playerId);

    private static float[] GetStateVector(Game game, TrainingSession session)
    {
        var rlPlayer = game.Players.FirstOrDefault(p => p.Id == session.RLPlayerId);
        return rlPlayer == null ? new float[RLBotStrategy.StateSize] : RLStateEncoder.Encode(game, rlPlayer, DecisionContext(game, session));
    }

    /// <summary>The bond a bond action (9-62) names: nation index * 9 + cost index.</summary>
    internal static Bond? BondForAction(Game game, int action)
    {
        int bondIdx = action - RLBotStrategy.BondActionBase;
        var nation = RLStateEncoder.Nations[bondIdx / RLStateEncoder.BondCosts.Length];
        int cost = RLStateEncoder.BondCosts[bondIdx % RLStateEncoder.BondCosts.Length];
        return game.Bonds.FirstOrDefault(b => b.Nation == nation && b.Cost == cost);
    }

    /// <summary>
    /// The agent's unit goes to <paramref name="target"/> with the posture decided. The mask offered only
    /// legal destinations, so an engine refusal is a bug in the mask.
    /// </summary>
    private static void MoveTraineeUnit(Game game, TrainingSession session, Player player, Unit unit, string target, bool hostile)
    {
        if (session.ManeuverOutcome?.Nation == unit.Nation)
        {
            session.ManeuverOutcome.AnyUnitChangedTerritory = true;
        }

        string from = unit.TerritoryId;
        var move = unit.UnitType == UnitType.Fleet
            ? ManeuverEngine.MoveFleet(null, game, unit.Id, target, hostile)
            : ManeuverEngine.MoveArmy(null, game, unit.Id, target, hostile);
        if (!move.Ok)
        {
            throw new InvalidOperationException($"Training step: mask allowed moving {unit.Nation}'s {unit.UnitType} from {from} to {target} but the engine refused: {move.Error}");
        }

        if (!game.PendingBattleDefenders.Any())
        {
            session.PendingFactoryDestructionTerritoryId = ManeuverEngine
                .FactoryDestructionCandidates(game, unit.Nation, player)
                .FirstOrDefault(t => !session.DecidedFactoryDestructionTerritoriesThisTurn.Contains(t));
        }
    }

    /// <summary>
    /// Asks the agent about a factory it can destroy (three of its armies, no defender) whenever its
    /// maneuver is waiting on nothing else - also after a battle won by standing up, or settled by the
    /// defenders' answers, not only right after one of its own moves (MoveTraineeUnit).
    /// </summary>
    private static void OfferFactoryDestruction(Game game, TrainingSession session, Player player)
    {
        if (game.Status != GameStatus.InProgress || game.IsInvestorTurn || game.CurrentManeuverPhase == ManeuverPhase.None
            || game.PendingBattleDefenders.Any() || session.PendingHostility != null || session.PendingFactoryDestructionTerritoryId != null)
            return;
        var ns = game.NationStates.FirstOrDefault(n => n.Nation == game.CurrentTurnNation);
        if (ns?.ControllerId != session.RLPlayerId) return;
        session.PendingFactoryDestructionTerritoryId = ManeuverEngine
            .FactoryDestructionCandidates(game, ns.Nation, player)
            .FirstOrDefault(t => !session.DecidedFactoryDestructionTerritoriesThisTurn.Contains(t));
    }

    private bool[] GetActionMask(Game game, TrainingSession session)
    {
        var mask = new bool[RLBotStrategy.TotalActionSize];
        var rlPlayerId = session.RLPlayerId;
        if (game == null) return mask;

        var rlPlayer = game.Players.FirstOrDefault(p => p.Id == rlPlayerId);
        if (rlPlayer == null) return mask;

        var decision = DecisionContext(game, session);
        var ns = game.NationStates.FirstOrDefault(n => n.Nation == game.CurrentTurnNation);
        switch (decision.Kind)
        {
            case RLDecision.FactoryDestroy:
                mask[RLBotStrategy.FactoryDestroyAction] = true;
                mask[RLBotStrategy.FactoryKeepAction] = true;
                return mask;

            case RLDecision.FactoryBuild:
                mask[RLBotStrategy.FactorySkipAction] = true;
                if (TreasuryFundingRules.CanAfford(ns!.Treasury, rlPlayer.Cash, FactoryCost))
                {
                    var (orderedHome, canBuild) = GetFactoryBuildOptions(game, ns);
                    for (int slotIdx = 0; slotIdx < orderedHome.Count && slotIdx < RLBotStrategy.FactoryBuildActionCount; slotIdx++)
                    {
                        if (canBuild[slotIdx]) mask[RLBotStrategy.FactoryBuildActionBase + slotIdx] = true;
                    }
                }
                return mask;

            case RLDecision.Import:
                mask[RLBotStrategy.ImportStopAction] = true;
                if (session.PendingImportRemaining > 0 && ns != null)
                {
                    // The same question the live bot asks (RLBotStrategy.ChooseNextImport).
                    var home = TerritoryData.AllTerritories.Where(t => t.Nation == ns.Nation).ToList();
                    var importMask = RLBotStrategy.ImportMask(game, ns, home, out _);
                    for (int a = RLBotStrategy.ImportPlaceActionBase; a < RLBotStrategy.ImportPlaceActionBase + RLBotStrategy.ImportPlaceActionCount; a++)
                    {
                        mask[a] = importMask[a];
                    }
                }
                return mask;

            case RLDecision.Hostility:
                mask[RLBotStrategy.HostileAction] = true;
                mask[RLBotStrategy.FriendlyAction] = true;
                return mask;

            case RLDecision.Battle:
                mask[RLBotStrategy.FightAction] = true;
                mask[RLBotStrategy.RetreatAction] = true;
                return mask;

            case RLDecision.TradeIn:
                var bond = game.Bonds.First(b => b.Id == decision.TradeInBond);
                return RLBotStrategy.TradeInMask(rlPlayer, bond, InvestorEngine.TradeInCandidates(game, rlPlayer, bond));

            case RLDecision.Bond:
                RLBotStrategy.FillInvestorMask(game, rlPlayer, mask, withTradeIns: true);
                return mask;

            case RLDecision.SwissBank:
                mask[RLBotStrategy.SwissBankForceAction] = true;
                mask[RLBotStrategy.SwissBankPassAction] = true;
                return mask;

            case RLDecision.ManeuverMove:
                FillManeuverMask(game, session, ns!, rlPlayer, mask);
                return mask;

            case RLDecision.Rondel:
            case RLDecision.FirstPlacement:
                int currentPos = ns!.RondelPosition ?? 0;
                for (int dist = 1; dist <= RondelData.MaxMoveDistance; dist++)
                {
                    int targetSlot = (currentPos + dist) % RondelData.SlotCount;
                    mask[dist - 1] = IsSlotValid(ns, rlPlayer, targetSlot);
                }

                mask[RondelData.MaxMoveDistance] = false; // Action 6 is unused for Rondel (moving 7 spaces is illegal in Imperial 2030)

                // Failsafe: if no actions are somehow valid, just force action 0 (move 1 space)
                if (!mask.Take(RondelData.MaxMoveDistance).Any(m => m)) mask[0] = true;

                // A first placement may be on any space (p.6), and costs nothing.
                if (decision.Kind == RLDecision.FirstPlacement)
                {
                    mask[RLBotStrategy.PlaceOnTaxationAction] = true;
                    mask[RLBotStrategy.PlaceOnManeuver2Action] = true;
                }
                return mask;

            default:
                return mask;
        }
    }

    private static void FillManeuverMask(Game game, TrainingSession session, NationState ns, Player rlPlayer, bool[] mask)
    {
        var units = game.Units.Where(u => u.Nation == ns.Nation).ToList();
        if (session.ManeuverSelectedTerritoryId == null) // Stage 1
        {
            mask[63] = true; // Pass (End Maneuver)

            // Select valid units based on phase
            var validUnits = game.CurrentManeuverPhase == ManeuverPhase.Fleets
                ? units.Where(u => u.UnitType == UnitType.Fleet && !u.HasMoved)
                : units.Where(u => u.UnitType == UnitType.Army && !u.HasMoved);

            foreach (var unit in validUnits)
            {
                int idx = Array.IndexOf(RLBotStrategy.AllManeuverTerritories, unit.TerritoryId);
                if (idx >= 0) mask[64 + idx] = true;
            }
            return;
        }

        // Stage 2
        mask[126] = true; // Do Not Move
        mask[63] = true; // Pass (End Maneuver) — always available now that Stage 1 auto-selects

        var unitType = game.CurrentManeuverPhase == ManeuverPhase.Fleets ? UnitType.Fleet : UnitType.Army;
        var selectedUnit = units.FirstOrDefault(u => u.TerritoryId == session.ManeuverSelectedTerritoryId && u.UnitType == unitType && !u.HasMoved);
        if (selectedUnit == null) return;

        // Legal destinations are the engine's, so the mask cannot offer a move it would refuse.
        if (!MapConnectivity.Adjacency.TryGetValue(selectedUnit.TerritoryId, out var neighbors)) return;
        if (unitType == UnitType.Fleet)
        {
            foreach (var dest in neighbors.Where(n => ManeuverEngine.FleetDestinationRefusal(game, selectedUnit, n, rlPlayer) == null))
            {
                int idx = Array.IndexOf(RLBotStrategy.AllManeuverTerritories, dest);
                if (idx >= 0) mask[127 + idx] = true;
            }
        }
        else
        {
            var destinations = Imperial2030.Server.Helpers.ManeuverHelper.GetAllReachableArmyDestinations(game, selectedUnit.TerritoryId, selectedUnit.Nation);
            foreach (var dest in destinations)
            {
                int idx = Array.IndexOf(RLBotStrategy.AllManeuverTerritories, dest.TerritoryId);
                if (idx >= 0) mask[127 + idx] = true;
            }
        }
    }

    private bool IsSlotValid(NationState ns, Player rlPlayer, int targetSlot)
    {
        if (ns.RondelPosition.HasValue && ns.RondelPosition.Value == targetSlot) return false;

        int moveCost = RondelData.GetMoveCost(ns.RondelPosition, targetSlot, ns.Power);
        return rlPlayer.Cash >= moveCost;
    }

    // Objective event rewards stay separate from the holistic positional term. They are named here so
    // their established magnitudes are explicit and regression-tested while the Maneuver shaping changes.
    /// <summary>
    /// The game's actual objective, added to the last step's reward unscaled: the final score margin over
    /// the best opponent, plus a flat bonus for winning or penalty for losing. Who won is the rulebook's
    /// ranking (Game.GetRankedPlayers, p.6 tie-break), so a tied score also ends in a win or a loss.
    /// </summary>
    public static float TerminalReward(float margin, bool won)
        => margin + (won ? WinBonus : -WinBonus);

    public const float WinBonus = 100f;

    /// <summary>
    /// The score estimate as potential-based shaping: gamma * Phi(next) - Phi(now), with Phi = 0 once the
    /// game is over. Summed over an episode it telescopes to -Phi(start) plus discounting terms, so it
    /// steers learning without changing which play is best.
    /// </summary>
    public static float PotentialShaping(float phiNow, float phiNext, float gamma, bool finished)
        => (finished ? 0f : gamma * phiNext) - phiNow;

    /// <summary>
    /// Whether this rondel move walked the marker past Taxation while stopping there would have paid
    /// <see cref="SkippedTaxationPowerThreshold"/> or more power. The passed space is nearer than the
    /// one the move paid to reach, so stopping on it was affordable by definition (p.6: the first three
    /// spaces are free, each further space costs more) - no cash check is needed.
    ///
    /// Power is the win condition (p.6: 25 points ends the game), and nothing in the reward compared a
    /// move against the taxation it gave up: measured over five games each, RL-5 walked past a 5+ power
    /// Taxation on 25 of 62 chances, RL-4 on 26 of 71, the heuristic Default bot on 15 of 60.
    /// </summary>
    public static bool SkippedValuableTaxation(int fromSlot, int targetSlot, int expectedTaxPowerGain)
    {
        if (expectedTaxPowerGain < SkippedTaxationPowerThreshold) return false;

        int toTaxation = RondelData.GetMoveDistance(fromSlot, RondelData.TaxationSlot);
        if (toTaxation == 0) return false; // Leaving Taxation is not passing it.

        return toTaxation < RondelData.GetMoveDistance(fromSlot, targetSlot);
    }

    /// <summary>
    /// Whether this move paid to reach the farther of the rondel's two identical spaces - Production is
    /// on spaces 2 and 6, Maneuver on 3 and 7 (p.6) - when the nearer one was reachable and cheaper. The
    /// action is the same either way, so the difference in move cost is money spent for nothing.
    ///
    /// Checked for both of each pair. It used to be checked only for the FIRST of each pair, so the move
    /// that cost this game 3M - Taxation to Production 2 (six spaces) with Production 1 two spaces away
    /// and free - went unpenalised.
    /// </summary>
    public static bool PaidForTheFartherTwinSlot(int fromSlot, int targetSlot, int power)
    {
        int twin = targetSlot switch
        {
            RondelData.ProductionSlot1 => RondelData.ProductionSlot2,
            RondelData.ProductionSlot2 => RondelData.ProductionSlot1,
            RondelData.ManeuverSlot1 => RondelData.ManeuverSlot2,
            RondelData.ManeuverSlot2 => RondelData.ManeuverSlot1,
            _ => -1
        };
        if (twin < 0) return false;

        int toTwin = RondelData.GetMoveDistance(fromSlot, twin);
        // The marker is standing on the twin, and staying is not a move (p.6) - there was no cheaper option.
        if (toTwin == 0) return false;
        if (toTwin >= RondelData.GetMoveDistance(fromSlot, targetSlot)) return false;

        return RondelData.GetMoveCost(fromSlot, targetSlot, power) > RondelData.GetMoveCost(fromSlot, twin, power);
    }

    /// <summary>Unchanged from when this was checked for one of each pair only.</summary>
    public const float FartherTwinSlotPenalty = 40.0f;

    /// <summary>The power gain that makes a Taxation worth stopping for.</summary>
    public const int SkippedTaxationPowerThreshold = 5;

    /// <summary>Base penalty at the 5-power threshold; scales upward for larger power gains and personal bonuses.</summary>
    public const float SkippedTaxationPenalty = 10.0f;
    public const float SkippedTaxationExtraPowerPenaltyPerPoint = 2.5f;
    public const float SkippedTaxationBonusPenaltyPerMillion = 1.5f;

    public const float TaxationPowerRewardPerPoint = 1.5f;
    public const float TaxationBonusRewardPerMillion = 1.0f;
    public const float TaxationPositiveTreasuryReward = 2.0f;
    public const float WastedTaxationPenalty = -5.0f;

    // General penalty for burning personal cash on 4–6 space rondel jumps whose target slot is not
    // already penalized as wasted/farther-twin. Measured against net unrecovered cash spend (after
    // Taxation bonus or Investor interest received) so self-funding Tax/Investor hops and winning
    // game-ending Taxation stay unpenalized, while paying 3M-6M for Production/Maneuver/Import/Factory
    // stops draining the agent's cash to $0 before Investor turns.
    public const float PaidRondelMovePenaltyPerNetMillion = 4.0f;
    public const float MaxPaidRondelMovePenalty = 30.0f;

    /// <summary>
    /// Whether raising <paramref name="nation"/>'s power helps <paramref name="controllerId"/> at least as
    /// much as the strongest opposing bondholder. A controller normally holds the most interest too,
    /// except when an opponent stacked several smaller bonds with higher combined interest than one large
    /// bond; in that case pumping power favors the opponent and skipping Taxation should not be penalized.
    /// </summary>
    public static bool PowerBenefitsController(Game game, Nation nation, Guid controllerId)
    {
        int rlInterest = game.Bonds
            .Where(b => b.Nation == nation && b.HolderId == controllerId)
            .Sum(b => b.Interest);
        int bestOpponentInterest = game.Players
            .Where(p => p.Id != controllerId)
            .Select(p => game.Bonds.Where(b => b.Nation == nation && b.HolderId == p.Id).Sum(b => b.Interest))
            .DefaultIfEmpty(0)
            .Max();
        return rlInterest >= bestOpponentInterest;
    }

    /// <summary>
    /// Proportional shaping reward for executing Taxation. Scales smoothly with actual power gained (when
    /// the controller benefits from that nation's power) and personal cash bonus so a +9 power / +5M bonus
    /// Taxation is rewarded far more strongly than a bare threshold tax — even when high unit upkeep makes
    /// net treasury negative.
    /// </summary>
    public static float ComputeTaxationReward(
        int actualPowerGain,
        int expectedTaxBonus,
        int expectedTaxTreasuryGain,
        bool powerBenefitsController)
    {
        if (actualPowerGain <= 0 && expectedTaxTreasuryGain <= 0)
        {
            return WastedTaxationPenalty;
        }

        float reward = 0f;
        if (powerBenefitsController && actualPowerGain > 0)
        {
            reward += actualPowerGain * TaxationPowerRewardPerPoint;
        }
        if (expectedTaxBonus > 0)
        {
            reward += expectedTaxBonus * TaxationBonusRewardPerMillion;
        }
        if (expectedTaxTreasuryGain > 0)
        {
            reward += TaxationPositiveTreasuryReward;
        }
        return reward;
    }

    /// <summary>
    /// Magnitude (positive) of the penalty for walking past a valuable Taxation space. Equals
    /// <see cref="SkippedTaxationPenalty"/> at the 5-power / 0-bonus floor and scales with each additional
    /// power point and million of skipped personal bonus.
    /// </summary>
    public static float ComputeSkippedTaxationPenalty(int expectedTaxPowerGain, int expectedTaxBonus)
    {
        int extraPower = Math.Max(0, expectedTaxPowerGain - SkippedTaxationPowerThreshold);
        int bonus = Math.Max(0, expectedTaxBonus);
        return SkippedTaxationPenalty
            + extraPower * SkippedTaxationExtraPowerPenaltyPerPoint
            + bonus * SkippedTaxationBonusPenaltyPerMillion;
    }

    /// <summary>
    /// Magnitude (positive) of the shaping penalty for spending personal cash on a 4–6 space rondel move
    /// that was not already penalized as wasted or a farther-twin jump. Returns 0 for free moves,
    /// winning game-ending Taxation, or Tax/Investor moves that immediately return at least their cost.
    /// </summary>
    public static float ComputePaidRondelMovePenalty(
        int moveCost,
        int directCashReturn,
        bool isWinningGameEndingTaxation,
        bool alreadyPenalized)
    {
        if (moveCost <= 0 || isWinningGameEndingTaxation || alreadyPenalized)
        {
            return 0f;
        }

        int netCashSpent = Math.Max(0, moveCost - Math.Max(0, directCashReturn));
        if (netCashSpent <= 0)
        {
            return 0f;
        }

        return MathF.Min(MaxPaidRondelMovePenalty, netCashSpent * PaidRondelMovePenaltyPerNetMillion);
    }

    public const float FlagPlacementReward = 1.0f;
    public const float EnemyUnitDestroyedReward = 1.0f;
    public const float HomeReliefReward = 15.0f;
    public const float EnemyFactoryDestroyedReward = 3.0f;
    public const float EnemyFactoryOccupiedReward = 2.0f;

    // Holistic Maneuver weights. The whole result is capped below one home-relief event, so positional
    // shaping cannot dominate the direct military/economic outcome or the terminal game objective.
    public const float MaxManeuverOutcomeReward = 8.0f;
    public const float WastedManeuverResultPenalty = 2.0f;
    private const float OccupiedHomePenalty = 3.0f;
    private const float CoveredHomeThreatReward = 1.5f;
    private const float HomeDefenseDeficitPenalty = 2.0f;
    private const float FactoryDefenseDeficitPenalty = 2.0f;
    private const float SurplusHomeUnitPenalty = 1.0f;
    private const float StrandedNeutralArmyPenalty = 1.5f;
    private const float ForwardStagingArmyReward = 1.0f;
    private const float UsefulReachObjectiveReward = 0.25f;
    private const int MaxUsefulReachObjectives = 12;
    private const float ManeuverPotentialEqualityTolerance = 0.0001f;

    public static bool TryArmManeuverOutcome(
        TrainingSession session,
        Game game,
        Nation nation,
        int targetSlot)
    {
        if (!RondelData.IsManeuverSlot(targetSlot) || session.ManeuverOutcome != null) return false;

        var nationState = game.NationStates.FirstOrDefault(state => state.Nation == nation);
        if (nationState?.ControllerId != session.RLPlayerId) return false;

        session.ManeuverOutcome = new ManeuverOutcomeSnapshot
        {
            Nation = nation,
            TurnCount = game.TurnCount,
            InitialStrategicPotential = CalculateManeuverStrategicPotential(
                game,
                nation,
                nationState.ControllerId)
        };
        return true;
    }

    /// <summary>
    /// Whether the step-by-step Import sequence is waiting for the agent's next placement: one is set up
    /// for the nation whose turn it is, and no Investor turn is open (no action may run while one is).
    /// </summary>
    public static bool IsImportSequencePending(TrainingSession session, Game game)
        => session.PendingImportRemaining.HasValue
           && session.ImportSequenceNation == game.CurrentTurnNation
           && !game.IsInvestorTurn;

    /// <summary>
    /// Whether a resolved rondel action may end the turn now: not while an Investor turn is open. Ending
    /// the turn after a move that passed over Investor opens that Investor turn (p.11), and the rotation
    /// moves on when it ends.
    /// </summary>
    public static bool MayRondelActionEndTheTurn(Game game)
        => game.Status == GameStatus.InProgress && !game.IsInvestorTurn;

    /// <summary>
    /// Whether the nation's rondel move this turn ended on <paramref name="slot"/>. A move a Swiss Bank
    /// stopped for its answer has not happened: HasMovedThisTurn is still false and the marker is where it
    /// was, which may already be <paramref name="slot"/> from an earlier turn.
    /// </summary>
    public static bool LandedThisTurn(NationState ns, int slot)
        => ns.HasMovedThisTurn && ns.RondelPosition == slot;

    public static bool IsManeuverOutcomeReady(TrainingSession session, Game game)
    {
        var snapshot = session.ManeuverOutcome;
        return snapshot != null
            && game.Status == GameStatus.InProgress
            && snapshot.Nation == game.CurrentTurnNation
            && snapshot.TurnCount == game.TurnCount
            && game.CurrentManeuverPhase == ManeuverPhase.None
            && !game.IsInvestorTurn
            && !game.PendingBattleDefenders.Any()
            && game.PendingSwissBankForceNation == null
            && session.PendingFactoryDestructionTerritoryId == null
            && session.PendingHostility == null;
    }

    public static float CompleteManeuverOutcome(TrainingSession session, float finalStrategicPotential)
    {
        var snapshot = session.ManeuverOutcome;
        if (snapshot == null) return 0f;

        float reward = CalculateManeuverOutcomeReward(snapshot, finalStrategicPotential);
        session.ManeuverOutcome = null;
        return reward;
    }

    public static float CalculateManeuverOutcomeReward(
        ManeuverOutcomeSnapshot snapshot,
        float finalStrategicPotential)
    {
        float delta = finalStrategicPotential - snapshot.InitialStrategicPotential;
        if (snapshot.AnyUnitChangedTerritory
            && !snapshot.DirectEventOccurred
            && delta <= ManeuverPotentialEqualityTolerance)
        {
            // This is one whole-phase verdict, not another per-move penalty: a rearrangement that did
            // not improve anything costs at least the small wasted-result amount, while a genuinely
            // damaging result keeps its larger (bounded) positional loss.
            delta = Math.Min(delta, -WastedManeuverResultPenalty);
        }

        if (MathF.Abs(delta) <= ManeuverPotentialEqualityTolerance) return 0f;
        return Math.Clamp(delta, -MaxManeuverOutcomeReward, MaxManeuverOutcomeReward);
    }

    /// <summary>
    /// Positional value used only at the two boundaries of one completed Maneuver. It deliberately omits
    /// flag, kill, factory-destruction, factory-occupation, and home-relief event counts: those retain
    /// their immediate rewards. Instead it measures whether the resulting board is safer and whether its
    /// forces are usefully placed for the next Maneuver.
    /// </summary>
    public static float CalculateManeuverStrategicPotential(Game game, Nation nation, Guid? controllerId)
    {
        var friendlyNations = game.NationStates
            .Where(state => controllerId.HasValue && state.ControllerId == controllerId)
            .Select(state => state.Nation)
            .Append(nation)
            .ToHashSet();

        float potential = 0f;
        foreach (var defense in HomeDefenseHelper.Assess(game, nation, controllerId))
        {
            int ownHomeFleets = game.Units.Count(unit =>
                unit.UnitType == UnitType.Fleet
                && unit.Nation == nation
                && string.Equals(
                    unit.TerritoryId,
                    defense.Territory.Id,
                    StringComparison.OrdinalIgnoreCase));

            // Imperial 2030 p.10 allows an invading army and a fleet still in harbor to battle, so a
            // harbor fleet covers one land attacker just as an army does for this defensive headcount.
            // A fleet in a home province can only belong to that nation: it starts in its own harbor and,
            // under p.8, cannot return to land after moving to sea.
            int availableHomeDefenders = defense.FriendlyArmyDefenders + ownHomeFleets;
            int coveredThreat = Math.Min(availableHomeDefenders, defense.LandThreat);
            int landDefenseDeficit = Math.Max(0, defense.LandThreat - availableHomeDefenders);
            potential += coveredThreat * CoveredHomeThreatReward;
            potential -= defense.ThreateningArmyOccupiers * OccupiedHomePenalty;
            potential -= landDefenseDeficit * HomeDefenseDeficitPenalty;

            // Home units are valuable up to the reachable land danger they collectively answer. Any
            // additional army or harbor fleet is surplus. This is part of the before/after position,
            // not a per-move penalty, so several moves in one Maneuver receive one net verdict.
            int surplusHomeDefenders = Math.Max(0, availableHomeDefenders - defense.LandThreat);
            potential -= surplusHomeDefenders * SurplusHomeUnitPenalty;

            bool hasFactory = game.TerritoryStates.Any(state =>
                state.TerritoryId == defense.Territory.Id && state.HasFactory);
            if (hasFactory)
            {
                potential -= landDefenseDeficit * FactoryDefenseDeficitPenalty;
            }
        }

        // Convoy carriers are marked used until AdvanceTurn. The potential describes the next Maneuver,
        // when that transient flag is reset, so temporarily normalize it and restore it in a finally.
        var convoyedFleets = game.Units.Where(unit => unit.HasConvoyed).ToList();
        foreach (var fleet in convoyedFleets) fleet.HasConvoyed = false;
        try
        {
            var usefulObjectives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var unit in game.Units.Where(unit => unit.Nation == nation))
            {
                foreach (string destinationId in ReachableDestinationsForPotential(game, unit))
                {
                    if (IsUsefulManeuverObjective(game, destinationId, nation, friendlyNations))
                    {
                        usefulObjectives.Add(destinationId);
                    }
                }
            }

            potential += Math.Min(usefulObjectives.Count, MaxUsefulReachObjectives)
                * UsefulReachObjectiveReward;

            var neutralStagingGroups = game.Units
                .Where(unit => unit.Nation == nation && unit.UnitType == UnitType.Army)
                .GroupBy(unit => unit.TerritoryId)
                .Where(group => IsControlledNeutralStagingRegion(game, group.Key, nation));

            foreach (var group in neutralStagingGroups)
            {
                bool reachesObjective = ManeuverHelper.GetAllReachableArmyDestinations(game, group.Key, nation)
                    .Any(destination => IsUsefulManeuverObjective(
                        game,
                        destination.TerritoryId,
                        nation,
                        friendlyNations));
                if (!reachesObjective)
                {
                    // Armies parked in a controlled neutral dead-end (e.g. Argentina) that reaches no
                    // useful objectives are only justified up to the enemy armies that can reach it.
                    // Penalizing excess stranded armies more than SurplusHomeUnitPenalty ensures stepping
                    // back home for rail redeployment (or out toward an objective-reaching neighbor) beats
                    // rotting in a safe dead-end.
                    int enemyThreat = ManeuverDefenseHelper.CountEnemyArmiesAbleToReach(game, group.Key, friendlyNations);
                    int strandedArmies = Math.Max(0, group.Count() - enemyThreat);
                    potential -= strandedArmies * StrandedNeutralArmyPenalty;
                    continue;
                }

                potential += Math.Min(group.Count(), ManeuverRules.DestroyFactoryArmyCost)
                    * ForwardStagingArmyReward;
            }
        }
        finally
        {
            foreach (var fleet in convoyedFleets) fleet.HasConvoyed = true;
        }

        return potential;
    }

    private static IEnumerable<string> ReachableDestinationsForPotential(Game game, Unit unit)
    {
        if (unit.UnitType == UnitType.Army)
        {
            return ManeuverHelper.GetAllReachableArmyDestinations(game, unit.TerritoryId, unit.Nation)
                .Select(destination => destination.TerritoryId);
        }

        return MapConnectivity.GetNeighbors(unit.TerritoryId, isFleet: true);
    }

    private static bool IsControlledNeutralStagingRegion(Game game, string territoryId, Nation nation)
    {
        var territory = TerritoryData.AllTerritories.FirstOrDefault(candidate => candidate.Id == territoryId);
        if (territory == null || territory.Type != TerritoryType.Land || territory.Nation.HasValue) return false;

        var occupyingUnits = game.Units.Where(unit => unit.TerritoryId == territoryId).ToList();
        if (occupyingUnits.Any(unit => unit.Nation != nation)) return false;

        var state = game.TerritoryStates.FirstOrDefault(candidate => candidate.TerritoryId == territoryId);
        if (state?.Controller == nation) return true;

        return occupyingUnits.Count > 0 && occupyingUnits.All(unit => unit.Nation == nation);
    }

    private static bool IsUsefulManeuverObjective(
        Game game,
        string territoryId,
        Nation nation,
        ISet<Nation> friendlyNations)
    {
        var territory = TerritoryData.AllTerritories.FirstOrDefault(candidate => candidate.Id == territoryId);
        if (territory == null) return false;

        if (territory.Nation == nation)
        {
            return game.Units.Any(unit =>
                unit.TerritoryId == territoryId
                && !friendlyNations.Contains(unit.Nation)
                && unit.IsHostile);
        }

        if (territory.Nation.HasValue)
        {
            return !friendlyNations.Contains(territory.Nation.Value);
        }

        var occupyingUnits = game.Units.Where(unit => unit.TerritoryId == territoryId).ToList();
        if (occupyingUnits.Any(unit => !friendlyNations.Contains(unit.Nation))) return true;

        var state = game.TerritoryStates.FirstOrDefault(candidate => candidate.TerritoryId == territoryId);
        if (state?.Controller is Nation controller && friendlyNations.Contains(controller)) return false;

        return occupyingUnits.Count == 0;
    }

    /// <summary>
    /// Hard cap on how many agent steps one training episode may take. Measured ep_len_mean is ~61, so
    /// this is roughly 30x a normal game - only a genuinely pathological session reaches it.
    /// </summary>
    public const int MaxSessionSteps = 2000;

    /// <summary>
    /// Hard cap on steps spent without the turn counter advancing. Catches a decision loop that re-derives
    /// the same candidate forever, which is a different failure from a game that is merely long.
    /// </summary>
    public const int MaxConsecutiveSameTurnSteps = 50;

    /// <summary>
    /// Writes a halted session's game to JSON beside the other training artifacts, for replay.
    ///
    /// Best-effort by design: this runs on a path that is already failing, and an export problem must not
    /// replace the halt reason with a serialization stack trace. A failure here is logged and swallowed -
    /// the throw that follows is what matters.
    /// </summary>
    private void TryExportStuckGame(Game game, string sessionId)
    {
        try
        {
            var export = GameExportBuilder.Build(game);
            var path = Path.Combine(AppContext.BaseDirectory, $"stuck_session_{sessionId}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(export, new JsonSerializerOptions { WriteIndented = true }));

            // The action log alone cannot answer basic questions about the halted position - it carries no
            // player cash, no bond holders, no unit positions, no per-nation power or treasury. Analysing
            // the first halted export meant inferring all of that from action metadata, which produced
            // several confidently wrong readings before the log was found to simply not contain the
            // answers. Everything needed is dumped here instead, in a SEPARATE file so
            // stuck_session_<id>.json stays a valid GameExportDto that imports and replays unchanged.
            var state = new
            {
                SessionId = sessionId,
                CapturedAt = DateTime.UtcNow,
                Game = new
                {
                    game.Id,
                    game.Name,
                    Status = game.Status.ToString(),
                    game.TurnCount,
                    CurrentTurnNation = game.CurrentTurnNation.ToString(),
                    CurrentManeuverPhase = game.CurrentManeuverPhase.ToString(),
                    game.IsInvestorTurn,
                    game.ActingPlayerId,
                    game.InvestorCardHolderId,
                    game.PendingBattleTerritoryId,
                    PendingBattleAggressorNation = game.PendingBattleAggressorNation?.ToString(),
                    game.PendingBattleAggressorUnitId,
                    PendingBattleDefenders = game.PendingBattleDefenders.Select(n => n.ToString()).ToList(),
                    PendingSwissBankForceNation = game.PendingSwissBankForceNation?.ToString(),
                    game.VariantBonusOnlyForTaxIncreases
                },
                Players = game.Players.Select(pl => new
                {
                    pl.Id,
                    pl.BotName,
                    pl.BotType,
                    pl.IsBot,
                    pl.IsHost,
                    pl.Cash,
                    BondCount = game.Bonds.Count(b => b.HolderId == pl.Id),
                    BondCredit = game.Bonds.Where(b => b.HolderId == pl.Id).Sum(b => b.Cost),
                    Score = game.CalculateScore(pl.Id)
                }).ToList(),
                NationStates = game.NationStates.Select(ns => new
                {
                    Nation = ns.Nation.ToString(),
                    ns.ControllerId,
                    ns.Power,
                    ns.Treasury,
                    ns.RondelPosition,
                    ns.HasMovedThisTurn,
                    ns.HasBuiltThisTurn,
                    ns.HasProducedThisTurn,
                    ns.HasImportedThisTurn,
                    ns.TaxRevenue,
                    ns.PreviousTaxRevenue
                }).ToList(),
                Bonds = game.Bonds.Select(b => new
                {
                    Nation = b.Nation.ToString(),
                    b.Cost,
                    b.Interest,
                    b.HolderId
                }).ToList(),
                Units = game.Units.Select(u => new
                {
                    Nation = u.Nation.ToString(),
                    UnitType = u.UnitType.ToString(),
                    u.TerritoryId,
                    u.IsHostile,
                    u.HasMoved,
                    u.HasConvoyed
                }).ToList(),
                TerritoryStates = game.TerritoryStates
                    .Where(t => t.HasFactory || t.Controller != null)
                    .Select(t => new { t.TerritoryId, t.HasFactory, Controller = t.Controller?.ToString() })
                    .ToList()
            };

            var statePath = Path.Combine(AppContext.BaseDirectory, $"stuck_session_{sessionId}_state.json");
            File.WriteAllText(statePath, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));

            _logger.LogWarning(
                $"[RL DIAGNOSTIC] Exported the halted game to '{path}' ({export.Actions.Count} actions) - " +
                $"import it to replay - and the full board state to '{statePath}'.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[RL DIAGNOSTIC] Could not export halted session {SessionId}; continuing to the halt.", sessionId);
        }
    }

    /// <summary>
    /// Why this session should be abandoned, or null to continue. Pure so the limits can be tested without
    /// standing up a session and a socket.
    /// </summary>
    public static string? SessionHaltReason(int totalSteps, int consecutiveSameTurnSteps)
    {
        if (totalSteps > MaxSessionSteps)
        {
            return $"exceeded {MaxSessionSteps} steps without finishing";
        }

        if (consecutiveSameTurnSteps > MaxConsecutiveSameTurnSteps)
        {
            return $"stalled for {consecutiveSameTurnSteps} consecutive steps without advancing the turn";
        }

        return null;
    }

    /// <summary>
    /// Whether the RL agent still owes a Factory build/skip decision for the nation whose turn it is.
    /// </summary>
    /// <remarks>
    /// Gated on <see cref="TrainingSession.FactoryDecisionOwedBy"/>, which the rondel move sets on landing
    /// here - not on <c>RondelPosition == FactorySlot</c>, which persists across turns and would say the
    /// decision is owed again on every later turn (Tests/TrainingFactorySlotTrapTests.cs).
    /// </remarks>
    public static bool IsFactoryDecisionPending(TrainingSession session, NationState? currentNs, Guid rlPlayerId)
        => currentNs != null && currentNs.ControllerId == rlPlayerId
           && session.FactoryDecisionOwedBy == currentNs.Nation && !currentNs.HasBuiltThisTurn
           // No action may run while an Investor turn is open. The decision stays owed and is asked once it clears.
           && !session.Game.IsInvestorTurn;

    public const float AvoidableFactorySkipPenalty = 30.0f;

    /// <summary>
    /// Paid for a successful factory build.
    ///
    /// Raised from 10 because the expected value of even *visiting* the Factory slot was negative. A
    /// nation normally gets just two builds per game - four home cities, one factory each
    /// (Imperial-2030-Rules.pdf p.7), two of them already built at setup (p.4) - plus any it rebuilds
    /// after an enemy destroys one (p.11), which is uncommon. So across a ~20-move nation-stint the agent
    /// gets roughly two payoffs and a long tail of dead landings. Landing on
    /// Factory unable to build costs <see cref="WastedFactoryActionPenalty"/>, plus
    /// <see cref="AllFactoriesBuiltPenalty"/> once both are up - so at +10 a landing needed better than a
    /// 57% chance of being buildable just to break even, and after the second build that chance is zero.
    /// At 16 the break-even is ~45%, which makes attempting under uncertainty rational rather than a
    /// mistake the agent has to be lucky to survive.
    /// </summary>
    public const float FactoryBuildReward = 16.0f;

    /// <summary>Landing on Factory when no build was possible. Was an inline -8.</summary>
    public const float WastedFactoryActionPenalty = 8.0f;

    /// <summary>Charged on top of <see cref="WastedFactoryActionPenalty"/> when every home city already
    /// has its factory - the one wasted landing the agent could always have foreseen.</summary>
    public const float AllFactoriesBuiltPenalty = 5.0f;

    /// <summary>
    /// Charged instead when the nation can afford the factory but not the factory AND a full Import.
    ///
    /// Below <see cref="FactoryAndFullImportCost"/> the two purchases genuinely compete for the same
    /// treasury, so holding the money can be a real plan rather than a wasted turn — the agent may be on
    /// its way to Import. Still non-zero, and deliberately so: a factory produces a unit every Production
    /// turn and adds 2M of tax revenue for the rest of the game, whereas an import buys units once, so
    /// the trade is usually still wrong. It is an excuse, not a justification.
    /// </summary>
    public const float ReducedFactorySkipPenalty = 10.0f;

    /// <summary>
    /// What a nation needs to do both: 5M for the factory plus a full Import of
    /// RLBotStrategy.MaxImportUnits units at 1M each (GamesController.ExecuteImport: `cost = Units.Count`).
    /// Derived rather than written as 8 so it cannot drift from either rule.
    /// </summary>
    private const int FactoryAndFullImportCost = FactoryCost + RLBotStrategy.MaxImportUnits;

    /// <summary>
    /// The penalty owed for however this factory decision was resolved: 0 when the skip was not
    /// avoidable at all, the reduced rate when building would have starved an Import, otherwise the
    /// full rate.
    /// </summary>
    public static float AvoidableFactorySkipPenaltyFor(Game game, NationState ns)
    {
        if (!WasAvoidableFactorySkip(game, ns)) return 0f;

        return ns.Treasury < FactoryAndFullImportCost
            ? ReducedFactorySkipPenalty
            : AvoidableFactorySkipPenalty;
    }

    /// <summary>
    /// True when the acting nation declined a factory it could actually have built: treasury covers the
    /// 5M cost and at least one home city is free and unblockaded.
    ///
    /// Scoped narrowly on purpose. "No treasury" and "every city built or occupied" are already covered,
    /// more precisely, by the wasted-Factory-action penalty applied to the rondel move itself, and firing
    /// for those here would double-penalize one event (.agents/AGENTS.md rule #25). Reuses
    /// GetFactoryBuildOptions rather than re-deriving buildability so the two cannot drift.
    /// </summary>
    public static bool WasAvoidableFactorySkip(Game game, NationState ns)
    {
        if (ns.Treasury < FactoryCost) return false;

        var (_, canBuild) = GetFactoryBuildOptionsFor(game, ns);
        return canBuild.Any(c => c);
    }

    /// <summary>The rulebook's factory price (Imperial-2030-Rules.pdf p.7: "The nation pays 5 million").</summary>
    private const int FactoryCost = GameConstants.FactoryCost;

    private (List<Territory> OrderedHome, bool[] CanBuild) GetFactoryBuildOptions(Game game, NationState ns)
        => GetFactoryBuildOptionsFor(game, ns);

    private static (List<Territory> OrderedHome, bool[] CanBuild) GetFactoryBuildOptionsFor(Game game, NationState ns)
    {
        // The ORDER is the action-space layout (FactoryBuildActionBase + index) and must not change - rule
        // #17: every home province by Id, as the deployed models were trained on. Legality per slot is the
        // engine's (which also requires a city; on this map every home province is one).
        var orderedHome = TerritoryData.AllTerritories.Where(t => t.Nation == ns.Nation).OrderBy(t => t.Id).ToList();
        var canBuild = new bool[orderedHome.Count];
        for (int i = 0; i < orderedHome.Count; i++)
        {
            canBuild[i] = FactoryEngine.IsBuildableSite(game, ns.Nation, orderedHome[i].Id);
        }
        return (orderedHome, canBuild);
    }
}
