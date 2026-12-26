using Imperial2030.Server.Models;
using Imperial2030.Server.Helpers;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;

namespace Imperial2030.Server.Services.Bots.Strategies;

public abstract class BotStrategyBase : IBotStrategy
{
    private const int RedundantNeutralStackScorePenalty = 20;
    private const int StrandedNeutralStayPenalty = 75;
    private const int StrandedExitToObjectiveStagingBonus = 20;
    private const int UncontrolledOpenNeutralBonus = 100;
    private const int ContestedNeutralBonus = 75;
    protected const int MaxPassiveHomeGarrisonPerProvince = 1;
    protected const int OwnHomeIdlePenalty = 50;
    private const double DefaultBaseRondelMoveCostPenalty = 2.0;

    public abstract string Name { get; }

    public abstract double ScoreRondelSlot(int slot, Game game, NationState ns, Player controller, int factories, int units);

    public virtual double GetRondelSelectionWeight(double candidateScore, double highestCandidateScore) =>
        candidateScore;

    protected virtual bool ShouldApplyBaseEnemyFactoryBonus => true;

    public virtual double RondelMoveCostPenalty => DefaultBaseRondelMoveCostPenalty;

    public virtual Bond? ChooseBondToBuy(Game game, Player actor, List<Nation> controlledNations, List<Bond> availableBonds)
    {
        var affordableBonds = availableBonds.Where(b => b.Cost <= actor.Cash).ToList();

        // 1. Try to strengthen control of own nations first
        var ownBond = affordableBonds.FirstOrDefault(b => controlledNations.Contains(b.Nation));
        if (ownBond != null) return ownBond;

        // 2. Buy bonds in the strongest nations first, then by highest yield (cost)
        return affordableBonds
            .OrderByDescending(b => game.NationStates.First(n => n.Nation == b.Nation).Power)
            .ThenByDescending(b => b.Cost)
            .FirstOrDefault();
    }

    public virtual string? ChooseCityForFactory(Game game, Nation nation, List<Territory> validCities)
    {
        if (validCities.Count == 0) return null;
        var rng = new Random();
        return validCities[rng.Next(validCities.Count)].Id;
    }

    private const double PreferArmyProbability = 0.80;

    /// <summary>
    /// The heuristics plan from the current board each time they are asked; the first unit of that plan
    /// is the next one. Placed units are on the board by then, so the plan moves on by itself.
    /// </summary>
    public virtual (UnitType Type, string TerritoryId)? ChooseNextImport(Game game, NationState ns, int remaining, List<Territory> homeTerritories)
    {
        var plan = ChooseImports(game, ns, remaining, homeTerritories);
        return plan.Count > 0 ? plan[0] : null;
    }

