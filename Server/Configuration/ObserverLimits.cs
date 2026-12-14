using Microsoft.Extensions.Configuration;

namespace Imperial2030.Server.Configuration;

/// <summary>
/// Hardware-scaled concurrent spectator (observer) caps for live games.
///
/// Each live observer holds a SignalR connection in a game's broadcast group and triggers a
/// <c>GET /api/games/{id}</c> refresh on every <c>GameUpdated</c> event. Sizing both the per-game
/// and server-wide observer ceilings from cgroup-aware CPU and RAM prevents spectator spikes
/// (e.g. thousands of viewers on a small VPS/EC2) from saturating sockets, bandwidth, and CPU.
/// Seated players are never subject to these caps.
/// </summary>
public sealed class ObserverLimits
{
    public const string ConfigSection = "ObserverLimits";

    public const int PerGameObserversPerCpu = 25;
    public const int PerGameMiBPerObserver = 32;
    public const int MinObserversPerGame = 10;
    public const int MaxObserversPerGameCeiling = 500;

    public const int TotalObserversPerCpu = 100;
    public const int TotalMiBPerObserver = 8;
    public const int MinTotalObservers = 25;
    public const int MaxTotalObserversCeiling = 2000;

    private const long BytesPerMiB = 1024L * 1024L;

    public int MaxObserversPerGame { get; }
    public int MaxTotalObservers { get; }
    public int DetectedProcessorCount { get; }
    public long DetectedAvailableMemoryMiB { get; }

    public ObserverLimits(
        int maxObserversPerGame,
        int maxTotalObservers,
        int detectedProcessorCount = 0,
        long detectedAvailableMemoryMiB = 0)
    {
        if (maxObserversPerGame <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxObserversPerGame), "Per-game observer limit must be positive.");
        if (maxTotalObservers <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxTotalObservers), "Total observer limit must be positive.");

        MaxObserversPerGame = maxObserversPerGame;
        MaxTotalObservers = maxTotalObservers;
        DetectedProcessorCount = detectedProcessorCount;
        DetectedAvailableMemoryMiB = detectedAvailableMemoryMiB;
    }

    public static ObserverLimits FromCurrentHardware() =>
        ComputeForHardware(Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    public static ObserverLimits FromConfiguration(IConfiguration configuration)
    {
        int? overridePerGame = configuration.GetValue<int?>($"{ConfigSection}:MaxPerGame");
        int? overrideTotal = configuration.GetValue<int?>($"{ConfigSection}:MaxTotal");
        return ComputeForHardware(
            Environment.ProcessorCount,
            GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            overridePerGame,
            overrideTotal);
    }

    public static ObserverLimits ComputeForHardware(
        int processorCount,
        long availableMemoryBytes,
        int? overridePerGame = null,
        int? overrideTotal = null)
    {
        int safeCpus = Math.Max(1, processorCount);
        long safeMiB = Math.Max(1, availableMemoryBytes / BytesPerMiB);

        int autoPerGame = ComputeBoundedBudget(
            safeCpus * PerGameObserversPerCpu,
            safeMiB / PerGameMiBPerObserver,
            MinObserversPerGame,
            MaxObserversPerGameCeiling);

        int autoTotal = ComputeBoundedBudget(
            safeCpus * TotalObserversPerCpu,
            safeMiB / TotalMiBPerObserver,
            MinTotalObservers,
            MaxTotalObserversCeiling);

        int resolvedPerGame = overridePerGame is > 0 ? overridePerGame.Value : autoPerGame;
        int resolvedTotal = overrideTotal is > 0 ? overrideTotal.Value : autoTotal;

        // If only MaxPerGame was overridden above autoTotal, keep total >= per-game unless total was explicitly set.
        if (overrideTotal is not > 0 && resolvedTotal < resolvedPerGame)
        {
            resolvedTotal = resolvedPerGame;
        }

        return new ObserverLimits(resolvedPerGame, resolvedTotal, safeCpus, safeMiB);
    }

    private static int ComputeBoundedBudget(long cpuBudget, long ramBudget, int min, int max)
    {
        long budget = Math.Min(cpuBudget, ramBudget);
        return (int)Math.Clamp(budget, min, max);
    }
}
