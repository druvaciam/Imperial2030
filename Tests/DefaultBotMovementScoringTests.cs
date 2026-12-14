using Imperial2030.Server.Models;
using Imperial2030.Server.Helpers;
using Imperial2030.Server.Services.Bots.Strategies;
using Imperial2030.Shared.Models;
using Xunit;

namespace Imperial2030.Tests;

public class DefaultBotMovementScoringTests
{
    [Theory]
    [InlineData(Nation.Brazil, "Manaus", "Colombia")]
    [InlineData(Nation.Europe, "Rome", "Turkey")]
    public void DefaultBotPrefersForwardStackOverLeavingArmyIdleAtHome(
        Nation nation,
        string homeTerritory,
        string stagingTerritory)
    {
        var controller = new Player();
        var game = NewGame(controller, nation);
        var mover = Army(nation, homeTerritory);
        game.Units.Add(mover);
        game.Units.Add(Army(nation, stagingTerritory));
        game.TerritoryStates.Add(new TerritoryState { TerritoryId = stagingTerritory, Controller = nation });

        var strategy = new DefaultBotStrategy();

        double stagingScore = strategy.ScoreManeuverDestination(game, mover, stagingTerritory, controller);
        double stayAtHomeScore = strategy.ScoreManeuverDestination(game, mover, homeTerritory, controller);

        Assert.True(stagingScore > stayAtHomeScore,
            $"Expected forward stack in {stagingTerritory} ({stagingScore}) to beat idling in {homeTerritory} ({stayAtHomeScore}).");
    }

    [Fact]
    public void DefaultBotPrefersClaimingOpenNeutralRegionOverRedundantNeutralStack()
    {
        var controller = new Player();
        var game = NewGame(controller, Nation.Brazil);
        var mover = Army(Nation.Brazil, "Manaus");
        game.Units.Add(mover);
        game.Units.Add(Army(Nation.Brazil, "Peru"));
        game.TerritoryStates.Add(new TerritoryState { TerritoryId = "Peru", Controller = Nation.Brazil });

        var strategy = new DefaultBotStrategy();

        double redundantPeruScore = strategy.ScoreManeuverDestination(game, mover, "Peru", controller);
        double openColombiaScore = strategy.ScoreManeuverDestination(game, mover, "Colombia", controller);

        Assert.True(openColombiaScore > redundantPeruScore,
            $"Expected open Colombia ({openColombiaScore}) to beat redundant Peru reinforcement ({redundantPeruScore}).");
    }

    [Fact]
    public void DefaultBotReinforcesNeutralRegionUntilDefendersMatchReachableEnemyThreat()
    {
        var controller = new Player();
        var opponent = new Player();
        var game = NewGame(controller, Nation.USA);
        game.NationStates.Add(new NationState { Nation = Nation.Russia, ControllerId = opponent.Id });

        var mover = Army(Nation.USA, "Chicago");
        game.Units.Add(mover);
        game.Units.Add(Army(Nation.USA, "Alaska"));
        game.Units.Add(Army(Nation.Russia, "Canada"));
        game.Units.Add(Army(Nation.Russia, "Canada"));
        game.TerritoryStates.Add(new TerritoryState { TerritoryId = "Alaska", Controller = Nation.USA });

        var friendlyNations = new HashSet<Nation> { Nation.USA };
        Assert.False(ManeuverDefenseHelper.IsRedundantStackMove(game, mover, "Alaska", friendlyNations));
    }

    [Fact]
    public void DefaultBotKeepsLastBerlinDefenderWhenRussianArmyCanReachIt()
    {
        var controller = new Player();
        var opponent = new Player();
        var game = NewGame(controller, Nation.Europe);
        game.Players.Add(opponent);
        game.NationStates.Add(new NationState { Nation = Nation.Russia, ControllerId = opponent.Id });

        var mover = Army(Nation.Europe, "Berlin");
        game.Units.Add(mover);
        game.Units.Add(Army(Nation.Russia, "Murmansk"));

        var strategy = new DefaultBotStrategy();

        double stayScore = strategy.ScoreManeuverDestination(game, mover, "Berlin", controller);
        double leaveForTurkeyScore = strategy.ScoreManeuverDestination(game, mover, "Turkey", controller);

        Assert.True(stayScore > leaveForTurkeyScore,
            $"Expected the last Berlin defender ({stayScore}) to outweigh staging in Turkey ({leaveForTurkeyScore}).");
    }