    public virtual List<(UnitType Type, string TerritoryId)> ChooseImports(Game game, NationState ns, int maxImport, List<Territory> homeTerritories)
    {
        var result = new List<(UnitType Type, string TerritoryId)>();
        var nation = ns.Nation;
        int imported = 0;
        int currentArmies = game.Units.Count(u => u.Nation == nation && u.UnitType == UnitType.Army);
        int currentFleets = game.Units.Count(u => u.Nation == nation && u.UnitType == UnitType.Fleet);

        // Fewest own units first: asked one unit at a time (ChooseNextImport), this spreads the units
        // over the home cities the way one call for all of them does.
        var validTerritories = homeTerritories.Where(t =>
            !game.Units.Any(u => u.TerritoryId == t.Id && u.Nation != nation && u.UnitType == UnitType.Army && u.IsHostile)
        ).OrderBy(t => game.Units.Count(u => u.TerritoryId == t.Id && u.Nation == nation)).ToList();

        if (validTerritories.Count == 0) return result;

        var allHomeTerritories = TerritoryData.AllTerritories.Where(t => t.Nation == nation).ToList();

        bool hasOccupiedTerritory = game.Units.Any(u =>
            u.Nation != nation && u.UnitType == UnitType.Army && u.IsHostile && allHomeTerritories.Any(ht => string.Equals(ht.Id, u.TerritoryId, StringComparison.OrdinalIgnoreCase)));

        int availableArmyFactories = allHomeTerritories.Count(ht =>
            ht.CityType == CityType.Brown &&
            game.TerritoryStates.Any(ts => string.Equals(ts.TerritoryId, ht.Id, StringComparison.OrdinalIgnoreCase) && ts.HasFactory) &&
            !game.Units.Any(u => string.Equals(u.TerritoryId, ht.Id, StringComparison.OrdinalIgnoreCase) && u.Nation != nation && u.UnitType == UnitType.Army && u.IsHostile));

        int availableFleetFactories = allHomeTerritories.Count(ht =>
            ht.CityType == CityType.LightBlue &&
            game.TerritoryStates.Any(ts => string.Equals(ts.TerritoryId, ht.Id, StringComparison.OrdinalIgnoreCase) && ts.HasFactory) &&
            !game.Units.Any(u => string.Equals(u.TerritoryId, ht.Id, StringComparison.OrdinalIgnoreCase) && u.Nation != nation && u.UnitType == UnitType.Army && u.IsHostile));

        bool preferArmy = hasOccupiedTerritory || availableArmyFactories < availableFleetFactories;
        var rng = new Random();

        while (imported < maxImport)
        {
            bool built = false;
            foreach (var t in validTerritories)
            {
                if (imported >= maxImport) break;

                bool canBuildArmy = currentArmies < NationData.GetMaxArmies(nation);
                bool canBuildFleet = currentFleets < NationData.GetMaxFleets(nation) && t.CityType == CityType.LightBlue;

                if (!canBuildArmy && !canBuildFleet) continue;

                UnitType typeToBuild;
                if (!canBuildFleet)
                {
                    typeToBuild = UnitType.Army;
                }
                else if (!canBuildArmy)
                {
                    typeToBuild = UnitType.Fleet;
                }
                else
                {
                    if (preferArmy)
                    {
                        typeToBuild = rng.NextDouble() < PreferArmyProbability ? UnitType.Army : UnitType.Fleet;
                    }
                    else
                    {
                        if (currentArmies < currentFleets)
                            typeToBuild = UnitType.Army;
                        else if (currentFleets < currentArmies)
                            typeToBuild = UnitType.Fleet;
                        else
                            typeToBuild = rng.Next(2) == 0 ? UnitType.Army : UnitType.Fleet;
                    }
                }

                result.Add((typeToBuild, t.Id));
                if (typeToBuild == UnitType.Army) currentArmies++;
                if (typeToBuild == UnitType.Fleet) currentFleets++;
                imported++;
                built = true;
            }

            if (!built) break;
        }

        return result;
    }
    /// <summary>The heuristic strategies move every unit; the RL policy may end a phase early.</summary>
    public virtual bool EndsManeuverPhaseEarly(Game game, Unit nextUnit, Player controller) => false;

