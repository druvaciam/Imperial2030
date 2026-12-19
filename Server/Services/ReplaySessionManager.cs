using System.Collections.Concurrent;
using System.Text.Json;
using Imperial2030.Server.Data;
using Imperial2030.Server.Helpers;
using Imperial2030.Server.Models;
using Imperial2030.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Imperial2030.Server.Services;

public class ReplaySession
{
    public required Guid Id { get; init; }
    public required Guid SourceGameId { get; init; }
    public string SourceGameName { get; init; } = "Replay";
    public required Guid ReplayGameId { get; init; }
    public required ApplicationDbContext Context { get; set; }
    public required List<GameActionDto> Actions { get; init; }
    public int CurrentActionIndex { get; set; } = -1;

    /// <summary>
    /// Delay between visibly-applied actions, per session rather than per manager: each viewer sets
    /// their own playback speed and must not change anyone else's. Seeded from the manager's
    /// <see cref="ReplaySessionManager.PacingMs"/> when the session starts.
    /// </summary>
    public int PacingMs { get; set; } = Imperial2030.Shared.Constants.ReplaySpeed.DefaultPacingMs;

    public bool IsPaused { get; set; }
    public bool IsComplete { get; set; }
    public bool IsStopped { get; set; }
    public string? ErrorMessage { get; set; }
    public GameDetailDto? LatestSnapshot { get; set; }
    public CancellationTokenSource Cts { get; set; } = new();
    public Task? LoopTask { get; set; }
    public DateTime LastAccessedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Serializes lifecycle transitions (Seek, Reset, Stop) on this session so two concurrent requests
    /// cannot interleave stopping the background loop and disposing/re-seeding the InMemory DbContext.
    /// </summary>
    internal SemaphoreSlim LifecycleLock { get; } = new(1, 1);

    /// <summary>
    /// Who asked for this session, for per-caller admission accounting. Opaque to this class — the
    /// controller decides what identifies a caller (today, the remote address).
    /// </summary>
    public required string OwnerKey { get; init; }
}

/// <summary>Why <see cref="ReplaySessionManager.StartReplayAsync"/> did or did not create a session.</summary>
public enum ReplayAdmission
{
    Accepted,

    /// <summary>The server is already running its maximum number of concurrent replay sessions.</summary>
    ServerAtCapacity,

    /// <summary>This caller already holds their maximum number of concurrent sessions.</summary>
    CallerAtCapacity
}

public readonly record struct StartReplayResult(Guid? SessionId, ReplayAdmission Admission);

/// <summary>
/// Owns "Start Replay" playback sessions: purely in-memory, ephemeral reconstructions of a finished game's
/// board that a viewer can watch play out turn-by-turn (paced, pausable, resettable). Mirrors the RL
/// training server's own pattern (Server/Program.cs's `opt.UseInMemoryDatabase("TrainingDB")` for
/// `--training` mode) — a real ApplicationDbContext/controllers, just backed by an EF InMemory provider
/// instead of the production database, so nothing here ever touches a real Game/Player/Unit row. A session
/// is never a real Game.Id — every method here keys off a synthetic replaySessionId instead.
///
/// The replay loop runs as fire-and-forget background work outliving the HTTP request that started it, so
/// (like BotService.TriggerBotTurn) it resolves its own dependencies from a fresh IServiceScopeFactory scope
/// rather than capturing the request-scoped services of whichever controller called StartReplayAsync —
/// those get disposed the moment that HTTP request ends.
/// </summary>
public class ReplaySessionManager : IDisposable
{
    // Starting pace for newly created sessions. Settable (not const) so tests can fast-forward it,
    // mirroring BotService.SkipDelays. A viewer's own speed choice then lives on ReplaySession.PacingMs;
    // this stays the default every session begins at.
    public int PacingMs { get; set; } = Shared.Constants.ReplaySpeed.DefaultPacingMs;

