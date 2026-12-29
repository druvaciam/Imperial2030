using System.Text.Json;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Helpers;
using Imperial2030.Shared.Models;
using Xunit;

namespace Tests;

public class ActionSpeechFormatterTests
{
    [Fact]
    public void SkipsEndAndPhaseBookkeepingActions()
    {
        var actions = new List<GameActionDto>
        {
            new() { OrderIndex = 1, ActionType = "EndPhase", Nation = Nation.China, PlayerName = "Bot Alpha (RL-10)" },
            new() { OrderIndex = 2, ActionType = "AutoEndPhase", Nation = Nation.China, PlayerName = "Bot Alpha (RL-10)" },
            new() { OrderIndex = 3, ActionType = "AutoSkipPhase", Nation = Nation.China, PlayerName = "Bot Alpha (RL-10)" },
            new() { OrderIndex = 4, ActionType = "EndTurn", Nation = Nation.China, PlayerName = "Bot Alpha (RL-10)" },
            new() { OrderIndex = 5, ActionType = "JoinGame", PlayerName = "player1" },
            new() { OrderIndex = 6, ActionType = "LeaveGame", PlayerName = "player1" },
        };

        var lines = ActionSpeechFormatter.FormatBatch(actions);

        Assert.Empty(lines);
    }

    [Fact]
    public void FormatsRondelMoveWithAndWithoutCost()
    {
        var freeMove = new GameActionDto
        {
            OrderIndex = 1,
            ActionType = "Move",
            Nation = Nation.China,
            PlayerName = "Bot Alpha (RL-10)",
            Metadata = JsonSerializer.Serialize(new RondelMoveMetadata { CurrentSlot = 1, TargetSlot = RondelData.TaxationSlot, Cost = 0 })
        };
        var paidMove = new GameActionDto
        {
            OrderIndex = 2,
            ActionType = "Move",
            Nation = Nation.USA,
            PlayerName = "player1",
            Metadata = JsonSerializer.Serialize(new RondelMoveMetadata { CurrentSlot = 0, TargetSlot = RondelData.InvestorSlot, Cost = 3 })
        };

        var lines = ActionSpeechFormatter.FormatBatch(new[] { freeMove, paidMove });

        Assert.Equal(2, lines.Count);
        Assert.Equal("China moves to Taxation.", lines[0].Text);
        Assert.Equal("U S A pays 3 to move to Investor.", lines[1].Text);
    }

    [Fact]
    public void SpeaksAllUnitMovesByDefaultAndFiltersInKeyEventsMode()
    {
        var move = new GameActionDto
        {
            OrderIndex = 1,
            ActionType = "MoveArmy",
            Nation = Nation.Russia,
            PlayerName = "Bot Bravo (Default)",
            Metadata = JsonSerializer.Serialize(new ActionMetadata
            {
                FromTerritoryId = "Moscow",
                ToTerritoryId = "Ukraine",
                IsHostileMove = true
            })
        };
        var stay = new GameActionDto
        {
            OrderIndex = 2,
            ActionType = "MoveFleet",
            Nation = Nation.India,
            PlayerName = "player1",
            Metadata = JsonSerializer.Serialize(new ActionMetadata
            {
                FromTerritoryId = "Mumbai",
                ToTerritoryId = "Mumbai",
                IsHostileMove = false
            })
        };

        var allLines = ActionSpeechFormatter.FormatBatch(new[] { move, stay }, keyEventsOnly: false);
        Assert.Equal(2, allLines.Count);
        Assert.Equal("Russia moves a hostile army from Moscow to Ukraine.", allLines[0].Text);
        Assert.Equal("India's fleet holds Mumbai.", allLines[1].Text);

        var keyOnly = ActionSpeechFormatter.FormatBatch(new[] { move, stay }, keyEventsOnly: true);
        Assert.Empty(keyOnly);
    }

