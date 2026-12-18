using System.Collections.Concurrent;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;

namespace Imperial2030.LoadTester;

public sealed record HttpSample(
    DateTime TimestampUtc,
    string EndpointGroup,
    string Method,
    int StatusCode,
    double LatencyMs,
    string? Error);

public sealed record ServerMetricSample(
    DateTime TimestampUtc,
    double AppCpuPct,
    double AppMemMiB,
    double PgCpuPct,
    double PgMemMiB,
    double NginxCpuPct,
    double NginxMemMiB,
    double HostLoad1m,
    double HostMemUsedMiB,
    double HostMemTotalMiB);

public sealed record PlayerOutcome(
    string Name,
    bool IsLocalRl,
    string BotLabel,
    int FinalScore,
    int Rank,
    int Cash,
    int BondScore);

public sealed record GameOutcome(
    Guid GameId,
    string GameName,
    DateTime StartedAtUtc,
    DateTime CompletedAtUtc,
    double DurationSeconds,
    int TurnCount,
    int PlayerCount,
    int LocalRlCount,
    string WinnerName,
    bool WinnerIsLocalRl,
    List<PlayerOutcome> Players);

public sealed record TimeBucketMetric(
    DateTime BucketStartUtc,
    double ElapsedSeconds,
    double RequestsPerSecond,
    int RequestCount,
    int ErrorCount,
    int RateLimit429Count,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    int ActiveGames);

public sealed record EndpointSummary(
    string Endpoint,
    int Count,
    int Errors,
    double MeanMs,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double MaxMs);

public sealed record CompetitorSummary(
    string Label,
    int Seats,
    int Wins,
    double WinRatePerSeatPct,
    double AvgRank,
    double AvgScore);

public sealed record MilestoneSnapshot(
    int MilestoneGames,
    DateTime CapturedAtUtc,
    double ElapsedSeconds,
    int ProvisionedAccounts,
    int ActiveGamesNow,
    int TotalRequests,
    int TotalErrors,
    int Total429,
    int Total5xx,
    double OverallRps,
    double OverallP50Ms,
    double OverallP95Ms,
    double OverallP99Ms,
    double OverallMaxMs,
    string ModelName,
    int LocalRlGamesPlayed,
    int LocalRlWins,
    double LocalRlWinRatePct,
    double LocalRlAvgRank,
    double LocalRlAvgScore,
    double ServerBotAvgScore,
    double AvgGameDurationSeconds,
    double AvgTurnsPerGame,
    List<CompetitorSummary> Competitors,
    List<EndpointSummary> Endpoints,
    List<TimeBucketMetric> TimeSeries,
    List<ServerMetricSample> ServerSamples,
    List<GameOutcome> Games);

public sealed class MetricsCollector
{
    private const int TimeBucketSeconds = 10;

    private readonly string _modelName;
    private readonly DateTime _startedAtUtc = DateTime.UtcNow;

    public MetricsCollector(string modelName = LoadTestConfig.DefaultModelName)
    {
        _modelName = string.IsNullOrWhiteSpace(modelName) ? LoadTestConfig.DefaultModelName : modelName;
    }
    private readonly ConcurrentQueue<HttpSample> _httpSamples = new();
    private readonly ConcurrentQueue<ServerMetricSample> _serverSamples = new();
    private readonly ConcurrentDictionary<Guid, GameOutcome> _completedGames = new();
    private readonly ConcurrentDictionary<long, int> _bucketActiveGamesPeak = new();

    private int _activeGames;
    private int _provisionedAccounts;

    public DateTime StartedAtUtc => _startedAtUtc;
    public int CompletedGameCount => _completedGames.Count;
    public int ActiveGames => Volatile.Read(ref _activeGames);
    public int ProvisionedAccounts => Volatile.Read(ref _provisionedAccounts);

    public void SetProvisionedAccounts(int count) => Volatile.Write(ref _provisionedAccounts, count);

    public void IncrementActiveGames()
    {
        int current = Interlocked.Increment(ref _activeGames);
        RecordBucketActiveGames(current);
    }

    public void DecrementActiveGames()
    {
        int current = Interlocked.Decrement(ref _activeGames);
        if (current < 0) Interlocked.CompareExchange(ref _activeGames, 0, current);
    }

