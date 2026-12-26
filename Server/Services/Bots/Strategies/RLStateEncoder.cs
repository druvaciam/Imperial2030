using Imperial2030.Server.Helpers;
using Imperial2030.Server.Models;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;

namespace Imperial2030.Server.Services.Bots.Strategies;

/// <summary>The kind of question the policy is being asked. Encoded in the observation (RL-6 onward).</summary>
public enum RLDecision
{
    None = -1,
    Rondel = 0,
    FirstPlacement,
    Bond,
    TradeIn,
    Battle,
    ManeuverMove,
    Hostility,
    FactoryBuild,
    FactoryDestroy,
    Import,
    SwissBank,
}

/// <summary>
/// What the question is about, beyond the board: the unit being moved, the defender being asked, the
/// destination whose posture is being chosen, the bond being bought, the nation a Swiss Bank may stop.
/// Training (<see cref="TcpTrainingServer"/>) and the live strategy (<see cref="RLBotStrategy"/>) fill it
/// for the same question in the same way, so a model sees in play what it saw in training.
/// </summary>
public readonly record struct RLDecisionContext(
    RLDecision Kind = RLDecision.None,
    string? SelectedTerritory = null,
    Nation? BattleDefender = null,
    string? HostilityTarget = null,
    bool HostilityStay = false,
    Guid? TradeInBond = null,
    Nation? SwissBankNation = null);

/// <summary>
/// The observation, built once for training and for play. Floats [0, <see cref="LegacySize"/>) are the
/// encoding every model up to RL-5 learned on and must never change (.agents/AGENTS.md rule #17;
/// guarded by StateVectorPrefixTests against a frozen copy). Everything after is appended.
/// </summary>
public static class RLStateEncoder
{
    public const int LegacySize = 3172;

    // Appended for RL-6 (section 3 of implementation_plan.md).
    private const int BattleBlockSize = 1 + 6 + 6 + 62;
    private const int DecisionKindCount = 11;
    private const int SubjectBlockSize = 62 + 1 + 54 + 6;
    private const int UnmovedBlockSize = 62;
    private const int SeatBlockSize = 6 + 1;
    public const int Size = LegacySize + BattleBlockSize + DecisionKindCount + SubjectBlockSize + UnmovedBlockSize + SeatBlockSize;

    private const int MaxPlayers = 6;
    private const int OpponentSlots = 5;

    public static readonly Nation[] Nations = { Nation.Russia, Nation.China, Nation.India, Nation.Brazil, Nation.USA, Nation.Europe };
    public static readonly int[] BondCosts = { 2, 4, 6, 9, 12, 16, 20, 25, 30 };

    // Each nation's home provinces in Id order: the order of every per-home-province block, and of the
    // Import and Factory action layouts.
    private static readonly Dictionary<Nation, List<Territory>> HomeById = Nations.ToDictionary(
        n => n,
        n => TerritoryData.AllTerritories.Where(x => x.Nation == n).OrderBy(x => x.Id).ToList());

    private static readonly Dictionary<string, int> ManeuverIndex = RLBotStrategy.AllManeuverTerritories
        .Select((id, index) => (id, index))
        .ToDictionary(x => x.id, x => x.index);

    private static readonly List<Unit> NoUnits = new();

