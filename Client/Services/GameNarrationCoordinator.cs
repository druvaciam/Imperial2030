using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Helpers;
using Imperial2030.Shared.Models;

namespace Imperial2030.Client.Services;

/// <summary>
/// Tracks per-game narration state for a single <c>GameRoom</c> instance: action high-water mark,
/// brief SignalR coalescing window, deferred single-resolution Rondel moves (Taxation, Factory,
/// Production, Import), and live player/game-over voice prompts.
/// </summary>
public sealed class GameNarrationCoordinator : IAsyncDisposable
{
    // Brief aggregation window so rapid back-to-back SignalR updates (e.g. MoveFleet followed
    // milliseconds later by EndPhase + FlagPlacement) merge into one spoken sentence.
    private const int NarrationBatchWindowMs = 150;
    // Slightly longer coalescing window used only when the speech queue is already backed up,
    // allowing rapid maneuver sub-steps to merge into one summarized sentence instead of falling
    // further behind. Prompts and EndTurn still flush immediately at NarrationBatchWindowMs.
    private const int CatchUpBatchWindowMs = 1200;
    // Active + queued utterances threshold at which narration switches to condensed maneuver
    // summaries and skips battle/peace negotiation chatter.
    private const int CatchUpPendingThreshold = 2;
    // Severe backlog threshold (approaching the JS queue cap) where plain non-capturing unit moves
    // are dropped temporarily so narration catches up without losing battles, captures, or prompts.
    private const int SevereLagPendingThreshold = 4;
    // Fallback cap for a deferred bot action (single-resolution Rondel Move or 2M InvestorBonus)
    // waiting for its 2s sub-step follow-up (+ up to ~900ms PUCT search on RL-AZ Investor turns).
    // Fast bots cancel this timer immediately when their follow-up arrives (~2s); humans never defer.
    private const int DeferredBotActionTimeoutMs = 3500;
    // Extra headroom added on top of a replay session's PacingMs (covers the ~400ms client poll
    // interval and network/DB jitter so replay steps combine reliably at any playback speed).
    private const int ReplayTimeoutBufferMs = 1500;

    // Refresh interval for the server-side Rondel voice hold while a long backlog is still playing.
    private static readonly TimeSpan VoiceHoldRefreshInterval = TimeSpan.FromSeconds(5);

    private readonly VoiceNarrationService _voice;
    private readonly Func<bool, Task>? _onVoiceBehindChanged;
    private readonly List<GameActionDto> _pendingActions = new();
    private readonly List<SpeechLine> _pendingPrompts = new();
    private Dictionary<string, string> _pendingShortNames = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string>? _pendingDeferrablePlayerNames;
    private int _pendingDeferredTimeoutMs = DeferredBotActionTimeoutMs;
    private List<Unit>? _pendingOccupationBaselineUnits;
    private List<Unit>? _pendingLatestUnits;
    private GameActionDto? _deferredAction;
    private bool _pendingFlushDeferredMove;
    private int _lastKnownPendingCount;
    private bool _reportedVoiceBehind;
    private DateTime _lastVoiceBehindRefreshUtc = DateTime.MinValue;
    private bool _isReplaySession;
    private long _lastNarratedActionOrderIndex = -1;
    private bool _baselineEstablished;
    private CancellationTokenSource? _batchCts;
    private CancellationTokenSource? _deferredMoveCts;

    public GameNarrationCoordinator(
        VoiceNarrationService voice,
        Func<bool, Task>? onVoiceBehindChanged = null)
    {
        _voice = voice;
        _onVoiceBehindChanged = onVoiceBehindChanged;
        _voice.PendingCountChanged += HandlePendingCountChanged;
    }

    private void HandlePendingCountChanged(int pendingCount)
    {
        _lastKnownPendingCount = pendingCount;
        bool shouldHold = !_isReplaySession && _voice.Settings.Enabled && pendingCount >= CatchUpPendingThreshold;
        _ = ReportVoiceBehindIfNeededAsync(shouldHold);
    }

    private async Task ReportVoiceBehindIfNeededAsync(bool isBehind)
    {
        if (_onVoiceBehindChanged == null) return;

        var now = DateTime.UtcNow;
        bool stateChanged = isBehind != _reportedVoiceBehind;
        bool needsRefresh = isBehind && (now - _lastVoiceBehindRefreshUtc) >= VoiceHoldRefreshInterval;
        if (!stateChanged && !needsRefresh) return;

        _reportedVoiceBehind = isBehind;
        _lastVoiceBehindRefreshUtc = isBehind ? now : DateTime.MinValue;
        try
        {
            await _onVoiceBehindChanged(isBehind);
        }
        catch
        {
            // Best-effort SignalR hint — never interrupt gameplay.
        }
    }

    public void ResetBaseline()
    {
        _baselineEstablished = false;
    }

