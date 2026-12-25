using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Imperial2030.Server.Engine;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Server.Services.Bots.Strategies;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Xunit;

namespace Imperial2030.Tests;

public class RLBotFallbackTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    private string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "imperial-rl-fallback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    private static (Game Game, Player Bot, NationState Nation) CreateStartedGame(string botType)
    {
        var game = new Game
        {
            Id = Guid.NewGuid(),
            Name = "Fallback Test",
            Status = GameStatus.Lobby,
            MaxPlayers = 6
        };
        for (int i = 0; i < 6; i++)
        {
            game.Players.Add(new Player
            {
                Id = Guid.NewGuid(),
                GameId = game.Id,
                IsBot = true,
                BotType = i == 0 ? botType : "Default",
                BotName = $"Bot {i + 1}"
            });
        }

        var started = GameLifecycle.Start(null, game, forcedDistribution: null, GameConstants.SystemPlayerName);
        Assert.True(started.Ok, started.Error);

        var bot = game.Players.First();
        var ns = game.NationStates.First(n => n.ControllerId == bot.Id);
        game.CurrentTurnNation = ns.Nation;
        return (game, bot, ns);
    }

    [Fact]
    public void RlBest_LoadsConfiguredTargetModel_AndRunsInference()
    {
        var strategy = new RLBotStrategy(GameConstants.BestRlBotType);

        Assert.NotNull(strategy.LoadedModelPath);
        Assert.Equal($"{BotTypeCatalog.BestRlModelTarget}.onnx", Path.GetFileName(strategy.LoadedModelPath));

        var (game, bot, ns) = CreateStartedGame(GameConstants.BestRlBotType);
        var scores = Enumerable.Range(0, RondelData.SlotCount)
            .Select(slot => strategy.ScoreRondelSlot(slot, game, ns, bot, factories: 2, units: 0))
            .ToArray();

        Assert.Equal(1, scores.Count(s => s > 0));
    }

    [Theory]
    [InlineData("RL")]
    [InlineData("RL-2")]
    [InlineData("RL-3")]
    [InlineData("RL-4")]
    [InlineData("RL-7")]
    [InlineData("RL-999")]
    public void MissingRlModel_FallsBackToRlBest_AndRunsInference(string missingBotType)
    {
        var strategy = new RLBotStrategy(missingBotType);

        Assert.Equal(missingBotType, strategy.Name);
        Assert.NotNull(strategy.LoadedModelPath);
        Assert.Equal($"{BotTypeCatalog.BestRlModelTarget}.onnx", Path.GetFileName(strategy.LoadedModelPath));

        var (game, bot, ns) = CreateStartedGame(missingBotType);
        var scores = Enumerable.Range(0, RondelData.SlotCount)
            .Select(slot => strategy.ScoreRondelSlot(slot, game, ns, bot, factories: 2, units: 0))
            .ToArray();

        Assert.Equal(1, scores.Count(s => s > 0));
    }

    [Fact]
    public void MissingRlModel_WhenBestTargetAbsent_FallsBackToHighestPresentModel()
    {
        string tempDir = CreateTempDir();
        foreach (var model in new[] { "RL-5", "RL-6" })
        {
            string srcOnnx = Path.Combine(AppContext.BaseDirectory, $"{model}.onnx");
            string srcData = Path.Combine(AppContext.BaseDirectory, $"{model}.onnx.data");
            Assert.True(File.Exists(srcOnnx), $"Expected {srcOnnx} in test output directory.");
            File.Copy(srcOnnx, Path.Combine(tempDir, $"{model}.onnx"));
            if (File.Exists(srcData))
            {
                File.Copy(srcData, Path.Combine(tempDir, $"{model}.onnx.data"));
            }
        }

        var strategy = new RLBotStrategy("RL-7", modelDirectory: tempDir);

        Assert.NotNull(strategy.LoadedModelPath);
        Assert.Equal("RL-6.onnx", Path.GetFileName(strategy.LoadedModelPath));
    }

    [Fact]
    public void MissingRlModel_WhenNoModelsExist_DegradesGracefullyWithoutThrowing()
    {
        string emptyDir = CreateTempDir();

        var strategy = new RLBotStrategy("RL-7", modelDirectory: emptyDir);

        Assert.Null(strategy.LoadedModelPath);
    }

    [Fact]
    public void NonRlSyntheticName_DoesNotLoadRlBestFallback()
    {
        var strategy = new RLBotStrategy("StateVectorParity-NoModel");

        Assert.Null(strategy.LoadedModelPath);
    }
}