    public static float[] Encode(Game game, Player rlPlayer, RLDecisionContext context)
    {
        float[] state = new float[Size];
        if (rlPlayer == null) return state;

        // Lookups built once instead of rescanning every unit for every region.
        var unitsAt = new Dictionary<string, List<Unit>>();
        foreach (var unit in game.Units)
        {
            if (!unitsAt.TryGetValue(unit.TerritoryId, out var list)) unitsAt[unit.TerritoryId] = list = new List<Unit>();
            list.Add(unit);
        }
        List<Unit> UnitsAt(string territoryId) => unitsAt.TryGetValue(territoryId, out var l) ? l : NoUnits;

        var territoryStates = new Dictionary<string, TerritoryState>();
        foreach (var ts in game.TerritoryStates) territoryStates.TryAdd(ts.TerritoryId, ts);
        TerritoryState? StateOf(string territoryId) => territoryStates.TryGetValue(territoryId, out var ts) ? ts : null;

        var bonds = new Dictionary<(Nation, int), Bond>();
        foreach (var bond in game.Bonds) bonds.TryAdd((bond.Nation, bond.Cost), bond);

        var allPlayers = game.Players.Select(p => new
        {
            Player = p,
            Score = game.CalculateScore(p.Id)
        })
        .OrderByDescending(x => x.Player.Id == rlPlayer.Id ? 1 : 0)
        .ThenBy(x => x.Player.Id)
        .ToList();
        var sortedOpponents = allPlayers.Where(x => x.Player.Id != rlPlayer.Id).ToList();

        int i = 0;
        foreach (var nation in Nations)
        {
            var ns = game.NationStates.FirstOrDefault(n => n.Nation == nation);
            if (ns != null)
            {
                state[i++] = ns.Power / 25.0f;
                state[i++] = ns.Treasury / 30.0f;
                state[i++] = ns.RondelPosition.HasValue ? ns.RondelPosition.Value / (float)(RondelData.SlotCount - 1) : -1.0f;

                foreach (var cost in BondCosts)
                {
                    bonds.TryGetValue((nation, cost), out var bond);
                    state[i++] = (bond == null || !bond.HolderId.HasValue) ? 1.0f : 0.0f; // Unowned
                    state[i++] = (bond != null && bond.HolderId == rlPlayer.Id) ? 1.0f : 0.0f; // Me
                    for (int oppIdx = 0; oppIdx < OpponentSlots; oppIdx++)
                    {
                        if (oppIdx < sortedOpponents.Count)
                        {
                            var oppId = sortedOpponents[oppIdx].Player.Id;
                            state[i++] = (bond != null && bond.HolderId == oppId) ? 1.0f : 0.0f;
                        }
                        else
                        {
                            state[i++] = 0.0f;
                        }
                    }
                }

                var homeTerritories = HomeById[nation];
                for (int tIdx = 0; tIdx < 4; tIdx++)
                {
                    if (tIdx < homeTerritories.Count)
                    {
                        var tData = homeTerritories[tIdx];
                        var ts = StateOf(tData.Id);
                        bool hasFactory = ts != null && ts.HasFactory;
                        bool isOccupied = UnitsAt(tData.Id).Any(u => u.Nation != nation && u.IsHostile);

                        state[i++] = (tData.CityType == CityType.Brown) ? 1.0f : 0.0f;
                        state[i++] = hasFactory ? 1.0f : 0.0f;
                        state[i++] = isOccupied ? 1.0f : 0.0f;
                        state[i++] = (ns.ControllerId == rlPlayer.Id) ? 1.0f : 0.0f;
                    }
                    else
                    {
                        for (int j = 0; j < 4; j++) state[i++] = 0;
                    }
                }

                int armies = 0, fleets = 0;
                foreach (var u in game.Units)
                {
                    if (u.Nation != nation) continue;
                    if (u.UnitType == UnitType.Army) armies++;
                    else if (u.UnitType == UnitType.Fleet) fleets++;
                }
                state[i++] = game.TerritoryStates.Count(t => t.Controller == nation) / 15.0f;
                state[i++] = armies / 10.0f;
                state[i++] = fleets / 10.0f;

                // Action-validity flags. Unlike the rondel preview below, "blocked" here counts any
                // hostile unit, army or not - kept exactly as the trained models saw it.
                bool noMoney = ns.Treasury < 5;
                bool allBuiltOrBlocked = homeTerritories.All(city =>
                {
                    var ts = StateOf(city.Id);
                    if (ts != null && ts.HasFactory) return true;
                    return UnitsAt(city.Id).Any(u => u.Nation != ns.Nation && u.IsHostile);
                });
                state[i++] = (!noMoney && !allBuiltOrBlocked) ? 1.0f : 0.0f; // Can build factory
                state[i++] = (armies + fleets > 0) ? 1.0f : 0.0f; // Has units for maneuver
                state[i++] = (ns.Treasury >= 1) ? 1.0f : 0.0f;
                state[i++] = (ns.Treasury >= 3) ? 1.0f : 0.0f;
            }
            else
            {
                state[i++] = 0;
                state[i++] = 0;
                state[i++] = -1.0f;
                for (int j = 0; j < 63; j++) state[i++] = 0;
                for (int j = 0; j < 16; j++) state[i++] = 0;
                state[i++] = 0;
                state[i++] = 0;
                state[i++] = 0;
                for (int j = 0; j < 4; j++) state[i++] = 0;
            }
        }

        foreach (var nation in Nations)
        {
            state[i++] = game.CurrentTurnNation == nation ? 1.0f : 0.0f;
        }

        state[i++] = rlPlayer.Cash / 50.0f;
        state[i++] = game.IsInvestorTurn ? 1.0f : 0.0f;

        // Scoreboard: 6 rows x 10 floats.
        for (int pIdx = 0; pIdx < MaxPlayers; pIdx++)
        {
            if (pIdx < allPlayers.Count)
            {
                var pData = allPlayers[pIdx];
                state[i++] = pData.Player.Id == rlPlayer.Id ? 1.0f : 0.0f;
                state[i++] = pData.Score / 100.0f;
                state[i++] = pData.Player.Cash / 50.0f;
                foreach (var nation in Nations)
                {
                    var ns = game.NationStates.FirstOrDefault(n => n.Nation == nation);
                    state[i++] = (ns != null && ns.ControllerId == pData.Player.Id) ? 1.0f : 0.0f;
                }
                state[i++] = pData.Player.Id == game.InvestorCardHolderId ? 1.0f : 0.0f;
            }
            else
            {
                for (int j = 0; j < 10; j++) state[i++] = 0f;
            }
        }

        // Pending battle (13 floats), as every model up to RL-5 learned it. It compares against
        // default(Nation), which is Russia, so a Russian defender reads as no battle; the corrected block
        // is appended further down and this one stays as the trained models know it.
        var legacyDefender = game.PendingBattleDefenders.FirstOrDefault(def =>
            game.NationStates.Any(ns => ns.Nation == def && ns.ControllerId == rlPlayer.Id));
        if (legacyDefender != default)
        {
            state[i++] = 1.0f;
            foreach (var nation in Nations) state[i++] = game.PendingBattleAggressorNation == nation ? 1.0f : 0.0f;
            foreach (var nation in Nations) state[i++] = legacyDefender == nation ? 1.0f : 0.0f;
        }
        else
        {
            for (int j = 0; j < 13; j++) state[i++] = 0f;
        }

        // Wasted-move preview for rondel actions 0-5 (6 floats). The same definition the training reward
        // judges the move by.
        var actingNs = game.NationStates.FirstOrDefault(n => n.Nation == game.CurrentTurnNation);
        bool isOwnRondelTurn = !game.IsInvestorTurn && !game.PendingBattleDefenders.Any() && actingNs != null && actingNs.ControllerId == rlPlayer.Id;
        for (int act = 0; act < 6; act++)
        {
            if (!isOwnRondelTurn)
            {
                state[i++] = 0f;
                continue;
            }
            int targetSlot = (actingNs!.RondelPosition.GetValueOrDefault() + act + 1) % RondelData.SlotCount;
            state[i++] = IsWastedRondelSpace(game, actingNs, targetSlot) ? 1.0f : 0.0f;
        }

        // Taxation outcome preview (3 floats).
        if (actingNs != null)
        {
            var taxPreview = Helpers.TaxationHelper.PreviewTaxation(game, actingNs);
            state[i++] = taxPreview.ExpectedBonus / 5.0f;
            state[i++] = taxPreview.ExpectedTreasuryGain / 23.0f;
            state[i++] = taxPreview.ExpectedPowerGain / 5.0f;
        }
        else
        {
            i += 3;
        }

        // Map (2474 floats).
        foreach (var tId in RLBotStrategy.HomeProvinceIds)
        {
            var here = UnitsAt(tId);
            foreach (var n in Nations)
            {
                int armyCount = 0;
                bool hasHostile = false;
                foreach (var u in here)
                {
                    if (u.Nation != n || u.UnitType != UnitType.Army) continue;
                    armyCount++;
                    if (u.IsHostile) hasHostile = true;
                }
                EncodeUnitCount(armyCount, state, ref i);
                state[i++] = hasHostile ? 1.0f : 0.0f;
            }
            foreach (var n in Nations) EncodeUnitCount(Count(here, n, UnitType.Fleet), state, ref i);
        }
        foreach (var tId in RLBotStrategy.NeutralLandIds)
        {
            var here = UnitsAt(tId);
            foreach (var n in Nations) EncodeUnitCount(Count(here, n, UnitType.Army), state, ref i);
            EncodeFlagControl(StateOf(tId)?.Controller, state, ref i);
        }
        foreach (var tId in RLBotStrategy.SeaZoneIds)
        {
            var here = UnitsAt(tId);
            foreach (var n in Nations) EncodeUnitCount(Count(here, n, UnitType.Fleet), state, ref i);
            EncodeFlagControl(StateOf(tId)?.Controller, state, ref i);
        }

        // Maneuver context (66 floats): the unit being moved, or none, and the phase.
        OneHotTerritory(context.SelectedTerritory, state, ref i);
        state[i++] = context.SelectedTerritory == null ? 1.0f : 0.0f;
        state[i++] = game.CurrentManeuverPhase == ManeuverPhase.None ? 1.0f : 0.0f;
        state[i++] = game.CurrentManeuverPhase == ManeuverPhase.Fleets ? 1.0f : 0.0f;
        state[i++] = game.CurrentManeuverPhase == ManeuverPhase.Armies ? 1.0f : 0.0f;

        // Investor risk (8 floats): interest owed per nation, and the acting nation's Investor preview.
        foreach (var nation in Nations)
        {
            state[i++] = game.Bonds.Where(b => b.Nation == nation && b.HolderId != null).Sum(b => b.Interest) / 45.0f;
        }
        var actingController = actingNs?.ControllerId != null ? game.Players.FirstOrDefault(p => p.Id == actingNs.ControllerId) : null;
        if (actingNs != null && actingController != null)
        {
            var investorPreview = Helpers.InvestorHelper.PreviewInterestPayment(game, actingNs, actingController);
            state[i++] = investorPreview.NetControllerCashDelta / 45.0f;
            state[i++] = investorPreview.WillGetFullOwnInterest ? 1.0f : 0.0f;
        }
        else
        {
            i += 2;
        }

        if (i != LegacySize) throw new InvalidOperationException($"Legacy observation block is {i} floats, expected {LegacySize}.");

        // ===== Appended for RL-6. Older models get the prefix above and never see these. =====

        // 3.1 Pending battle, done right (75): flag, attacker, the defender being asked, where.
        Nation? defender = context.BattleDefender;
        if (defender == null)
        {
            foreach (var def in game.PendingBattleDefenders)
            {
                if (game.NationStates.Any(ns => ns.Nation == def && ns.ControllerId == rlPlayer.Id)) { defender = def; break; }
            }
        }
        if (defender.HasValue && game.PendingBattleDefenders.Contains(defender.Value))
        {
            state[i++] = 1.0f;
            foreach (var nation in Nations) state[i++] = game.PendingBattleAggressorNation == nation ? 1.0f : 0.0f;
            foreach (var nation in Nations) state[i++] = defender == nation ? 1.0f : 0.0f;
            OneHotTerritory(game.PendingBattleTerritoryId, state, ref i);
        }
        else
        {
            i += BattleBlockSize;
        }

        // 3.2 The kind of question (11).
        if (context.Kind != RLDecision.None) state[i + (int)context.Kind] = 1.0f;
        i += DecisionKindCount;

        // 3.3 The question's subject (123): posture destination (+ "staying"), bond being bought, Swiss Bank nation.
        OneHotTerritory(context.Kind == RLDecision.Hostility ? context.HostilityTarget : null, state, ref i);
        state[i++] = context.Kind == RLDecision.Hostility && context.HostilityStay ? 1.0f : 0.0f;
        var tradeInBond = context.TradeInBond.HasValue ? game.Bonds.FirstOrDefault(b => b.Id == context.TradeInBond.Value) : null;
        for (int nIdx = 0; nIdx < Nations.Length; nIdx++)
        {
            for (int cIdx = 0; cIdx < BondCosts.Length; cIdx++)
            {
                state[i++] = tradeInBond != null && tradeInBond.Nation == Nations[nIdx] && tradeInBond.Cost == BondCosts[cIdx] ? 1.0f : 0.0f;
            }
        }
        foreach (var nation in Nations) state[i++] = context.SwissBankNation == nation ? 1.0f : 0.0f;

        // 3.4 Where the acting nation still has units to move this phase (62).
        if (game.CurrentManeuverPhase != ManeuverPhase.None && actingNs != null && actingNs.ControllerId == rlPlayer.Id)
        {
            var phaseType = game.CurrentManeuverPhase == ManeuverPhase.Fleets ? UnitType.Fleet : UnitType.Army;
            foreach (var u in game.Units)
            {
                if (u.Nation != actingNs.Nation || u.UnitType != phaseType || u.HasMoved) continue;
                if (ManeuverIndex.TryGetValue(u.TerritoryId, out int idx)) state[i + idx] = 1.0f;
            }
        }
        i += UnmovedBlockSize;

        // 3.5 Seat order of each scoreboard row, clockwise from the agent, and the number of players (7).
        var playOrder = game.Players.GetOrderedPlayers().Select(p => p.Id).ToList();
        int mySeat = playOrder.IndexOf(rlPlayer.Id);
        for (int pIdx = 0; pIdx < MaxPlayers; pIdx++)
        {
            if (pIdx < allPlayers.Count && mySeat >= 0)
            {
                int seat = playOrder.IndexOf(allPlayers[pIdx].Player.Id);
                state[i] = seat < 0 ? 0f : ((seat - mySeat + playOrder.Count) % playOrder.Count) / (float)(MaxPlayers - 1);
            }
            i++;
        }
        state[i++] = game.Players.Count / (float)MaxPlayers;

        if (i != Size) throw new InvalidOperationException($"Observation is {i} floats, expected {Size}.");
        return state;
    }

