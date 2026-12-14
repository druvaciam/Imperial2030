using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Imperial2030.Server.Configuration;
using Imperial2030.Server.Data;
using Imperial2030.Server.Hubs;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Imperial2030.Tests;

public class ObserverLimitTests
{
    private const long MiB = 1024L * 1024L;

    [Theory]
    [InlineData(1, 512, 16, 64)]       // RAM-bound tiny container
    [InlineData(1, 1024, 25, 100)]     // 1 vCPU / 1 GiB VPS
    [InlineData(2, 1834, 50, 200)]     // AWS t4g.small (2 vCPU / ~1.8 GiB)
    [InlineData(4, 4096, 100, 400)]    // 4 vCPU / 4 GiB VPS
    [InlineData(8, 16384, 200, 800)]   // 8 vCPU / 16 GiB host
    [InlineData(64, 65536, 500, 2000)] // Clamped at ceiling
    [InlineData(1, 128, 10, 25)]       // Clamped at floor
    public void ComputeForHardware_ScalesWithCpuAndMemoryWithinBounds(
        int cpus,
        long ramMiB,
        int expectedPerGame,
        int expectedTotal)
    {
        var limits = ObserverLimits.ComputeForHardware(cpus, ramMiB * MiB);

        Assert.Equal(expectedPerGame, limits.MaxObserversPerGame);
        Assert.Equal(expectedTotal, limits.MaxTotalObservers);
    }

    [Fact]
    public void ComputeForHardware_RespectsExplicitOverrides()
    {
        var limits = ObserverLimits.ComputeForHardware(2, 1834 * MiB, overridePerGame: 15, overrideTotal: 60);
        Assert.Equal(15, limits.MaxObserversPerGame);
        Assert.Equal(60, limits.MaxTotalObservers);

        // Overriding only MaxPerGame above autoTotal raises total to match so per-game cap is achievable.
        var highPerGame = ObserverLimits.ComputeForHardware(1, 1024 * MiB, overridePerGame: 150, overrideTotal: null);
        Assert.Equal(150, highPerGame.MaxObserversPerGame);
        Assert.Equal(150, highPerGame.MaxTotalObservers);
    }

    [Fact]
    public void PresenceTracker_EnforcesPerGameAndGlobalLimitsAndReleasesOnDisconnectOrRemove()
    {
        var tracker = new PresenceTracker(new ObserverLimits(maxObserversPerGame: 2, maxTotalObservers: 3));

        // Game 1 admits 2 distinct observers, rejects 3rd with PerGameLimitReached.
        Assert.True(tracker.TryAddObserver("g1", "u1", "c1", out int count1, out var r1));
        Assert.Equal(1, count1);
        Assert.Equal(ObserverRejectionReason.None, r1);

        Assert.True(tracker.TryAddObserver("g1", "u1", "c2", out int count2, out var r2)); // same user, 2nd tab still counts against connection cap
        Assert.Equal(1, count2); // distinct viewers = 1
        Assert.Equal(2, tracker.GetObserverConnectionCount("g1"));
        Assert.Equal(ObserverRejectionReason.None, r2);

        Assert.False(tracker.TryAddObserver("g1", "u2", "c3", out _, out var r3));
        Assert.Equal(ObserverRejectionReason.PerGameLimitReached, r3);

        // Game 2 admits 1 observer (total = 3), then rejects 2nd with ServerLimitReached.
        Assert.True(tracker.TryAddObserver("g2", "u3", "c4", out _, out _));
        Assert.Equal(3, tracker.TotalObserverConnectionCount);

        Assert.False(tracker.TryAddObserver("g2", "u4", "c5", out _, out var r5));
        Assert.Equal(ObserverRejectionReason.ServerLimitReached, r5);

        // Disconnecting c2 (even without prior UserConnected) releases slot in g1 and total.
        var (obsUpdates, _) = tracker.UserDisconnected("c2");
        Assert.Equal(1, obsUpdates["g1"]);
        Assert.Equal(1, tracker.GetObserverConnectionCount("g1"));
        Assert.Equal(2, tracker.TotalObserverConnectionCount);

        // Now g1 can admit u2.
        Assert.True(tracker.TryAddObserver("g1", "u2", "c3", out int countAfter, out _));
        Assert.Equal(2, countAfter);
        Assert.Equal(3, tracker.TotalObserverConnectionCount);

        // Deleting g1 releases all its connections from the global budget.
        tracker.RemoveGame("g1");
        Assert.Equal(0, tracker.GetObserverConnectionCount("g1"));
        Assert.Equal(1, tracker.TotalObserverConnectionCount);
    }

