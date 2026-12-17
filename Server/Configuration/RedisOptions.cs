using Microsoft.Extensions.Configuration;

namespace Imperial2030.Server.Configuration;

/// <summary>
/// Optional Redis / Valkey backplane configuration for multi-instance deployments.
///
/// When <see cref="ConnectionString"/> is omitted or blank (single-node Azure App Service,
/// Linux VPS, single-EC2 Docker Compose, local dev, unit tests), multi-instance Redis features
/// stay completely disabled and all in-process defaults remain active with zero external dependencies.
/// </summary>
public sealed class RedisOptions
{
    public const string ConfigSection = "Redis";
    public const string DefaultChannelPrefix = "imperial2030";

    public string? ConnectionString { get; }
    public string ChannelPrefix { get; }
    public bool IsEnabled => !string.IsNullOrWhiteSpace(ConnectionString);

    public RedisOptions(string? connectionString = null, string? channelPrefix = null)
    {
        ConnectionString = string.IsNullOrWhiteSpace(connectionString) ? null : connectionString.Trim();
        ChannelPrefix = string.IsNullOrWhiteSpace(channelPrefix) ? DefaultChannelPrefix : channelPrefix.Trim();
    }

    public static RedisOptions FromConfiguration(IConfiguration configuration)
    {
        string? connectionString = configuration[$"{ConfigSection}:ConnectionString"];
        string? channelPrefix = configuration[$"{ConfigSection}:ChannelPrefix"];
        return new RedisOptions(connectionString, channelPrefix);
    }
}