    private void RecordBucketActiveGames(int count)
    {
        long bucketIdx = (long)((DateTime.UtcNow - _startedAtUtc).TotalSeconds / TimeBucketSeconds);
        _bucketActiveGamesPeak.AddOrUpdate(bucketIdx, count, (_, existing) => Math.Max(existing, count));
    }

    public void RecordHttp(string endpointGroup, string method, int statusCode, double latencyMs, string? error = null)
    {
        var now = DateTime.UtcNow;
        _httpSamples.Enqueue(new HttpSample(now, endpointGroup, method, statusCode, latencyMs, error));
        RecordBucketActiveGames(ActiveGames);
    }

    public void RecordServerSample(ServerMetricSample sample)
    {
        _serverSamples.Enqueue(sample);
    }

    public bool TryRecordCompletedGame(GameDetailDto finalDto, DateTime startedAtUtc, string accountPrefix, out GameOutcome outcome)
    {
        var completedAtUtc = DateTime.UtcNow;
        var powerByNation = finalDto.NationStates.ToDictionary(ns => ns.Nation, ns => ns.Power);

        var scored = finalDto.Players.Select(p =>
        {
            int bondScore = p.Bonds.Sum(b =>
            {
                int power = powerByNation.GetValueOrDefault(b.Nation, 0);
                return b.Interest * RondelData.GetPowerFactor(power);
            });
            int total = p.Cash + bondScore;
            bool isLocalRl = !p.IsBot && p.UserName.StartsWith(accountPrefix, StringComparison.OrdinalIgnoreCase);
            string botLabel = isLocalRl ? $"{_modelName} (local)" : p.IsBot ? ExtractLabel(p.UserName) : "Human";
            return (Player: p, Total: total, BondScore: bondScore, IsLocal: isLocalRl, Label: botLabel);
        })
        .OrderByDescending(x => x.Total)
        .ThenByDescending(x => x.Player.Cash)
        .ToList();

        var players = new List<PlayerOutcome>(scored.Count);
        for (int i = 0; i < scored.Count; i++)
        {
            var s = scored[i];
            players.Add(new PlayerOutcome(
                s.Player.UserName,
                s.IsLocal,
                s.Label,
                s.Total,
                i + 1,
                s.Player.Cash,
                s.BondScore));
        }

        string winnerName = !string.IsNullOrWhiteSpace(finalDto.WinnerName)
            ? finalDto.WinnerName
            : players.FirstOrDefault()?.Name ?? "Unknown";
        bool winnerIsLocal = players.FirstOrDefault()?.IsLocalRl == true
            || winnerName.StartsWith(accountPrefix, StringComparison.OrdinalIgnoreCase);

        outcome = new GameOutcome(
            finalDto.Id,
            finalDto.Name,
            startedAtUtc,
            completedAtUtc,
            Math.Max(0.1, (completedAtUtc - startedAtUtc).TotalSeconds),
            DtoToGameMapper.DeriveTurnCount(finalDto),
            finalDto.Players.Count,
            players.Count(p => p.IsLocalRl),
            winnerName,
            winnerIsLocal,
            players);

        return _completedGames.TryAdd(finalDto.Id, outcome);
    }