    // The per-step delay is served in slices this long rather than one Task.Delay(PacingMs), so changing
    // speed mid-beat takes effect within a slice instead of after the current (up to 10s) wait finishes.
    private const int PacingSliceMs = 100;

    // How often the loop re-checks a paused session for resumption.
    private const int PauseCheckMs = 200;

    // Fast-forwarded actions during SeekAsync execute within milliseconds and would otherwise all carry
    // fresh UtcNow timestamps, causing GameMap's 11-second recent-action lookback to draw every
    // historical move arrow and battle at once. Backdating them keeps OrderIndex intact while keeping
    // the jumped-to snapshot visually clean.
    private static readonly TimeSpan FastForwardActionBackdate = TimeSpan.FromHours(1);

    // How long a session may go untouched before it's evicted. StopAsync (the viewer clicking "Exit Replay",
    // or GameRoom.razor's DisposeAsync on navigating away) is only ever best-effort: a closed laptop, a
    // crashed tab or a dropped connection never sends it, and this manager is a Singleton holding a live
    // in-memory ApplicationDbContext per session — so without this sweep those orphans accumulate for the
    // lifetime of the process. Any viewer actually watching keeps their session alive implicitly, since
    // GetReplayState polls roughly every 400ms and Get() refreshes LastAccessedUtc.
    // Settable for the same reason as PacingMs.
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan IdleSweepInterval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Hard ceiling on concurrent sessions. StartReplay is [AllowAnonymous] (the Vue viewer consumes it
    /// without auth) and every accepted session costs a dedicated EF InMemory database, a long-lived
    /// DbContext, a background replay task and a full GameDetailDto snapshot held until the idle sweep
    /// reclaims it — so without a ceiling an unauthenticated caller can allocate those in a loop until the
    /// process dies. Settable so an operator can tune it and tests can drive it down.
    /// </summary>
    public int MaxConcurrentSessions { get; set; } = 20;

    /// <summary>
    /// Ceiling per caller, so one client cannot consume the whole global budget and lock everyone else out
    /// — that would be the same denial of service with extra steps.
    ///
    /// Deliberately generous, for the same reason the auth rate limiter is (see AuthSecurity): the caller
    /// key is the transport-level remote address, so behind a reverse proxy that does not rewrite it every
    /// viewer can collapse into one key and share this budget. Erring high keeps a shared-proxy deployment
    /// working; the global cap above is what actually protects the process.
    /// </summary>
    public int MaxSessionsPerOwner { get; set; } = 5;

    private readonly ILogger<ReplaySessionManager> _logger;
    private readonly ConcurrentDictionary<Guid, ReplaySession> _sessions = new();
    private readonly Timer _idleSweepTimer;

    // Counting live sessions and then inserting is not atomic on a ConcurrentDictionary, so two concurrent
    // requests could both observe "one slot left" and both take it. Admission is decided under this lock;
    // everything after it (seeding, starting the loop) stays outside so the lock is never held across I/O.
    private readonly object _admissionLock = new();

    // Sessions admitted but not yet in _sessions (seeding in flight), id -> ownerKey. Counted against both
    // budgets so a burst of concurrent requests cannot all pass the capacity check before any of them lands.
    private readonly ConcurrentDictionary<Guid, string> _reservations = new();

    private bool _disposed;

    public ReplaySessionManager(ILogger<ReplaySessionManager> logger)
    {
        _logger = logger;
        _idleSweepTimer = new Timer(_ => _ = EvictIdleSessionsAsync(), null, IdleSweepInterval, IdleSweepInterval);
    }

    /// <summary>
    /// Disposes every session whose last access is older than <see cref="IdleTimeout"/>. Runs on a timer,
    /// and is also safe to call directly (tests do). Eviction goes through the same StopAsync path a viewer
    /// would trigger, so the background loop is always cancelled and awaited before its context is disposed.
    /// </summary>
    public async Task<int> EvictIdleSessionsAsync()
    {
        var cutoff = DateTime.UtcNow - IdleTimeout;
        // Snapshot the keys first: StopAsync mutates the dictionary.
        var stale = _sessions.Where(kv => kv.Value.LastAccessedUtc <= cutoff).Select(kv => kv.Key).ToList();

        int evicted = 0;
        foreach (var id in stale)
        {
            try
            {
                // TryRemove inside StopAsync makes this safe against a concurrent sweep or a viewer
                // stopping the same session — only one caller wins and disposes.
                if (await StopAsync(id))
                {
                    evicted++;
                    _logger.LogInformation("[ReplaySession {Id}] Evicted after {Minutes:F0} min idle.", id, IdleTimeout.TotalMinutes);
                }
            }
            catch (Exception ex)
            {
                // One bad session must not stop the sweep from reclaiming the rest.
                _logger.LogError(ex, "[ReplaySession {Id}] Failed to evict idle session.", id);
            }
        }
        return evicted;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _idleSweepTimer.Dispose();
        foreach (var id in _sessions.Keys.ToList())
        {
            try { StopAsync(id).GetAwaiter().GetResult(); } catch { /* best effort on shutdown */ }
        }
        GC.SuppressFinalize(this);
    }

    public ReplaySession? Get(Guid replaySessionId)
    {
        if (_sessions.TryGetValue(replaySessionId, out var session))
        {
            session.LastAccessedUtc = DateTime.UtcNow;
            return session;
        }
        return null;
    }

    /// <summary>
    /// Decides admission without allocating anything, so a caller who is already at capacity can be turned
    /// away before the endpoint does any expensive work. Cheap and side-effect-free by design — see
    /// GamesController.StartReplay, which calls this before loading the source game and projecting its
    /// whole action log.
    /// </summary>
    public ReplayAdmission CheckAdmission(string ownerKey)
    {
        lock (_admissionLock)
        {
            return EvaluateAdmission(ownerKey);
        }
    }

    // Callers must hold _admissionLock. Reservations count towards both budgets: a session that has been
    // admitted but is still being seeded is already committed to, and ignoring it would let a burst of
    // concurrent requests all pass the check before any of them lands in _sessions.
    private ReplayAdmission EvaluateAdmission(string ownerKey)
    {
        if (_sessions.Count + _reservations.Count >= MaxConcurrentSessions) return ReplayAdmission.ServerAtCapacity;

        int ownedByCaller = _sessions.Values.Count(s => s.OwnerKey == ownerKey)
                          + _reservations.Values.Count(key => key == ownerKey);
        if (ownedByCaller >= MaxSessionsPerOwner) return ReplayAdmission.CallerAtCapacity;

        return ReplayAdmission.Accepted;
    }

    // sourceGame.Name is used only for the scratch replay Game's display name; orderedActions must already
    // be sorted by OrderIndex and setupMeta must be the deserialized StartGame action's GameSetupMetadata —
    // the caller (GamesController.StartReplay) already has to load/validate both to authorize the request.
    // ownerKey identifies the caller for per-caller capacity accounting.
    public async Task<StartReplayResult> StartReplayAsync(
        Game sourceGame, List<GameActionDto> orderedActions, GameSetupMetadata setupMeta, string ownerKey)
    {
        var replaySessionId = Guid.NewGuid();

        // Re-check under the lock and reserve in the same critical section. CheckAdmission earlier in the
        // request is only an early-out to avoid wasted work; this is the decision that actually binds.
        lock (_admissionLock)
        {
            var admission = EvaluateAdmission(ownerKey);
            if (admission != ReplayAdmission.Accepted)
            {
                return new StartReplayResult(null, admission);
            }
            _reservations[replaySessionId] = ownerKey;
        }

        try
        {
            var replayGameId = Guid.NewGuid();
            var replayContext = CreateInMemoryContext(replaySessionId);

            await SeedGameAsync(replayContext, replayGameId, sourceGame.Name, setupMeta);

            var session = new ReplaySession
            {
                Id = replaySessionId,
                SourceGameId = sourceGame.Id,
                SourceGameName = sourceGame.Name,
                ReplayGameId = replayGameId,
                Context = replayContext,
                Actions = orderedActions,
                PacingMs = PacingMs,
                OwnerKey = ownerKey
            };
            _sessions[replaySessionId] = session;

            session.LoopTask = RunReplayLoopAsync(session);

            return new StartReplayResult(replaySessionId, ReplayAdmission.Accepted);
        }
        finally
        {
            // Released whether seeding succeeded (the session now holds the slot) or threw (nothing holds
            // it, and the slot must not leak — a reservation that is never cleared permanently shrinks
            // capacity, which is the very failure this cap exists to prevent).
            _reservations.TryRemove(replaySessionId, out _);
        }
    }

    public void Pause(Guid replaySessionId)
    {
        if (_sessions.TryGetValue(replaySessionId, out var session)) session.IsPaused = true;
    }

    public void Resume(Guid replaySessionId)
    {
        if (_sessions.TryGetValue(replaySessionId, out var session)) session.IsPaused = false;
    }

    /// <summary>
    /// Sets a session's playback speed, returning the value actually applied after normalization, or
    /// null when no such session exists. Takes effect on the beat currently being waited out, not just
    /// the next one — see PacingSliceMs.
    /// </summary>
    public int? SetSpeed(Guid replaySessionId, int pacingMs)
    {
        if (!_sessions.TryGetValue(replaySessionId, out var session)) return null;

        session.PacingMs = Shared.Constants.ReplaySpeed.Normalize(pacingMs);
        session.LastAccessedUtc = DateTime.UtcNow;
        return session.PacingMs;
    }

    public async Task<bool> ResetAsync(Guid replaySessionId)
    {
        if (!_sessions.TryGetValue(replaySessionId, out var session)) return false;

        await session.LifecycleLock.WaitAsync();
        try
        {
            if (session.IsStopped) return false;
            session.LastAccessedUtc = DateTime.UtcNow;

            await RestartContextAsync(session);

            // session.PacingMs is deliberately left alone: Reset restarts the playback, not the viewer's
            // chosen speed.
            session.CurrentActionIndex = -1;
            session.IsPaused = false;
            session.IsComplete = false;
            session.ErrorMessage = null;
            session.LatestSnapshot = null;
            session.Cts = new CancellationTokenSource();

            session.LoopTask = RunReplayLoopAsync(session);
            return true;
        }
        finally
        {
            session.LifecycleLock.Release();
        }
    }

    /// <summary>
    /// Jumps a replay session directly to <paramref name="targetActionIndex"/> (0-based, clamped to
    /// <c>[0, Actions.Count - 1]</c>), returning the clamped index once the board snapshot at that action
    /// is captured, or <c>null</c> when the session does not exist.
    ///
    /// Preserves <see cref="ReplaySession.PacingMs"/>. If the session was paused or already complete,
    /// it stays paused at the target action (unless seeking to the final action, which completes); if
    /// it was actively playing, playback continues from the target action.
    /// </summary>
    public async Task<int?> SeekAsync(Guid replaySessionId, int targetActionIndex)
    {
        if (!_sessions.TryGetValue(replaySessionId, out var session)) return null;

        await session.LifecycleLock.WaitAsync();
        try
        {
            if (session.IsStopped) return null;
            session.LastAccessedUtc = DateTime.UtcNow;

            if (session.Actions.Count == 0) return 0;

            int clamped = Math.Clamp(targetActionIndex, 0, session.Actions.Count - 1);
            bool stayPaused = (session.IsPaused || session.IsComplete) && clamped < session.Actions.Count - 1;

            await RestartContextAsync(session);

            session.CurrentActionIndex = -1;
            session.IsPaused = stayPaused;
            session.IsComplete = false;
            session.ErrorMessage = null;
            session.LatestSnapshot = null;
            session.Cts = new CancellationTokenSource();

            var seekReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            session.LoopTask = RunReplayLoopAsync(session, seekTargetIndex: clamped, seekReady: seekReady);

            await seekReady.Task;
            return clamped;
        }
        finally
        {
            session.LifecycleLock.Release();
        }
    }

    public async Task<bool> StopAsync(Guid replaySessionId)
    {
        if (!_sessions.TryRemove(replaySessionId, out var session)) return false;

        await session.LifecycleLock.WaitAsync();
        try
        {
            session.IsStopped = true;
            await StopLoopAsync(session);
            session.Context.Dispose();
            return true;
        }
        finally
        {
            session.LifecycleLock.Release();
        }
    }

    private async Task RestartContextAsync(ReplaySession session)
    {
        await StopLoopAsync(session);
        session.Context.Dispose();

        var startGameAction = session.Actions.First(a => a.ActionType == "StartGame");
        var setupMeta = JsonSerializer.Deserialize<GameSetupMetadata>(startGameAction.Metadata, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        // A fresh InMemory store name — reusing the old one could resurrect stale data if disposal hasn't
        // fully released it yet.
        session.Context = CreateInMemoryContext(Guid.NewGuid());
        await SeedGameAsync(session.Context, session.ReplayGameId, session.SourceGameName, setupMeta);
    }

    private static ApplicationDbContext CreateInMemoryContext(Guid uniqueSeed)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"Replay-{uniqueSeed}")
            .Options;
        return new ApplicationDbContext(options);
    }

