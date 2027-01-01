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
        Assert.Equal("USA pays 3 to move to Investor.", lines[1].Text);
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
        Assert.Single(allLines);
        Assert.Equal("Russia moves a hostile army from Moscow to Ukraine.", allLines[0].Text);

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
                ActionType = "Investor",
                Nation = Nation.Russia,
                PlayerName = GameConstants.SystemPlayerName,
                Metadata = JsonSerializer.Serialize(new InvestorMetadata { Type = "InterestPaid", PaidAmount = 4, PayeeName = "Bot Alpha (RL-10)" })
            },
            new()
            {
                OrderIndex = 11,
                ActionType = "Investor",
                Nation = Nation.Russia,
                PlayerName = GameConstants.SystemPlayerName,
                Metadata = JsonSerializer.Serialize(new InvestorMetadata { Type = "InterestPartial", PaidAmount = 2, ExpectedAmount = 3, PayeeName = "Bot Bravo (Default)" })
            },
            new()
            {
                OrderIndex = 12,
                ActionType = "Investor",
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
    public void FormatsSinglePartialInterestAndPersonalContribution()
    {
        var actions = new List<GameActionDto>
        {
            new()
            {
                OrderIndex = 1,
                ActionType = "Investor",
                Nation = Nation.China,
                PlayerName = GameConstants.SystemPlayerName,
                Metadata = JsonSerializer.Serialize(new InvestorMetadata
                {
                    Type = "InterestPartial",
                    PaidAmount = 6,
                    ExpectedAmount = 9,
                    PayeeName = "Bot Alpha (RL-9)"
                })
            },
            new()
            {
                OrderIndex = 2,
                ActionType = "Investor",
                Nation = Nation.China,
                PlayerName = "Bot Bravo (RL-10)",
                Metadata = JsonSerializer.Serialize(new InvestorMetadata
                {
                    Type = "PersonallyContributed",
                    PersonalContribution = 3
                })
            }
        };

        var lines = ActionSpeechFormatter.FormatBatch(actions);

        Assert.Equal(2, lines.Count);
        Assert.Equal("China pays Alpha 6 of 9 million.", lines[0].Text);
        Assert.Equal("Bravo contributes 3 million from pocket.", lines[1].Text);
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
        Assert.Equal("USA taxes for 14, gaining 4 power and a 2 million bonus.", lines[2].Text);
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
    public void KeepsUnitMoveSeparateFromEndOfPhaseFlagPlacementForConsistency()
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

        Assert.Equal(2, lines.Count);
        Assert.Equal("Russia moves a fleet from Sea Of Japan to China Sea.", lines[0].Text);
        Assert.Equal(SpeechPriority.Normal, lines[0].Priority);
        Assert.Equal("Russia captures China Sea.", lines[1].Text);
        Assert.Equal(SpeechPriority.Normal, lines[1].Priority);
    }

    [Fact]
    public void AggregatesMoveWithImmediateBattleAndSpeaksEndOfPhaseCapturesAsSingleSummary()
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
            },
            new()
            {
                OrderIndex = 4,
                ActionType = "FlagPlacement",
                Nation = Nation.Russia,
                PlayerName = "Bot Alpha (RL-10)",
                Metadata = JsonSerializer.Serialize(new FlagPlacementMetadata
                {
                    TerritoryId = "Turkey",
                    NewController = Nation.Russia
                })
            }
        };

        var lines = ActionSpeechFormatter.FormatBatch(actions);

        Assert.Equal(2, lines.Count);
        Assert.Equal("Russia moves an army from Moscow to Ukraine and destroys Europe's army!", lines[0].Text);
        Assert.Equal(SpeechPriority.High, lines[0].Priority);
        Assert.Equal("Russia takes Ukraine from Europe and captures Turkey.", lines[1].Text);
        Assert.Equal(SpeechPriority.High, lines[1].Priority);
    }

    [Fact]
    public void CoalescesMultipleEnemyTakeoversGroupedByPreviousController()
    {
        var actions = new List<GameActionDto>
        {
            new()
            {
                OrderIndex = 1,
                ActionType = "FlagPlacement",
                Nation = Nation.Russia,
                Metadata = JsonSerializer.Serialize(new FlagPlacementMetadata
                {
                    TerritoryId = "Ukraine",
                    OldController = Nation.Europe,
                    NewController = Nation.Russia
                })
            },
            new()
            {
                OrderIndex = 2,
                ActionType = "FlagPlacement",
                Nation = Nation.Russia,
                Metadata = JsonSerializer.Serialize(new FlagPlacementMetadata
                {
                    TerritoryId = "Turkey",
                    OldController = Nation.Europe,
                    NewController = Nation.Russia
                })
            },
            new()
            {
                OrderIndex = 3,
                ActionType = "FlagPlacement",
                Nation = Nation.Russia,
                Metadata = JsonSerializer.Serialize(new FlagPlacementMetadata
                {
                    TerritoryId = "Kazakhstan",
                    OldController = Nation.China,
                    NewController = Nation.Russia
                })
            }
        };

        var lines = ActionSpeechFormatter.FormatBatch(actions);

        Assert.Single(lines);
        Assert.Equal("Russia takes Ukraine and Turkey from Europe and Kazakhstan from China.", lines[0].Text);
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

    [Fact]
    public void DefersRondelMoveAcrossSeparateBatchesAndCombinesWithDelayedProduction()
    {
        GameActionDto? deferred = null;

        var move = new GameActionDto
        {
            OrderIndex = 100,
            ActionType = "Move",
            Nation = Nation.Brazil,
            PlayerName = "Bot Alpha (RL-9)",
            Metadata = JsonSerializer.Serialize(new RondelMoveMetadata { CurrentSlot = RondelData.InvestorSlot, TargetSlot = RondelData.ProductionSlot1, Cost = 0 })
        };
        var prod = new GameActionDto
        {
            OrderIndex = 101,
            ActionType = "Production",
            Nation = Nation.Brazil,
            PlayerName = "Bot Alpha (RL-9)",
            Metadata = JsonSerializer.Serialize(new ProductionMetadata
            {
                ProducedCount = 3,
                Units = new()
                {
                    new() { TerritoryId = "Brasilia", UnitType = UnitType.Army },
                    new() { TerritoryId = "RioDeJaneiro", UnitType = UnitType.Fleet },
                    new() { TerritoryId = "Fortaleza", UnitType = UnitType.Fleet }
                }
            })
        };
        var endTurn = new GameActionDto
        {
            OrderIndex = 102,
            ActionType = "EndTurn",
            Nation = Nation.Brazil,
            PlayerName = "Bot Alpha (RL-9)"
        };

        // 20:55:22 — Move to Production arrives alone and is held briefly
        var batch1 = ActionSpeechFormatter.FormatBatchWithDeferredMove(new[] { move }, ref deferred);
        Assert.Empty(batch1);
        Assert.NotNull(deferred);

        // 20:55:27 — Production arrives 5s later and merges into one sentence
        var batch2 = ActionSpeechFormatter.FormatBatchWithDeferredMove(new[] { prod }, ref deferred);
        Assert.Single(batch2);
        Assert.Equal("Brazil produces 3 units.", batch2[0].Text);
        Assert.Null(deferred);

        // 20:55:32 — EndTurn stays silent
        var batch3 = ActionSpeechFormatter.FormatBatchWithDeferredMove(new[] { endTurn }, ref deferred);
        Assert.Empty(batch3);
        Assert.Null(deferred);
    }

    [Fact]
    public void FlushesDeferredRondelMoveIfTurnEndsWithoutSlotActionOrInterruptedByInvestor()
    {
        GameActionDto? deferred = null;

        var factoryMove = new GameActionDto
        {
            OrderIndex = 1,
            ActionType = "Move",
            Nation = Nation.India,
            Metadata = JsonSerializer.Serialize(new RondelMoveMetadata { CurrentSlot = 0, TargetSlot = RondelData.FactorySlot, Cost = 0 })
        };
        var endTurn = new GameActionDto
        {
            OrderIndex = 2,
            ActionType = "EndTurn",
            Nation = Nation.India
        };

        Assert.Empty(ActionSpeechFormatter.FormatBatchWithDeferredMove(new[] { factoryMove }, ref deferred));
        Assert.NotNull(deferred);

        var flushedOnEndTurn = ActionSpeechFormatter.FormatBatchWithDeferredMove(new[] { endTurn }, ref deferred);
        Assert.Single(flushedOnEndTurn);
        Assert.Equal("India moves to Factory.", flushedOnEndTurn[0].Text);
        Assert.Null(deferred);

        // Maneuver moves speak immediately without deferring
        var maneuverMove = new GameActionDto
        {
            OrderIndex = 3,
            ActionType = "Move",
            Nation = Nation.China,
            Metadata = JsonSerializer.Serialize(new RondelMoveMetadata { CurrentSlot = 2, TargetSlot = RondelData.ManeuverSlot1, Cost = 0 })
        };
        var immediate = ActionSpeechFormatter.FormatBatchWithDeferredMove(new[] { maneuverMove }, ref deferred);
        Assert.Single(immediate);
        Assert.Equal("China moves to Maneuver.", immediate[0].Text);
        Assert.Null(deferred);
    }

    [Fact]
    public void FormatsGameOverShortSummaryWithEndingNationAndTopThree()
    {
        var normal = ActionSpeechFormatter.FormatGameOverSummary(
            Nation.Russia,
            new List<(string, int)>
            {
                ("Bot Alpha (RL-11)", 124),
                ("GPT-OSS-120B", 97),
                ("Bot Bravo (RL-10)", 89),
                ("Bot Charlie (RL-9)", 66),
            });

        Assert.Equal(
            "Game over! Russia reached 25 power. Alpha wins with 124 points, ahead of GPT-OSS-120B with 97 and Bravo with 89.",
            normal.Text);
        Assert.Equal(SpeechPriority.High, normal.Priority);

        var tiebreak = ActionSpeechFormatter.FormatGameOverSummary(
            Nation.USA,
            new List<(string, int)>
            {
                ("Bot Alpha (RL-11)", 96),
                ("Bot Charlie (RL-9)", 96),
                ("Bot Bravo (RL-10)", 84),
            });

        Assert.Equal(
            "Game over! USA reached 25 power. Alpha wins on tiebreaker with 96 points over Charlie, followed by Bravo with 84.",
            tiebreak.Text);
    }

    [Fact]
    public void CondensedModeSkipsNegotiationChatterAndSummarizesManeuversWhileKeepingBattles()
    {
        var actions = new List<GameActionDto>
        {
            new()
            {
                OrderIndex = 1,
                ActionType = "MoveFleet",
                Nation = Nation.Russia,
                Metadata = JsonSerializer.Serialize(new ActionMetadata
                {
                    FromTerritoryId = "SeaOfJapan",
                    ToTerritoryId = "ChinaSea",
                    IsHostileMove = false,
                    DefendersStr = "China"
                })
            },
            new()
            {
                OrderIndex = 2,
                ActionType = "BattleResponse",
                Nation = Nation.China,
                Metadata = JsonSerializer.Serialize(new ActionMetadata
                {
                    TerritoryId = "ChinaSea",
                    RespondingNationStr = "China"
                })
            },
            new()
            {
                OrderIndex = 3,
                ActionType = "AllPartiesPeace",
                Nation = Nation.Russia,
                Metadata = JsonSerializer.Serialize(new ActionMetadata { TerritoryId = "ChinaSea" })
            },
            new()
            {
                OrderIndex = 4,
                ActionType = "ToggleHostility",
                Nation = Nation.Russia,
                Metadata = JsonSerializer.Serialize(new HostilityMetadata
                {
                    TerritoryId = "Moscow",
                    UnitType = UnitType.Army,
                    IsHostile = true
                })
            },
            new()
            {
                OrderIndex = 5,
                ActionType = "MoveArmy",
                Nation = Nation.Russia,
                Metadata = JsonSerializer.Serialize(new ActionMetadata
                {
                    FromTerritoryId = "Moscow",
                    ToTerritoryId = "Ukraine",
                    IsHostileMove = true
                })
            },
            new()
            {
                OrderIndex = 6,
                ActionType = "MoveArmy",
                Nation = Nation.Russia,
                Metadata = JsonSerializer.Serialize(new ActionMetadata
                {
                    FromTerritoryId = "Novosibirsk",
                    ToTerritoryId = "Kazakhstan",
                    IsHostileMove = false
                })
            },
            new()
            {
                OrderIndex = 7,
                ActionType = "Battle",
                Nation = Nation.Russia,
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
                OrderIndex = 8,
                ActionType = "FlagPlacement",
                Nation = Nation.Russia,
                Metadata = JsonSerializer.Serialize(new FlagPlacementMetadata
                {
                    TerritoryId = "Ukraine",
                    OldController = Nation.Europe,
                    NewController = Nation.Russia
                })
            },
            new()
            {
                OrderIndex = 9,
                ActionType = "FlagPlacement",
                Nation = Nation.Russia,
                Metadata = JsonSerializer.Serialize(new FlagPlacementMetadata
                {
                    TerritoryId = "Kazakhstan",
                    NewController = Nation.Russia
                })
            }
        };

        var condensed = ActionSpeechFormatter.FormatBatch(actions, condensed: true);

        Assert.Equal(2, condensed.Count);
        Assert.Equal("Russia maneuvers 2 units, taking Ukraine from Europe and capturing Kazakhstan.", condensed[0].Text);
        Assert.Equal(SpeechPriority.High, condensed[0].Priority);
        Assert.Equal("Battle in Ukraine! Russia destroys Europe's army.", condensed[1].Text);
        Assert.Equal(SpeechPriority.High, condensed[1].Priority);

        // Severe lag (condensed + keyEventsOnly) drops the move count but keeps captures & battle
        var severe = ActionSpeechFormatter.FormatBatch(actions, keyEventsOnly: true, condensed: true);
        Assert.Equal(2, severe.Count);
        Assert.Equal("Russia takes Ukraine from Europe and captures Kazakhstan.", severe[0].Text);
        Assert.Equal("Battle in Ukraine! Russia destroys Europe's army.", severe[1].Text);
    }

    [Fact]
    public void CondensedModeShortensSingleMoveAndManyCaptures()
    {
        var single = new[]
        {
            new GameActionDto
            {
                OrderIndex = 1,
                ActionType = "MoveArmy",
                Nation = Nation.China,
                Metadata = JsonSerializer.Serialize(new ActionMetadata
                {
                    FromTerritoryId = "Beijing",
                    ToTerritoryId = "Mongolia",
                    IsHostileMove = true
                })
            }
        };

        var singleLines = ActionSpeechFormatter.FormatBatch(single, condensed: true);
        Assert.Single(singleLines);
        Assert.Equal("China moves an army to Mongolia.", singleLines[0].Text);

        var manyCaptures = new[]
        {
            new GameActionDto
            {
                OrderIndex = 1,
                ActionType = "MoveArmy",
                Nation = Nation.India,
                Metadata = JsonSerializer.Serialize(new ActionMetadata { FromTerritoryId = "NewDelhi", ToTerritoryId = "Afghanistan" })
            },
            new GameActionDto
            {
                OrderIndex = 2,
                ActionType = "MoveArmy",
                Nation = Nation.India,
                Metadata = JsonSerializer.Serialize(new ActionMetadata { FromTerritoryId = "Kolkata", ToTerritoryId = "Indochina" })
            },
            new GameActionDto
            {
                OrderIndex = 3,
                ActionType = "MoveFleet",
                Nation = Nation.India,
                Metadata = JsonSerializer.Serialize(new ActionMetadata { FromTerritoryId = "Mumbai", ToTerritoryId = "IndianOcean" })
            },
            new GameActionDto
            {
                OrderIndex = 4,
                ActionType = "FlagPlacement",
                Nation = Nation.India,
                Metadata = JsonSerializer.Serialize(new FlagPlacementMetadata { TerritoryId = "Afghanistan" })
            },
            new GameActionDto
            {
                OrderIndex = 5,
                ActionType = "FlagPlacement",
                Nation = Nation.India,
                Metadata = JsonSerializer.Serialize(new FlagPlacementMetadata { TerritoryId = "Indochina" })
            },
            new GameActionDto
            {
                OrderIndex = 6,
                ActionType = "FlagPlacement",
                Nation = Nation.India,
                Metadata = JsonSerializer.Serialize(new FlagPlacementMetadata { TerritoryId = "IndianOcean" })
            }
        };

        var manyLines = ActionSpeechFormatter.FormatBatch(manyCaptures, condensed: true);
        Assert.Single(manyLines);
        Assert.Equal("India maneuvers 3 units, capturing 3 territories.", manyLines[0].Text);
    }

    [Fact]
    public void CombinesInvestorBonusAndSamePlayerInvestmentForBuyTakeoverUpgradeAndPass()
    {
        var actions = new List<GameActionDto>
        {
            new()
            {
                OrderIndex = 1,
                ActionType = "InvestorBonus",
                PlayerName = "Greedy Bot 1",
                Metadata = JsonSerializer.Serialize(new InvestorMetadata { Type = "InvestorBonus", PaidAmount = 2 })
            },
            new()
            {
                OrderIndex = 2,
                ActionType = "Investment",
                PlayerName = "Greedy Bot 1",
                Metadata = JsonSerializer.Serialize(new InvestmentMetadata { Nation = "Russia", Cost = 4 })
            },
            new()
            {
                OrderIndex = 3,
                ActionType = "InvestorBonus",
                PlayerName = "Bot Alpha (RL-11)",
                Metadata = JsonSerializer.Serialize(new InvestorMetadata { Type = "InvestorBonus", PaidAmount = 2 })
            },
            new()
            {
                OrderIndex = 4,
                ActionType = "Investment",
                PlayerName = "Bot Alpha (RL-11)",
                Metadata = JsonSerializer.Serialize(new InvestmentMetadata
                {
                    Nation = "China",
                    Cost = 9,
                    TradeInCost = 4,
                    OldControllerName = "Bot Bravo (RL-10)",
                    NewControllerName = "Bot Alpha (RL-11)"
                })
            },
            new()
            {
                OrderIndex = 5,
                ActionType = "InvestorBonus",
                PlayerName = "Bot Charlie (RL-9)",
                Metadata = JsonSerializer.Serialize(new InvestorMetadata { Type = "InvestorBonus", PaidAmount = 2 })
            },
            new()
            {
                OrderIndex = 6,
                ActionType = "Investment",
                PlayerName = "Bot Charlie (RL-9)",
                Metadata = string.Empty
            }
        };

        var lines = ActionSpeechFormatter.FormatBatch(actions);

        Assert.Equal(3, lines.Count);
        Assert.Equal("Greedy Bot 1 takes the 2 million bonus and buys Russia's 4 million bond.", lines[0].Text);
        Assert.Equal(SpeechPriority.Normal, lines[0].Priority);
        Assert.Equal("Alpha takes the 2 million bonus and upgrades China's bond to 9 million, taking China from Bravo!", lines[1].Text);
        Assert.Equal(SpeechPriority.High, lines[1].Priority);
        Assert.Equal("Charlie takes the 2 million bonus and passes.", lines[2].Text);
        Assert.Equal(SpeechPriority.Normal, lines[2].Priority);
    }

    [Fact]
    public void DefersRondelMoveAndInvestorBonusOnlyForBotsNeverForHumans()
    {
        var botPlayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Greedy Bot 1",
            "Bot Alpha (RL-9)"
        };

        var botBonus = new GameActionDto
        {
            OrderIndex = 10,
            ActionType = "InvestorBonus",
            PlayerName = "Greedy Bot 1",
            Metadata = JsonSerializer.Serialize(new InvestorMetadata { Type = "InvestorBonus", PaidAmount = 2 })
        };
        var botBuy = new GameActionDto
        {
            OrderIndex = 11,
            ActionType = "Investment",
            PlayerName = "Greedy Bot 1",
            Metadata = JsonSerializer.Serialize(new InvestmentMetadata { Nation = "Russia", Cost = 4 })
        };

        // Bot InvestorBonus: defer across batches and merge when Investment arrives
        GameActionDto? deferred = null;
        var batch1 = ActionSpeechFormatter.FormatBatchWithDeferredMove(
            new[] { botBonus },
            ref deferred,
            deferrablePlayerNames: botPlayers);
        Assert.Empty(batch1);
        Assert.NotNull(deferred);

        var batch2 = ActionSpeechFormatter.FormatBatchWithDeferredMove(
            new[] { botBuy },
            ref deferred,
            deferrablePlayerNames: botPlayers);
        Assert.Single(batch2);
        Assert.Equal("Greedy Bot 1 takes the 2 million bonus and buys Russia's 4 million bond.", batch2[0].Text);
        Assert.Null(deferred);

        // Human InvestorBonus: never deferred — speaks immediately
        var humanBonus = new GameActionDto
        {
            OrderIndex = 20,
            ActionType = "InvestorBonus",
            PlayerName = "Alice",
            Metadata = JsonSerializer.Serialize(new InvestorMetadata { Type = "InvestorBonus", PaidAmount = 2 })
        };
        var humanBonusImmediate = ActionSpeechFormatter.FormatBatchWithDeferredMove(
            new[] { humanBonus },
            ref deferred,
            deferrablePlayerNames: botPlayers);
        Assert.Single(humanBonusImmediate);
        Assert.Equal("Alice receives a 2 million investor bonus.", humanBonusImmediate[0].Text);
        Assert.Null(deferred);

        // Human Rondel Move: never deferred — speaks immediately
        var humanFactoryMove = new GameActionDto
        {
            OrderIndex = 21,
            ActionType = "Move",
            Nation = Nation.China,
            PlayerName = "Alice",
            Metadata = JsonSerializer.Serialize(new RondelMoveMetadata { CurrentSlot = 1, TargetSlot = RondelData.FactorySlot, Cost = 0 })
        };
        var humanMoveImmediate = ActionSpeechFormatter.FormatBatchWithDeferredMove(
            new[] { humanFactoryMove },
            ref deferred,
            deferrablePlayerNames: botPlayers);
        Assert.Single(humanMoveImmediate);
        Assert.Equal("China moves to Factory.", humanMoveImmediate[0].Text);
        Assert.Null(deferred);

        // Different player's Investment never merges with another player's InvestorBonus
        var otherBuy = new GameActionDto
        {
            OrderIndex = 22,
            ActionType = "Investment",
            PlayerName = "Bob",
            Metadata = JsonSerializer.Serialize(new InvestmentMetadata { Nation = "India", Cost = 2 })
        };
        var unmerged = ActionSpeechFormatter.FormatBatch(new[] { humanBonus, otherBuy });
        Assert.Equal(2, unmerged.Count);
        Assert.Equal("Alice receives a 2 million investor bonus.", unmerged[0].Text);
        Assert.Equal("Bob buys India's 2 million bond.", unmerged[1].Text);
    }

    [Fact]
    public void DetectsHomeCityOccupationAndFreeingTransitionsWithoutFalsePositives()
    {
        var empty = new List<Unit>();

        // Friendly foreign army in Beijing does NOT occupy
        var friendlyInBeijing = new List<Unit>
        {
            new() { Nation = Nation.Russia, UnitType = UnitType.Army, TerritoryId = "Beijing", IsHostile = false }
        };
        Assert.Empty(ActionSpeechFormatter.FormatHomeOccupationChanges(empty, friendlyInBeijing));

        // Foreign army turning hostile (or entering hostilely) occupies Beijing
        var hostileInBeijing = new List<Unit>
        {
            new() { Nation = Nation.Russia, UnitType = UnitType.Army, TerritoryId = "Beijing", IsHostile = true }
        };
        var occupied = ActionSpeechFormatter.FormatHomeOccupationChanges(friendlyInBeijing, hostileInBeijing);
        Assert.Single(occupied);
        Assert.Equal("Russia occupies China's Beijing!", occupied[0].Text);
        Assert.Equal(SpeechPriority.High, occupied[0].Priority);

        // Second hostile occupier entering an already-occupied city does not re-announce occupation
        var twoOccupiers = new List<Unit>
        {
            new() { Nation = Nation.Russia, UnitType = UnitType.Army, TerritoryId = "Beijing", IsHostile = true },
            new() { Nation = Nation.India, UnitType = UnitType.Army, TerritoryId = "Beijing", IsHostile = true }
        };
        Assert.Empty(ActionSpeechFormatter.FormatHomeOccupationChanges(hostileInBeijing, twoOccupiers));

        // Removing only ONE of two hostile occupiers does NOT falsely announce Beijing is freed
        Assert.Empty(ActionSpeechFormatter.FormatHomeOccupationChanges(twoOccupiers, hostileInBeijing));

        // Removing the last hostile occupier (by battle, move out, or turning friendly) frees Beijing
        var freed = ActionSpeechFormatter.FormatHomeOccupationChanges(hostileInBeijing, friendlyInBeijing);
        Assert.Single(freed);
        Assert.Equal("China's Beijing is freed from occupation!", freed[0].Text);
        Assert.Equal(SpeechPriority.High, freed[0].Priority);

        // Own nation's hostile army in own home province never triggers occupation
        var ownHostileArmy = new List<Unit>
        {
            new() { Nation = Nation.China, UnitType = UnitType.Army, TerritoryId = "Beijing", IsHostile = true }
        };
        Assert.Empty(ActionSpeechFormatter.FormatHomeOccupationChanges(empty, ownHostileArmy));
    }

    [Fact]
    public void FormatsFifteenFlagCapRemovalAndMergesSkippedRondelOutcomes()
    {
        var actions = new List<GameActionDto>
        {
            new()
            {
                OrderIndex = 1,
                ActionType = "FlagPlacement",
                Nation = null,
                PlayerName = "Bot Alpha (RL-11)",
                Metadata = JsonSerializer.Serialize(new FlagPlacementMetadata
                {
                    TerritoryId = "Ukraine",
                    OldController = Nation.Europe,
                    NewController = null
                })
            },
            new()
            {
                OrderIndex = 2,
                ActionType = "Move",
                Nation = Nation.China,
                PlayerName = "Bot Bravo (RL-10)",
                Metadata = JsonSerializer.Serialize(new RondelMoveMetadata { CurrentSlot = 0, TargetSlot = RondelData.FactorySlot, Cost = 0 })
            },
            new()
            {
                OrderIndex = 3,
                ActionType = "FactoryNoFunds",
                Nation = Nation.China,
                PlayerName = "Bot Bravo (RL-10)"
            },
            new()
            {
                OrderIndex = 4,
                ActionType = "Move",
                Nation = Nation.India,
                PlayerName = "Bot Charlie (RL-9)",
                Metadata = JsonSerializer.Serialize(new RondelMoveMetadata { CurrentSlot = 0, TargetSlot = RondelData.ProductionSlot1, Cost = 2 })
            },
            new()
            {
                OrderIndex = 5,
                ActionType = "ProductionBlockaded",
                Nation = Nation.India,
                PlayerName = "Bot Charlie (RL-9)"
            }
        };

        var lines = ActionSpeechFormatter.FormatBatch(actions);

        Assert.Equal(3, lines.Count);
        Assert.Equal("Europe loses its flag in Ukraine.", lines[0].Text);
        Assert.Equal(SpeechPriority.High, lines[0].Priority);
        Assert.Equal("China cannot afford a factory.", lines[1].Text);
        Assert.Equal("India pays 2. India's production is blockaded.", lines[2].Text);
    }
}
