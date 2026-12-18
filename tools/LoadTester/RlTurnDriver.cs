using Imperial2030.Server.Engine;
using Imperial2030.Server.Helpers;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services.Bots;
using Imperial2030.Server.Services.Bots.Strategies;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace Imperial2030.LoadTester;

public enum TurnStepOutcome
{
    Idle,
    Acted,
    StaleState,
    Error
}

public sealed record TurnStepResult(TurnStepOutcome Outcome, string? Detail = null);

/// <summary>
/// Drives one authenticated human seat over the public REST API using a local <see cref="RLBotStrategy"/>
/// instance (e.g., RL-8). Each player/worker owns its own <see cref="RlTurnDriver"/> instance because
/// <see cref="RLBotStrategy"/> holds per-decision mutable caches while sharing the underlying ONNX
/// InferenceSession thread-safely.
/// </summary>
public sealed class RlTurnDriver
{
    private const int ArmiesRequiredToDestroyFactory = 3;

    private readonly ApiClient _api;
    private readonly string _modelName;
    private readonly RLBotStrategy _strategy;
    private readonly HashSet<(Guid GameId, int TurnCount, Nation Nation, string TerritoryId)> _declinedFactoryDestructions = new();
    private readonly HashSet<(Guid GameId, int TurnCount, Guid UnitId, string DestinationId)> _rejectedUnitMoves = new();

    public RlTurnDriver(ApiClient api, string modelName = LoadTestConfig.DefaultModelName)
    {
        _api = api;
        _modelName = modelName;
        _strategy = new RLBotStrategy(modelName, NullLogger.Instance);
    }