    public virtual double ScoreManeuverDestination(Game game, Unit unit, string destinationId, Player controller)
    {
        var nation = unit.Nation;
        var friendlyNations = game.NationStates
            .Where(ns => ns.ControllerId == controller.Id)
            .Select(ns => ns.Nation)
            .ToHashSet();

        int score = Random.Shared.Next(0, 10);
        bool hasEnemy = game.Units.Any(u => u.TerritoryId == destinationId && !friendlyNations.Contains(u.Nation));
        var ts = game.TerritoryStates.FirstOrDefault(t => t.TerritoryId == destinationId);
        var def = TerritoryData.AllTerritories.FirstOrDefault(t => t.Id == destinationId);
        bool isMyHome = def != null && def.Nation == nation;

        if (hasEnemy)
        {
            if (isMyHome)
            {
                score += 200; // High priority to free own home territory
                if (ts != null && ts.HasFactory)
                {
                    score += 300; // Even higher priority to free factories
                }
            }
            else
            {
                score += 10; // Normal enemy
            }
        }

        bool isEnemyFactory = ts != null && ts.HasFactory &&
            (
                (def != null && def.Nation.HasValue && !friendlyNations.Contains(def.Nation.Value)) ||
                (ts.Controller.HasValue && !friendlyNations.Contains(ts.Controller.Value))
            );

        if (isEnemyFactory && ShouldApplyBaseEnemyFactoryBonus)
        {
            var targetNation = def?.Nation ?? ts?.Controller;
            if (targetNation.HasValue)
            {
                int investment = game.Bonds.Where(b => b.HolderId == controller.Id && b.Nation == targetNation.Value).Sum(b => b.Cost);
                if (investment <= 2 && Random.Shared.Next(0, 10) < 5) // 50% chance to block if investment is low
                {
                    score += 150;
                }
            }
        }

        var currentDef = TerritoryData.AllTerritories.FirstOrDefault(t => t.Id == unit.TerritoryId);
        bool strandedInDeadEnd = ManeuverDefenseHelper.IsStrandedInSafeNeutralDeadEnd(game, unit, friendlyNations);

        if (destinationId == unit.TerritoryId)
        {
            score += 15; // Small bias to stay put to avoid useless wander
            if (strandedInDeadEnd)
            {
                // Avoid parking excess armies in safe dead-end neutrals (e.g. Argentina) that reach
                // no objectives; prefer stepping toward an objective-reaching neighbor or back home to rail.
                score -= StrandedNeutralStayPenalty;
            }

            // Strongly prefer maintaining a blockade on enemy home territory,
            // but keep it slightly below the +100 bonus for acquiring a tax flag
            if (unit.IsHostile)
            {
                if (currentDef != null && currentDef.Nation.HasValue && !friendlyNations.Contains(currentDef.Nation.Value))
                {
                    score += 80;
                }
            }
        }

        bool isHomeProvince = def != null && def.Nation.HasValue;
        bool uncontrolled = !isHomeProvince && (ts == null || ts.Controller == null || !friendlyNations.Contains(ts.Controller.Value));
        if (uncontrolled)
        {
            score += hasEnemy ? ContestedNeutralBonus : UncontrolledOpenNeutralBonus;
        }

        bool notFriendlyHome = def?.Nation == null || !friendlyNations.Contains(def.Nation.Value);
        if (notFriendlyHome)
        {
            score += 10;
            if (strandedInDeadEnd && destinationId != unit.TerritoryId
                && ManeuverDefenseHelper.ReachesUsefulArmyObjective(game, destinationId, nation, friendlyNations))
            {
                score += StrandedExitToObjectiveStagingBonus;
            }
        }
        else if (ShouldPenalizeIdleOwnHome(game, unit, destinationId, controller, hasEnemy))
        {
            // Only penalize idling within own safe home provinces (armies at home can rail straight
            // out on the same turn). Never penalize stepping back into own home from outside, transiting
            // an allied nation's home province, or defending a home province under potential threat.
            score -= OwnHomeIdlePenalty;
        }

        // A neutral region only needs enough armies to match the enemy armies that can reach it. Prefer
        // an open or contested destination once it has that defence, but keep forward staging better than
        // leaving the army idle in a friendly home province when no stronger option exists.
        if (ManeuverDefenseHelper.IsRedundantStackMove(game, unit, destinationId, friendlyNations))
        {
            score -= RedundantNeutralStackScorePenalty;
        }

        return score;
    }

    protected static bool ShouldPenalizeIdleOwnHome(Game game, Unit unit, string destinationId, Player controller, bool hasEnemy)
    {
        if (hasEnemy) return false;
        var destDef = TerritoryData.AllTerritories.FirstOrDefault(t => t.Id == destinationId);
        var currentDef = TerritoryData.AllTerritories.FirstOrDefault(t => t.Id == unit.TerritoryId);
        if (destDef?.Nation != unit.Nation || currentDef?.Nation != unit.Nation) return false;
        return !IsOwnHomeInPotentialDanger(game, unit, destinationId, controller);
    }

    private static bool IsOwnHomeInPotentialDanger(Game game, Unit unit, string destinationId, Player controller)
    {
        if (unit.UnitType != UnitType.Army) return false;

        var homeDefense = HomeDefenseHelper.Assess(game, unit.Nation, controller.Id)
            .FirstOrDefault(province => string.Equals(
                province.Territory.Id,
                destinationId,
                StringComparison.OrdinalIgnoreCase));
        if (homeDefense == null) return false;

        bool moverAlreadyDefendsDestination = string.Equals(
            unit.TerritoryId,
            destinationId,
            StringComparison.OrdinalIgnoreCase);
        int defendersAfterMove = homeDefense.FriendlyArmyDefenders + (moverAlreadyDefendsDestination ? 0 : 1);

        int targetLandGarrison = homeDefense.ThreateningArmyOccupiers > 0
            ? homeDefense.LandThreat
            : Math.Min(homeDefense.LandThreat, MaxPassiveHomeGarrisonPerProvince);

        return (targetLandGarrison > 0 && defendersAfterMove <= targetLandGarrison)
            || (homeDefense.AdjacentEnemyFleets > 0 && defendersAfterMove <= 1);
    }