    /// <summary>
    /// Whether landing on <paramref name="targetSlot"/> would waste the turn: the space's action cannot do
    /// anything for this nation from the position as it stands. The state vector's per-move preview and
    /// the training reward that judges the move use this one definition.
    /// </summary>
    public static bool IsWastedRondelSpace(Game game, NationState actingNs, int targetSlot, int moveCost = 0, bool allowFullShortfall = false)
    {
        if (targetSlot == RondelData.FactorySlot)
        {
            if (allowFullShortfall)
            {
                var ctrl = game.Players.FirstOrDefault(p => p.Id == actingNs.ControllerId);
                int cashAfterMove = Math.Max(0, (ctrl?.Cash ?? 0) - moveCost);
                if (!TreasuryFundingRules.CanAfford(actingNs.Treasury, cashAfterMove, GameConstants.FactoryCost)) return true;
            }
            else if (actingNs.Treasury < GameConstants.FactoryCost)
            {
                return true;
            }
            var homeCities = TerritoryData.AllTerritories.Where(t => t.Nation == actingNs.Nation && t.CityType != CityType.None);
            return homeCities.All(city =>
            {
                var ts = game.TerritoryStates.FirstOrDefault(t => t.TerritoryId == city.Id);
                if (ts != null && ts.HasFactory) return true;
                return game.Units.Any(u => u.TerritoryId == city.Id && u.UnitType == UnitType.Army && u.Nation != actingNs.Nation && u.IsHostile);
            });
        }
        if (targetSlot == RondelData.ImportSlot)
        {
            if (allowFullShortfall)
            {
                var ctrl = game.Players.FirstOrDefault(p => p.Id == actingNs.ControllerId);
                int cashAfterMove = Math.Max(0, (ctrl?.Cash ?? 0) - moveCost);
                return !TreasuryFundingRules.CanAfford(actingNs.Treasury, cashAfterMove, GameConstants.ImportUnitCost);
            }
            return actingNs.Treasury < GameConstants.ImportUnitCost;
        }
        if (RondelData.IsManeuverSlot(targetSlot))
        {
            return !game.Units.Any(u => u.Nation == actingNs.Nation);
        }
        if (RondelData.IsProductionSlot(targetSlot))
        {
            // No unblockaded home factory can produce: every eligible factory's unit type is at its cap.
            var homeCities = TerritoryData.AllTerritories.Where(t => t.Nation == actingNs.Nation);
            int currentArmies = game.Units.Count(u => u.Nation == actingNs.Nation && u.UnitType == UnitType.Army);
            int currentFleets = game.Units.Count(u => u.Nation == actingNs.Nation && u.UnitType == UnitType.Fleet);
            int maxArmies = NationData.GetMaxArmies(actingNs.Nation);
            int maxFleets = NationData.GetMaxFleets(actingNs.Nation);
            bool canProduceAnything = homeCities.Any(city =>
            {
                var ts = game.TerritoryStates.FirstOrDefault(t => t.TerritoryId == city.Id);
                if (ts == null || !ts.HasFactory) return false;
                bool isBlockaded = game.Units.Any(u => u.TerritoryId == city.Id && u.Nation != actingNs.Nation && u.UnitType == UnitType.Army && u.IsHostile);
                if (isBlockaded) return false;
                return city.CityType == CityType.LightBlue ? currentFleets < maxFleets : currentArmies < maxArmies;
            });
            return !canProduceAnything;
        }
        if (targetSlot == RondelData.InvestorSlot)
        {
            // The controller nets nothing, or pays from their own pocket (InvestorHelper's preview).
            var moveController = game.Players.FirstOrDefault(p => p.Id == actingNs.ControllerId);
            if (moveController == null) return false;
            return Helpers.InvestorHelper.PreviewInterestPayment(game, actingNs, moveController).NetControllerCashDelta <= 0;
        }
        if (targetSlot == RondelData.TaxationSlot)
        {
            // No power gain and no treasury gain - the same ExpectedTreasuryGain the reward reads, which
            // accounts for soldiers' pay capped at what the treasury can pay.
            var taxMovePreview = Helpers.TaxationHelper.PreviewTaxation(game, actingNs);
            return taxMovePreview.ExpectedPowerGain == 0 && taxMovePreview.ExpectedTreasuryGain <= 0;
        }
        return false;
    }

