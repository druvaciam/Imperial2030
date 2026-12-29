using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Imperial2030.Server.Models;
using System.Linq;
using Imperial2030.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Imperial2030.Server.Data;
using System.Collections.Generic;

namespace Imperial2030.Server.Services
{
    public interface INotificationService
    {
        Task NotifyGameStartedAsync(Game game);
        Task NotifyGameFinishedAsync(Game game, string summary);
        Task SendPasswordResetEmailAsync(string toEmail, string userName, string resetUrl);
    }

    public class NoOpNotificationService : INotificationService
    {
        public Task NotifyGameStartedAsync(Game game) => Task.CompletedTask;
        public Task NotifyGameFinishedAsync(Game game, string summary) => Task.CompletedTask;
        public Task SendPasswordResetEmailAsync(string toEmail, string userName, string resetUrl) => Task.CompletedTask;
    }

    public class NotificationService : INotificationService
    {
        private const string FunctionUrlConfigKey = "AzureFunctionNotificationUrl";
        private const string FunctionKeyConfigKey = "AzureFunctionNotificationKey";
        private const string FunctionKeyHeader = "x-functions-key";
        private static readonly TimeSpan[] DefaultRetryDelays =
        {
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(5)
        };

        private readonly HttpClient _httpClient;
        private readonly IConfiguration _configuration;
        private readonly ILogger<NotificationService> _logger;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IReadOnlyList<TimeSpan> _retryDelays;

        public NotificationService(HttpClient httpClient, IConfiguration configuration, ILogger<NotificationService> logger, IServiceScopeFactory scopeFactory)
            : this(httpClient, configuration, logger, scopeFactory, DefaultRetryDelays)
        {
        }

        internal NotificationService(HttpClient httpClient, IConfiguration configuration, ILogger<NotificationService> logger, IServiceScopeFactory scopeFactory, IReadOnlyList<TimeSpan> retryDelays)
        {
            _httpClient = httpClient;
            _configuration = configuration;
            _logger = logger;
            _scopeFactory = scopeFactory;
            _retryDelays = retryDelays;
        }

        private static bool IsTransientStatusCode(HttpStatusCode statusCode) =>
            statusCode is HttpStatusCode.RequestTimeout
                or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.GatewayTimeout;

        private async Task PostWithRetryAsync(string functionUrl, string routePath, string json, string failureLogContext)
        {
            var endpointUrl = $"{functionUrl.TrimEnd('/')}{routePath}";
            var functionKey = _configuration[FunctionKeyConfigKey];
            int maxAttempts = _retryDelays.Count + 1;

            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, endpointUrl);
                    if (!string.IsNullOrEmpty(functionKey))
                    {
                        request.Headers.Add(FunctionKeyHeader, functionKey);
                    }
                    request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

                    using var response = await _httpClient.SendAsync(request);
                    if (response.IsSuccessStatusCode)
                    {
                        return;
                    }

                    var errorContent = await response.Content.ReadAsStringAsync();
                    if (IsTransientStatusCode(response.StatusCode) && attempt < _retryDelays.Count)
                    {
                        var delay = _retryDelays[attempt];
                        _logger.LogWarning(
                            "Transient error sending {Context} (attempt {Attempt}/{MaxAttempts}, status {StatusCode}). Retrying after {DelayMs}ms.",
                            failureLogContext, attempt + 1, maxAttempts, response.StatusCode, (int)delay.TotalMilliseconds);
                        if (delay > TimeSpan.Zero)
                        {
                            await Task.Delay(delay);
                        }
                        continue;
                    }