    [Fact]
    public void CoalescesConsecutiveInterestPaymentsForSameNation()
    {
        var actions = new List<GameActionDto>
        {
            new()
            {
                OrderIndex = 10,
                ActionType = "InvestorPayment",
                Nation = Nation.Russia,
                PlayerName = GameConstants.SystemPlayerName,
                Metadata = JsonSerializer.Serialize(new InvestorMetadata { Type = "InterestPaid", PaidAmount = 4, PayeeName = "Bot Alpha (RL-10)" })
            },
            new()
            {
                OrderIndex = 11,
                ActionType = "InvestorPayment",
                Nation = Nation.Russia,
                PlayerName = GameConstants.SystemPlayerName,
                Metadata = JsonSerializer.Serialize(new InvestorMetadata { Type = "InterestPartial", PaidAmount = 2, ExpectedAmount = 3, PayeeName = "Bot Bravo (Default)" })
            },
            new()
            {
                OrderIndex = 12,
                ActionType = "InvestorPayment",
                Nation = Nation.Russia,
                PlayerName = GameConstants.SystemPlayerName,
                Metadata = JsonSerializer.Serialize(new InvestorMetadata { Type = "UnableToPay", ExpectedAmount = 1, PayeeName = "player1" })
            }
        };

        var lines = ActionSpeechFormatter.FormatBatch(actions);

        Assert.Single(lines);
        Assert.Equal("Russia pays interest: 4 to Alpha, 2 of 3 to Bravo, none to player1.", lines[0].Text);
    }

    [Fact]
    public void FormatsInvestmentBuyTakeoverAndPassCleanly()
    {
        var buy = new GameActionDto
        {
            OrderIndex = 1,
            ActionType = "Investment",
            PlayerName = "Bot Alpha (RL-10)",
            Metadata = JsonSerializer.Serialize(new InvestmentMetadata
            {
                Nation = "China",
                Cost = 9,
                OldControllerName = "Bot Bravo (Default)",
                NewControllerName = "Bot Alpha (RL-10)"
            })
        };
        var pass = new GameActionDto
        {
            OrderIndex = 2,
            ActionType = "Investment",
            PlayerName = "Bot Charlie (RL-9)",
            Metadata = string.Empty
        };

        var lines = ActionSpeechFormatter.FormatBatch(new[] { buy, pass });

        Assert.Equal(2, lines.Count);
        Assert.Equal("Alpha buys China's 9 million bond, taking China from Bravo!", lines[0].Text);
        Assert.Equal(SpeechPriority.High, lines[0].Priority);
        Assert.Equal("Charlie passes.", lines[1].Text);
        Assert.Equal(SpeechPriority.Normal, lines[1].Priority);
    }

    [Fact]
    public void FormatsBattleFactoryTaxationAndSwissBank()
    {
        var actions = new List<GameActionDto>
        {
            new()
            {
                OrderIndex = 1,
                ActionType = "Battle",
                Nation = Nation.China,
                PlayerName = "Bot Alpha (RL-10)",
                Metadata = JsonSerializer.Serialize(new ActionMetadata
                {
                    TerritoryId = "North-Africa",
                    DefenderNation = Nation.Europe,
                    DefenderUnitType = UnitType.Army,
                    IsResponse = false
                })
            },
            new()
            {
                OrderIndex = 2,
                ActionType = "Factory",
                Nation = Nation.Russia,
                PlayerName = "player1",
                Metadata = JsonSerializer.Serialize(new ActionMetadata { TerritoryId = "Novosibirsk", PersonalContribution = 2 })
            },
            new()
            {
                OrderIndex = 3,
                ActionType = "Taxation",
                Nation = Nation.USA,
                PlayerName = "player1",
                Metadata = JsonSerializer.Serialize(new TaxationMetadata { TotalRevenue = 14, PowerGain = 4, Bonus = 2, SoldiersPay = 3, TreasuryGain = 9 })
            },
            new()
            {
                OrderIndex = 4,
                ActionType = "SwissBankResponse",
                PlayerName = "Bot Echo (RL-11)",
                Metadata = JsonSerializer.Serialize(new SwissBankResponseMetadata { Nation = Nation.Europe, IsForceStop = true })
            }
        };

        var lines = ActionSpeechFormatter.FormatBatch(actions);

        Assert.Equal(4, lines.Count);
        Assert.Equal("Battle in North Africa! China destroys Europe's army.", lines[0].Text);
        Assert.Equal(SpeechPriority.High, lines[0].Priority);
        Assert.Equal("Russia builds a factory in Novosibirsk, paying 2 from pocket.", lines[1].Text);
        Assert.Equal("U S A taxes for 14, gaining 4 power and a 2 million bonus.", lines[2].Text);
        Assert.Equal("Echo forces Europe to stop on Investor!", lines[3].Text);
        Assert.Equal(SpeechPriority.High, lines[3].Priority);
    }