    private static int Count(List<Unit> units, Nation nation, UnitType type)
    {
        int count = 0;
        foreach (var u in units) if (u.Nation == nation && u.UnitType == type) count++;
        return count;
    }

    private static void OneHotTerritory(string? territoryId, float[] state, ref int i)
    {
        if (territoryId != null && ManeuverIndex.TryGetValue(territoryId, out int idx)) state[i + idx] = 1.0f;
        i += RLBotStrategy.AllManeuverTerritories.Length;
    }

    private static void EncodeUnitCount(int count, float[] state, ref int i)
    {
        // 4-float thermometer: [1,0,0,0]=1, [0,1,0,0]=2, [0,0,1,0]=3, [0,0,0,1]=4+
        state[i++] = count == 1 ? 1f : 0f;
        state[i++] = count == 2 ? 1f : 0f;
        state[i++] = count == 3 ? 1f : 0f;
        state[i++] = count >= 4 ? 1f : 0f;
    }

    private static void EncodeFlagControl(Nation? controller, float[] state, ref int i)
    {
        // 7-float one-hot: 6 nations + uncontrolled
        foreach (var n in Nations) state[i++] = (controller.HasValue && controller.Value == n) ? 1f : 0f;
        state[i++] = !controller.HasValue ? 1f : 0f;
    }
}
