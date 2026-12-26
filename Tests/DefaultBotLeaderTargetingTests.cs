using System;
using System.Collections.Generic;
using System.Linq;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services.Bots.Strategies;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Xunit;

namespace Imperial2030.Tests;

public class DefaultBotLeaderTargetingTests
{
    private static Game CreateGame(
        Player defaultPlayer,
        Player leaderPlayer,
        Player trailerPlayer,
        Nation defaultNation,
        Nation leaderNation,
        Nation trailerNation,
        int defaultPower = 8,
        int leaderPower = 20,
        int trailerPower = 2)
    {
        return new Game
        {
            Id = Guid.NewGuid(),
            Name = "Default leader targeting test",
            Status = GameStatus.InProgress,
            CurrentTurnNation = defaultNation,
            Players = new List<Player> { defaultPlayer, leaderPlayer, trailerPlayer },
            NationStates = Enum.GetValues<Nation>().Select(n => new NationState
            {
                Nation = n,
                ControllerId = n == defaultNation ? defaultPlayer.Id
                    : n == leaderNation ? leaderPlayer.Id
                    : n == trailerNation ? trailerPlayer.Id
                    : trailerPlayer.Id,
                Power = n == defaultNation ? defaultPower
                    : n == leaderNation ? leaderPower
                    : trailerPower,
                Treasury = 10,
                RondelPosition = RondelData.ManeuverSlot1
            }).ToList(),
            TerritoryStates = TerritoryData.AllTerritories.Select(t => new TerritoryState { TerritoryId = t.Id }).ToList(),
            Units = new List<Unit>(),
            Bonds = new List<Bond>(),
            Actions = new List<GameAction>()
        };
    }