    public async Task<TurnStepResult> TryActAsync(
        Guid gameId,
        GameDetailDto dto,
        string userId,
        string bearerToken,
        CancellationToken ct)
    {
        if (dto.Status != GameStatus.InProgress || dto.IsPaused)
        {
            return new TurnStepResult(TurnStepOutcome.Idle);
        }

        var myPlayerDto = dto.Players.FirstOrDefault(p => !p.IsBot && string.Equals(p.UserId, userId, StringComparison.Ordinal));
        if (myPlayerDto == null)
        {
            return new TurnStepResult(TurnStepOutcome.Idle);
        }

        var game = DtoToGameMapper.Map(dto, _modelName);
        var myPlayer = game.Players.First(p => p.Id == myPlayerDto.Id);

        // 1. Pending battle response (highest priority, matches BotService)
        if (game.PendingBattleDefenders.Count > 0 && game.PendingBattleAggressorNation.HasValue)
        {
            var myDefendingNation = game.PendingBattleDefenders.FirstOrDefault(defNation =>
            {
                var ns = game.NationStates.FirstOrDefault(n => n.Nation == defNation);
                if (ns == null) return false;
                if (ns.ControllerId == myPlayer.Id) return true;
                return ns.ControllerId == null && myPlayer.IsHost;
            });

            if (game.PendingBattleDefenders.Contains(myDefendingNation))
            {
                var defNs = game.NationStates.FirstOrDefault(n => n.Nation == myDefendingNation);
                bool isFight;
                if (defNs?.ControllerId == myPlayer.Id)
                {
                    var battle = new PendingBattle
                    {
                        TerritoryId = game.PendingBattleTerritoryId ?? string.Empty,
                        AggressorNation = game.PendingBattleAggressorNation.Value,
                        DefenderNations = game.PendingBattleDefenders.ToList(),
                        RespondingNation = myDefendingNation
                    };
                    bool retreat = _strategy.RetreatFromBattle(game, battle);
                    isFight = !retreat;
                }
                else
                {
                    isFight = false;
                }

                var resp = await _api.BattleResponseAsync(
                    gameId,
                    new BattleResponseRequest { IsFight = isFight, Nation = myDefendingNation },
                    bearerToken,
                    ct);
                return ClassifyResponse(resp, $"battle-response({myDefendingNation}, fight={isFight})");
            }

            return new TurnStepResult(TurnStepOutcome.Idle);
        }

        // 2. Pending Swiss Bank forced-stop response
        if (game.PendingSwissBankForceNation.HasValue && game.PendingSwissBankResponders.Contains(myPlayer.Id))
        {
            bool forceStop = _strategy.ShouldForceSwissBankStop(game, myPlayer, game.PendingSwissBankForceNation.Value);
            var resp = await _api.SwissBankResponseAsync(gameId, forceStop, bearerToken, ct);
            return ClassifyResponse(resp, $"swissbank-response(force={forceStop})");
        }

        // 3. Investor turn
        if (game.IsInvestorTurn)
        {
            if (game.ActingPlayerId != myPlayer.Id)
            {
                return new TurnStepResult(TurnStepOutcome.Idle);
            }

            var controlledNations = game.NationStates
                .Where(ns => ns.ControllerId == myPlayer.Id)
                .Select(ns => ns.Nation)
                .ToList();
            var availableBonds = game.Bonds.Where(b => b.HolderId == null).ToList();

            var bondToBuy = _strategy.ChooseBondToBuy(game, myPlayer, controlledNations, availableBonds);
            if (bondToBuy != null)
            {
                var candidates = InvestorEngine.TradeInCandidates(game, myPlayer, bondToBuy);
                var tradeIn = candidates.Count > 0
                    ? _strategy.ChooseTradeIn(game, myPlayer, bondToBuy, candidates)
                    : null;
                if (tradeIn != null && !candidates.Contains(tradeIn))
                {
                    tradeIn = null;
                }

                var resp = await _api.PerformInvestmentAsync(gameId, "Buy", bondToBuy.Id, tradeIn?.Id, bearerToken, ct);
                return ClassifyResponse(resp, $"investor-buy({bondToBuy.Nation} {bondToBuy.Cost}M)");
            }
            else
            {
                var resp = await _api.PerformInvestmentAsync(gameId, "Pass", null, null, bearerToken, ct);
                return ClassifyResponse(resp, "investor-pass");
            }
        }

        // 4. Active nation turn
        var currentNs = game.NationStates.FirstOrDefault(ns => ns.Nation == game.CurrentTurnNation);
        if (currentNs == null || currentNs.ControllerId != myPlayer.Id)
        {
            return new TurnStepResult(TurnStepOutcome.Idle);
        }

        var nation = currentNs.Nation;

        // 4a. Rondel move
        if (!currentNs.HasMovedThisTurn)
        {
            int targetSlot = ChooseRondelSlot(game, currentNs, myPlayer);
            var resp = await _api.MoveNationAsync(gameId, nation, targetSlot, bearerToken, ct);
            return ClassifyResponse(resp, $"move({nation}->slot {targetSlot})");
        }

        if (!currentNs.RondelPosition.HasValue)
        {
            return new TurnStepResult(TurnStepOutcome.StaleState, "HasMovedThisTurn without RondelPosition");
        }

        int slot = currentNs.RondelPosition.Value;
        switch (slot)
        {
            case RondelData.TaxationSlot:
            {
                var resp = await _api.ExecuteTaxationAsync(gameId, bearerToken, ct);
                return ClassifyResponse(resp, $"taxation({nation})");
            }

            case RondelData.ProductionSlot1:
            case RondelData.ProductionSlot2:
            {
                if (!currentNs.HasProducedThisTurn)
                {
                    var prod = await _api.ExecuteProductionAsync(gameId, bearerToken, ct);
                    if (!prod.Ok) return ClassifyResponse(prod, $"production({nation})");
                }
                var end = await _api.EndTurnAsync(gameId, bearerToken, ct);
                return ClassifyResponse(end, $"production+end-turn({nation})");
            }

            case RondelData.FactorySlot:
            {
                if (!currentNs.HasBuiltThisTurn && currentNs.Treasury >= GameConstants.FactoryCost)
                {
                    var validCities = FactoryEngine.BuildableCities(game, nation);
                    var chosenCity = validCities.Count > 0
                        ? _strategy.ChooseCityForFactory(game, nation, validCities)
                        : null;
                    if (!string.IsNullOrEmpty(chosenCity))
                    {
                        var build = await _api.BuildFactoryAsync(gameId, chosenCity, bearerToken, ct);
                        if (!build.Ok) return ClassifyResponse(build, $"build-factory({chosenCity})");
                    }
                }
                var end = await _api.EndTurnAsync(gameId, bearerToken, ct);
                return ClassifyResponse(end, $"factory+end-turn({nation})");
            }

            case RondelData.ImportSlot:
            {
                if (!currentNs.HasImportedThisTurn && currentNs.Treasury >= GameConstants.ImportUnitCost)
                {
                    var homeTerritories = TerritoryData.AllTerritories.Where(t => t.Nation == nation).ToList();
                    var planned = new List<ImportUnit>();
                    while (planned.Count < GameConstants.MaxImportUnits && currentNs.Treasury >= GameConstants.ImportUnitCost)
                    {
                        var next = _strategy.ChooseNextImport(
                            game,
                            currentNs,
                            GameConstants.MaxImportUnits - planned.Count,
                            homeTerritories);
                        if (next == null) break;

                        // Simulate locally so subsequent ChooseNextImport sees the placed unit and reduced treasury.
                        var sim = ImportEngine.PlaceOne(null, game, next.Value.TerritoryId, next.Value.Type);
                        if (!sim.Ok) break;

                        planned.Add(new ImportUnit
                        {
                            UnitType = next.Value.Type,
                            TerritoryId = next.Value.TerritoryId
                        });
                    }

                    if (planned.Count > 0)
                    {
                        var imp = await _api.ExecuteImportAsync(gameId, new ImportRequest { Units = planned }, bearerToken, ct);
                        if (!imp.Ok) return ClassifyResponse(imp, $"import({nation} x{planned.Count})");
                    }
                }
                var end = await _api.EndTurnAsync(gameId, bearerToken, ct);
                return ClassifyResponse(end, $"import+end-turn({nation})");
            }

            case RondelData.ManeuverSlot1:
            case RondelData.ManeuverSlot2:
                return await ExecuteManeuverStepAsync(gameId, game, nation, myPlayer, bearerToken, ct);

            case RondelData.InvestorSlot:
            default:
            {
                var end = await _api.EndTurnAsync(gameId, bearerToken, ct);
                return ClassifyResponse(end, $"end-turn({nation})");
            }
        }
    }