    public abstract bool RetreatFromBattle(Game game, PendingBattle battle);

    public virtual bool DetermineHostility(bool hasEnemy, bool isForeignHome)
    {
        if (!hasEnemy && !isForeignHome) return false;
        return Random.Shared.Next(0, 100) < 80; // Default 80% hostile
    }

    public virtual bool DecideHostility(Game game, Unit unit, string targetId, Player controller, bool hasEnemy, bool isForeignHome)
        => DetermineHostility(hasEnemy, isForeignHome);

    /// <summary>Forces the stop when it holds a bond of the nation - the interest is its to collect.</summary>
    public virtual bool ShouldForceSwissBankStop(Game game, Player responder, Nation nation)
        => game.Bonds.Any(b => b.Nation == nation && b.HolderId == responder.Id);

    /// <summary>Pays in full when it can; otherwise returns the cheapest bond that makes the purchase affordable.</summary>
    public virtual Bond? ChooseTradeIn(Game game, Player actor, Bond bond, List<Bond> candidates)
        => actor.Cash >= bond.Cost ? null : candidates.OrderBy(b => b.Cost).FirstOrDefault();

    public virtual bool ShouldDestroyFactory(Game game, Nation nation, string territoryId, Player controller)
    {
        return Random.Shared.Next(0, 2) == 0; // 50/50 chance
    }

    // Shared helpers
    protected int EstimateProductionYield(Game game, Nation nation)
    {
        int produced = 0;
        int currentArmies = game.Units.Count(u => u.Nation == nation && u.UnitType == UnitType.Army);
        int currentFleets = game.Units.Count(u => u.Nation == nation && u.UnitType == UnitType.Fleet);

        foreach (var ts in game.TerritoryStates.Where(t => t.HasFactory))
        {
            var def = TerritoryData.AllTerritories.FirstOrDefault(t => t.Id == ts.TerritoryId);
            if (def?.Nation != nation) continue;
            bool blocked = game.Units.Any(u => u.TerritoryId == ts.TerritoryId && u.UnitType == UnitType.Army && u.Nation != nation && u.IsHostile);
            if (blocked) continue;

            var unitType = def.CityType == CityType.LightBlue ? UnitType.Fleet : UnitType.Army;
            if (unitType == UnitType.Army)
            {
                if (currentArmies >= NationData.GetMaxArmies(nation)) continue;
                currentArmies++;
            }
            else
            {
                if (currentFleets >= NationData.GetMaxFleets(nation)) continue;
                currentFleets++;
            }
            produced++;
        }
        return produced;
    }

    protected int EstimateTaxRevenue(Game game, Nation nation)
    {
        // Shares the rules with the real Taxation step rather than re-deriving them; this copy
        // also used to skip the 15-flag cap, so bots could over-estimate a nation's revenue.
        int unblockedFactories = Helpers.TaxationHelper.CountUnblockedFactories(game, nation);
        int flagCount = game.TerritoryStates.Count(ts => ts.Controller == nation);
        return TaxationRules.ComputeRevenue(unblockedFactories, flagCount);
    }

