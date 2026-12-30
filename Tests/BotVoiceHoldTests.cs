using System.Diagnostics;
using System.Security.Claims;
using Imperial2030.Server.Data;
using Imperial2030.Server.Hubs;
using Imperial2030.Server.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Imperial2030.Tests;

public class BotVoiceHoldTests
{
    [Fact]
    public async Task WaitUntilClearReleasesImmediatelyWhenHoldCleared()
    {
        var tracker = new BotVoiceHoldTracker();
        var gameId = Guid.NewGuid();
        tracker.SetHold(gameId, "conn-1", isBehind: true, leaseDuration: TimeSpan.FromSeconds(10));

        Assert.True(tracker.HasActiveHold(gameId));

        var sw = Stopwatch.StartNew();
        var waitTask = tracker.WaitUntilClearAsync(gameId, maxWait: TimeSpan.FromSeconds(5));

        await Task.Delay(80);
        Assert.False(waitTask.IsCompleted);

        tracker.SetHold(gameId, "conn-1", isBehind: false);
        await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        sw.Stop();

        Assert.False(tracker.HasActiveHold(gameId));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"Expected prompt release, got {sw.Elapsed}");
    }

    [Fact]
    public async Task WaitUntilClearReleasesOnDisconnectAndMultiPlayerLastClear()
    {
        var tracker = new BotVoiceHoldTracker();
        var gameId = Guid.NewGuid();
        tracker.SetHold(gameId, "conn-1", isBehind: true, leaseDuration: TimeSpan.FromSeconds(10));
        tracker.SetHold(gameId, "conn-2", isBehind: true, leaseDuration: TimeSpan.FromSeconds(10));

        var waitTask = tracker.WaitUntilClearAsync(gameId, maxWait: TimeSpan.FromSeconds(5));

        tracker.ClearConnection("conn-1");
        await Task.Delay(60);
        Assert.True(tracker.HasActiveHold(gameId));
        Assert.False(waitTask.IsCompleted);

        tracker.ClearConnection("conn-2");
        await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(tracker.HasActiveHold(gameId));
    }

    [Fact]
    public async Task WaitUntilClearAutoReleasesOnLeaseExpiryAndRespectsMaxWaitCap()
    {
        var tracker = new BotVoiceHoldTracker();
        var gameId = Guid.NewGuid();

        // Short lease auto-expiry
        tracker.SetHold(gameId, "conn-exp", isBehind: true, leaseDuration: TimeSpan.FromMilliseconds(120));
        var swLease = Stopwatch.StartNew();
        await tracker.WaitUntilClearAsync(gameId, maxWait: TimeSpan.FromSeconds(5));
        swLease.Stop();
        Assert.False(tracker.HasActiveHold(gameId));
        Assert.True(swLease.Elapsed >= TimeSpan.FromMilliseconds(90) && swLease.Elapsed < TimeSpan.FromSeconds(2));

        // Long lease capped by maxWait
        tracker.SetHold(gameId, "conn-cap", isBehind: true, leaseDuration: TimeSpan.FromSeconds(30));
        var swCap = Stopwatch.StartNew();
        await tracker.WaitUntilClearAsync(gameId, maxWait: TimeSpan.FromMilliseconds(150));
        swCap.Stop();
        Assert.True(swCap.Elapsed >= TimeSpan.FromMilliseconds(120) && swCap.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void GameHubSetVoiceNarrationBusyAllowsSeatedActivePlayerAndIgnoresObserver()
    {
        var presence = new PresenceTracker();
        var voiceHolds = new BotVoiceHoldTracker();
        var scopeFactory = new Mock<IServiceScopeFactory>();
        var gameId = Guid.NewGuid();

        // Seated active player
        presence.AddActivePlayer(gameId.ToString(), "player-user", "conn-player");

        var playerCtx = new Mock<HubCallerContext>();
        playerCtx.SetupGet(c => c.ConnectionId).Returns("conn-player");
        playerCtx.SetupGet(c => c.UserIdentifier).Returns("player-user");
        playerCtx.SetupGet(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "player-user") })));

        var playerHub = new GameHub(presence, scopeFactory.Object, voiceHolds) { Context = playerCtx.Object };
        playerHub.SetVoiceNarrationBusy(gameId.ToString(), true);
        Assert.True(voiceHolds.HasActiveHold(gameId));

        playerHub.SetVoiceNarrationBusy(gameId.ToString(), false);
        Assert.False(voiceHolds.HasActiveHold(gameId));

        // Observer / non-seated user cannot set a hold
        var obsCtx = new Mock<HubCallerContext>();
        obsCtx.SetupGet(c => c.ConnectionId).Returns("conn-obs");
        obsCtx.SetupGet(c => c.UserIdentifier).Returns("observer-user");
        obsCtx.SetupGet(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "observer-user") })));

        var obsHub = new GameHub(presence, scopeFactory.Object, voiceHolds) { Context = obsCtx.Object };
        obsHub.SetVoiceNarrationBusy(gameId.ToString(), true);
        Assert.False(voiceHolds.HasActiveHold(gameId));
    }
}
