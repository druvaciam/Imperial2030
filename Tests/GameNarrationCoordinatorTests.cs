using System.Text.Json;
using Imperial2030.Client.Services;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Microsoft.JSInterop;
using Moq;
using Xunit;

namespace Tests;

public class GameNarrationCoordinatorTests
{
    private static async Task<(VoiceNarrationService Voice, List<string> Spoken)> CreateVoiceAsync(Func<int>? pendingCountProvider = null)
    {
        var spoken = new List<string>();
        var js = new Mock<IJSRuntime>();

        js.Setup(j => j.InvokeAsync<bool>("imperialVoice.isSpeechSupported", It.IsAny<object?[]>()))
            .ReturnsAsync(true);
        js.Setup(j => j.InvokeAsync<VoiceSettings>("imperialVoice.getSettings", It.IsAny<object?[]>()))
            .ReturnsAsync(new VoiceSettings { Enabled = true });
        js.Setup(j => j.InvokeAsync<KokoroEngineStatus>("imperialVoice.getKokoroStatus", It.IsAny<object?[]>()))
            .ReturnsAsync(new KokoroEngineStatus());
        js.Setup(j => j.InvokeAsync<int>("imperialVoice.getKokoroEstimatedMb", It.IsAny<object?[]>()))
            .ReturnsAsync(93);
        js.Setup(j => j.InvokeAsync<List<VoiceOption>>("imperialVoice.getKokoroVoices", It.IsAny<object?[]>()))
            .ReturnsAsync(new List<VoiceOption>());
        js.Setup(j => j.InvokeAsync<List<VoiceOption>>("imperialVoice.getBrowserVoices", It.IsAny<object?[]>()))
            .ReturnsAsync(new List<VoiceOption>());
        js.Setup(j => j.InvokeAsync<int>("imperialVoice.getPendingCount", It.IsAny<object?[]>()))
            .ReturnsAsync(() => pendingCountProvider?.Invoke() ?? 0);
        js.Setup(j => j.InvokeAsync<int>("imperialVoice.enqueueBatch", It.IsAny<object?[]>()))
            .Callback<string, object?[]>((_, args) =>
            {
                if (args.Length > 0 && args[0] is Array batch)
                {
                    foreach (var item in batch)
                    {
                        var textProp = item?.GetType().GetProperty("text");
                        if (textProp?.GetValue(item) is string text)
                        {
                            spoken.Add(text);
                        }
                    }
                }
            })
            .ReturnsAsync(() => pendingCountProvider?.Invoke() ?? 0);

        var voice = new VoiceNarrationService(js.Object);
        await voice.InitializeAsync();
        return (voice, spoken);
    }

    private static GameDetailDto BuildSnapshot(
        List<PlayerDto> players,
        List<GameActionDto> actions,
        bool isInvestorTurn = false,
        Guid? actingPlayerId = null) => new()
    {
        Id = Guid.NewGuid(),
        Status = GameStatus.InProgress,
        Players = players,
        NationStates = new List<NationStateDto>(),
        Actions = actions,
        IsInvestorTurn = isInvestorTurn,
        ActingPlayerId = actingPlayerId
    };