    public async Task CancelAsync(bool resetBaseline = false)
    {
        if (resetBaseline)
        {
            _baselineEstablished = false;
        }
        _batchCts?.Cancel();
        _batchCts?.Dispose();
        _batchCts = null;
        CancelDeferredMoveTimer();
        _pendingActions.Clear();
        _pendingPrompts.Clear();
        _pendingDeferrablePlayerNames = null;
        _pendingDeferredTimeoutMs = DeferredBotActionTimeoutMs;
        _pendingOccupationBaselineUnits = null;
        _pendingLatestUnits = null;
        _deferredAction = null;
        _pendingFlushDeferredMove = false;
        _lastKnownPendingCount = 0;
        await ReportVoiceBehindIfNeededAsync(false);
        await _voice.CancelAsync();
    }

    public void ProcessDelta(
        GameDetailDto? previousGame,
        GameDetailDto nextGame,
        PlayerDto? myPlayer,
        bool isReplayUpdate,
        Func<List<PlayerDto>> getRankedPlayers,
        Func<PlayerDto, int> getPlayerScore,
        int? replayPacingMs = null,
        bool isReplayPaused = false)
    {
        _isReplaySession = isReplayUpdate;
        if (isReplayUpdate && _reportedVoiceBehind)
        {
            _ = ReportVoiceBehindIfNeededAsync(false);
        }

        var actions = nextGame.Actions ?? new List<GameActionDto>();
        long maxOrder = actions.Count > 0 ? actions.Max(a => a.OrderIndex) : -1;

        if (!_baselineEstablished)
        {
            _lastNarratedActionOrderIndex = maxOrder;
            _baselineEstablished = true;
            return;
        }

        var newActions = actions.Where(a => a.OrderIndex > _lastNarratedActionOrderIndex).ToList();
        if (maxOrder > _lastNarratedActionOrderIndex)
        {
            _lastNarratedActionOrderIndex = maxOrder;
        }

        if (!_voice.Settings.Enabled) return;

        var shortNames = ActionSpeechFormatter.BuildShortNameLookup(nextGame.Players);
        var prompts = new List<SpeechLine>();

        if (!isReplayUpdate && previousGame != null && myPlayer != null)
        {
            bool wasMyTurn = IsMyRondelTurnOn(previousGame, myPlayer);
            bool nowMyTurn = IsMyRondelTurnOn(nextGame, myPlayer);
            bool turnNationChanged = previousGame.CurrentTurnNation != nextGame.CurrentTurnNation;
            if (nowMyTurn && (!wasMyTurn || turnNationChanged))
            {
                prompts.Add(ActionSpeechFormatter.FormatYourTurnPrompt(nextGame.CurrentTurnNation));
            }

            bool wasMyInvestor = previousGame.IsInvestorTurn && previousGame.ActingPlayerId == myPlayer.Id;
            bool nowMyInvestor = nextGame.IsInvestorTurn && nextGame.ActingPlayerId == myPlayer.Id;
            if (nowMyInvestor && !wasMyInvestor)
            {
                prompts.Add(ActionSpeechFormatter.FormatInvestorTurnPrompt());
            }

            if (IsPendingBattleForMe(nextGame, myPlayer) && !IsPendingBattleForMe(previousGame, myPlayer))
            {
                prompts.Add(ActionSpeechFormatter.FormatBattlePrompt(nextGame.PendingBattleTerritoryId!));
            }

            if (IsPendingSwissBankForMe(nextGame, myPlayer) && !IsPendingSwissBankForMe(previousGame, myPlayer))
            {
                prompts.Add(ActionSpeechFormatter.FormatSwissBankPrompt(nextGame.PendingSwissBankForceNation!.Value));
            }
        }

        if (previousGame != null && previousGame.Status != GameStatus.Finished && nextGame.Status == GameStatus.Finished)
        {
            var endingNation = nextGame.NationStates
                .OrderByDescending(n => n.Power)
                .FirstOrDefault(n => n.Power >= GameConstants.MaxPowerPoints)?.Nation;
            var standings = getRankedPlayers()
                .Select(p => (p.UserName, getPlayerScore(p)))
                .ToList();
            prompts.Add(ActionSpeechFormatter.FormatGameOverSummary(endingNation, standings, shortNames));
        }

        // In live games, only bots may ever have voice actions deferred; human actions always speak
        // immediately without deferral. In replays, all players step automatically like bots
        // (GameSetupHelper keeps IsBot = false on replay players so BotService never interferes).
        bool isPaused = nextGame.IsPaused || (isReplayUpdate && isReplayPaused);
        HashSet<string>? deferrablePlayerNames = isReplayUpdate
            ? null
            : new HashSet<string>(
                nextGame.Players
                    .Where(p => p.IsBot && !string.IsNullOrWhiteSpace(p.UserName))
                    .Select(p => p.UserName),
                StringComparer.OrdinalIgnoreCase);

        bool hasHumanAction = !isReplayUpdate && newActions.Any(a =>
            !string.IsNullOrWhiteSpace(a.PlayerName)
            && nextGame.Players.Any(p => !p.IsBot && string.Equals(p.UserName, a.PlayerName, StringComparison.OrdinalIgnoreCase)));

        bool actingInvestorIsBot = !isPaused
            && nextGame.IsInvestorTurn
            && (isReplayUpdate
                || (nextGame.ActingPlayerId.HasValue
                    && nextGame.Players.Any(p => p.Id == nextGame.ActingPlayerId.Value && p.IsBot)));

        int deferredTimeoutMs = isReplayUpdate && replayPacingMs is > 0
            ? Math.Max(DeferredBotActionTimeoutMs, replayPacingMs.Value + ReplayTimeoutBufferMs)
            : DeferredBotActionTimeoutMs;

        bool canDiffOccupation = previousGame != null
            && previousGame.Id == nextGame.Id
            && previousGame.Status == GameStatus.InProgress;
        bool hasOccupationChange = canDiffOccupation
            && ActionSpeechFormatter.FormatHomeOccupationChanges(previousGame!.Units, nextGame.Units).Count > 0;
        if (canDiffOccupation)
        {
            _pendingOccupationBaselineUnits ??= previousGame!.Units;
            _pendingLatestUnits = nextGame.Units;
        }

        bool flushDeferred = prompts.Count > 0
            || nextGame.Status == GameStatus.Finished
            || isPaused
            || (nextGame.IsInvestorTurn && (!actingInvestorIsBot || (_deferredAction?.ActionType == "Move" && newActions.Count == 0)))
            || nextGame.PendingSwissBankForceNation != null;
        QueueBatch(newActions, prompts, shortNames, deferrablePlayerNames, deferredTimeoutMs, flushDeferred, hasHumanAction, hasOccupationChange);
    }

