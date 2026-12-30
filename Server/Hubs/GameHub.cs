using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Imperial2030.Server.Data;
using Imperial2030.Server.Services;
using Imperial2030.Shared.Constants;
using System.Security.Claims;
using System.Threading.Tasks;

namespace Imperial2030.Server.Hubs;

public class GameHub : Hub
{
    private readonly PresenceTracker _presenceTracker;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly BotVoiceHoldTracker? _voiceHoldTracker;

    public GameHub(
        PresenceTracker presenceTracker,
        IServiceScopeFactory scopeFactory,
        BotVoiceHoldTracker? voiceHoldTracker = null)
    {
        _presenceTracker = presenceTracker;
        _scopeFactory = scopeFactory;
        _voiceHoldTracker = voiceHoldTracker;
    }

    /// <summary>
    /// Verifies that <paramref name="gameId"/> names a real game and whether <paramref name="userId"/>
    /// is actually seated as a non-bot player in it.
    ///
    /// PresenceTracker keys off this string, so without the existence check any caller could grow a
    /// process-lifetime singleton without bound by joining invented ids. Checking seated membership on
    /// the server also prevents a spectator from spoofing <c>isObserver: false</c> to bypass the
    /// hardware-scaled observer cap.
    /// </summary>
    private async Task<(bool Exists, bool IsSeatedPlayer)> ResolveGameMembershipAsync(string gameId, string? userId)
    {
        if (!System.Guid.TryParse(gameId, out var parsed)) return (false, false);

        using var scope = _scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var gameExists = await context.Games.AsNoTracking().AnyAsync(g => g.Id == parsed);
        if (!gameExists) return (false, false);

        if (string.IsNullOrEmpty(userId)) return (true, false);

        bool isSeated = await context.Players.AsNoTracking()
            .AnyAsync(p => p.GameId == parsed && !p.IsBot && p.UserId == userId);
        return (true, isSeated);
    }

    public override async Task OnConnectedAsync()
    {
        var userId = Context.UserIdentifier ?? Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!string.IsNullOrEmpty(userId))
        {
            bool wasOnline = _presenceTracker.IsUserOnline(userId);
            _presenceTracker.UserConnected(userId, Context.ConnectionId);

            if (!wasOnline)
            {
                await Clients.All.SendAsync("UserPresenceChanged", userId, true);
            }
        }
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        _voiceHoldTracker?.ClearConnection(Context.ConnectionId);
        var userId = Context.UserIdentifier ?? Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        
        var (observerUpdates, playerUpdates) = _presenceTracker.UserDisconnected(Context.ConnectionId);
        foreach (var update in observerUpdates)
        {
            await Clients.Group(update.Key).SendAsync("ObserverCountChanged", update.Value);
        }
        foreach (var update in playerUpdates)
        {
            foreach (var pUserId in update.Value)
            {
                bool stillActive = _presenceTracker.IsUserActiveInGame(update.Key, pUserId);
                await Clients.Group(update.Key).SendAsync("PlayerActiveChanged", pUserId, stillActive);
            }
        }

        if (!string.IsNullOrEmpty(userId) && !_presenceTracker.IsUserOnline(userId))
        {
            await Clients.All.SendAsync("UserPresenceChanged", userId, false);
        }

        await base.OnDisconnectedAsync(exception);
    }

    public async Task<int> JoinGameGroup(string gameId, bool isObserver = false)
    {
        var userId = Context.UserIdentifier ?? Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var (exists, isSeatedPlayer) = await ResolveGameMembershipAsync(gameId, userId);
        if (!exists) return 0;

        bool treatAsObserver = isObserver || !isSeatedPlayer;

        if (treatAsObserver)
        {
            string observerKey = !string.IsNullOrEmpty(userId) ? userId : $"anon:{Context.ConnectionId}";
            if (!_presenceTracker.TryAddObserver(gameId, observerKey, Context.ConnectionId, out int observerCount, out var reason))
            {
                string errorMessage = reason == ObserverRejectionReason.ServerLimitReached
                    ? $"{GameConstants.ObserverLimitServerPrefix}{_presenceTracker.Limits.MaxTotalObservers}"
                    : $"{GameConstants.ObserverLimitGamePrefix}{_presenceTracker.Limits.MaxObserversPerGame}";
                throw new HubException(errorMessage);
            }

            await Groups.AddToGroupAsync(Context.ConnectionId, gameId);
            await Clients.Group(gameId).SendAsync("ObserverCountChanged", observerCount);
            return observerCount;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, gameId);
        _presenceTracker.AddActivePlayer(gameId, userId!, Context.ConnectionId);
        int currentObservers = _presenceTracker.GetObserverCount(gameId);
        await Clients.Group(gameId).SendAsync("PlayerActiveChanged", userId!, true);
        return currentObservers;
    }

    public async Task LeaveGameGroup(string gameId, bool isObserver = false)
    {
        _voiceHoldTracker?.ClearConnection(Context.ConnectionId);
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, gameId);
        var userId = Context.UserIdentifier ?? Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        if (_presenceTracker.TryRemoveObserver(gameId, Context.ConnectionId, out int observerCount))
        {
            await Clients.Group(gameId).SendAsync("ObserverCountChanged", observerCount);
            return;
        }

        if (!isObserver && !string.IsNullOrEmpty(userId))
        {
            _presenceTracker.RemoveActivePlayer(gameId, userId, Context.ConnectionId);
            bool stillActive = _presenceTracker.IsUserActiveInGame(gameId, userId);
            await Clients.Group(gameId).SendAsync("PlayerActiveChanged", userId, stillActive);
        }
    }

    /// <summary>
    /// Lets an active seated human player signal that client-side voice narration is falling behind
    /// so <see cref="BotService"/> briefly pauses before starting the next bot's Rondel move.
    /// Observers and non-seated callers are ignored.
    /// </summary>
    public void SetVoiceNarrationBusy(string gameId, bool isBehind)
    {
        if (_voiceHoldTracker == null || !System.Guid.TryParse(gameId, out var parsed)) return;

        if (!isBehind)
        {
            _voiceHoldTracker.SetHold(parsed, Context.ConnectionId, isBehind: false);
            return;
        }

        var userId = Context.UserIdentifier ?? Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userId) || !_presenceTracker.IsUserActiveInGame(gameId, userId))
            return;

        _voiceHoldTracker.SetHold(parsed, Context.ConnectionId, isBehind: true);
    }
}
