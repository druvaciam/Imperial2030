using System.Collections.Concurrent;
using Imperial2030.Shared.Models;
using Microsoft.AspNetCore.SignalR.Client;

namespace Imperial2030.LoadTester;

public sealed class LoadTestRunner
{
    private static readonly TimeSpan GameStallTimeout = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan LobbyPollInterval = TimeSpan.FromSeconds(2);

    private readonly LoadTestConfig _config;
    private readonly MetricsCollector _metrics;
    private readonly ApiClient _api;
    private readonly ConcurrentQueue<AccountSession> _accountPool = new();
    private readonly SemaphoreSlim _accountAvailable = new(0);
    private readonly SemaphoreSlim _lobbyCreationGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, int> _localSeatsByGame = new();
    private readonly ConcurrentDictionary<Guid, List<string>> _preSeatedBotsByGame = new();
    private readonly object _milestoneLock = new();

    private IReadOnlyList<string> _rlBots = Array.Empty<string>();
    private IReadOnlyList<string> _otherBots = Array.Empty<string>();
    private IReadOnlyList<string> _resolvedRequiredBots = Array.Empty<string>();
    private int _gameSeq;
    private int _gamesStartedOrInFlight;
    private int _nextMilestone;

    public LoadTestRunner(LoadTestConfig config, MetricsCollector metrics, ApiClient api)
    {
        _config = config;
        _metrics = metrics;
        _api = api;
        _nextMilestone = config.ChartEveryGames;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        VerifyLocalModelExists();
        await DiscoverServerBotsAsync(ct);

        using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var monitor = new ServerMonitor(_config, _metrics);
        var monitorTask = monitor.RunAsync(monitorCts.Token);

        // Stream accounts into the worker pool as they are registered/logged in (honors 20 req / 60s auth limit).
        var provisioner = new AccountProvisioner(_config, _api, _metrics);
        var provisionTask = Task.Run(async () =>
        {
            await provisioner.ProvisionStreamingAsync(session =>
            {
                _accountPool.Enqueue(session);
                _accountAvailable.Release();
            }, ct);
        }, ct);

        Console.WriteLine($"[Runner] Launching {_config.WorkerCount} parallel player workers (target={_config.TargetGames} games, maxActive={_config.MaxActiveGames}, wait={_config.WaitMinSeconds}-{_config.WaitMaxSeconds}s)");

        using var workersCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var workerTasks = Enumerable.Range(1, _config.WorkerCount)
            .Select(id => RunWorkerLoopAsync(id, workersCts.Token))
            .ToArray();

        await Task.WhenAll(workerTasks);

        // Ensure all requested accounts (e.g. all 100) have finished provisioning before exiting.
        if (!provisionTask.IsCompleted)
        {
            Console.WriteLine($"[Runner] Target games reached; waiting for remaining accounts ({_metrics.ProvisionedAccounts}/{_config.AccountCount}) to finish provisioning...");
            await provisionTask;
        }
        else
        {
            await provisionTask;
        }

        monitorCts.Cancel();
        try { await monitorTask; } catch (OperationCanceledException) { }

        // Always emit final report if the last completed count didn't already trigger a milestone.
        int completed = _metrics.CompletedGameCount;
        if (completed > 0 && (completed % _config.ChartEveryGames != 0 || completed < _nextMilestone))
        {
            EmitMilestone(completed);
        }
    }

    private void VerifyLocalModelExists()
    {
        string onnxPath = Path.Combine(AppContext.BaseDirectory, $"{_config.ModelName}.onnx");
        if (!File.Exists(onnxPath))
        {
            throw new FileNotFoundException(
                $"Local ONNX model '{_config.ModelName}.onnx' not found in {AppContext.BaseDirectory}. Copy it into Server/ and rebuild LoadTester.",
                onnxPath);
        }
        Console.WriteLine($"[Runner] Local ONNX model verified: {onnxPath}");
    }