    private void QueueBatch(
        List<GameActionDto> newActions,
        List<SpeechLine> prompts,
        Dictionary<string, string> shortNames,
        HashSet<string>? deferrablePlayerNames,
        int deferredTimeoutMs,
        bool flushDeferred,
        bool hasHumanAction,
        bool hasOccupationChange)
    {
        if (newActions.Count == 0 && prompts.Count == 0 && !hasOccupationChange && !(flushDeferred && _deferredAction != null))
            return;

        _pendingActions.AddRange(newActions);
        _pendingPrompts.AddRange(prompts);
        _pendingShortNames = shortNames;
        _pendingDeferrablePlayerNames = deferrablePlayerNames;
        _pendingDeferredTimeoutMs = deferredTimeoutMs;
        if (flushDeferred) _pendingFlushDeferredMove = true;

        // Cancel any armed deferred-action fallback timer as soon as a real follow-up or flush
        // arrives so the timeout cannot fire while this batch waits for FlushAfterDelayAsync.
        if (flushDeferred || prompts.Count > 0 || newActions.Any(a => !ActionSpeechFormatter.IsPresenceAction(a.ActionType)))
        {
            CancelDeferredMoveTimer();
        }

        _batchCts?.Cancel();
        _batchCts?.Dispose();
        _batchCts = new CancellationTokenSource();
        var token = _batchCts.Token;

        bool urgentFlush = prompts.Count > 0
            || flushDeferred
            || hasHumanAction
            || _deferredAction != null
            || newActions.Any(a => a.ActionType == "EndTurn");
        int delayMs = (!urgentFlush && _lastKnownPendingCount >= CatchUpPendingThreshold)
            ? CatchUpBatchWindowMs
            : NarrationBatchWindowMs;

        _ = FlushAfterDelayAsync(delayMs, token);
    }

    private async Task FlushAfterDelayAsync(int delayMs, CancellationToken token)
    {
        try
        {
            await Task.Delay(delayMs, token);
            if (token.IsCancellationRequested) return;
            await FlushPendingAsync();
        }
        catch (TaskCanceledException)
        {
            // Superseded by a newer update or explicit cancellation.
        }
    }

