using System.Collections.Concurrent;
using System.Reflection;
using Imperial2030.Server.Services;
using Imperial2030.Server.Services.Bots;
using Imperial2030.Server.Services.Bots.Strategies;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Imperial2030.Tests;

/// <summary>
/// A new training episode has to start at the agent's first decision. Set-up hands the first turn to
/// the first governed nation (GameLifecycle), which is usually an opponent's; the reset used to return
/// that position with an all-false action mask, so the trainer sampled a meaningless action for it and
/// the step that followed was paid for the opponents' turns.
/// </summary>
public sealed class TrainingResetTests
{
    [Fact]
    public async Task EveryEpisodeStartsWithSomethingForTheAgentToDecide()
    {
        var server = NewServer();
        var sessions = (ConcurrentDictionary<string, TcpTrainingServer.TrainingSession>)typeof(TcpTrainingServer)
            .GetField("_sessions", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var reset = typeof(TcpTrainingServer).GetMethod("HandleResetAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        // Six seats, one nation each: the agent moves first in about one game in six, so twenty resets
        // all but certainly include games where it does not.
        for (int i = 0; i < 20; i++)
        {
            var request = new TcpTrainingServer.TcpRequest { Command = "reset", BotType = "RL-Reset", Opponents = ["Default"] };
            var start = await (Task<TcpTrainingServer.ResetResponse>)reset.Invoke(server, [request])!;
            try
            {
                Assert.Contains(true, start.ActionMask);
            }
            finally
            {
                RLBotStrategy.TrainingActionOverride.Value = null;
                sessions.TryRemove(start.SessionId, out _);
            }
        }
    }

    internal static TcpTrainingServer NewServer()
    {
        var hub = new Mock<IHubContext<Imperial2030.Server.Hubs.GameHub>>();
        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns(new Mock<IClientProxy>().Object);
        hub.Setup(h => h.Clients).Returns(clients.Object);
        // A game that ends inside a bot's Taxation asks for the notification service (BotService.BotTaxation).
        var scopeFactory = new Mock<IServiceScopeFactory>();
        scopeFactory.Setup(f => f.CreateScope()).Returns(() =>
        {
            var provider = new Mock<IServiceProvider>();
            provider.Setup(p => p.GetService(typeof(INotificationService))).Returns(new Mock<INotificationService>().Object);
            var scope = new Mock<IServiceScope>();
            scope.Setup(s => s.ServiceProvider).Returns(provider.Object);
            return scope.Object;
        });
        var strategies = new List<IBotStrategy> { new DefaultBotStrategy(), new RandomBotStrategy() };
        var botService = new BotService(scopeFactory.Object, hub.Object, strategies,
            NullLogger<BotService>.Instance) { SkipDelays = true };
        return new TcpTrainingServer(botService, NullLogger<TcpTrainingServer>.Instance);
    }
}