    [Fact]
    public void ShortensProductionAndImportWhenManyUnits()
    {
        var prod2 = new GameActionDto
        {
            OrderIndex = 1,
            ActionType = "Production",
            Nation = Nation.India,
            Metadata = JsonSerializer.Serialize(new ProductionMetadata
            {
                ProducedCount = 2,
                Units = new()
                {
                    new() { TerritoryId = "Mumbai", UnitType = UnitType.Fleet },
                    new() { TerritoryId = "NewDelhi", UnitType = UnitType.Army }
                }
            })
        };
        var prod4 = new GameActionDto
        {
            OrderIndex = 2,
            ActionType = "Production",
            Nation = Nation.Russia,
            Metadata = JsonSerializer.Serialize(new ProductionMetadata
            {
                ProducedCount = 4,
                Units = new()
                {
                    new() { TerritoryId = "Moscow", UnitType = UnitType.Army },
                    new() { TerritoryId = "Vladivostok", UnitType = UnitType.Fleet },
                    new() { TerritoryId = "Murmansk", UnitType = UnitType.Fleet },
                    new() { TerritoryId = "Novosibirsk", UnitType = UnitType.Army }
                }
            })
        };

        var lines = ActionSpeechFormatter.FormatBatch(new[] { prod2, prod4 });

        Assert.Equal(2, lines.Count);
        Assert.Equal("India produces in Mumbai and New Delhi.", lines[0].Text);
        Assert.Equal("Russia produces 4 units.", lines[1].Text);
    }

    [Fact]
    public void AggregatesUnitMoveAndFlagPlacementIntoSingleSentence()
    {
        var actions = new List<GameActionDto>
        {
            new()
            {
                OrderIndex = 10,
                ActionType = "MoveFleet",
                Nation = Nation.Russia,
                PlayerName = "Aggressive Bot 3",
                Metadata = JsonSerializer.Serialize(new ActionMetadata
                {
                    FromTerritoryId = "SeaOfJapan",
                    ToTerritoryId = "ChinaSea",
                    IsHostileMove = false
                })
            },
            new()
            {
                OrderIndex = 11,
                ActionType = "AutoEndPhase",
                Nation = Nation.Russia,
                PlayerName = "Aggressive Bot 3"
            },
            new()
            {
                OrderIndex = 12,
                ActionType = "FlagPlacement",
                Nation = Nation.Russia,
                PlayerName = "Aggressive Bot 3",
                Metadata = JsonSerializer.Serialize(new FlagPlacementMetadata
                {
                    TerritoryId = "ChinaSea",
                    NewController = Nation.Russia
                })
            }
        };

        var lines = ActionSpeechFormatter.FormatBatch(actions);

        Assert.Single(lines);
        Assert.Equal("Russia moves a fleet from Sea Of Japan to capture China Sea.", lines[0].Text);
        Assert.Equal(SpeechPriority.Normal, lines[0].Priority);
    }