    private async Task<TurnStepResult> ExecuteManeuverStepAsync(
        Guid gameId,
        Game game,
        Nation nation,
        Player myPlayer,
        string bearerToken,
        CancellationToken ct)
    {
        var friendlyNations = ManeuverEngine.FriendlyNations(game, myPlayer, nation);

        if (game.CurrentManeuverPhase == ManeuverPhase.Fleets)
        {
            var fleet = game.Units.FirstOrDefault(u => u.Nation == nation && u.UnitType == UnitType.Fleet && !u.HasMoved);
            if (fleet == null || _strategy.EndsManeuverPhaseEarly(game, fleet, myPlayer))
            {
                var next = await _api.NextManeuverPhaseAsync(gameId, bearerToken, ct);
                return ClassifyResponse(next, $"next-phase(Fleets,{nation})");
            }

            var candidates = new List<string>();
            if (MapConnectivity.Adjacency.TryGetValue(fleet.TerritoryId, out var neighbors))
            {
                candidates.AddRange(neighbors.Where(n =>
                    ManeuverEngine.FleetDestinationRefusal(game, fleet, n, myPlayer) == null
                    && !_rejectedUnitMoves.Contains((gameId, game.TurnCount, fleet.Id, n))));
            }
            if (!_rejectedUnitMoves.Contains((gameId, game.TurnCount, fleet.Id, fleet.TerritoryId)))
            {
                candidates.Add(fleet.TerritoryId);
            }
            if (candidates.Count == 0)
            {
                var next = await _api.NextManeuverPhaseAsync(gameId, bearerToken, ct);
                return ClassifyResponse(next, $"next-phase-fallback(Fleets,{nation})");
            }

            var target = candidates
                .OrderByDescending(n => _strategy.ScoreManeuverDestination(game, fleet, n, myPlayer))
                .First();

            if (target == fleet.TerritoryId)
            {
                var stayRes = await StayUnitAsync(gameId, game, fleet, nation, myPlayer, friendlyNations, isFleet: true, bearerToken, ct);
                if (stayRes.Outcome == TurnStepOutcome.StaleState)
                {
                    _rejectedUnitMoves.Add((gameId, game.TurnCount, fleet.Id, target));
                    Console.WriteLine($"[Driver] Fleet stay rejected (skipping): {stayRes.Detail}");
                }
                return stayRes;
            }

            bool isHostile = DecideHostility(game, fleet, target, friendlyNations, nation, myPlayer);
            var moveResp = await _api.MoveFleetAsync(
                gameId,
                new MoveUnitRequest { UnitId = fleet.Id, DestinationId = target, IsHostile = isHostile },
                bearerToken,
                ct);
            var moveRes = ClassifyResponse(moveResp, $"move-fleet({fleet.TerritoryId}->{target}, hostile={isHostile})");
            if (moveRes.Outcome == TurnStepOutcome.StaleState)
            {
                _rejectedUnitMoves.Add((gameId, game.TurnCount, fleet.Id, target));
                Console.WriteLine($"[Driver] Fleet move rejected (skipping): {moveRes.Detail}");
            }
            return moveRes;
        }

        if (game.CurrentManeuverPhase == ManeuverPhase.Armies)
        {
            var army = game.Units.FirstOrDefault(u => u.Nation == nation && u.UnitType == UnitType.Army && !u.HasMoved);
            if (army == null || _strategy.EndsManeuverPhaseEarly(game, army, myPlayer))
            {
                // Before ending the Army phase, check if the local RL bot wants to destroy any eligible enemy factory.
                foreach (var territoryId in ManeuverEngine.FactoryDestructionCandidates(game, nation, myPlayer))
                {
                    var key = (gameId, game.TurnCount, nation, territoryId);
                    if (_declinedFactoryDestructions.Contains(key)) continue;

                    if (_strategy.ShouldDestroyFactory(game, nation, territoryId, myPlayer))
                    {
                        var armyIds = game.Units
                            .Where(u => u.Nation == nation && u.UnitType == UnitType.Army && u.TerritoryId == territoryId)
                            .Take(ArmiesRequiredToDestroyFactory)
                            .Select(u => u.Id)
                            .ToList();
                        if (armyIds.Count == ArmiesRequiredToDestroyFactory)
                        {
                            var destroyResp = await _api.DestroyFactoryAsync(
                                gameId,
                                new DestroyFactoryRequest { TerritoryId = territoryId, UnitIds = armyIds },
                                bearerToken,
                                ct);
                            return ClassifyResponse(destroyResp, $"destroy-factory({territoryId})");
                        }
                    }
                    else
                    {
                        _declinedFactoryDestructions.Add(key);
                    }
                }

                var next = await _api.NextManeuverPhaseAsync(gameId, bearerToken, ct);
                return ClassifyResponse(next, $"next-phase(Armies,{nation})");
            }

            var candidates = ManeuverHelper.GetAllReachableArmyDestinations(game, army.TerritoryId, nation)
                .Select(d => d.TerritoryId)
                .Where(d => !_rejectedUnitMoves.Contains((gameId, game.TurnCount, army.Id, d)))
                .ToHashSet();
            if (!_rejectedUnitMoves.Contains((gameId, game.TurnCount, army.Id, army.TerritoryId)))
            {
                candidates.Add(army.TerritoryId);
            }
            if (candidates.Count == 0)
            {
                var next = await _api.NextManeuverPhaseAsync(gameId, bearerToken, ct);
                return ClassifyResponse(next, $"next-phase-fallback(Armies,{nation})");
            }

            var best = candidates
                .OrderByDescending(n => _strategy.ScoreManeuverDestination(game, army, n, myPlayer))
                .First();

            if (best == army.TerritoryId)
            {
                var stayRes = await StayUnitAsync(gameId, game, army, nation, myPlayer, friendlyNations, isFleet: false, bearerToken, ct);
                if (stayRes.Outcome == TurnStepOutcome.StaleState)
                {
                    _rejectedUnitMoves.Add((gameId, game.TurnCount, army.Id, best));
                    Console.WriteLine($"[Driver] Army stay rejected (skipping): {stayRes.Detail}");
                }
                return stayRes;
            }

            bool isHostile = DecideHostility(game, army, best, friendlyNations, nation, myPlayer);
            var moveResp = await _api.MoveArmyAsync(
                gameId,
                new MoveUnitRequest { UnitId = army.Id, DestinationId = best, IsHostile = isHostile },
                bearerToken,
                ct);
            var moveRes = ClassifyResponse(moveResp, $"move-army({army.TerritoryId}->{best}, hostile={isHostile})");
            if (moveRes.Outcome == TurnStepOutcome.StaleState)
            {
                _rejectedUnitMoves.Add((gameId, game.TurnCount, army.Id, best));
                Console.WriteLine($"[Driver] Army move rejected (skipping): {moveRes.Detail}");
            }
            return moveRes;
        }

        // ManeuverPhase.None: finish the turn.
        var endResp = await _api.EndTurnAsync(gameId, bearerToken, ct);
        return ClassifyResponse(endResp, $"maneuver+end-turn({nation})");
    }

