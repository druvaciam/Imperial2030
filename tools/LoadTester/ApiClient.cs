using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Imperial2030.Server.Controllers;
using Imperial2030.Shared.Auth;
using Imperial2030.Shared.Models;

namespace Imperial2030.LoadTester;

public sealed record ApiResponse<T>(
    bool Ok,
    int StatusCode,
    T? Data,
    string? Error,
    TimeSpan? RetryAfter);

public sealed class ApiClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly MetricsCollector _metrics;

    public ApiClient(string baseUrl, MetricsCollector metrics)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 256,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(30)
        };
        _ownsHttpClient = true;
        _metrics = metrics;
    }

    public ApiClient(HttpClient externalClient, MetricsCollector metrics)
    {
        _http = externalClient;
        _ownsHttpClient = false;
        _metrics = metrics;
    }

    public void Dispose()
    {
        if (_ownsHttpClient) _http.Dispose();
    }

    public Task<ApiResponse<LoginResult>> RegisterAsync(string userName, string email, string password, CancellationToken ct)
        => SendJsonAsync<LoginResult>(
            HttpMethod.Post,
            "api/auth/register",
            "/api/auth/register",
            new RegisterRequest { UserName = userName, Email = email, Password = password, ConfirmPassword = password },
            bearerToken: null,
            ct);

    public Task<ApiResponse<LoginResult>> LoginAsync(string userName, string password, CancellationToken ct)
        => SendJsonAsync<LoginResult>(
            HttpMethod.Post,
            "api/auth/login",
            "/api/auth/login",
            new LoginRequest { UserName = userName, Password = password },
            bearerToken: null,
            ct);

    public Task<ApiResponse<List<string>>> GetAvailableBotsAsync(CancellationToken ct)
        => SendJsonAsync<List<string>>(
            HttpMethod.Get,
            "api/games/available-bots",
            "/api/games/available-bots",
            body: null,
            bearerToken: null,
            ct);

    public Task<ApiResponse<PagedResult<GameDto>>> GetLobbyGamesAsync(string searchPrefix, string bearerToken, int pageSize, CancellationToken ct)
    {
        var url = $"api/games/paged?page=1&pageSize={pageSize}&includeLobby=true&includeInProgress=false&includeFinished=false&search={Uri.EscapeDataString(searchPrefix)}";
        return SendJsonAsync<PagedResult<GameDto>>(HttpMethod.Get, url, "/api/games/paged", body: null, bearerToken, ct);
    }

    public Task<ApiResponse<GameDto>> CreateGameAsync(string name, int maxPlayers, string bearerToken, CancellationToken ct)
        => SendJsonAsync<GameDto>(
            HttpMethod.Post,
            "api/games",
            "/api/games",
            new CreateGameRequest { Name = name, MaxPlayers = maxPlayers, IsPrivate = false },
            bearerToken,
            ct);

    public Task<ApiResponse<object>> JoinGameAsync(Guid gameId, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/games/{gameId}/join",
            "/api/games/{id}/join",
            new JoinGameRequest(),
            bearerToken,
            ct);

    public Task<ApiResponse<object>> AddBotAsync(Guid gameId, string botType, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/games/{gameId}/add-bot?botType={Uri.EscapeDataString(botType)}",
            "/api/games/{id}/add-bot",
            body: null,
            bearerToken,
            ct);

    public Task<ApiResponse<object>> StartGameAsync(Guid gameId, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/games/{gameId}/start",
            "/api/games/{id}/start",
            body: null,
            bearerToken,
            ct);

    public Task<ApiResponse<GameDetailDto>> GetGameAsync(Guid gameId, string bearerToken, CancellationToken ct, long? sinceActionIndex = null)
    {
        string url = sinceActionIndex.HasValue
            ? $"api/games/{gameId}?sinceActionIndex={sinceActionIndex.Value}"
            : $"api/games/{gameId}";
        return SendJsonAsync<GameDetailDto>(
            HttpMethod.Get,
            url,
            "/api/games/{id}",
            body: null,
            bearerToken,
            ct);
    }

    public Task<ApiResponse<object>> MoveNationAsync(Guid gameId, Nation nation, int targetSlot, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/games/{gameId}/move/{nation}/{targetSlot}",
            "/api/games/{id}/move",
            body: null,
            bearerToken,
            ct);

    public Task<ApiResponse<object>> ExecuteTaxationAsync(Guid gameId, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/games/{gameId}/taxation",
            "/api/games/{id}/taxation",
            body: null,
            bearerToken,
            ct);

    public Task<ApiResponse<object>> ExecuteProductionAsync(Guid gameId, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/games/{gameId}/production",
            "/api/games/{id}/production",
            body: null,
            bearerToken,
            ct);

    public Task<ApiResponse<object>> BuildFactoryAsync(Guid gameId, string territoryId, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/games/{gameId}/build-factory/{Uri.EscapeDataString(territoryId)}",
            "/api/games/{id}/build-factory",
            body: null,
            bearerToken,
            ct);

    public Task<ApiResponse<object>> ExecuteImportAsync(Guid gameId, ImportRequest request, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/games/{gameId}/import",
            "/api/games/{id}/import",
            request,
            bearerToken,
            ct);

    public Task<ApiResponse<object>> EndTurnAsync(Guid gameId, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/games/{gameId}/end-turn",
            "/api/games/{id}/end-turn",
            body: null,
            bearerToken,
            ct);

    public Task<ApiResponse<object>> PerformInvestmentAsync(Guid gameId, string actionType, Guid? bondId, Guid? tradeInBondId, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/games/{gameId}/investor-action",
            "/api/games/{id}/investor-action",
            new GamesController.InvestmentActionDto { ActionType = actionType, BondId = bondId, TradeInBondId = tradeInBondId },
            bearerToken,
            ct);

    public Task<ApiResponse<object>> SwissBankResponseAsync(Guid gameId, bool forceStop, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/games/{gameId}/swissbank-response",
            "/api/games/{id}/swissbank-response",
            new SwissBankResponseRequest { ForceStop = forceStop },
            bearerToken,
            ct);

    public Task<ApiResponse<object>> MoveFleetAsync(Guid gameId, MoveUnitRequest request, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/maneuver/{gameId}/move-fleet",
            "/api/maneuver/{id}/move-fleet",
            request,
            bearerToken,
            ct);

    public Task<ApiResponse<object>> MoveArmyAsync(Guid gameId, MoveUnitRequest request, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/maneuver/{gameId}/move-army",
            "/api/maneuver/{id}/move-army",
            request,
            bearerToken,
            ct);

    public Task<ApiResponse<object>> ToggleHostilityAsync(Guid gameId, Guid unitId, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/maneuver/{gameId}/toggle-hostility/{unitId}",
            "/api/maneuver/{id}/toggle-hostility",
            body: null,
            bearerToken,
            ct);

    public Task<ApiResponse<object>> StationaryBattleAsync(Guid gameId, MoveUnitRequest request, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/maneuver/{gameId}/battle",
            "/api/maneuver/{id}/battle",
            request,
            bearerToken,
            ct);

    public Task<ApiResponse<object>> DestroyFactoryAsync(Guid gameId, DestroyFactoryRequest request, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/maneuver/{gameId}/destroy-factory",
            "/api/maneuver/{id}/destroy-factory",
            request,
            bearerToken,
            ct);

    public Task<ApiResponse<object>> NextManeuverPhaseAsync(Guid gameId, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/maneuver/{gameId}/next-phase",
            "/api/maneuver/{id}/next-phase",
            body: null,
            bearerToken,
            ct);

    public Task<ApiResponse<object>> BattleResponseAsync(Guid gameId, BattleResponseRequest request, string bearerToken, CancellationToken ct)
        => SendNoContentAsync(
            HttpMethod.Post,
            $"api/maneuver/{gameId}/battle-response",
            "/api/maneuver/{id}/battle-response",
            request,
            bearerToken,
            ct);

    private async Task<ApiResponse<T>> SendJsonAsync<T>(
        HttpMethod method,
        string relativeUrl,
        string endpointGroup,
        object? body,
        string? bearerToken,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var req = BuildRequest(method, relativeUrl, body, bearerToken);
            using var resp = await _http.SendAsync(req, ct);
            sw.Stop();

            int code = (int)resp.StatusCode;
            TimeSpan? retryAfter = ExtractRetryAfter(resp);

            if (resp.IsSuccessStatusCode)
            {
                T? data = await resp.Content.ReadFromJsonAsync<T>(JsonOptions, ct);
                _metrics.RecordHttp(endpointGroup, method.Method, code, sw.Elapsed.TotalMilliseconds);
                return new ApiResponse<T>(true, code, data, null, retryAfter);
            }

            string errText = await ReadBodySnippetAsync(resp, ct);
            T? errorPayload = default;
            try
            {
                if (!string.IsNullOrWhiteSpace(errText))
                {
                    errorPayload = JsonSerializer.Deserialize<T>(errText, JsonOptions);
                }
            }
            catch
            {
                // Ignore non-JSON error body
            }

            _metrics.RecordHttp(endpointGroup, method.Method, code, sw.Elapsed.TotalMilliseconds, errText);
            return new ApiResponse<T>(false, code, errorPayload, errText, retryAfter);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _metrics.RecordHttp(endpointGroup, method.Method, 0, sw.Elapsed.TotalMilliseconds, ex.Message);
            return new ApiResponse<T>(false, 0, default, ex.Message, null);
        }
    }

    private async Task<ApiResponse<object>> SendNoContentAsync(
        HttpMethod method,
        string relativeUrl,
        string endpointGroup,
        object? body,
        string? bearerToken,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var req = BuildRequest(method, relativeUrl, body, bearerToken);
            using var resp = await _http.SendAsync(req, ct);
            sw.Stop();

            int code = (int)resp.StatusCode;
            TimeSpan? retryAfter = ExtractRetryAfter(resp);

            if (resp.IsSuccessStatusCode)
            {
                _metrics.RecordHttp(endpointGroup, method.Method, code, sw.Elapsed.TotalMilliseconds);
                return new ApiResponse<object>(true, code, null, null, retryAfter);
            }

            string errText = await ReadBodySnippetAsync(resp, ct);
            _metrics.RecordHttp(endpointGroup, method.Method, code, sw.Elapsed.TotalMilliseconds, errText);
            return new ApiResponse<object>(false, code, null, errText, retryAfter);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            _metrics.RecordHttp(endpointGroup, method.Method, 0, sw.Elapsed.TotalMilliseconds, ex.Message);
            return new ApiResponse<object>(false, 0, null, ex.Message, null);
        }
    }

    private static HttpRequestMessage BuildRequest(HttpMethod method, string relativeUrl, object? body, string? bearerToken)
    {
        var req = new HttpRequestMessage(method, relativeUrl);
        if (!string.IsNullOrEmpty(bearerToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }
        if (body != null)
        {
            req.Content = JsonContent.Create(body, options: JsonOptions);
        }
        return req;
    }

    private static TimeSpan? ExtractRetryAfter(HttpResponseMessage resp)
    {
        if (resp.Headers.RetryAfter == null) return null;
        if (resp.Headers.RetryAfter.Delta.HasValue) return resp.Headers.RetryAfter.Delta.Value;
        if (resp.Headers.RetryAfter.Date.HasValue)
        {
            var diff = resp.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow;
            return diff > TimeSpan.Zero ? diff : TimeSpan.FromSeconds(1);
        }
        return null;
    }

    private static async Task<string> ReadBodySnippetAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            string s = await resp.Content.ReadAsStringAsync(ct);
            return s.Length > 300 ? s[..300] : s;
        }
        catch
        {
            return string.Empty;
        }
    }
}