    [Fact]
    public void TakingFlags_PrefersStealingFlagFromStrongestLeaderNationOverTrailerOrUnowned()
    {
        var defPlayer = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "Default", Cash = 5 };
        var leader = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "RL-9", Cash = 20 };
        var trailer = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "Default", Cash = 2 };

        var game = CreateGame(defPlayer, leader, trailer, Nation.China, Nation.India, Nation.Russia,
            defaultPower: 8, leaderPower: 21, trailerPower: 2);
        // Leader holds heavy India bonds (high VP)
        game.Bonds.Add(new Bond { Id = Guid.NewGuid(), Nation = Nation.India, Cost = 16, Interest = 6, HolderId = leader.Id });
        game.Bonds.Add(new Bond { Id = Guid.NewGuid(), Nation = Nation.India, Cost = 12, Interest = 5, HolderId = leader.Id });

        // Kazakhstan belongs to India (21 Power, VP leader); Mongolia belongs to Russia (2 Power, trailer)
        game.TerritoryStates.First(t => t.TerritoryId == "Kazakhstan").Controller = Nation.India;
        game.TerritoryStates.First(t => t.TerritoryId == "Mongolia").Controller = Nation.Russia;

        var mover = new Unit { Id = Guid.NewGuid(), Nation = Nation.China, UnitType = UnitType.Army, TerritoryId = "Urumqi" };
        game.Units.Add(mover);

        var strategy = new DefaultBotStrategy();
        double leaderFlagScore = strategy.ScoreManeuverDestination(game, mover, "Kazakhstan", defPlayer);
        double trailerFlagScore = strategy.ScoreManeuverDestination(game, mover, "Mongolia", defPlayer);

        Assert.True(leaderFlagScore > trailerFlagScore + 20,
            $"Expected stealing leader India's Kazakhstan ({leaderFlagScore}) to clearly beat trailer Russia's Mongolia ({trailerFlagScore}).");
    }

    [Fact]
    public void OccupyingFactories_StronglyPrefersLeadingRivalFactoryOverStalledOrOwnInvestedNation()
    {
        var defPlayer = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "Default", Cash = 5 };
        var leader = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "RL-9", Cash = 20 };
        var trailer = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "Default", Cash = 2 };

        var game = CreateGame(defPlayer, leader, trailer, Nation.China, Nation.India, Nation.Russia,
            defaultPower: 8, leaderPower: 22, trailerPower: 3);
        game.Bonds.Add(new Bond { Id = Guid.NewGuid(), Nation = Nation.India, Cost = 16, Interest = 6, HolderId = leader.Id });
        game.Bonds.Add(new Bond { Id = Guid.NewGuid(), Nation = Nation.India, Cost = 12, Interest = 5, HolderId = leader.Id });

        game.TerritoryStates.First(t => t.TerritoryId == "NewDelhi").HasFactory = true;
        game.TerritoryStates.First(t => t.TerritoryId == "Vladivostok").HasFactory = true;

        var mover = new Unit { Id = Guid.NewGuid(), Nation = Nation.China, UnitType = UnitType.Army, TerritoryId = "Urumqi" };
        game.Units.Add(mover);

        var strategy = new DefaultBotStrategy();
        // Run multiple samples to verify deterministic preference (not a 50/50 coin flip!)
        for (int i = 0; i < 10; i++)
        {
            double leaderFactoryScore = strategy.ScoreManeuverDestination(game, mover, "NewDelhi", defPlayer);
            double trailerFactoryScore = strategy.ScoreManeuverDestination(game, mover, "Vladivostok", defPlayer);
            Assert.True(leaderFactoryScore > trailerFactoryScore + 50,
                $"Expected occupying 22-Power India's NewDelhi ({leaderFactoryScore}) to decisively beat 3-Power Russia's Vladivostok ({trailerFactoryScore}).");
        }
    }

    [Fact]
    public void HostilityAndFactoryDestruction_TargetDangerousRivalAndSpareOwnInvestedNation()
    {
        var defPlayer = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "Default", Cash = 5 };
        var leader = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "RL-9", Cash = 20 };
        var trailer = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "Default", Cash = 2 };

        var game = CreateGame(defPlayer, leader, trailer, Nation.China, Nation.India, Nation.Russia,
            defaultPower: 8, leaderPower: 21, trailerPower: 3);
        game.Bonds.Add(new Bond { Id = Guid.NewGuid(), Nation = Nation.India, Cost = 16, Interest = 6, HolderId = leader.Id });
        // Default holds heavy stake in Russia
        game.Bonds.Add(new Bond { Id = Guid.NewGuid(), Nation = Nation.Russia, Cost = 12, Interest = 5, HolderId = defPlayer.Id });

        var mover = new Unit { Id = Guid.NewGuid(), Nation = Nation.China, UnitType = UnitType.Army, TerritoryId = "Urumqi" };
        game.Units.Add(mover);

        var strategy = new DefaultBotStrategy();
        for (int i = 0; i < 10; i++)
        {
            Assert.True(strategy.DecideHostility(game, mover, "NewDelhi", defPlayer, hasEnemy: false, isForeignHome: true));
            Assert.True(strategy.ShouldDestroyFactory(game, Nation.China, "NewDelhi", defPlayer));
            Assert.False(strategy.DecideHostility(game, mover, "Vladivostok", defPlayer, hasEnemy: false, isForeignHome: true));
            Assert.False(strategy.ShouldDestroyFactory(game, Nation.China, "Vladivostok", defPlayer));
        }
    }

    [Fact]
    public void BuyingBonds_PicksSurgingHighPowerNationOrTradeInOverStalledOwnNation()
    {
        var defPlayer = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "Default", Cash = 14 };
        var leader = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "RL-9", Cash = 10 };
        var trailer = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "Default", Cash = 2 };

        var game = CreateGame(defPlayer, leader, trailer, Nation.USA, Nation.India, Nation.Russia,
            defaultPower: 3, leaderPower: 21, trailerPower: 2);

        // Default already owns In4 (can trade in for In16 at net cost 12M!) and controls stalled USA (3 Power)
        var ownIn4 = new Bond { Id = Guid.NewGuid(), Nation = Nation.India, Cost = 4, Interest = 2, HolderId = defPlayer.Id };
        var ownUs9 = new Bond { Id = Guid.NewGuid(), Nation = Nation.USA, Cost = 9, Interest = 4, HolderId = defPlayer.Id };
        var availUs4 = new Bond { Id = Guid.NewGuid(), Nation = Nation.USA, Cost = 4, Interest = 2, HolderId = null };
        var availIn16 = new Bond { Id = Guid.NewGuid(), Nation = Nation.India, Cost = 16, Interest = 6, HolderId = null };
        foreach (var b in new[] { ownIn4, ownUs9, availUs4, availIn16 }) game.Bonds.Add(b);

        var strategy = new DefaultBotStrategy();
        var chosen = strategy.ChooseBondToBuy(game, defPlayer, new List<Nation> { Nation.USA }, new List<Bond> { availUs4, availIn16 });

        Assert.Equal(availIn16.Id, chosen?.Id);
        var tradeIn = strategy.ChooseTradeIn(game, defPlayer, availIn16, new List<Bond> { ownIn4 });
        Assert.Equal(ownIn4.Id, tradeIn?.Id);
    }

    [Fact]
    public void BuyingBonds_PassesInEndgameWhenAllAffordableBondsAreNegativeEv()
    {
        var defPlayer = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "Default", Cash = 9 };
        var leader = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "RL-9", Cash = 10 };
        var trailer = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "Default", Cash = 2 };

        var game = CreateGame(defPlayer, leader, trailer, Nation.USA, Nation.India, Nation.Russia,
            defaultPower: 4, leaderPower: 24, trailerPower: 2);

        // Only low-power bonds available while India is at 24 Power (game about to end!)
        var availUs9 = new Bond { Id = Guid.NewGuid(), Nation = Nation.USA, Cost = 9, Interest = 4, HolderId = null };
        var availRu6 = new Bond { Id = Guid.NewGuid(), Nation = Nation.Russia, Cost = 6, Interest = 3, HolderId = null };
        foreach (var b in new[] { availUs9, availRu6 }) game.Bonds.Add(b);

        var strategy = new DefaultBotStrategy();
        var chosen = strategy.ChooseBondToBuy(game, defPlayer, new List<Nation> { Nation.USA }, new List<Bond> { availUs9, availRu6 });

        Assert.Null(chosen);
    }

    [Fact]
    public void InvestorRondelScore_RewardsPositiveNetDividendsAndAvoidsDeficit()
    {
        var defPlayer = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "Default", Cash = 10 };
        var leader = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "RL-9", Cash = 10 };
        var trailer = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "Default", Cash = 2 };

        var game = CreateGame(defPlayer, leader, trailer, Nation.China, Nation.India, Nation.Russia,
            defaultPower: 12, leaderPower: 15, trailerPower: 2);
        var china = game.NationStates.First(n => n.Nation == Nation.China);
        china.Treasury = 18;
        game.Bonds.Add(new Bond { Id = Guid.NewGuid(), Nation = Nation.China, Cost = 9, Interest = 4, HolderId = defPlayer.Id });
        game.Bonds.Add(new Bond { Id = Guid.NewGuid(), Nation = Nation.China, Cost = 12, Interest = 5, HolderId = defPlayer.Id });
        game.Bonds.Add(new Bond { Id = Guid.NewGuid(), Nation = Nation.China, Cost = 6, Interest = 3, HolderId = leader.Id });

        var strategy = new DefaultBotStrategy();
        double richInvestorScore = strategy.ScoreRondelSlot(RondelData.InvestorSlot, game, china, defPlayer, factories: 3, units: 4);
        Assert.True(richInvestorScore >= 30, $"Expected profitable Investor payout (+9M net) to score >= 30, got {richInvestorScore}.");

        // Now empty treasury so controller pays out of pocket (-3M deficit)
        china.Treasury = 0;
        double deficitInvestorScore = strategy.ScoreRondelSlot(RondelData.InvestorSlot, game, china, defPlayer, factories: 3, units: 4);
        Assert.Equal(0, deficitInvestorScore);
    }

    [Fact]
    public void EndgameTaxation_BoostedWhenWinningAndSuppressedWhenLosing()
    {
        var defPlayer = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "Default", Cash = 10 };
        var leader = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "RL-9", Cash = 80 };
        var trailer = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "Default", Cash = 2 };

        var game = CreateGame(defPlayer, leader, trailer, Nation.China, Nation.India, Nation.Russia,
            defaultPower: 24, leaderPower: 20, trailerPower: 2);
        var china = game.NationStates.First(n => n.Nation == Nation.China);
        china.RondelPosition = RondelData.ManeuverSlot2;
        game.TerritoryStates.First(t => t.TerritoryId == "Beijing").HasFactory = true;
        game.TerritoryStates.First(t => t.TerritoryId == "Shanghai").HasFactory = true;
        game.TerritoryStates.First(t => t.TerritoryId == "Chongqing").HasFactory = true;

        var strategy = new DefaultBotStrategy();
        // Leader has 80M cash -> Default would LOSE if China hits 25 Power now!
        double losingTaxScore = strategy.ScoreRondelSlot(RondelData.TaxationSlot, game, china, defPlayer, factories: 3, units: 2);
        Assert.True(losingTaxScore <= 1, $"Expected losing game-ending tax to be suppressed (<= 1), got {losingTaxScore}.");

        // Flip cash so Default WINS if China hits 25 Power now!
        leader.Cash = 5;
        defPlayer.Cash = 50;
        double winningTaxScore = strategy.ScoreRondelSlot(RondelData.TaxationSlot, game, china, defPlayer, factories: 3, units: 2);
        Assert.True(winningTaxScore >= 150, $"Expected winning game-ending tax to score >= 150, got {winningTaxScore}.");
    }

    [Fact]
    public void Maneuver_DoesNotStackArmiesPeacefullyOntoSparedInvestedNationInContestedNeutral()
    {
        // Reproduces the Korea pileup: Russia's Default controller holds >= 4 interest in China (Ch4 + Ch9),
        // so DecideHostility spares China. China has 1 hostile army holding Korea's flag. Russia must NOT
        // score Korea above staying/moving elsewhere or pile armies peacefully onto Korea (which cannot flip
        // Korea's flag while China's army remains).
        var russiaBot = new Player { Id = Guid.NewGuid(), Cash = 5, IsBot = true, BotType = "Default" };
        var chinaPlayer = new Player { Id = Guid.NewGuid(), Cash = 5 };

        var game = new Game
        {
            Status = GameStatus.InProgress,
            Players = new List<Player> { russiaBot, chinaPlayer },
            NationStates = new List<NationState>
            {
                new() { Nation = Nation.Russia, ControllerId = russiaBot.Id, Power = 8 },
                new() { Nation = Nation.China, ControllerId = chinaPlayer.Id, Power = 16 }
            },
            TerritoryStates = new List<TerritoryState>
            {
                new() { TerritoryId = "Korea", Controller = Nation.China },
                new() { TerritoryId = "Mongolia", Controller = Nation.Russia }
            },
            Units = new List<Unit>(),
            Bonds = new List<Bond>
            {
                new() { Nation = Nation.China, Cost = 4, Interest = 2, HolderId = russiaBot.Id },
                new() { Nation = Nation.China, Cost = 9, Interest = 4, HolderId = russiaBot.Id },
                new() { Nation = Nation.China, Cost = 16, Interest = 6, HolderId = chinaPlayer.Id }
            },
            Actions = new List<GameAction>()
        };

        var russiaArmy = new Unit { Id = Guid.NewGuid(), Nation = Nation.Russia, UnitType = UnitType.Army, TerritoryId = "Vladivostok" };
        var chinaArmy = new Unit { Id = Guid.NewGuid(), Nation = Nation.China, UnitType = UnitType.Army, TerritoryId = "Korea", IsHostile = true };
        game.Units.Add(russiaArmy);
        game.Units.Add(chinaArmy);

        var strategy = new DefaultBotStrategy();
        Assert.False(strategy.DecideHostility(game, russiaArmy, "Korea", russiaBot, hasEnemy: true, isForeignHome: false));

        double koreaScore = strategy.ScoreManeuverDestination(game, russiaArmy, "Korea", russiaBot);
        double mongoliaScore = strategy.ScoreManeuverDestination(game, russiaArmy, "Mongolia", russiaBot);
        double stayHomeScore = strategy.ScoreManeuverDestination(game, russiaArmy, "Vladivostok", russiaBot);

        Assert.True(koreaScore < mongoliaScore,
            $"Peacefully entering Korea ({koreaScore}) cannot flip China's flag and must score below staging in Mongolia ({mongoliaScore}).");
        Assert.True(koreaScore < stayHomeScore,
            $"Peacefully entering Korea ({koreaScore}) must not lure armies out of home ({stayHomeScore}).");

        // Even if one Russian army is already coexisting in Korea, a second army must be strongly discouraged from piling on.
        game.Units.Add(new Unit { Id = Guid.NewGuid(), Nation = Nation.Russia, UnitType = UnitType.Army, TerritoryId = "Korea", IsHostile = false });
        double secondArmyKoreaScore = strategy.ScoreManeuverDestination(game, russiaArmy, "Korea", russiaBot);
        Assert.True(secondArmyKoreaScore < koreaScore,
            $"Second army piling peacefully into Korea ({secondArmyKoreaScore}) must score even lower than first ({koreaScore}).");
    }
}
