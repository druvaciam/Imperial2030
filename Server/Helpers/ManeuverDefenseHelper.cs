using Imperial2030.Server.Models;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;

namespace Imperial2030.Server.Helpers;

/// <summary>
/// Maneuver evaluation used by heuristic bots to avoid low-value neutral-region stacking.
/// </summary>
public static class ManeuverDefenseHelper
{
    /// <summary>
    /// True when moving <paramref name="unit"/> to <paramref name="targetTerritoryId"/> adds an army to
    /// a neutral region that friendly armies already defend strongly enough against every enemy army
    /// able to reach it on its next maneuver.
    /// </summary>
    public static bool IsRedundantStackMove(
        Game game,
        Unit unit,
        string targetTerritoryId,
        ISet<Nation>? friendlyNations = null)
    {
        if (unit.UnitType != UnitType.Army) return false;
        if (targetTerritoryId == unit.TerritoryId) return false;

        var target = TerritoryData.AllTerritories.FirstOrDefault(t => t.Id == targetTerritoryId);

        // Neutral land only: home provinces (anyone's) have their own reasons to be stacked.
        if (target == null || target.Nation.HasValue || target.Type != TerritoryType.Land) return false;

        bool IsFriendly(Nation nation) => friendlyNations?.Contains(nation) ?? nation == unit.Nation;

        var occupants = game.Units
            .Where(candidate => candidate.TerritoryId == targetTerritoryId && candidate.Id != unit.Id)
            .ToList();

        // Anything foreign there makes this reinforcement, not waste.
        if (occupants.Any(candidate => !IsFriendly(candidate.Nation))) return false;

        int defendersAlreadyThere = occupants.Count(candidate => candidate.UnitType == UnitType.Army);
        if (defendersAlreadyThere == 0) return false;

        return defendersAlreadyThere >= CountEnemyArmiesAbleToReach(
            game,
            targetTerritoryId,
            IsFriendly,
            unit.Id);
    }

    /// <summary>
    /// True when <paramref name="unit"/> is an army parked in a friendly-controlled neutral land region
    /// with no foreign units, no useful objective reachable on its next maneuver, and more friendly armies
    /// than the number of enemy armies able to reach that region. Such an army is stranded in a safe
    /// dead-end (e.g. Argentina once South America is flagged) and is better off redeploying toward an
    /// objective-reaching neighbor (e.g. Peru) or back into a home province for rail transport.
    /// </summary>
    public static bool IsStrandedInSafeNeutralDeadEnd(
        Game game,
        Unit unit,
        ISet<Nation> friendlyNations)
    {
        if (unit.UnitType != UnitType.Army) return false;

        var current = TerritoryData.AllTerritories.FirstOrDefault(t => t.Id == unit.TerritoryId);
        if (current == null || current.Nation.HasValue || current.Type != TerritoryType.Land) return false;

        var ts = game.TerritoryStates.FirstOrDefault(t => t.TerritoryId == unit.TerritoryId);
        if (ts?.Controller is not Nation controller || !friendlyNations.Contains(controller)) return false;

        var occupants = game.Units.Where(u => u.TerritoryId == unit.TerritoryId).ToList();
        if (occupants.Any(u => !friendlyNations.Contains(u.Nation))) return false;

        if (ReachesUsefulArmyObjective(game, unit.TerritoryId, unit.Nation, friendlyNations)) return false;

        int friendlyArmiesHere = occupants.Count(u => u.UnitType == UnitType.Army && friendlyNations.Contains(u.Nation));
        int enemyThreat = CountEnemyArmiesAbleToReach(game, unit.TerritoryId, friendlyNations, unit.Id);
        return friendlyArmiesHere > enemyThreat;
    }

    /// <summary>
    /// True when an army of <paramref name="nation"/> standing in <paramref name="territoryId"/> can
    /// reach at least one useful objective (uncontrolled neutral land, enemy-occupied territory, foreign
    /// home province, or hostily-occupied own home province) on its next maneuver.
    /// </summary>
    public static bool ReachesUsefulArmyObjective(
        Game game,
        string territoryId,
        Nation nation,
        ISet<Nation> friendlyNations)
    {
        return ManeuverHelper.GetAllReachableArmyDestinations(game, territoryId, nation)
            .Any(destination => IsUsefulArmyObjective(game, destination.TerritoryId, nation, friendlyNations));
    }

    /// <summary>
    /// Whether <paramref name="territoryId"/> is a useful land objective for <paramref name="nation"/>:
    /// a hostily-occupied own home province, a foreign home province, a territory with enemy units, or
    /// an unclaimed/enemy-flagged neutral land region.
    /// </summary>
    public static bool IsUsefulArmyObjective(
        Game game,
        string territoryId,
        Nation nation,
        ISet<Nation> friendlyNations)
    {
        var territory = TerritoryData.AllTerritories.FirstOrDefault(candidate => candidate.Id == territoryId);
        if (territory == null || territory.Type != TerritoryType.Land) return false;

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
    /// Counts enemy armies that could enter <paramref name="territoryId"/> on their next maneuver using
    /// the engine's normal adjacency, rail and convoy reachability.
    /// </summary>
    public static int CountEnemyArmiesAbleToReach(
        Game game,
        string territoryId,
        ISet<Nation> friendlyNations,
        Guid? excludeUnitId = null)
        => CountEnemyArmiesAbleToReach(game, territoryId, friendlyNations.Contains, excludeUnitId);

    private static int CountEnemyArmiesAbleToReach(
        Game game,
        string territoryId,
        Func<Nation, bool> isFriendly,
        Guid? excludeUnitId)
    {
        return game.Units.Count(candidate =>
            (!excludeUnitId.HasValue || candidate.Id != excludeUnitId.Value) &&
            candidate.UnitType == UnitType.Army &&
            !isFriendly(candidate.Nation) &&
            ManeuverHelper.GetAllReachableArmyDestinations(
                    game,
                    candidate.TerritoryId,
                    candidate.Nation)
                .Any(destination => destination.TerritoryId == territoryId));
    }
}