    public MilestoneSnapshot CreateSnapshot(int milestoneGames)
    {
        var now = DateTime.UtcNow;
        double elapsed = Math.Max(0.1, (now - _startedAtUtc).TotalSeconds);
        var httpList = _httpSamples.ToArray();
        var serverList = _serverSamples.OrderBy(s => s.TimestampUtc).ToList();
        var gameList = _completedGames.Values.OrderBy(g => g.CompletedAtUtc).ToList();

        var allLatencies = httpList.Select(s => s.LatencyMs).OrderBy(x => x).ToArray();
        int total429 = httpList.Count(s => s.StatusCode == 429);
        int total5xx = httpList.Count(s => s.StatusCode >= 500 || s.StatusCode == 0);
        int totalErrors = httpList.Count(s => s.StatusCode == 0 || s.StatusCode >= 400);

        var endpoints = httpList
            .GroupBy(s => $"{s.Method} {s.EndpointGroup}")
            .Select(g =>
            {
                var arr = g.Select(x => x.LatencyMs).OrderBy(x => x).ToArray();
                return new EndpointSummary(
                    g.Key,
                    arr.Length,
                    g.Count(x => x.StatusCode == 0 || x.StatusCode >= 400),
                    arr.Length > 0 ? Math.Round(arr.Average(), 1) : 0,
                    Percentile(arr, 0.50),
                    Percentile(arr, 0.95),
                    Percentile(arr, 0.99),
                    arr.Length > 0 ? Math.Round(arr[^1], 1) : 0);
            })
            .OrderByDescending(e => e.Count)
            .ToList();

        var timeSeries = httpList
            .GroupBy(s => Math.Max(0L, (long)((s.TimestampUtc - _startedAtUtc).TotalSeconds / TimeBucketSeconds)))
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var arr = g.Select(x => x.LatencyMs).OrderBy(x => x).ToArray();
                double bucketElapsed = g.Key * TimeBucketSeconds;
                return new TimeBucketMetric(
                    _startedAtUtc.AddSeconds(bucketElapsed),
                    bucketElapsed,
                    Math.Round(arr.Length / (double)TimeBucketSeconds, 2),
                    arr.Length,
                    g.Count(x => x.StatusCode == 0 || x.StatusCode >= 400),
                    g.Count(x => x.StatusCode == 429),
                    Percentile(arr, 0.50),
                    Percentile(arr, 0.95),
                    Percentile(arr, 0.99),
                    _bucketActiveGamesPeak.GetValueOrDefault(g.Key, 0));
            })
            .ToList();

        var localPlayerSeats = gameList.SelectMany(g => g.Players.Where(p => p.IsLocalRl)).ToList();
        var serverBotSeats = gameList.SelectMany(g => g.Players.Where(p => !p.IsLocalRl)).ToList();
        int localWins = gameList.Count(g => g.WinnerIsLocalRl);
        double winRatePct = gameList.Count > 0 ? Math.Round(100.0 * localWins / gameList.Count, 1) : 0;

        var competitors = gameList
            .SelectMany(g => g.Players)
            .GroupBy(p => p.BotLabel)
            .Select(grp =>
            {
                int seats = grp.Count();
                int wins = grp.Count(p => p.Rank == 1);
                return new CompetitorSummary(
                    grp.Key,
                    seats,
                    wins,
                    seats > 0 ? Math.Round(100.0 * wins / seats, 1) : 0,
                    Math.Round(grp.Average(p => p.Rank), 2),
                    Math.Round(grp.Average(p => p.FinalScore), 1));
            })
            .OrderBy(c => c.AvgRank)
            .ThenByDescending(c => c.AvgScore)
            .ToList();

        return new MilestoneSnapshot(
            milestoneGames,
            now,
            Math.Round(elapsed, 1),
            ProvisionedAccounts,
            ActiveGames,
            httpList.Length,
            totalErrors,
            total429,
            total5xx,
            Math.Round(httpList.Length / elapsed, 2),
            Percentile(allLatencies, 0.50),
            Percentile(allLatencies, 0.95),
            Percentile(allLatencies, 0.99),
            allLatencies.Length > 0 ? Math.Round(allLatencies[^1], 1) : 0,
            _modelName,
            gameList.Count,
            localWins,
            winRatePct,
            localPlayerSeats.Count > 0 ? Math.Round(localPlayerSeats.Average(p => p.Rank), 2) : 0,
            localPlayerSeats.Count > 0 ? Math.Round(localPlayerSeats.Average(p => p.FinalScore), 1) : 0,
            serverBotSeats.Count > 0 ? Math.Round(serverBotSeats.Average(p => p.FinalScore), 1) : 0,
            gameList.Count > 0 ? Math.Round(gameList.Average(g => g.DurationSeconds), 1) : 0,
            gameList.Count > 0 ? Math.Round(gameList.Average(g => g.TurnCount), 1) : 0,
            competitors,
            endpoints,
            timeSeries,
            serverList,
            gameList);
    }

    public static double Percentile(double[] sortedValues, double p)
    {
        if (sortedValues.Length == 0) return 0;
        double idx = (sortedValues.Length - 1) * p;
        int lo = (int)Math.Floor(idx);
        int hi = (int)Math.Ceiling(idx);
        if (lo == hi) return Math.Round(sortedValues[lo], 1);
        double frac = idx - lo;
        return Math.Round(sortedValues[lo] * (1 - frac) + sortedValues[hi] * frac, 1);
    }

    private static string ExtractLabel(string name)
    {
        int open = name.LastIndexOf('(');
        int close = name.LastIndexOf(')');
        return open >= 0 && close > open + 1 ? name.Substring(open + 1, close - open - 1).Trim() : name;
    }
}