    [Fact]
    public void AggregatesMoveBattleAndTakeoverIntoOneHighPrioritySentence()
    {
        var actions = new List<GameActionDto>
        {
            new()
            {
                OrderIndex = 1,
                ActionType = "MoveArmy",
                Nation = Nation.Russia,
                PlayerName = "Bot Alpha (RL-10)",
                Metadata = JsonSerializer.Serialize(new ActionMetadata
                {
                    FromTerritoryId = "Moscow",
                    ToTerritoryId = "Ukraine",
                    IsHostileMove = true
                })
            },
            new()
            {
                OrderIndex = 2,
                ActionType = "Battle",
                Nation = Nation.Russia,
                PlayerName = "Bot Alpha (RL-10)",
                Metadata = JsonSerializer.Serialize(new ActionMetadata
                {
                    TerritoryId = "Ukraine",
                    DefenderNation = Nation.Europe,
                    DefenderUnitType = UnitType.Army,
                    IsResponse = false
                })
            },
            new()
            {
                OrderIndex = 3,
                ActionType = "FlagPlacement",
                Nation = Nation.Russia,
                PlayerName = "Bot Alpha (RL-10)",
                Metadata = JsonSerializer.Serialize(new FlagPlacementMetadata
                {
                    TerritoryId = "Ukraine",
                    OldController = Nation.Europe,
                    NewController = Nation.Russia
                })
            }
        };

        var lines = ActionSpeechFormatter.FormatBatch(actions);

        Assert.Single(lines);
        Assert.Equal("Russia moves an army from Moscow to Ukraine, destroys Europe's army, and takes it from Europe!", lines[0].Text);
        Assert.Equal(SpeechPriority.High, lines[0].Priority);
    }

    [Fact]
    public void AggregatesRondelMoveWithImmediateSlotResolution()
    {
        var actions = new List<GameActionDto>
        {
            new()
            {
                OrderIndex = 1,
                ActionType = "Move",
                Nation = Nation.China,
                Metadata = JsonSerializer.Serialize(new RondelMoveMetadata { CurrentSlot = 1, TargetSlot = RondelData.TaxationSlot, Cost = 0 })
            },
            new()
            {
                OrderIndex = 2,
                ActionType = "Taxation",
                Nation = Nation.China,
                Metadata = JsonSerializer.Serialize(new TaxationMetadata { TotalRevenue = 14, PowerGain = 4, Bonus = 2 })
            },
            new()
            {
                OrderIndex = 3,
                ActionType = "Move",
                Nation = Nation.Russia,
                Metadata = JsonSerializer.Serialize(new RondelMoveMetadata { CurrentSlot = 5, TargetSlot = RondelData.FactorySlot, Cost = 2 })
            },
            new()
            {
                OrderIndex = 4,
                ActionType = "Factory",
                Nation = Nation.Russia,
                Metadata = JsonSerializer.Serialize(new ActionMetadata { TerritoryId = "Novosibirsk" })
            }
        };

        var lines = ActionSpeechFormatter.FormatBatch(actions);

        Assert.Equal(2, lines.Count);
        Assert.Equal("China taxes for 14, gaining 4 power and a 2 million bonus.", lines[0].Text);
        Assert.Equal("Russia pays 2 and builds a factory in Novosibirsk.", lines[1].Text);
        Assert.Equal(SpeechPriority.High, lines[1].Priority);
    }

    [Fact]
    public void CoalescesStandaloneCapturesAndPreservesCapturesInKeyEventsMode()
    {
        var actions = new List<GameActionDto>
        {
            new()
            {
                OrderIndex = 1,
                ActionType = "MoveArmy",
                Nation = Nation.Russia,
                Metadata = JsonSerializer.Serialize(new ActionMetadata { FromTerritoryId = "Moscow", ToTerritoryId = "Ukraine" })
            },
            new()
            {
                OrderIndex = 2,
                ActionType = "FlagPlacement",
                Nation = Nation.Russia,
                Metadata = JsonSerializer.Serialize(new FlagPlacementMetadata { TerritoryId = "Ukraine" })
            },
            new()
            {
                OrderIndex = 3,
                ActionType = "FlagPlacement",
                Nation = Nation.Russia,
                Metadata = JsonSerializer.Serialize(new FlagPlacementMetadata { TerritoryId = "Turkey" })
            }
        };

        var keyOnly = ActionSpeechFormatter.FormatBatch(actions, keyEventsOnly: true);
        Assert.Single(keyOnly);
        Assert.Equal("Russia captures Ukraine and Turkey.", keyOnly[0].Text);
    }
}