    [Fact]
    public void DefaultBotReleasesExcessBerlinDefenderAfterThreatIsMatched()
    {
        var controller = new Player();
        var opponent = new Player();
        var game = NewGame(controller, Nation.Europe);
        game.Players.Add(opponent);
        game.NationStates.Add(new NationState { Nation = Nation.Russia, ControllerId = opponent.Id });

        var mover = Army(Nation.Europe, "Berlin");
        game.Units.Add(mover);
        game.Units.Add(Army(Nation.Europe, "Berlin"));
        game.Units.Add(Army(Nation.Russia, "Murmansk"));

        var strategy = new DefaultBotStrategy();

        double stayScore = strategy.ScoreManeuverDestination(game, mover, "Berlin", controller);
        double leaveForTurkeyScore = strategy.ScoreManeuverDestination(game, mover, "Turkey", controller);

        Assert.True(leaveForTurkeyScore > stayScore,
            $"Expected an excess Berlin defender to be released toward Turkey ({leaveForTurkeyScore} vs {stayScore}).");
    }

    [Fact]
    public void DefaultBotReinforcesThreatenedHomeProvinceUntilThreatIsMatched()
    {
        var controller = new Player();
        var opponent = new Player();
        var game = NewGame(controller, Nation.Europe);
        game.Players.Add(opponent);
        game.NationStates.Add(new NationState { Nation = Nation.Russia, ControllerId = opponent.Id });

        var mover = Army(Nation.Europe, "Paris");
        game.Units.Add(mover);
        game.Units.Add(Army(Nation.Russia, "Murmansk"));

        var strategy = new DefaultBotStrategy();

        double reinforceBerlinScore = strategy.ScoreManeuverDestination(game, mover, "Berlin", controller);
        double stayInParisScore = strategy.ScoreManeuverDestination(game, mover, "Paris", controller);

        Assert.True(reinforceBerlinScore > stayInParisScore,
            $"Expected Berlin reinforcement ({reinforceBerlinScore}) to beat staying in Paris ({stayInParisScore}).");
    }

    [Fact]
    public void BotDoesNotPenalizeMovingThroughAlliedHomeProvince()
    {
        var controller = new Player();
        var game = NewGame(controller, Nation.Russia);
        game.NationStates.Add(new NationState { Nation = Nation.Europe, ControllerId = controller.Id });
        var mover = Army(Nation.Russia, "Ukraine");
        game.Units.Add(mover);

        var strategy = new FriendlyBotStrategy();
        double enterAlliedBerlin = strategy.ScoreManeuverDestination(game, mover, "Berlin", controller);

        Assert.True(enterAlliedBerlin >= 0,
            $"Transiting allied Europe's Berlin from Ukraine should not suffer the -50 own-home idle penalty (got {enterAlliedBerlin}).");
    }

    [Fact]
    public void BotDoesNotPenalizeSteppingIntoOwnHomeFromOutside()
    {
        var controller = new Player();
        var game = NewGame(controller, Nation.Russia);
        var mover = Army(Nation.Russia, "Mongolia");
        game.Units.Add(mover);
        game.TerritoryStates.Add(new TerritoryState { TerritoryId = "Mongolia", Controller = Nation.Russia });

        var strategy = new FriendlyBotStrategy();
        double stepHomeToNovosibirsk = strategy.ScoreManeuverDestination(game, mover, "Novosibirsk", controller);

        Assert.True(stepHomeToNovosibirsk >= 0,
            $"Stepping from Mongolia back into own home Novosibirsk for rail should not suffer -50 (got {stepHomeToNovosibirsk}).");
    }

    [Fact]
    public void BaseBotDoesNotPenalizeDefendingHomeProvinceInPotentialDanger()
    {
        var controller = new Player();
        var opponent = new Player();
        var game = NewGame(controller, Nation.Europe);
        game.Players.Add(opponent);
        game.NationStates.Add(new NationState { Nation = Nation.Russia, ControllerId = opponent.Id });

        var mover = Army(Nation.Europe, "Paris");
        game.Units.Add(mover);
        game.Units.Add(Army(Nation.Russia, "Murmansk")); // Can reach Berlin on next maneuver

        var strategy = new FriendlyBotStrategy();
        double reinforceBerlin = strategy.ScoreManeuverDestination(game, mover, "Berlin", controller);
        double stayInSafeParis = strategy.ScoreManeuverDestination(game, mover, "Paris", controller);

        Assert.True(reinforceBerlin >= 0,
            $"Reinforcing threatened Berlin should not suffer -50 (got {reinforceBerlin}).");
        Assert.True(reinforceBerlin > stayInSafeParis,
            $"Reinforcing threatened Berlin ({reinforceBerlin}) should beat idling in safe Paris ({stayInSafeParis}).");
    }