                    _logger.LogError(
                        "Failed to send {Context}. Status code: {StatusCode}. Details: {Details}",
                        failureLogContext, response.StatusCode, errorContent);
                    return;
                }
                catch (HttpRequestException ex) when (attempt < _retryDelays.Count)
                {
                    var delay = _retryDelays[attempt];
                    _logger.LogWarning(
                        ex,
                        "Network error sending {Context} (attempt {Attempt}/{MaxAttempts}). Retrying after {DelayMs}ms.",
                        failureLogContext, attempt + 1, maxAttempts, (int)delay.TotalMilliseconds);
                    if (delay > TimeSpan.Zero)
                    {
                        await Task.Delay(delay);
                    }
                }
            }
        }

        public async Task NotifyGameStartedAsync(Game game)
        {
            try
            {
                var functionUrl = _configuration[FunctionUrlConfigKey];
                if (string.IsNullOrEmpty(functionUrl))
                {
                    _logger.LogWarning("AzureFunctionNotificationUrl is not configured.");
                    return;
                }

                List<string> playerEmails = new List<string>();
                string hostName = "Unknown";
                int playerCount = game.Players?.Count ?? 0;
                List<string> playerNames = new List<string>();

                using (var scope = _scopeFactory.CreateScope())
                {
                    var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                    var fullGame = await context.Games
                        .Include(g => g.Players).ThenInclude(p => p.User)
                        .FirstOrDefaultAsync(g => g.Id == game.Id);

                    if (fullGame != null)
                    {
                        playerCount = fullGame.Players.Count;
                        hostName = fullGame.Players.FirstOrDefault(p => p.IsHost)?.User?.UserName ?? "Unknown";
                        
                        foreach (var player in fullGame.Players)
                        {
                            if (player.IsBot)
                            {
                                playerNames.Add(player.BotName ?? "Bot");
                            }
                            else if (player.User != null)
                            {
                                playerNames.Add(player.User.UserName ?? "Player");
                                if (!string.IsNullOrEmpty(player.User.Email))
                                {
                                    playerEmails.Add(player.User.Email);
                                }
                            }
                        }
                    }
                }

                var payload = new
                {
                    GameName = game.Name,
                    HostName = hostName,
                    PlayerCount = playerCount,
                    PlayerNames = playerNames,
                    VariantBonusOnlyForTaxIncreases = game.VariantBonusOnlyForTaxIncreases,
                    PlayerEmails = playerEmails,
                    StartedDate = game.StartedAt ?? game.CreatedAt
                };

                // Fire and forget
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var json = System.Text.Json.JsonSerializer.Serialize(payload);
                        await PostWithRetryAsync(functionUrl, "/api/GameStarted", json, "GameStarted notification");
                    }
                    catch (Exception ex)
                    {
                        try { _logger.LogError(ex, "Error calling GameStarted Azure Function."); } catch { }
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error preparing GameStarted notification.");
            }
        }

        public async Task NotifyGameFinishedAsync(Game game, string summary)
        {
            try
            {
                var functionUrl = _configuration[FunctionUrlConfigKey];
                if (string.IsNullOrEmpty(functionUrl))
                {
                    _logger.LogWarning("AzureFunctionNotificationUrl is not configured.");
                    return;
                }

                List<string> playerEmails = new List<string>();
                List<string> playerNames = new List<string>();
                var standings = new List<object>();
                int playerCount = 0;
                string hostName = "Unknown";
                int winnerVP = 0;
                string? winnerEmail = null;

                using (var scope = _scopeFactory.CreateScope())
                {
                    var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                    
                    // Fetch full player entities to get User and calculate VP
                    var fullGame = await context.LoadGameGraphAsync(game.Id);

                    if (fullGame != null)
                    {
                        playerCount = fullGame.Players.Count;
                        hostName = fullGame.Players.FirstOrDefault(p => p.IsHost)?.User?.UserName ?? "Unknown";

                        foreach (var player in fullGame.Players)
                        {
                            if (player.IsBot)
                            {
                                playerNames.Add(player.BotName ?? "Bot");
                            }
                            else if (player.User != null)
                            {
                                playerNames.Add(player.User.UserName ?? "Player");
                                if (!string.IsNullOrEmpty(player.User.Email))
                                {
                                    playerEmails.Add(player.User.Email);
                                }
                            }
                        }

                        // Determine ranked standings (matching GameRoom's Game Over results table)
                        var ranked = fullGame.GetRankedPlayers();
                        for (int i = 0; i < ranked.Count; i++)
                        {
                            var player = ranked[i];
                            int totalVp = fullGame.CalculateScore(player.Id);
                            int bondValue = totalVp - player.Cash;
                            string displayName = player.IsBot
                                ? (player.BotName ?? "Bot")
                                : (player.User?.UserName ?? "Player");

                            standings.Add(new
                            {
                                Rank = i + 1,
                                PlayerName = displayName,
                                Cash = player.Cash,
                                BondValue = bondValue,
                                TotalVP = totalVp
                            });

                            if (i == 0)
                            {
                                winnerVP = totalVp;
                                if (!player.IsBot && player.User != null)
                                {
                                    winnerEmail = player.User.Email;
                                }
                            }
                        }
                    }
                }

                var payload = new
                {
                    GameName = game.Name,
                    WinnerName = game.WinnerName ?? "Unknown",
                    WinnerVP = winnerVP,
                    WinnerEmail = winnerEmail,
                    TurnsTaken = game.TurnCount,
                    StartedDate = game.StartedAt ?? game.CreatedAt,
                    FinishedDate = game.FinishedAt ?? DateTime.UtcNow,
                    HostName = hostName,
                    PlayerCount = playerCount,
                    PlayerNames = playerNames,
                    Standings = standings,
                    VariantBonusOnlyForTaxIncreases = game.VariantBonusOnlyForTaxIncreases,
                    Summary = summary,
                    PlayerEmails = playerEmails
                };

                // Fire and forget
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var json = System.Text.Json.JsonSerializer.Serialize(payload);
                        await PostWithRetryAsync(functionUrl, "/api/GameFinished", json, "GameFinished notification");
                    }
                    catch (Exception ex)
                    {
                        try { _logger.LogError(ex, "Error calling GameFinished Azure Function."); } catch { }
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error preparing GameFinished notification.");
            }
        }

        public async Task SendPasswordResetEmailAsync(string toEmail, string userName, string resetUrl)
        {
            try
            {
                var functionUrl = _configuration[FunctionUrlConfigKey];
                if (string.IsNullOrEmpty(functionUrl))
                {
                    _logger.LogWarning("AzureFunctionNotificationUrl is not configured; cannot send password reset email.");
                    return;
                }

                var payload = new
                {
                    ToEmail = toEmail,
                    UserName = userName,
                    ResetUrl = resetUrl
                };

                var json = System.Text.Json.JsonSerializer.Serialize(payload);
                await PostWithRetryAsync(functionUrl, "/api/PasswordReset", json, "PasswordReset email");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error calling PasswordReset notification endpoint.");
            }
        }
    }
}