    [Fact]
    public async Task ReplayCombinesMoveAndProductionAndInvestorBonusEvenWhenPlayersHaveIsBotFalse()
    {
        var (voice, spoken) = await CreateVoiceAsync();
        await using var coordinator = new GameNarrationCoordinator(voice);

        var bot1Id = Guid.NewGuid();
        var bot2Id = Guid.NewGuid();
        // Replay sessions deliberately keep IsBot = false so BotService never runs against them.
        var players = new List<PlayerDto>
        {
            new() { Id = bot1Id, UserName = "Greedy Bot 1", IsBot = false },
            new() { Id = bot2Id, UserName = "Default Bot 2", IsBot = false }
        };

        var baseline = BuildSnapshot(players, new List<GameActionDto>
        {
            new() { OrderIndex = 1, ActionType = "StartGame", PlayerName = GameConstants.SystemPlayerName }
        });
        coordinator.ProcessDelta(null, baseline, null, isReplayUpdate: true, () => players, _ => 0, replayPacingMs: 2500);

        var moveAction = new GameActionDto
        {
            OrderIndex = 2,
            ActionType = "Move",
            Nation = Nation.Brazil,
            PlayerName = "Default Bot 2",
            Metadata = JsonSerializer.Serialize(new RondelMoveMetadata { CurrentSlot = RondelData.ManeuverSlot2, TargetSlot = RondelData.ProductionSlot1, Cost = 0 })
        };
        var prodAction = new GameActionDto
        {
            OrderIndex = 3,
            ActionType = "Production",
            Nation = Nation.Brazil,
            PlayerName = "Default Bot 2",
            Metadata = JsonSerializer.Serialize(new ProductionMetadata
            {
                ProducedCount = 4,
                Units = new()
                {
                    new() { TerritoryId = "Brasilia", UnitType = UnitType.Army },
                    new() { TerritoryId = "RioDeJaneiro", UnitType = UnitType.Fleet },
                    new() { TerritoryId = "Manaus", UnitType = UnitType.Army },
                    new() { TerritoryId = "Fortaleza", UnitType = UnitType.Fleet }
                }
            })
        };

        // Step 1: Move arrives alone during unpaused replay -> held waiting for Production
        var snap1 = BuildSnapshot(players, new List<GameActionDto> { baseline.Actions[0], moveAction });
        coordinator.ProcessDelta(baseline, snap1, null, isReplayUpdate: true, () => players, _ => 0, replayPacingMs: 2500);
        await Task.Delay(300);
        Assert.Empty(spoken);

        // Step 2: Production arrives -> merges into one sentence
        var snap2 = BuildSnapshot(players, new List<GameActionDto> { baseline.Actions[0], moveAction, prodAction });
        coordinator.ProcessDelta(snap1, snap2, null, isReplayUpdate: true, () => players, _ => 0, replayPacingMs: 2500);
        await Task.Delay(300);
        Assert.Single(spoken);
        Assert.Equal("Brazil produces 4 units.", spoken[0]);

        // Step 3: InvestorBonus arrives -> held waiting for Investment in replay
        var bonusAction = new GameActionDto
        {
            OrderIndex = 4,
            ActionType = "InvestorBonus",
            PlayerName = "Greedy Bot 1",
            Metadata = JsonSerializer.Serialize(new InvestorMetadata { Type = "InvestorBonus", PaidAmount = 2 })
        };
        var buyAction = new GameActionDto
        {
            OrderIndex = 5,
            ActionType = "Investment",
            PlayerName = "Greedy Bot 1",
            Metadata = JsonSerializer.Serialize(new InvestmentMetadata { Nation = "Russia", Cost = 4 })
        };

        var snap3 = BuildSnapshot(players, new List<GameActionDto>(snap2.Actions) { bonusAction }, isInvestorTurn: true, actingPlayerId: bot1Id);
        coordinator.ProcessDelta(snap2, snap3, null, isReplayUpdate: true, () => players, _ => 0, replayPacingMs: 5000);
        await Task.Delay(300);
        Assert.Single(spoken); // Still held

        var snap4 = BuildSnapshot(players, new List<GameActionDto>(snap3.Actions) { buyAction }, isInvestorTurn: false);
        coordinator.ProcessDelta(snap3, snap4, null, isReplayUpdate: true, () => players, _ => 0, replayPacingMs: 5000);
        await Task.Delay(300);
        Assert.Equal(2, spoken.Count);
        Assert.Equal("Greedy Bot 1 takes the 2 million bonus and buys Russia's 4 million bond.", spoken[1]);
    }

    [Fact]
    public async Task LiveGameNeverDefersHumanActionsButPromptlyCombinesBotFollowUpsEvenWhenQueueIsBusy()
    {
        int pending = 3; // Above CatchUpPendingThreshold (2) to exercise catch-up batching
        var (voice, spoken) = await CreateVoiceAsync(() => pending);
        await using var coordinator = new GameNarrationCoordinator(voice);

        var humanId = Guid.NewGuid();
        var botId = Guid.NewGuid();
        var players = new List<PlayerDto>
        {
            new() { Id = humanId, UserName = "Alice", IsBot = false },
            new() { Id = botId, UserName = "Default Bot 2", IsBot = true }
        };

        var baseline = BuildSnapshot(players, new List<GameActionDto>
        {
            new() { OrderIndex = 1, ActionType = "StartGame", PlayerName = GameConstants.SystemPlayerName }
        });
        coordinator.ProcessDelta(null, baseline, null, isReplayUpdate: false, () => players, _ => 0);

        // Human Rondel Move speaks immediately (never deferred, never delayed by catch-up window)
        var humanMove = new GameActionDto
        {
            OrderIndex = 2,
            ActionType = "Move",
            Nation = Nation.China,
            PlayerName = "Alice",
            Metadata = JsonSerializer.Serialize(new RondelMoveMetadata { CurrentSlot = 0, TargetSlot = RondelData.FactorySlot, Cost = 0 })
        };
        var snap1 = BuildSnapshot(players, new List<GameActionDto> { baseline.Actions[0], humanMove });
        coordinator.ProcessDelta(baseline, snap1, null, isReplayUpdate: false, () => players, _ => 0);
        await Task.Delay(300);
        Assert.Single(spoken);
        Assert.Equal("China moves to Factory.", spoken[0]);

        // Bot Rondel Move defers, and its follow-up Production merges promptly at 150ms (not 1200ms)
        pending = 0; // Start clear so Move defers quickly at 150ms
        voice.OnPendingCountChanged(0);
        var botMove = new GameActionDto
        {
            OrderIndex = 3,
            ActionType = "Move",
            Nation = Nation.Brazil,
            PlayerName = "Default Bot 2",
            Metadata = JsonSerializer.Serialize(new RondelMoveMetadata { CurrentSlot = RondelData.ManeuverSlot2, TargetSlot = RondelData.ProductionSlot1, Cost = 0 })
        };
        var snap2 = BuildSnapshot(players, new List<GameActionDto>(snap1.Actions) { botMove });
        coordinator.ProcessDelta(snap1, snap2, null, isReplayUpdate: false, () => players, _ => 0);
        await Task.Delay(300);
        Assert.Single(spoken); // Deferred

        pending = 3; // Queue now busy when Production arrives; urgentFlush + timer cancel should merge in ~150ms
        voice.OnPendingCountChanged(3);
        var botProd = new GameActionDto
        {
            OrderIndex = 4,
            ActionType = "Production",
            Nation = Nation.Brazil,
            PlayerName = "Default Bot 2",
            Metadata = JsonSerializer.Serialize(new ProductionMetadata
            {
                ProducedCount = 4,
                Units = new()
                {
                    new() { TerritoryId = "Brasilia", UnitType = UnitType.Army },
                    new() { TerritoryId = "RioDeJaneiro", UnitType = UnitType.Fleet },
                    new() { TerritoryId = "Manaus", UnitType = UnitType.Army },
                    new() { TerritoryId = "Fortaleza", UnitType = UnitType.Fleet }
                }
            })
        };
        var snap3 = BuildSnapshot(players, new List<GameActionDto>(snap2.Actions) { botProd });
        coordinator.ProcessDelta(snap2, snap3, null, isReplayUpdate: false, () => players, _ => 0);
        await Task.Delay(350);
        Assert.Equal(2, spoken.Count);
        Assert.Equal("Brazil produces 4 units.", spoken[1]);
    }