    [Fact]
    public async Task PresenceTracker_ParallelBurstJoins_NeverExceedsCap()
    {
        var tracker = new PresenceTracker(new ObserverLimits(maxObserversPerGame: 10, maxTotalObservers: 25));

        var tasks = Enumerable.Range(0, 50).Select(i => Task.Run(() =>
            tracker.TryAddObserver("g1", $"u{i}", $"c{i}", out _, out _))).ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(10, results.Count(ok => ok));
        Assert.Equal(10, tracker.GetObserverConnectionCount("g1"));
        Assert.Equal(10, tracker.TotalObserverConnectionCount);
    }

    [Fact]
    public async Task GameHub_SeatedPlayerAlwaysJoinsEvenWhenObserversFull_AndNonSeatedCannotSpoof()
    {
        var dbName = Guid.NewGuid().ToString();
        var gameId = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(dbName).Options;

        using (var seed = new ApplicationDbContext(options))
        {
            var game = new Game { Id = gameId, Name = "CapTest", Status = GameStatus.InProgress };
            seed.Games.Add(game);
            seed.Players.Add(new Player { GameId = gameId, UserId = "seated-player", IsBot = false });
            await seed.SaveChangesAsync();
        }

        var scopeFactory = new Mock<IServiceScopeFactory>();
        scopeFactory.Setup(f => f.CreateScope()).Returns(() =>
        {
            var scope = new Mock<IServiceScope>();
            var sp = new Mock<IServiceProvider>();
            sp.Setup(p => p.GetService(typeof(ApplicationDbContext))).Returns(new ApplicationDbContext(options));
            scope.Setup(s => s.ServiceProvider).Returns(sp.Object);
            return scope.Object;
        });

        var tracker = new PresenceTracker(new ObserverLimits(maxObserversPerGame: 1, maxTotalObservers: 1));
        var groups = new Mock<IGroupManager>();

        GameHub CreateHub(string connectionId, string? userId)
        {
            var ctx = new Mock<HubCallerContext>();
            ctx.Setup(c => c.ConnectionId).Returns(connectionId);
            ctx.Setup(c => c.UserIdentifier).Returns(userId);
            var clients = new Mock<IHubCallerClients>();
            clients.Setup(c => c.Group(It.IsAny<string>())).Returns(new Mock<IClientProxy>().Object);
            clients.Setup(c => c.All).Returns(new Mock<IClientProxy>().Object);
            return new GameHub(tracker, scopeFactory.Object)
            {
                Context = ctx.Object,
                Clients = clients.Object,
                Groups = groups.Object
            };
        }

        // First spectator fills the 1-observer cap.
        var obs1 = CreateHub("conn-obs-1", "guest-1");
        int count = await obs1.JoinGameGroup(gameId.ToString(), isObserver: true);
        Assert.Equal(1, count);

        // Second spectator is rejected with OBSERVER_LIMIT_GAME:1 and NOT added to SignalR group.
        var obs2 = CreateHub("conn-obs-2", "guest-2");
        var ex = await Assert.ThrowsAsync<HubException>(() => obs2.JoinGameGroup(gameId.ToString(), isObserver: true));
        Assert.StartsWith(GameConstants.ObserverLimitGamePrefix + "1", ex.Message);
        groups.Verify(g => g.AddToGroupAsync("conn-obs-2", gameId.ToString(), default), Times.Never);

        // A non-seated caller attempting to spoof isObserver: false is STILL treated as an observer and rejected.
        var spoofer = CreateHub("conn-spoof", "outsider");
        var spoofEx = await Assert.ThrowsAsync<HubException>(() => spoofer.JoinGameGroup(gameId.ToString(), isObserver: false));
        Assert.StartsWith(GameConstants.ObserverLimitGamePrefix + "1", spoofEx.Message);
        groups.Verify(g => g.AddToGroupAsync("conn-spoof", gameId.ToString(), default), Times.Never);

        // A real seated player is NEVER blocked even when the observer cap is full.
        var playerHub = CreateHub("conn-player", "seated-player");
        int obsSeenByPlayer = await playerHub.JoinGameGroup(gameId.ToString(), isObserver: false);
        Assert.Equal(1, obsSeenByPlayer);
        Assert.True(tracker.IsUserActiveInGame(gameId.ToString(), "seated-player"));
        groups.Verify(g => g.AddToGroupAsync("conn-player", gameId.ToString(), default), Times.Once);

        // Leaving releases the observer slot so obs2 can now join.
        await obs1.LeaveGameGroup(gameId.ToString(), isObserver: true);
        int countAfterLeave = await obs2.JoinGameGroup(gameId.ToString(), isObserver: true);
        Assert.Equal(1, countAfterLeave);
    }
}
