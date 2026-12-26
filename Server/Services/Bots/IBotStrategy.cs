using Imperial2030.Shared.Models;
using Imperial2030.Server.Models;
using Imperial2030.Shared.Constants;

namespace Imperial2030.Server.Services.Bots;

public class PendingBattle
{
    public string TerritoryId { get; set; } = "";
    public Imperial2030.Shared.Models.Nation AggressorNation { get; set; }
    public List<Imperial2030.Shared.Models.Nation> DefenderNations { get; set; } = new();

    /// <summary>
    /// The defender this question is put to. Several nations can be offered the same battle, and they
    /// answer one at a time; null means the first still waiting.
    /// </summary>
    public Imperial2030.Shared.Models.Nation? RespondingNation { get; set; }
}

public interface IBotStrategy
{
    string Name { get; }
    
    // Core decision weighting
    double ScoreRondelSlot(int slot, Game game, NationState ns, Player controller, int factories, int units);

    double GetRondelSelectionWeight(double candidateScore, double highestCandidateScore);

    /// <summary>Score subtracted per 1M of personal cash spent on a 4–6 space rondel move.</summary>
    double RondelMoveCostPenalty { get; }
    
    // Specific actions
    Bond? ChooseBondToBuy(Game game, Player actor, List<Nation> controlledNations, List<Bond> availableBonds);
    
    string? ChooseCityForFactory(Game game, Nation nation, List<Territory> validCities);
    
    /// <summary>A whole import planned at once from the current board; the heuristics' planner. Tests and the E2E driver use it directly.</summary>
    List<(UnitType Type, string TerritoryId)> ChooseImports(Game game, NationState ns, int maxImport, List<Territory> homeTerritories);

    /// <summary>
    /// The next unit to import - decided on the board as it is now, with the units already placed this
    /// turn on it and paid for - or null to stop. This is how the bot imports: place, then ask again, up
    /// to <paramref name="remaining"/> more times; the same sequence of questions the RL policy is
    /// trained on.
    /// </summary>
    (UnitType Type, string TerritoryId)? ChooseNextImport(Game game, NationState ns, int remaining, List<Territory> homeTerritories);
    
    double ScoreManeuverDestination(Game game, Unit unit, string destinationId, Player controller);

    /// <summary>
    /// Whether the bot ends the current maneuver phase now, before <paramref name="nextUnit"/> and every
    /// unit after it have moved; they stay where they are. Asked before each unit of the phase.
    /// </summary>
    bool EndsManeuverPhaseEarly(Game game, Unit nextUnit, Player controller);
    
    bool RetreatFromBattle(Game game, PendingBattle battle);
    
    bool DetermineHostility(bool hasEnemy, bool isForeignHome);

    /// <summary>
    /// Whether <paramref name="unit"/> enters <paramref name="targetId"/> - or, when the target is where it
    /// already stands, stays there - hostile (standing upright) rather than friendly (p.10). Asked only
    /// where the rules leave the choice: foreign units present, or a foreign home province. The base
    /// answer is <see cref="DetermineHostility"/>.
    /// </summary>
    bool DecideHostility(Game game, Unit unit, string targetId, Player controller, bool hasEnemy, bool isForeignHome);

    /// <summary>
    /// A Swiss Bank's answer when <paramref name="nation"/> would pass over Investor: force it to stop
    /// there (p.12) or let it pass.
    /// </summary>
    bool ShouldForceSwissBankStop(Game game, Player responder, Nation nation);

    /// <summary>
    /// Which of <paramref name="candidates"/> - the actor's own lower bonds of the same nation, each one
    /// it can afford the difference for - to return when buying <paramref name="bond"/> (p.11: "increase
    /// one existing bond"), or null to pay in full. Null is only valid when the actor can pay in full.
    /// </summary>
    Bond? ChooseTradeIn(Game game, Player actor, Bond bond, List<Bond> candidates);

    /// <summary>
    /// Decides whether the bot should destroy an enemy factory when it has >= 3 armies on a foreign factory territory.
    /// </summary>
    bool ShouldDestroyFactory(Game game, Nation nation, string territoryId, Player controller);

    /// <summary>
    /// Whether the bot is willing to cover a Factory treasury shortfall from personal cash
    /// (Imperial-2030-Rules.pdf p.7 "Separate Funds").
    /// </summary>
    bool CanUsePersonalCashForFactory(Game game, NationState ns, Player controller);

    /// <summary>
    /// Whether the bot is willing to cover the next Import unit's 1M cost from personal cash when
    /// the nation's treasury is empty (Imperial-2030-Rules.pdf p.7 "Separate Funds").
    /// </summary>
    bool CanUsePersonalCashForNextImport(Game game, NationState ns, Player controller, int personalSpentSoFar);
}
