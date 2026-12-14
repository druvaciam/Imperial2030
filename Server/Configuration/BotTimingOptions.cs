using Microsoft.Extensions.Configuration;

namespace Imperial2030.Server.Configuration;

/// <summary>
/// Configurable pacing delays for server-side bots.
///
/// Defaults match live human-readable pacing (5 s between turn steps, 2 s between unit moves).
/// Operators or load-test deployments can lower or zero them via configuration / environment
/// variables (<c>BotTiming__TurnDelayMs</c>, <c>BotTiming__UnitActionDelayMs</c>) without
/// rebuilding the server.
/// </summary>
public sealed class BotTimingOptions
{
    public const string ConfigSection = "BotTiming";
    public const int DefaultTurnDelayMs = 5000;
    public const int DefaultUnitActionDelayMs = 2000;

    public int TurnDelayMs { get; }
    public int UnitActionDelayMs { get; }

    public BotTimingOptions(
        int turnDelayMs = DefaultTurnDelayMs,
        int unitActionDelayMs = DefaultUnitActionDelayMs)
    {
        TurnDelayMs = Math.Max(0, turnDelayMs);
        UnitActionDelayMs = Math.Max(0, unitActionDelayMs);
    }

    public static BotTimingOptions FromConfiguration(IConfiguration configuration)
    {
        int turnDelay = configuration.GetValue<int?>($"{ConfigSection}:TurnDelayMs") ?? DefaultTurnDelayMs;
        int unitDelay = configuration.GetValue<int?>($"{ConfigSection}:UnitActionDelayMs") ?? DefaultUnitActionDelayMs;
        return new BotTimingOptions(turnDelay, unitDelay);
    }
}
