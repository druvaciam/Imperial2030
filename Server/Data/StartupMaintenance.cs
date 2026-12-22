using Imperial2030.Server.Helpers;
using Imperial2030.Server.Services;
using Imperial2030.Shared.Models;
using Microsoft.EntityFrameworkCore;

namespace Imperial2030.Server.Data;

/// <summary>
/// One-off housekeeping run once per process start, after the database has been seeded/migrated.
///
/// Extracted from Program.cs, which had accumulated JWT resolution, rate-limit policies, Identity
/// lockout, a ReplaySessionManager factory and this data maintenance in one file. Composition and data
/// chores are different jobs; keeping them together made Program.cs the place unrelated policies met.
///
/// Deliberately not a hosted service: this must finish before the first request is served (the
/// WinnerName backfill is what the lobby reads), and IHostedService.StartAsync runs concurrently with
/// the server coming up. Calling it explicitly keeps the ordering obvious.
/// </summary>
public static class StartupMaintenance
{
    /// <summary>
    /// How long an unfinished game may sit untouched before it is deleted. Lobby and in-progress games
    /// only — finished games are the historical record and are never swept.
    /// </summary>
    public static readonly TimeSpan AbandonedGameRetention = TimeSpan.FromDays(14);

    /// <summary>
    /// Maximum number of expired games deleted per batch so startup cleanup never loads or
    /// cascade-deletes tens of thousands of rows in a single transaction.
    /// </summary>
    public const int AbandonedGameDeleteBatchSize = 200;

    // Fixed lock ID used to serialize migrations, seeding, and startup housekeeping across multiple
    // instances booting simultaneously against a shared database (no-op contention on single-node hosts).
    private static readonly Guid StartupMaintenanceLockId = new("00000000-0000-0000-0000-000000000001");

    /// <summary>
    /// Seeds/migrates, then runs the housekeeping passes. Failures are logged and swallowed: a stale-data
    /// chore must never stop the server from starting, and both passes are idempotent, so the next start
    /// simply retries.
    /// </summary>
    public static async Task RunAsync(IServiceProvider services, ILogger logger)
    {
        try
        {
            var lockManager = services.GetService<IGameLockManager>();
            using var startupLock = lockManager != null
                ? await lockManager.AcquireAsync(StartupMaintenanceLockId)
                : null;

            await DbSeeder.SeedAsync(services);

            var dbContext = services.GetRequiredService<ApplicationDbContext>();
            await RemoveAbandonedGamesAsync(dbContext, logger);
            await BackfillMissingWinnerNamesAsync(dbContext, logger);

            var rankingsService = services.GetService<RankingsService>();
            if (rankingsService != null)
            {
                await rankingsService.BackfillUnprocessedGamesAsync(dbContext, logger);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Startup maintenance failed (database seed or housekeeping).");
        }
    }

    internal static async Task<int> RemoveAbandonedGamesAsync(
        ApplicationDbContext dbContext,
        ILogger logger,
        int batchSize = AbandonedGameDeleteBatchSize)
    {
        if (batchSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(batchSize), "Batch size must be positive.");
        }

        var cutoff = DateTime.UtcNow - AbandonedGameRetention;
        var statuses = new[] { GameStatus.Lobby, GameStatus.InProgress };
        int totalRemoved = 0;

        if (dbContext.Database.IsRelational())
        {
            while (true)
            {
                var batchIds = await dbContext.Games
                    .AsNoTracking()
                    .Where(g => statuses.Contains(g.Status) && g.CreatedAt < cutoff)
                    .OrderBy(g => g.CreatedAt)
                    .Take(batchSize)
                    .Select(g => g.Id)
                    .ToListAsync();

                if (batchIds.Count == 0) break;

                int deleted = await dbContext.Games
                    .Where(g => batchIds.Contains(g.Id))
                    .ExecuteDeleteAsync();

                totalRemoved += deleted;
                if (batchIds.Count < batchSize || deleted == 0) break;
            }
        }
        else
        {
            // EF Core InMemory does not support ExecuteDeleteAsync; delete in bounded batches and clear
            // the change tracker between iterations so large sweeps stay O(batchSize) in RAM.
            while (true)
            {
                var batch = await dbContext.Games
                    .Where(g => statuses.Contains(g.Status) && g.CreatedAt < cutoff)
                    .OrderBy(g => g.CreatedAt)
                    .Take(batchSize)
                    .ToListAsync();

                if (batch.Count == 0) break;

                dbContext.Games.RemoveRange(batch);
                await dbContext.SaveChangesAsync();
                dbContext.ChangeTracker.Clear();

                totalRemoved += batch.Count;
                if (batch.Count < batchSize) break;
            }
        }

        if (totalRemoved > 0)
        {
            logger.LogInformation(
                "Removed {Count} abandoned lobby/in-progress games created before {Cutoff:u}.",
                totalRemoved, cutoff);
        }

        return totalRemoved;
    }

    /// <summary>
    /// Fills in WinnerName for finished games saved before that column existed. Idempotent — once a game
    /// has a name it is no longer selected.
    /// </summary>
    private static async Task BackfillMissingWinnerNamesAsync(ApplicationDbContext dbContext, ILogger logger)
    {
        var missing = await dbContext.Games
            .Where(g => g.Status == GameStatus.Finished && (g.WinnerName == null || g.WinnerName == ""))
            .ToListAsync();

        if (missing.Count == 0) return;

        logger.LogInformation("Backfilling WinnerName for {Count} finished games.", missing.Count);
        foreach (var game in missing)
        {
            await game.SetWinnerNameAsync(dbContext);
        }
        await dbContext.SaveChangesAsync();
    }
}