    [Fact]
    public void DefaultBotReleasesSurplusHomeArmiesEvenWhenLandThreatExceedsOne()
    {
        // Reproduces game 6b7a3925: 3 Russian armies in Moscow faced 3 separate adjacent threats
        // (Ukraine, Iran, Kazakhstan), pinning all 3 at home instead of attacking Ukraine.
        var controller = new Player();
        var europeOwner = new Player();
        var chinaOwner = new Player();
        var game = NewGame(controller, Nation.Russia);
        game.Players.Add(europeOwner);
        game.Players.Add(chinaOwner);
        game.NationStates.Add(new NationState { Nation = Nation.Europe, ControllerId = europeOwner.Id });
        game.NationStates.Add(new NationState { Nation = Nation.China, ControllerId = chinaOwner.Id });

        var mover = Army(Nation.Russia, "Moscow");
        game.Units.Add(mover);
        game.Units.Add(Army(Nation.Russia, "Moscow"));
        game.Units.Add(Army(Nation.Russia, "Moscow"));

        // 3 adjacent enemy armies -> LandThreat = 3 on Moscow
        game.Units.Add(Army(Nation.Europe, "Ukraine"));
        game.Units.Add(Army(Nation.Europe, "Iran"));
        game.Units.Add(Army(Nation.China, "Kazakhstan"));
        game.TerritoryStates.Add(new TerritoryState { TerritoryId = "Ukraine", Controller = Nation.Europe });

        var strategy = new DefaultBotStrategy();

        double stayScore = strategy.ScoreManeuverDestination(game, mover, "Moscow", controller);
        double attackUkraineScore = strategy.ScoreManeuverDestination(game, mover, "Ukraine", controller);

        Assert.True(attackUkraineScore > stayScore,
            $"Expected surplus Moscow army to attack enemy-held Ukraine ({attackUkraineScore}) instead of staying in Moscow ({stayScore}).");
    }

    [Fact]
    public void DefaultBotContestedNeutralScoresAbovePassiveWander()
    {
        var controller = new Player();
        var opponent = new Player();
        var game = NewGame(controller, Nation.Russia);
        game.Players.Add(opponent);
        game.NationStates.Add(new NationState { Nation = Nation.Europe, ControllerId = opponent.Id });

        var mover = Army(Nation.Russia, "Moscow");
        game.Units.Add(mover);
        game.Units.Add(Army(Nation.Russia, "Moscow"));
        game.Units.Add(Army(Nation.Europe, "Ukraine"));
        game.TerritoryStates.Add(new TerritoryState { TerritoryId = "Ukraine", Controller = Nation.Europe });
        game.TerritoryStates.Add(new TerritoryState { TerritoryId = "Kazakhstan", Controller = Nation.Russia });

        var strategy = new DefaultBotStrategy();

        double attackUkraineScore = strategy.ScoreManeuverDestination(game, mover, "Ukraine", controller);
        double wanderToOwnNeutralScore = strategy.ScoreManeuverDestination(game, mover, "Kazakhstan", controller);

        Assert.True(attackUkraineScore > wanderToOwnNeutralScore + 30,
            $"Expected attacking enemy-held Ukraine ({attackUkraineScore}) to strongly beat wandering to already-controlled Kazakhstan ({wanderToOwnNeutralScore}).");
    }

    [Fact]
    public void DefaultBotEnemyFactoryStrikeOutweighsPassiveHomeGarrison()
    {
        var controller = new Player();
        var opponent = new Player();
        var game = NewGame(controller, Nation.Russia);
        game.Players.Add(opponent);
        game.NationStates.Add(new NationState { Nation = Nation.Europe, ControllerId = opponent.Id });

        var mover = Army(Nation.Russia, "Murmansk");
        game.Units.Add(mover);
        game.Units.Add(Army(Nation.Europe, "Ukraine")); // Threatens Murmansk (LandThreat = 1)
        game.TerritoryStates.Add(new TerritoryState { TerritoryId = "Berlin", HasFactory = true });

        var strategy = new DefaultBotStrategy();

        // Enemy factory bonus has a 50% roll per call; across 40 samples it must beat passive home garrison.
        bool beatStay = Enumerable.Range(0, 40).Any(_ =>
            strategy.ScoreManeuverDestination(game, mover, "Berlin", controller) >
            strategy.ScoreManeuverDestination(game, mover, "Murmansk", controller));

        Assert.True(beatStay,
            "Expected hitting an undefended enemy factory (Berlin) to be able to outweigh passive home garrison in Murmansk.");
    }

    private static Game NewGame(Player controller, Nation controlledNation) => new()
    {
        Status = GameStatus.InProgress,
        Players = new List<Player> { controller },
        NationStates = new List<NationState>
        {
            new() { Nation = controlledNation, ControllerId = controller.Id }
        },
        TerritoryStates = new List<TerritoryState>(),
        Units = new List<Unit>(),
        Actions = new List<GameAction>()
    };

    private static Unit Army(Nation nation, string territoryId) => new()
    {
        Nation = nation,
        UnitType = UnitType.Army,
        TerritoryId = territoryId
    };
}
