using Google.Apis.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Imperial2030.Server.Services;

public sealed record GoogleTokenPayload(
    string Subject,
    string Email,
    bool EmailVerified,
    string? Name);

public interface IGoogleTokenValidator
{
    string? ClientId { get; }
    bool IsConfigured { get; }
    Task<GoogleTokenPayload?> ValidateAsync(string idToken, CancellationToken cancellationToken = default);
}

/// <summary>
/// Cryptographically validates Google Identity Services (GIS) RS256 ID tokens against Google's
/// public JWKS and the configured OAuth Web ClientId.
/// </summary>
public sealed class GoogleTokenValidator : IGoogleTokenValidator
{
    public const string ClientIdConfigKey = "Authentication:Google:ClientId";

    private readonly ILogger<GoogleTokenValidator> _logger;

    public string? ClientId { get; }
    public bool IsConfigured => !string.IsNullOrEmpty(ClientId);

    public GoogleTokenValidator(IConfiguration configuration, ILogger<GoogleTokenValidator> logger)
    {
        _logger = logger;
        var configured = configuration[ClientIdConfigKey]?.Trim();
        ClientId = string.IsNullOrEmpty(configured) ? null : configured;
    }

    public async Task<GoogleTokenPayload?> ValidateAsync(string idToken, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(idToken))
        {
            return null;
        }

        try
        {
            var settings = new GoogleJsonWebSignature.ValidationSettings
            {
                Audience = new[] { ClientId! }
            };

            var payload = await GoogleJsonWebSignature.ValidateAsync(idToken, settings);
            if (payload == null
                || string.IsNullOrWhiteSpace(payload.Subject)
                || string.IsNullOrWhiteSpace(payload.Email)
                || !payload.EmailVerified)
            {
                return null;
            }

            return new GoogleTokenPayload(
                Subject: payload.Subject,
                Email: payload.Email,
                EmailVerified: payload.EmailVerified,
                Name: payload.Name);
        }
        catch (Exception ex) when (ex is InvalidJwtException or ArgumentException)
        {
            _logger.LogInformation("Rejected invalid Google ID token: {Reason}", ex.Message);
            return null;
        }
    }
}