    private async Task<TurnStepResult> StayUnitAsync(
        Guid gameId,
        Game game,
        Unit unit,
        Nation nation,
        Player myPlayer,
        HashSet<Nation> friendlyNations,
        bool isFleet,
        string bearerToken,
        CancellationToken ct)
    {
        var home = TerritoryData.AllTerritories.FirstOrDefault(t => t.Id == unit.TerritoryId)?.Nation;
        if (home.HasValue)
        {
            bool isFriendlyHome = friendlyNations.Contains(home.Value);
            if (isFriendlyHome && unit.IsHostile)
            {
                await _api.ToggleHostilityAsync(gameId, unit.Id, bearerToken, ct);
            }
            else if (ManeuverEngine.StayAsksPosture(game, unit, nation, friendlyNations))
            {
                bool isEnemyPresent = game.Units.Any(u => u.TerritoryId == unit.TerritoryId && u.Id != unit.Id && !friendlyNations.Contains(u.Nation));
                if (_strategy.DecideHostility(game, unit, unit.TerritoryId, myPlayer, isEnemyPresent, isForeignHome: true))
                {
                    await _api.ToggleHostilityAsync(gameId, unit.Id, bearerToken, ct);
                }
            }
        }

        var stayReq = new MoveUnitRequest
        {
            UnitId = unit.Id,
            DestinationId = unit.TerritoryId,
            IsHostile = unit.IsHostile
        };
        var resp = isFleet
            ? await _api.MoveFleetAsync(gameId, stayReq, bearerToken, ct)
            : await _api.MoveArmyAsync(gameId, stayReq, bearerToken, ct);
        return ClassifyResponse(resp, $"stay({unit.UnitType}@{unit.TerritoryId})");
    }