    private async Task DiscoverServerBotsAsync(CancellationToken ct)
    {
        var resp = await _api.GetAvailableBotsAsync(ct);
        var all = resp.Ok && resp.Data is { Count: > 0 } ? resp.Data : new List<string> { "Default" };
        _rlBots = all.Where(b => b.StartsWith("RL", StringComparison.OrdinalIgnoreCase)).ToList();
        _otherBots = all.Where(b => !b.StartsWith("RL", StringComparison.OrdinalIgnoreCase)).ToList();
        if (_rlBots.Count == 0) _rlBots = all;
        if (_otherBots.Count == 0) _otherBots = all;

        var resolved = new List<string>();
        foreach (var req in _config.RequiredBots)
        {
            var match = all.FirstOrDefault(b => b.Equals(req, StringComparison.OrdinalIgnoreCase));
            if (match != null) resolved.Add(match);
        }
        _resolvedRequiredBots = resolved;
        Console.WriteLine($"[Runner] Server bots discovered: RL=[{string.Join(", ", _rlBots)}] | Other=[{string.Join(", ", _otherBots)}] | Required({ _config.MinBotEnemies })=[{string.Join(", ", _resolvedRequiredBots)}]");
    }

    private async Task RunWorkerLoopAsync(int workerId, CancellationToken ct)
    {
        var driver = new RlTurnDriver(_api, _config.ModelName);

        while (!ct.IsCancellationRequested)
        {
            if (_metrics.CompletedGameCount >= _config.TargetGames)
            {
                break;
            }

            // Wait for an idle authenticated account (check periodically so workers exit promptly when target games finish).
            if (!await _accountAvailable.WaitAsync(TimeSpan.FromSeconds(2), ct))
            {
                continue;
            }

            if (!_accountPool.TryDequeue(out var session))
            {
                continue;
            }

            try
            {
                if (_metrics.CompletedGameCount >= _config.TargetGames)
                {
                    break;
                }

                // 1. Check open load-test lobbies first and try to join one.
                Guid? joinedGameId = await TryJoinOpenLobbyAsync(session, ct);
                if (joinedGameId.HasValue)
                {
                    await PlayGameAsParticipantAsync(workerId, session, joinedGameId.Value, isHost: false, driver, ct);
                    continue;
                }

                // 2. Otherwise try to create a new lobby game (if below concurrency & target caps).
                var created = await TryCreateLobbyAsync(session, ct);
                if (created != null)
                {
                    bool activeCounted = true;
                    _metrics.IncrementActiveGames();
                    try
                    {
                        bool started = await HostWaitFillAndStartAsync(workerId, session, created.Id, created.Name, ct);
                        if (started)
                        {
                            await PlayGameAsParticipantAsync(workerId, session, created.Id, isHost: true, driver, ct);
                        }
                        else
                        {
                            Interlocked.Decrement(ref _gamesStartedOrInFlight);
                        }
                    }
                    finally
                    {
                        if (activeCounted) _metrics.DecrementActiveGames();
                    }
                }
                else
                {
                    // At concurrency cap or no open lobbies yet; sleep briefly before re-checking.
                    await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(2, 5)), ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[W{workerId:00}/{session.UserName}] Unexpected worker error: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            finally
            {
                // Return account to the back of the queue so all 100 accounts cycle fairly.
                _accountPool.Enqueue(session);
                _accountAvailable.Release();
            }
        }
    }

    private async Task<Guid?> TryJoinOpenLobbyAsync(AccountSession session, CancellationToken ct)
    {
        var resp = await _api.GetLobbyGamesAsync(_config.GameNamePrefix, session.Token, pageSize: 100, ct);
        if (!resp.Ok || resp.Data?.Items == null || resp.Data.Items.Count == 0)
        {
            return null;
        }

        int maxLocalSeats = Math.Max(1, _config.MaxGamePlayers - _config.MinBotEnemies);

        // Shuffle open lobbies so parallel threads spread across lobbies cleanly.
        var candidates = resp.Data.Items
            .Where(g => g.Status == GameStatus.Lobby
                        && !g.IsPrivate
                        && !g.IsFull
                        && !g.IsCurrentUserInGame
                        && g.Name.StartsWith(_config.GameNamePrefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(_ => Random.Shared.Next())
            .ToList();

        foreach (var lobby in candidates)
        {
            if (!TryReserveLocalSeat(lobby.Id, maxLocalSeats))
            {
                continue;
            }

            var join = await _api.JoinGameAsync(lobby.Id, session.Token, ct);
            if (join.Ok)
            {
                Console.WriteLine($"[Lobby] {session.UserName} joined {lobby.Name} ({lobby.Id.ToString()[..8]})");
                return lobby.Id;
            }

            ReleaseLocalSeat(lobby.Id);
        }

        return null;
    }

    private bool TryReserveLocalSeat(Guid gameId, int maxLocalSeats)
    {
        while (true)
        {
            int current = _localSeatsByGame.GetOrAdd(gameId, 1);
            if (current >= maxLocalSeats) return false;
            if (_localSeatsByGame.TryUpdate(gameId, current + 1, current)) return true;
        }
    }

    private void ReleaseLocalSeat(Guid gameId)
    {
        while (_localSeatsByGame.TryGetValue(gameId, out int current) && current > 0)
        {
            if (_localSeatsByGame.TryUpdate(gameId, current - 1, current)) return;
        }
    }

    private async Task<GameDto?> TryCreateLobbyAsync(AccountSession session, CancellationToken ct)
    {
        await _lobbyCreationGate.WaitAsync(ct);
        try
        {
            if (_metrics.ActiveGames >= _config.MaxActiveGames)
            {
                return null;
            }
            if (Volatile.Read(ref _gamesStartedOrInFlight) >= _config.TargetGames)
            {
                return null;
            }

            // Re-check once inside the gate so two workers don't open two lobbies when one still has a local seat.
            int maxLocalSeats = Math.Max(1, _config.MaxGamePlayers - _config.MinBotEnemies);
            var existing = await _api.GetLobbyGamesAsync(_config.GameNamePrefix, session.Token, pageSize: 10, ct);
            if (existing.Ok && existing.Data?.Items.Any(g =>
                    g.Status == GameStatus.Lobby && !g.IsFull && !g.IsCurrentUserInGame
                    && g.Name.StartsWith(_config.GameNamePrefix, StringComparison.OrdinalIgnoreCase)
                    && _localSeatsByGame.GetValueOrDefault(g.Id, 1) < maxLocalSeats) == true)
            {
                return null;
            }

            int seq = Interlocked.Increment(ref _gameSeq);
            string gameName = $"{_config.GameNamePrefix}{seq}";
            int maxPlayers = _config.MaxGamePlayers;

            var createResp = await _api.CreateGameAsync(gameName, maxPlayers, session.Token, ct);
            if (!createResp.Ok || createResp.Data == null)
            {
                Console.WriteLine($"[Lobby] Failed to create {gameName}: HTTP {createResp.StatusCode} {createResp.Error}");
                return null;
            }

            var gameId = createResp.Data.Id;
            _localSeatsByGame[gameId] = 1;

            // Pre-seat the required bot enemies (e.g. RL-6, RL-5, Default) immediately on creation
            // so other local RL player threads cannot crowd them out during the lobby wait window.
            var preSeatedBots = new List<string>();
            for (int i = 0; i < _config.MinBotEnemies; i++)
            {
                string botType = i < _resolvedRequiredBots.Count
                    ? _resolvedRequiredBots[i]
                    : PickBotType();
                var addResp = await _api.AddBotAsync(gameId, botType, session.Token, ct);
                if (addResp.Ok)
                {
                    preSeatedBots.Add(botType);
                }
            }
            _preSeatedBotsByGame[gameId] = preSeatedBots;

            Interlocked.Increment(ref _gamesStartedOrInFlight);
            Console.WriteLine($"[Lobby] {session.UserName} created {gameName} ({gameId.ToString()[..8]}) with {preSeatedBots.Count} pre-seated bots [{string.Join(",", preSeatedBots)}] [active={_metrics.ActiveGames + 1}/{_config.MaxActiveGames}]");
            return createResp.Data;
        }
        finally
        {
            _lobbyCreationGate.Release();
        }
    }

    private async Task<bool> HostWaitFillAndStartAsync(
        int workerId,
        AccountSession host,
        Guid gameId,
        string gameName,
        CancellationToken ct)
    {
        int waitSec = Random.Shared.Next(_config.WaitMinSeconds, _config.WaitMaxSeconds + 1);
        var deadline = DateTime.UtcNow.AddSeconds(waitSec);
        int targetPlayers = Random.Shared.Next(_config.MinGamePlayers, _config.MaxGamePlayers + 1);

        // Wait 30–60s for other player threads to join, waking early if the lobby reaches MaxGamePlayers.
        GameDetailDto? latest = null;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            var detail = await _api.GetGameAsync(gameId, host.Token, ct);
            if (detail.Ok && detail.Data != null)
            {
                latest = detail.Data;
                if (latest.Status != GameStatus.Lobby)
                {
                    return latest.Status == GameStatus.InProgress;
                }
                if (latest.Players.Count >= _config.MaxGamePlayers)
                {
                    break;
                }
            }

            var remaining = deadline - DateTime.UtcNow;
            var delay = remaining < LobbyPollInterval ? remaining : LobbyPollInterval;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
        }

        // Refresh lobby count before adding bots.
        var finalCheck = await _api.GetGameAsync(gameId, host.Token, ct);
        if (finalCheck.Ok && finalCheck.Data != null) latest = finalCheck.Data;
        if (latest == null) return false;
        if (latest.Status != GameStatus.Lobby) return latest.Status == GameStatus.InProgress;

        int currentPlayers = latest.Players.Count;
        int currentHumans = latest.Players.Count(p => !p.IsBot);
        int seatsToFill = Math.Max(0, targetPlayers - currentPlayers);
        if (currentPlayers + seatsToFill < 2) seatsToFill = 2 - currentPlayers;

        var preSeated = _preSeatedBotsByGame.TryRemove(gameId, out var initialBots) ? initialBots : new List<string>();
        var addedBots = new List<string>(preSeated);
        for (int i = 0; i < seatsToFill; i++)
        {
            string botType = PickBotType();
            var addResp = await _api.AddBotAsync(gameId, botType, host.Token, ct);
            if (addResp.Ok)
            {
                addedBots.Add(botType);
            }
            else if (addResp.StatusCode == 400 && addResp.Error?.Contains("full", StringComparison.OrdinalIgnoreCase) == true)
            {
                break;
            }
        }

        _localSeatsByGame.TryRemove(gameId, out _);

        var startResp = await _api.StartGameAsync(gameId, host.Token, ct);
        if (!startResp.Ok)
        {
            Console.WriteLine($"[W{workerId:00}] Failed to start {gameName}: HTTP {startResp.StatusCode} {startResp.Error}");
            return false;
        }

        Console.WriteLine($"[Game] Started {gameName} ({gameId.ToString()[..8]}) after {waitSec}s wait: {currentHumans} local {_config.ModelName} + {addedBots.Count} bots [{string.Join(",", addedBots)}]");
        return true;
    }

    private string PickBotType()
    {
        var pool = Random.Shared.NextDouble() < _config.RlBotProbability ? _rlBots : _otherBots;
        return pool[Random.Shared.Next(pool.Count)];
    }

    private async Task PlayGameAsParticipantAsync(
        int workerId,
        AccountSession session,
        Guid gameId,
        bool isHost,
        RlTurnDriver driver,
        CancellationToken ct)
    {
        var gameStartedAtUtc = DateTime.UtcNow;
        var lastProgressAtUtc = DateTime.UtcNow;
        int lastTurn = -1;
        int lastActionCount = -1;
        long? lastActionOrderIndex = null;
        var knownActions = new List<GameActionDto>();
        var knownActionIds = new HashSet<Guid>();

        async Task<ApiResponse<GameDetailDto>> FetchMergedGameAsync()
        {
            var resp = await _api.GetGameAsync(gameId, session.Token, ct, lastActionOrderIndex);
            if (resp.Ok && resp.Data != null)
            {
                foreach (var action in resp.Data.Actions)
                {
                    if (knownActionIds.Add(action.Id))
                    {
                        knownActions.Add(action);
                        if (!lastActionOrderIndex.HasValue || action.OrderIndex > lastActionOrderIndex.Value)
                        {
                            lastActionOrderIndex = action.OrderIndex;
                        }
                    }
                }
                resp.Data.Actions = knownActions.ToList();
            }
            return resp;
        }

        using var wakeSignal = new SemaphoreSlim(1, 1);
        HubConnection? hub = null;

        try
        {
            hub = new HubConnectionBuilder()
                .WithUrl($"{_config.BaseUrl}/gamehub", opts =>
                {
                    opts.AccessTokenProvider = () => Task.FromResult<string?>(session.Token);
                })
                .WithAutomaticReconnect()
                .Build();

            void Pulse()
            {
                if (wakeSignal.CurrentCount == 0) wakeSignal.Release();
            }

            hub.On<Guid>("GameUpdated", id => { if (id == gameId) Pulse(); });
            hub.On<Guid>("GameStarted", id => { if (id == gameId) Pulse(); });
            hub.On<Guid>("GameEnded", id => { if (id == gameId) Pulse(); });

            await hub.StartAsync(ct);
            await hub.InvokeAsync<int>("JoinGameGroup", gameId.ToString(), false, ct);
        }
        catch (Exception ex)
        {
            // SignalR is an optimization; 2s fallback polling still drives the game cleanly.
            Console.WriteLine($"[W{workerId:00}/{session.UserName}] SignalR connect warning for {gameId.ToString()[..8]}: {ex.Message}");
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var detail = await FetchMergedGameAsync();
                if (!detail.Ok || detail.Data == null)
                {
                    if (detail.StatusCode == 404)
                    {
                        break;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    continue;
                }

                var dto = detail.Data;
                int derivedTurn = DtoToGameMapper.DeriveTurnCount(dto);
                if (derivedTurn != lastTurn || dto.Actions.Count != lastActionCount)
                {
                    lastTurn = derivedTurn;
                    lastActionCount = dto.Actions.Count;
                    lastProgressAtUtc = DateTime.UtcNow;
                }

                if (dto.Status == GameStatus.Finished)
                {
                    if (_metrics.TryRecordCompletedGame(dto, gameStartedAtUtc, _config.AccountPrefix, out var outcome))
                    {
                        int totalDone = _metrics.CompletedGameCount;
                        Console.WriteLine($"[Done {totalDone}/{_config.TargetGames}] {outcome.GameName} finished in {outcome.DurationSeconds:0.0}s ({outcome.TurnCount} turns) | Winner: {outcome.WinnerName} ({_config.ModelName}={outcome.WinnerIsLocalRl})");
                        CheckMilestone(totalDone);
                    }
                    break;
                }

                if (dto.Status == GameStatus.InProgress)
                {
                    // Drain consecutive actions owned by this player (e.g. rondel move -> fleet moves -> army moves -> end turn)
                    bool keepActing = true;
                    int burst = 0;
                    while (keepActing && burst < 40 && !ct.IsCancellationRequested)
                    {
                        burst++;
                        var step = await driver.TryActAsync(gameId, dto, session.UserId, session.Token, ct);
                        if (step.Outcome == TurnStepOutcome.Acted)
                        {
                            lastProgressAtUtc = DateTime.UtcNow;
                            var refreshed = await FetchMergedGameAsync();
                            if (refreshed.Ok && refreshed.Data != null)
                            {
                                dto = refreshed.Data;
                                if (dto.Status == GameStatus.Finished) break;
                            }
                            else
                            {
                                keepActing = false;
                            }
                        }
                        else if (step.Outcome == TurnStepOutcome.StaleState)
                        {
                            // Refresh once on stale state, then wait for next pulse.
                            keepActing = false;
                        }
                        else if (step.Outcome == TurnStepOutcome.Error)
                        {
                            Console.WriteLine($"[W{workerId:00}/{session.UserName}] Turn step error in {dto.Name}: {step.Detail}");
                            keepActing = false;
                        }
                        else
                        {
                            keepActing = false;
                        }
                    }

                    if (dto.Status == GameStatus.Finished) continue;
                }

                if (DateTime.UtcNow - lastProgressAtUtc > GameStallTimeout)
                {
                    Console.WriteLine($"[W{workerId:00}/{session.UserName}] WARNING: Game {dto.Name} ({gameId.ToString()[..8]}) stalled > {GameStallTimeout.TotalMinutes:0}m at turn {dto.TurnCount}; detaching.");
                    if (isHost) Interlocked.Decrement(ref _gamesStartedOrInFlight);
                    break;
                }

                await wakeSignal.WaitAsync(_config.FallbackPollMs, ct);
            }
        }
        finally
        {
            if (hub != null)
            {
                try { await hub.DisposeAsync(); } catch { }
            }
        }
    }

    private void CheckMilestone(int completedCount)
    {
        lock (_milestoneLock)
        {
            while (completedCount >= _nextMilestone)
            {
                EmitMilestone(_nextMilestone);
                _nextMilestone += _config.ChartEveryGames;
            }
        }
    }

    private void EmitMilestone(int milestone)
    {
        var snapshot = _metrics.CreateSnapshot(milestone);
        var (htmlPath, _) = ReportGenerator.WriteMilestoneReport(snapshot, _config.ReportDirectory);
        ReportGenerator.PrintConsoleSummary(snapshot, Path.GetFullPath(htmlPath));
    }
}

public static class LoadTesterApp
{
    public static async Task<int> Main(string[] args)
    {
        var config = LoadTestConfig.Parse(args);
        Console.WriteLine($"Imperial 2030 LoadTester starting -> {config.BaseUrl}");
        Console.WriteLine($"Model={config.ModelName} | Accounts={config.AccountCount} ({config.AccountPrefix}1..{config.AccountCount}) | Games={config.TargetGames} (chart every {config.ChartEveryGames}) | Workers={config.WorkerCount} | MaxActive={config.MaxActiveGames}");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Console.WriteLine("[Main] Ctrl+C received, stopping gracefully...");
            cts.Cancel();
        };

        var metrics = new MetricsCollector(config.ModelName);
        using var api = new ApiClient(config.BaseUrl, metrics);
        var runner = new LoadTestRunner(config, metrics, api);

        try
        {
            await runner.RunAsync(cts.Token);
            Console.WriteLine("[Main] Load test completed successfully.");
            return 0;
        }
        catch (OperationCanceledException)
        {
            var snap = metrics.CreateSnapshot(metrics.CompletedGameCount);
            var (htmlPath, _) = ReportGenerator.WriteMilestoneReport(snap, config.ReportDirectory);
            ReportGenerator.PrintConsoleSummary(snap, Path.GetFullPath(htmlPath));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Main] Fatal error: {ex}");
            return 1;
        }
    }
}