    protected bool HasExpandableTargets(Game game, Nation nation, Player controller)
    {
        var friendlyNations = game.NationStates
            .Where(ns => ns.ControllerId == controller.Id)
            .Select(ns => ns.Nation)
            .ToList();

        var myArmyTerritories = game.Units.Where(u => u.Nation == nation && u.UnitType == UnitType.Army).Select(u => u.TerritoryId).Distinct();
        foreach (var tid in myArmyTerritories)
        {
            if (MapConnectivity.Adjacency.TryGetValue(tid, out var neighbors))
            {
                if (neighbors.Any(n =>
                {
                    var ts = game.TerritoryStates.FirstOrDefault(t => t.TerritoryId == n);
                    var hasEnemy = game.Units.Any(u => u.TerritoryId == n && !friendlyNations.Contains(u.Nation));
                    var isUncontrolled = ts == null || ts.Controller == null || !friendlyNations.Contains(ts.Controller.Value);
                    return isUncontrolled || hasEnemy;
                }))
                {
                    return true;
                }
            }
        }

        var myFleetTerritories = game.Units.Where(u => u.Nation == nation && u.UnitType == UnitType.Fleet).Select(u => u.TerritoryId).Distinct();
        foreach (var tid in myFleetTerritories)
        {
            if (MapConnectivity.Adjacency.TryGetValue(tid, out var neighbors))
            {
                if (neighbors.Any(n =>
                {
                    var def = TerritoryData.AllTerritories.FirstOrDefault(t => t.Id == n);
                    return def != null && def.Type == TerritoryType.Sea && !game.Units.Any(u => u.TerritoryId == n && u.UnitType == UnitType.Fleet && friendlyNations.Contains(u.Nation));
                }))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // Conservative personal-cash shortfall heuristics (Imperial-2030-Rules.pdf p.7 "Separate Funds")
    // shared by built-in heuristic bots and legacy RL models (RL-5..RL-10) that were trained before
    // personal-cash funding was enabled. Newly trained RL-11+ models learn the full trade-off directly.
    public const int MaxHeuristicFactoryShortfall = 2;
    public const int FactoryShortfall1MEndgamePowerCap = 20;
    public const int FactoryShortfall2MEndgamePowerCap = 15;
    public const int MaxHeuristicImportShortfallUnderThreat = 2;
    public const int ImportShortfallEndgamePowerCap = 20;
    public const int FirstLearnedPersonalShortfallGeneration = 11;

    /// <summary>
    /// Whether a heuristic bot or legacy RL model should allow funding a Factory build (including a
    /// 1M-2M personal-cash shortfall when treasury is 3M-4M). Never authorizes 3M-5M personal cash
    /// shortfalls or late-game personal-cash factory builds that won't pay back before game end.
    /// </summary>
    public static bool CanFundFactoryWithPersonalShortfall(Game game, NationState ns, Player controller, int moveCost = 0)
    {
        if (ns.Treasury >= GameConstants.FactoryCost) return true;

        int shortfall = GameConstants.FactoryCost - ns.Treasury;
        if (shortfall > MaxHeuristicFactoryShortfall) return false;
        if (controller.Cash < moveCost + shortfall) return false;

        int maxPower = game.NationStates.Count > 0 ? game.NationStates.Max(n => n.Power) : 0;
        if (shortfall == 1) return maxPower < FactoryShortfall1MEndgamePowerCap;
        return maxPower < FactoryShortfall2MEndgamePowerCap && ns.Power < FactoryShortfall2MEndgamePowerCap;
    }

    /// <summary>
    /// Whether a heuristic bot or legacy RL model should allow funding an Import unit (including up to
    /// 2M personal cash when treasury is empty and a home province is occupied by a hostile foreign army).
    /// </summary>
    public static bool CanFundNextImportWithPersonalShortfall(
        Game game,
        NationState ns,
        Player controller,
        int personalSpentSoFar,
        int moveCost = 0)
    {
        if (ns.Treasury >= GameConstants.ImportUnitCost) return true;
        if (personalSpentSoFar >= MaxHeuristicImportShortfallUnderThreat) return false;
        if (controller.Cash < moveCost + GameConstants.ImportUnitCost) return false;

        int maxPower = game.NationStates.Count > 0 ? game.NationStates.Max(n => n.Power) : 0;
        if (maxPower >= ImportShortfallEndgamePowerCap) return false;

        bool hasHostileInHome = game.Units.Any(u =>
            u.Nation != ns.Nation
            && u.UnitType == UnitType.Army
            && u.IsHostile
            && TerritoryData.AllTerritories.Any(t => t.Id == u.TerritoryId && t.Nation == ns.Nation));
        return hasHostileInHome;
    }

    public virtual bool CanUsePersonalCashForFactory(Game game, NationState ns, Player controller)
        => CanFundFactoryWithPersonalShortfall(game, ns, controller);

    public virtual bool CanUsePersonalCashForNextImport(Game game, NationState ns, Player controller, int personalSpentSoFar)
        => CanFundNextImportWithPersonalShortfall(game, ns, controller, personalSpentSoFar);

    protected bool CanBuildFactory(Game game, Nation nation)
    {
        var homeCities = TerritoryData.AllTerritories.Where(t => t.Nation == nation && t.CityType != CityType.None);
        foreach (var city in homeCities)
        {
            var ts = game.TerritoryStates.FirstOrDefault(t => t.TerritoryId == city.Id);
            if (ts == null || !ts.HasFactory)
            {
                bool hasHostileForeignArmy = game.Units.Any(u => u.TerritoryId == city.Id && u.UnitType == UnitType.Army && u.Nation != nation && u.IsHostile);
                if (!hasHostileForeignArmy) return true;
            }
        }
        return false;
    }
}