    private bool DecideHostility(
        Game game,
        Unit unit,
        string targetId,
        HashSet<Nation> friendlyNations,
        Nation nation,
        Player controller)
    {
        bool hasEnemy = game.Units.Any(u => u.TerritoryId == targetId && !friendlyNations.Contains(u.Nation));
        var def = TerritoryData.AllTerritories.FirstOrDefault(t => t.Id == targetId);
        bool isForeignHome = def != null && def.Nation.HasValue && !friendlyNations.Contains(def.Nation.Value);

        if (ManeuverEngine.MustEnterPeacefully(game, nation, targetId, unit.Id)) return false;
        if (def?.Nation == nation && hasEnemy) return true;
        return _strategy.DecideHostility(game, unit, targetId, controller, hasEnemy, isForeignHome);
    }

    private int ChooseRondelSlot(Game game, NationState ns, Player controller)
    {
        var nation = ns.Nation;
        int factoryCount = game.TerritoryStates.Count(ts =>
            ts.HasFactory && TerritoryData.AllTerritories.Any(t => t.Id == ts.TerritoryId && t.Nation == nation));
        int unitCount = game.Units.Count(u => u.Nation == nation);

        int fallbackSlot = ns.RondelPosition.HasValue
            ? (ns.RondelPosition.Value + 1) % RondelData.SlotCount
            : RondelData.ProductionSlot1;
        int bestSlot = fallbackSlot;
        double maxScore = double.NegativeInfinity;

        for (int slot = 0; slot < RondelData.SlotCount; slot++)
        {
            if (ns.RondelPosition.HasValue && slot == ns.RondelPosition.Value) continue;

            int moveCost = 0;
            if (ns.RondelPosition.HasValue)
            {
                int dist = RondelData.GetMoveDistance(ns.RondelPosition.Value, slot);
                if (dist > RondelData.MaxMoveDistance) continue;
                moveCost = RondelData.GetMoveCost(ns.RondelPosition, slot, ns.Power);
            }

            if (moveCost > controller.Cash) continue;

            double raw = _strategy.ScoreRondelSlot(slot, game, ns, controller, factoryCount, unitCount);
            bool ignoreCost = moveCost > 0
                && slot == RondelData.TaxationSlot
                && TaxationHelper.IsProjectedWinningGameEndingTaxation(game, ns, controller);
            double score = ignoreCost ? raw : raw - moveCost * _strategy.RondelMoveCostPenalty;

            if (score > maxScore)
            {
                maxScore = score;
                bestSlot = slot;
            }
        }

        return bestSlot;
    }

    private static TurnStepResult ClassifyResponse<T>(ApiResponse<T> resp, string detail)
    {
        if (resp.Ok) return new TurnStepResult(TurnStepOutcome.Acted, detail);
        if (resp.StatusCode is 400 or 403 or 409)
        {
            return new TurnStepResult(TurnStepOutcome.StaleState, $"{detail}: HTTP {resp.StatusCode} {resp.Error}");
        }
        return new TurnStepResult(TurnStepOutcome.Error, $"{detail}: HTTP {resp.StatusCode} {resp.Error}");
    }
}
