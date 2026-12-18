using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json;

namespace Imperial2030.LoadTester;

public sealed record AccountSession(
    string UserName,
    string UserId,
    string Token,
    DateTime ExpiresAtUtc);

/// <summary>
/// Registers and signs in load-test accounts while strictly respecting the server's
/// RateLimitPolicies.Auth (20 req / 60s) and Retry-After headers. Caches valid JWTs to disk
/// and streams each ready account immediately into the worker pool.
/// </summary>
public sealed class AccountProvisioner
{
    private static readonly JsonSerializerOptions CacheJsonOptions = new() { WriteIndented = true };
    private static readonly TimeSpan ExpirySafetyMargin = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan Default429Backoff = TimeSpan.FromSeconds(65);
    private static readonly TimeSpan AuthWindow = TimeSpan.FromSeconds(61);

    private readonly LoadTestConfig _config;
    private readonly ApiClient _api;
    private readonly MetricsCollector _metrics;
    private readonly Queue<DateTime> _authTimestamps = new();
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, AccountSession> _cache = new(StringComparer.OrdinalIgnoreCase);

    public AccountProvisioner(LoadTestConfig config, ApiClient api, MetricsCollector metrics)
    {
        _config = config;
        _api = api;
        _metrics = metrics;
    }

    public async Task ProvisionStreamingAsync(Action<AccountSession> onAccountReady, CancellationToken ct)
    {
        LoadCache();

        int readyCount = 0;
        for (int i = 1; i <= _config.AccountCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            string userName = $"{_config.AccountPrefix}{i}";
            string email = $"{userName}@{LoadTestConfig.DefaultEmailDomain}";

            if (_cache.TryGetValue(userName, out var cached)
                && cached.ExpiresAtUtc > DateTime.UtcNow.Add(ExpirySafetyMargin)
                && !string.IsNullOrWhiteSpace(cached.UserId)
                && !string.IsNullOrWhiteSpace(cached.Token))
            {
                readyCount++;
                _metrics.SetProvisionedAccounts(readyCount);
                onAccountReady(cached);
                continue;
            }

            var session = await RegisterOrLoginAsync(userName, email, ct);
            if (session != null)
            {
                lock (_cacheLock)
                {
                    _cache[userName] = session;
                    SaveCacheLocked();
                }
                readyCount++;
                _metrics.SetProvisionedAccounts(readyCount);
                onAccountReady(session);

                if (readyCount == 1 || readyCount % 10 == 0 || readyCount == _config.AccountCount)
                {
                    Console.WriteLine($"[Auth] Provisioned {readyCount}/{_config.AccountCount} accounts (latest: {userName})");
                }
            }
            else
            {
                Console.WriteLine($"[Auth] WARNING: Failed to provision {userName}, skipping.");
            }
        }
    }

    private async Task<AccountSession?> RegisterOrLoginAsync(string userName, string email, CancellationToken ct)
    {
        // Try register first (returns 200 without token if newly created, or 400 "already taken" if existing).
        for (int attempt = 0; attempt < 5; attempt++)
        {
            await WaitForAuthBudgetAsync(ct);
            var reg = await _api.RegisterAsync(userName, email, _config.Password, ct);
            if (reg.StatusCode == 429)
            {
                await HandleRateLimitAsync(reg.RetryAfter, $"register {userName}", ct);
                continue;
            }
            if (reg.Ok)
            {
                break;
            }
            if (reg.StatusCode == 400 && (reg.Error?.Contains("already taken", StringComparison.OrdinalIgnoreCase) == true
                                          || reg.Data?.Error?.Contains("already taken", StringComparison.OrdinalIgnoreCase) == true))
            {
                break; // Account already exists; proceed to login
            }
            if (reg.StatusCode == 0 || reg.StatusCode >= 500)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
                continue;
            }
            Console.WriteLine($"[Auth] Unexpected register response for {userName}: HTTP {reg.StatusCode} {reg.Error}");
            break;
        }

