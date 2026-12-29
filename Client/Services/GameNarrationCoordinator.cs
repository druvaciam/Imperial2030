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
    // Slightly longer than the server's 2s bot sub-step delay so bot Rondel moves merge with their
    // follow-up Production/Taxation/Factory/Import action into one sentence, while a human pausing
    // longer still hears the Rondel move after a short 2.5s wait.
    private const int DeferredRondelMoveTimeoutMs = 2500;

    private readonly VoiceNarrationService _voice;
    private readonly List<GameActionDto> _pendingActions = new();
    private readonly List<SpeechLine> _pendingPrompts = new();
    private Dictionary<string, string> _pendingShortNames = new(StringComparer.OrdinalIgnoreCase);
    private GameActionDto? _deferredRondelMove;
    private bool _pendingFlushDeferredMove;
    private long _lastNarratedActionOrderIndex = -1;
    private bool _baselineEstablished;
    private CancellationTokenSource? _batchCts;
    private CancellationTokenSource? _deferredMoveCts;

    public GameNarrationCoordinator(VoiceNarrationService voice)
    {
        _voice = voice;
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
        _deferredRondelMove = null;
        _pendingFlushDeferredMove = false;
        await _voice.CancelAsync();
    }

    public void ProcessDelta(
        GameDetailDto? previousGame,
        GameDetailDto nextGame,
        PlayerDto? myPlayer,
        bool isReplayUpdate,
        Func<List<PlayerDto>> getRankedPlayers,
        Func<PlayerDto, int> getPlayerScore)
    {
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

        bool flushDeferred = prompts.Count > 0
            || nextGame.Status == GameStatus.Finished
            || nextGame.IsInvestorTurn
            || nextGame.PendingSwissBankForceNation != null;
        QueueBatch(newActions, prompts, shortNames, flushDeferred);
    }

    private void QueueBatch(
        List<GameActionDto> newActions,
        List<SpeechLine> prompts,
        Dictionary<string, string> shortNames,
        bool flushDeferred)
    {
        if (newActions.Count == 0 && prompts.Count == 0 && !(flushDeferred && _deferredRondelMove != null))
            return;

        _pendingActions.AddRange(newActions);
        _pendingPrompts.AddRange(prompts);
        _pendingShortNames = shortNames;
        if (flushDeferred) _pendingFlushDeferredMove = true;

        _batchCts?.Cancel();
        _batchCts?.Dispose();
        _batchCts = new CancellationTokenSource();
        var token = _batchCts.Token;

        _ = FlushAfterDelayAsync(token);
    }

    private async Task FlushAfterDelayAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(NarrationBatchWindowMs, token);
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
        if (_pendingActions.Count == 0 && _pendingPrompts.Count == 0 && !(_pendingFlushDeferredMove && _deferredRondelMove != null))
            return;

        var actionsSnapshot = _pendingActions.ToList();
        var promptsSnapshot = _pendingPrompts.ToList();
        var shortNamesSnapshot = _pendingShortNames;
        bool flushDeferred = _pendingFlushDeferredMove || promptsSnapshot.Count > 0;
        _pendingActions.Clear();
        _pendingPrompts.Clear();
        _pendingFlushDeferredMove = false;

        if (!_voice.Settings.Enabled)
        {
            _deferredRondelMove = null;
            CancelDeferredMoveTimer();
            return;
        }

        var lines = ActionSpeechFormatter.FormatBatchWithDeferredMove(
            actionsSnapshot,
            ref _deferredRondelMove,
            shortNamesSnapshot,
            _voice.Settings.KeyEventsOnly,
            flushDeferred);

        if (_deferredRondelMove != null)
        {
            ScheduleDeferredMoveFlush(shortNamesSnapshot);
        }
        else
        {
            CancelDeferredMoveTimer();
        }

        lines.AddRange(promptsSnapshot);
        if (lines.Count > 0)
        {
            await _voice.SpeakLinesAsync(lines);
        }
    }

    private void CancelDeferredMoveTimer()
    {
        _deferredMoveCts?.Cancel();
        _deferredMoveCts?.Dispose();
        _deferredMoveCts = null;
    }

    private void ScheduleDeferredMoveFlush(Dictionary<string, string> shortNames)
    {
        CancelDeferredMoveTimer();
        _deferredMoveCts = new CancellationTokenSource();
        var token = _deferredMoveCts.Token;
        _ = FlushDeferredMoveAfterTimeoutAsync(shortNames, token);
    }

    private async Task FlushDeferredMoveAfterTimeoutAsync(Dictionary<string, string> shortNames, CancellationToken token)
    {
        try
        {
            await Task.Delay(DeferredRondelMoveTimeoutMs, token);
            if (token.IsCancellationRequested || _deferredRondelMove == null || !_voice.Settings.Enabled)
                return;

            var lines = ActionSpeechFormatter.FormatBatchWithDeferredMove(
                Array.Empty<GameActionDto>(),
                ref _deferredRondelMove,
                shortNames,
                _voice.Settings.KeyEventsOnly,
                flushDeferred: true);
            if (lines.Count > 0)
            {
                await _voice.SpeakLinesAsync(lines);
            }
        }
        catch (TaskCanceledException)
        {
            // Deferred move was merged with its follow-up action or cancelled.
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
        await CancelAsync(resetBaseline: true);
    }
}