    private async Task FlushPendingAsync()
    {
        bool hasPendingOccupationDiff = _pendingOccupationBaselineUnits != null && _pendingLatestUnits != null;
        if (_pendingActions.Count == 0 && _pendingPrompts.Count == 0 && !hasPendingOccupationDiff && !(_pendingFlushDeferredMove && _deferredAction != null))
            return;

        var actionsSnapshot = _pendingActions.ToList();
        var promptsSnapshot = _pendingPrompts.ToList();
        var shortNamesSnapshot = _pendingShortNames;
        var deferrableNamesSnapshot = _pendingDeferrablePlayerNames;
        int deferredTimeoutMs = _pendingDeferredTimeoutMs;
        var occupationBaselineSnapshot = _pendingOccupationBaselineUnits;
        var occupationLatestSnapshot = _pendingLatestUnits;
        bool flushDeferred = _pendingFlushDeferredMove || promptsSnapshot.Count > 0;
        _pendingActions.Clear();
        _pendingPrompts.Clear();
        _pendingFlushDeferredMove = false;
        _pendingOccupationBaselineUnits = null;
        _pendingLatestUnits = null;
        CancelDeferredMoveTimer();

        if (!_voice.Settings.Enabled)
        {
            _deferredAction = null;
            return;
        }

        int livePending = await _voice.GetPendingCountAsync();
        _lastKnownPendingCount = livePending;
        bool condensed = livePending >= CatchUpPendingThreshold;
        bool effectiveKeyEventsOnly = _voice.Settings.KeyEventsOnly || livePending >= SevereLagPendingThreshold;

        var lines = ActionSpeechFormatter.FormatBatchWithDeferredMove(
            actionsSnapshot,
            ref _deferredAction,
            shortNamesSnapshot,
            effectiveKeyEventsOnly,
            flushDeferred,
            condensed,
            deferrableNamesSnapshot);

        if (_deferredAction != null)
        {
            ScheduleDeferredActionFlush(shortNamesSnapshot, deferredTimeoutMs);
        }

        if (occupationBaselineSnapshot != null && occupationLatestSnapshot != null)
        {
            lines.AddRange(ActionSpeechFormatter.FormatHomeOccupationChanges(occupationBaselineSnapshot, occupationLatestSnapshot));
        }

        lines.AddRange(promptsSnapshot);
        if (lines.Count > 0)
        {
            _lastKnownPendingCount = await _voice.SpeakLinesAsync(lines);
            bool shouldHold = !_isReplaySession && _voice.Settings.Enabled && _lastKnownPendingCount >= CatchUpPendingThreshold;
            await ReportVoiceBehindIfNeededAsync(shouldHold);
        }
    }

    private void CancelDeferredMoveTimer()
    {
        _deferredMoveCts?.Cancel();
        _deferredMoveCts?.Dispose();
        _deferredMoveCts = null;
    }

    private void ScheduleDeferredActionFlush(Dictionary<string, string> shortNames, int timeoutMs)
    {
        CancelDeferredMoveTimer();
        _deferredMoveCts = new CancellationTokenSource();
        var token = _deferredMoveCts.Token;
        _ = FlushDeferredActionAfterTimeoutAsync(shortNames, timeoutMs, token);
    }

    private async Task FlushDeferredActionAfterTimeoutAsync(Dictionary<string, string> shortNames, int timeoutMs, CancellationToken token)
    {
        try
        {
            await Task.Delay(timeoutMs, token);
            if (token.IsCancellationRequested || _deferredAction == null || !_voice.Settings.Enabled)
                return;

            var lines = ActionSpeechFormatter.FormatBatchWithDeferredMove(
                Array.Empty<GameActionDto>(),
                ref _deferredAction,
                shortNames,
                _voice.Settings.KeyEventsOnly,
                flushDeferred: true);
            if (lines.Count > 0)
            {
                _lastKnownPendingCount = await _voice.SpeakLinesAsync(lines);
            }
        }
        catch (TaskCanceledException)
        {
            // Deferred action was merged with its follow-up action or cancelled.
        }
    }

    private static bool IsPendingBattleForMe(GameDetailDto? targetGame, PlayerDto? myPlayer)
    {
        if (targetGame == null || targetGame.PendingBattleTerritoryId == null || myPlayer == null) return false;
        return targetGame.PendingBattleDefenders.Any(d =>
            targetGame.NationStates.Any(ns => ns.Nation == d && ns.ControllerId == myPlayer.Id));
    }

    private static bool IsPendingSwissBankForMe(GameDetailDto? targetGame, PlayerDto? myPlayer)
    {
        if (targetGame == null || targetGame.PendingSwissBankForceNation == null || myPlayer == null) return false;
        return targetGame.PendingSwissBankResponders.Contains(myPlayer.Id);
    }

    private static bool IsMyRondelTurnOn(GameDetailDto? targetGame, PlayerDto? myPlayer)
    {
        if (targetGame == null || targetGame.Status != GameStatus.InProgress || targetGame.IsInvestorTurn || myPlayer == null)
            return false;
        var ns = targetGame.NationStates.FirstOrDefault(n => n.Nation == targetGame.CurrentTurnNation);
        return ns?.ControllerName == myPlayer.UserName;
    }

    public async ValueTask DisposeAsync()
    {
        _voice.PendingCountChanged -= HandlePendingCountChanged;
        await CancelAsync(resetBaseline: true);
    }
}