    private static async Task SeedGameAsync(ApplicationDbContext context, Guid gameId, string sourceName, GameSetupMetadata setupMeta)
    {
        context.Games.Add(new Game
        {
            Id = gameId,
            Name = $"{sourceName} (Replay)",
            Status = GameStatus.Lobby,
            MaxPlayers = setupMeta.MaxPlayers > 0 ? setupMeta.MaxPlayers : setupMeta.Players.Count,
            IsPrivate = setupMeta.IsPrivate,
            VariantBonusOnlyForTaxIncreases = setupMeta.VariantBonusOnlyForTaxIncreases
        });
        await context.SaveChangesAsync();
        await GameSetupHelper.ReconstructRosterAndSetupAsync(context, gameId, setupMeta);
    }

    private async Task StopLoopAsync(ReplaySession session)
    {
        session.Cts.Cancel();
        if (session.LoopTask != null)
        {
            try { await session.LoopTask; }
            catch { /* expected: the loop observes cancellation via OperationCanceledException */ }
        }
    }

    private async Task RunReplayLoopAsync(ReplaySession session, int? seekTargetIndex = null, TaskCompletionSource<bool>? seekReady = null)
    {
        var replayService = new GameReplayService();
        var token = session.Cts.Token;
        int lastActionIndex = session.Actions.Count - 1;

        try
        {
            var result = await replayService.ReplayActionsAsync(
                session.Context, session.ReplayGameId, session.Actions,
                onActionReplayed: async (_, index, wasSkipped) =>
                {
                    token.ThrowIfCancellationRequested();
                    session.CurrentActionIndex = index;

                    // Fast-forwarding to a sought action: skip intermediate snapshot captures and pacing
                    // delays so jumping hundreds of actions completes in a fraction of a second.
                    if (seekTargetIndex.HasValue && index < seekTargetIndex.Value)
                    {
                        return;
                    }

                    // Landing directly on the sought target: always capture a snapshot (even when the
                    // target action itself is informational/skipped), unblock SeekAsync once ready, and
                    // honor paused vs playing state without delaying a paused viewer on resume.
                    if (seekTargetIndex.HasValue && index == seekTargetIndex.Value)
                    {
                        seekTargetIndex = null;
                        await BackdateFastForwardedActionsAsync(session);
                        await CaptureSnapshotAsync(session);

                        // When seeking to the final action, let ReplayActionsAsync return so IsComplete
                        // is marked before unblocking SeekAsync.
                        if (index >= lastActionIndex)
                        {
                            return;
                        }

                        seekReady?.TrySetResult(true);
                        if (session.IsPaused)
                        {
                            await WaitWhilePausedAsync(session, token);
                        }
                        else
                        {
                            await WaitForNextStepAsync(session, token);
                        }
                        return;
                    }

                    // Skipped entries (JoinGame/LeaveGame/StartGame/Investor/InvestorBonus, and a derived
                    // Battle/FlagPlacement the replayed move already produced) are purely
                    // informational — GameReplayService applies no state change for them, so pausing a full
                    // beat on each just stalls playback with nothing to look at. They were making the gap
                    // between two consecutive *visible* events run several times PacingMs (e.g. an investor
                    // payout followed by three skipped entries showed as ~20s at the 5s default instead of
                    // one 5s beat). Advance the index so progress still counts them, then move straight on.
                    if (wasSkipped) return;

                    await CaptureSnapshotAsync(session);
                    await WaitForNextStepAsync(session, token);
                });

            session.IsComplete = true;
            session.IsPaused = false;
            if (!result.Success)
            {
                session.ErrorMessage = $"Replay stopped at action #{result.FailedActionOrderIndex} ({result.FailedActionType}): {result.ErrorMessage}";
                _logger.LogWarning("[ReplaySession {Id}] {Error}", session.Id, session.ErrorMessage);
            }
            else
            {
                await CaptureSnapshotAsync(session);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected: Stop/Reset/Seek cancels the token deliberately.
        }
        catch (Exception ex)
        {
            session.ErrorMessage = ex.Message;
            _logger.LogError(ex, "[ReplaySession {Id}] Replay loop failed", session.Id);
        }
        finally
        {
            seekReady?.TrySetResult(true);
        }
    }

    private static async Task WaitWhilePausedAsync(ReplaySession session, CancellationToken token)
    {
        while (session.IsPaused)
        {
            await Task.Delay(PauseCheckMs, token);
        }
    }

    /// <summary>
    /// Waits out one playback beat, then holds while the session is paused.
    ///
    /// The wait is served in <see cref="PacingSliceMs"/> slices re-reading session.PacingMs each time,
    /// rather than a single Task.Delay: a viewer who drops from 10s to 0.5s should see playback speed up
    /// right away instead of sitting through the remainder of a delay that was scheduled at the old
    /// value. Lowering the speed below what has already elapsed simply ends the wait immediately.
    ///
    /// A PacingMs of 0 (what the tests set) skips the loop entirely, preserving the old fast-forward
    /// behaviour exactly.
    /// </summary>
    private static async Task WaitForNextStepAsync(ReplaySession session, CancellationToken token)
    {
        int waited = 0;
        while (waited < session.PacingMs)
        {
            token.ThrowIfCancellationRequested();
            var slice = Math.Min(PacingSliceMs, session.PacingMs - waited);
            await Task.Delay(slice, token);
            waited += slice;
        }

        while (session.IsPaused)
        {
            await Task.Delay(PauseCheckMs, token);
        }
    }

    private static async Task BackdateFastForwardedActionsAsync(ReplaySession session)
    {
        var backdatedUtc = DateTime.UtcNow - FastForwardActionBackdate;
        var logged = await session.Context.GameActions
            .Where(a => a.GameId == session.ReplayGameId)
            .ToListAsync();
        foreach (var action in logged)
        {
            action.Timestamp = backdatedUtc;
        }
        await session.Context.SaveChangesAsync();
    }

    private static async Task CaptureSnapshotAsync(ReplaySession session)
    {
        var game = await session.Context.LoadGameDetailAsync(session.ReplayGameId);
        if (game != null)
        {
            session.LatestSnapshot = GameDetailDtoBuilder.Build(game, null, session.Context, presence: null);
        }
    }
}