    [Fact]
    public async Task VoicesHomeCityOccupationAndFreeingEvenInKeyEventsOnlyMode()
    {
        var (voice, spoken) = await CreateVoiceAsync();
        voice.Settings.KeyEventsOnly = true;
        await using var coordinator = new GameNarrationCoordinator(voice);

        var gameId = Guid.NewGuid();
        var players = new List<PlayerDto>
        {
            new() { Id = Guid.NewGuid(), UserName = "Bot Alpha (RL-11)", IsBot = true },
            new() { Id = Guid.NewGuid(), UserName = "Bot Bravo (RL-10)", IsBot = true }
        };

        GameDetailDto MakeState(List<GameActionDto> actions, List<Unit> units) => new()
        {
            Id = gameId,
            Status = GameStatus.InProgress,
            Players = players,
            NationStates = new List<NationStateDto>(),
            Actions = actions,
            Units = units
        };

        var start = new GameActionDto { OrderIndex = 1, ActionType = "StartGame", PlayerName = GameConstants.SystemPlayerName };
        var baseline = MakeState(new List<GameActionDto> { start }, new List<Unit>
        {
            new() { Nation = Nation.India, UnitType = UnitType.Army, TerritoryId = "NewDelhi", IsHostile = false }
        });
        coordinator.ProcessDelta(null, baseline, null, isReplayUpdate: false, () => players, _ => 0);

        // India moves hostile army into China's Urumqi (MoveArmy itself is filtered in KeyEventsOnly,
        // but the home-city occupation still speaks at High priority).
        var occupyMove = new GameActionDto
        {
            OrderIndex = 2,
            ActionType = "MoveArmy",
            Nation = Nation.India,
            PlayerName = "Bot Alpha (RL-11)",
            Metadata = JsonSerializer.Serialize(new ActionMetadata { FromTerritoryId = "NewDelhi", ToTerritoryId = "Urumqi", IsHostileMove = true })
        };
        var occupiedSnap = MakeState(new List<GameActionDto> { start, occupyMove }, new List<Unit>
        {
            new() { Nation = Nation.India, UnitType = UnitType.Army, TerritoryId = "Urumqi", IsHostile = true }
        });
        coordinator.ProcessDelta(baseline, occupiedSnap, null, isReplayUpdate: false, () => players, _ => 0);
        await Task.Delay(300);
        Assert.Single(spoken);
        Assert.Equal("India occupies China's Urumqi!", spoken[0]);

        // India's army turns friendly in Urumqi (ToggleHostility is filtered in KeyEventsOnly,
        // but freeing Urumqi from occupation still speaks at High priority).
        var toggleFriendly = new GameActionDto
        {
            OrderIndex = 3,
            ActionType = "ToggleHostility",
            Nation = Nation.India,
            PlayerName = "Bot Alpha (RL-11)",
            Metadata = JsonSerializer.Serialize(new HostilityMetadata { TerritoryId = "Urumqi", UnitType = UnitType.Army, IsHostile = false })
        };
        var freedSnap = MakeState(new List<GameActionDto> { start, occupyMove, toggleFriendly }, new List<Unit>
        {
            new() { Nation = Nation.India, UnitType = UnitType.Army, TerritoryId = "Urumqi", IsHostile = false }
        });
        coordinator.ProcessDelta(occupiedSnap, freedSnap, null, isReplayUpdate: false, () => players, _ => 0);
        await Task.Delay(300);
        Assert.Equal(2, spoken.Count);
        Assert.Equal("China's Urumqi is freed from occupation!", spoken[1]);
    }
}