        // Login to obtain JWT (and parse UserId + Expiry directly from JWT without spending another auth call on /me).
        for (int attempt = 0; attempt < 5; attempt++)
        {
            await WaitForAuthBudgetAsync(ct);
            var login = await _api.LoginAsync(userName, _config.Password, ct);
            if (login.StatusCode == 429)
            {
                await HandleRateLimitAsync(login.RetryAfter, $"login {userName}", ct);
                continue;
            }
            if (login.Ok && !string.IsNullOrWhiteSpace(login.Data?.Token))
            {
                return ParseJwtSession(userName, login.Data.Token!);
            }
            if (login.StatusCode == 0 || login.StatusCode >= 500)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
                continue;
            }
            Console.WriteLine($"[Auth] Login failed for {userName}: HTTP {login.StatusCode} {login.Error}");
            return null;
        }

        return null;
    }

    public static AccountSession ParseJwtSession(string userName, string token)
    {
        var handler = new JwtSecurityTokenHandler();
        var jwt = handler.ReadJwtToken(token);
        string userId = jwt.Claims.FirstOrDefault(c => c.Type == JwtRegisteredClaimNames.Sub)?.Value
            ?? jwt.Claims.FirstOrDefault(c => c.Type == ClaimTypes.NameIdentifier)?.Value
            ?? jwt.Claims.FirstOrDefault(c => c.Type == "nameid")?.Value
            ?? string.Empty;
        return new AccountSession(userName, userId, token, jwt.ValidTo.ToUniversalTime());
    }

    private async Task WaitForAuthBudgetAsync(CancellationToken ct)
    {
        int maxPerWindow = Math.Max(1, _config.AuthRequestsPerMinute);
        while (true)
        {
            var now = DateTime.UtcNow;
            while (_authTimestamps.Count > 0 && now - _authTimestamps.Peek() >= AuthWindow)
            {
                _authTimestamps.Dequeue();
            }

            if (_authTimestamps.Count < maxPerWindow)
            {
                _authTimestamps.Enqueue(now);
                return;
            }

            var wait = AuthWindow - (now - _authTimestamps.Peek()) + TimeSpan.FromMilliseconds(250);
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, ct);
            }
        }
    }

    private static async Task HandleRateLimitAsync(TimeSpan? retryAfter, string op, CancellationToken ct)
    {
        var wait = retryAfter is { TotalSeconds: > 0 } ? retryAfter.Value + TimeSpan.FromSeconds(2) : Default429Backoff;
        Console.WriteLine($"[Auth] 429 on {op}; honoring Retry-After and sleeping {wait.TotalSeconds:0.0}s");
        await Task.Delay(wait, ct);
    }

    private void LoadCache()
    {
        if (string.IsNullOrWhiteSpace(_config.TokensFile) || !File.Exists(_config.TokensFile)) return;
        try
        {
            var json = File.ReadAllText(_config.TokensFile);
            var list = JsonSerializer.Deserialize<List<AccountSession>>(json);
            if (list == null) return;
            foreach (var item in list)
            {
                if (!string.IsNullOrWhiteSpace(item.UserName))
                {
                    _cache[item.UserName] = item;
                }
            }
            Console.WriteLine($"[Auth] Loaded {_cache.Count} cached tokens from {_config.TokensFile}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Auth] Could not read token cache {_config.TokensFile}: {ex.Message}");
        }
    }

    private void SaveCacheLocked()
    {
        if (string.IsNullOrWhiteSpace(_config.TokensFile)) return;
        try
        {
            var dir = Path.GetDirectoryName(_config.TokensFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var ordered = _cache.Values.OrderBy(a => a.UserName, StringComparer.OrdinalIgnoreCase).ToList();
            File.WriteAllText(_config.TokensFile, JsonSerializer.Serialize(ordered, CacheJsonOptions));
        }
        catch
        {
            // Non-fatal cache write error
        }
    }
}
