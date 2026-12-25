using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Imperial2030.Server.Data;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Shared.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Imperial2030.Tests;

public class RankingsServiceTests
{
    private static ApplicationDbContext CreateInMemoryContext(string dbName)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        return new ApplicationDbContext(options);
    }

    private sealed class SqlCaptureInterceptor : DbCommandInterceptor
    {
        public List<(string Sql, List<(string Name, object? Value)> Parameters)> Commands { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var parms = new List<(string, object?)>();
            foreach (DbParameter p in command.Parameters)
            {
                parms.Add((p.ParameterName, p.Value));
            }
            Commands.Add((command.CommandText, parms));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task GetSummaryAndSlice_WithNoFinishedGames_ReturnsEmpty()
    {
        using var db = CreateInMemoryContext($"RankingsEmpty_{Guid.NewGuid()}");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new RankingsService(cache);

        db.Games.Add(new Game { Id = Guid.NewGuid(), Name = "Lobby Only", Status = GameStatus.Lobby });
        db.Games.Add(new Game { Id = Guid.NewGuid(), Name = "In Progress", Status = GameStatus.InProgress });
        await db.SaveChangesAsync();

        var summary = await service.GetSummaryAsync(db, currentUserId: "u-1");
        Assert.Equal(0, summary.TotalFinishedGames);
        Assert.Equal(0, summary.TotalRankedPlayers);
        Assert.Equal(0, summary.TotalRankedBots);
        Assert.Null(summary.CurrentUserStanding);

        var slice = await service.GetSliceAsync(db, isBot: false, skip: 0, take: 50);
        Assert.Equal(0, slice.TotalCount);
        Assert.Empty(slice.Items);
    }

    [Fact]
    public async Task RecordFinishedGame_IsIdempotent_ComputesExactVpTieBreakers_RenameAndDeleteRevert()
    {
        using var db = CreateInMemoryContext($"RankingsIncremental_{Guid.NewGuid()}");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new RankingsService(cache);

        var alice = new ApplicationUser { Id = "u-alice", UserName = "Alice", NormalizedUserName = "ALICE" };
        var bob = new ApplicationUser { Id = "u-bob", UserName = "Bob", NormalizedUserName = "BOB" };
        db.Users.AddRange(alice, bob);

        // Game 1 (Finished): Tie on VP (25 vs 25) broken by credit sum in highest-power nation (Russia, Power=25 -> factor 5).
        // Alice: Cash=5, Russia bond (Interest=4, Cost=9) -> 5 + 4*5 = 25 VP, Russia credit = 9 (1st).
        // Bob:   Cash=15, China bond (Interest=5, Cost=12, Power=10 -> factor 2) -> 15 + 5*2 = 25 VP, Russia credit = 0 (2nd).
        // Bot RL-9: Cash=10 -> 10 VP (3rd).
        var g1 = new Game { Id = Guid.NewGuid(), Name = "Game 1", Status = GameStatus.Finished, FinishedAt = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc) };
        var g1Alice = new Player { Id = Guid.NewGuid(), GameId = g1.Id, UserId = alice.Id, IsBot = false, Cash = 5 };
        var g1Bob = new Player { Id = Guid.NewGuid(), GameId = g1.Id, UserId = bob.Id, IsBot = false, Cash = 15 };
        var g1Bot = new Player { Id = Guid.NewGuid(), GameId = g1.Id, IsBot = true, BotName = "Bot Alpha", BotType = "RL-9", Cash = 10 };

        db.Games.Add(g1);
        db.Players.AddRange(g1Alice, g1Bob, g1Bot);
        db.NationStates.AddRange(
            new NationState { GameId = g1.Id, Nation = Nation.Russia, Power = 25 },
            new NationState { GameId = g1.Id, Nation = Nation.China, Power = 10 }
        );
        db.Bonds.AddRange(
            new Bond { GameId = g1.Id, Nation = Nation.Russia, Cost = 9, Interest = 4, HolderId = g1Alice.Id },
            new Bond { GameId = g1.Id, Nation = Nation.China, Cost = 12, Interest = 5, HolderId = g1Bob.Id }
        );

        // Game 2 (Finished): Bot RL-9 wins with 60 VP; Alice 2nd (40 VP).
        var g2 = new Game { Id = Guid.NewGuid(), Name = "Game 2", Status = GameStatus.Finished, FinishedAt = new DateTime(2026, 6, 2, 12, 0, 0, DateTimeKind.Utc) };
        var g2Alice = new Player { Id = Guid.NewGuid(), GameId = g2.Id, UserId = alice.Id, IsBot = false, Cash = 40 };
        var g2Bot = new Player { Id = Guid.NewGuid(), GameId = g2.Id, IsBot = true, BotName = "Bot Bravo", BotType = "RL-9", Cash = 60 };
        db.Games.Add(g2);
        db.Players.AddRange(g2Alice, g2Bot);
        db.NationStates.Add(new NationState { GameId = g2.Id, Nation = Nation.USA, Power = 25 });

        await db.SaveChangesAsync();

        // Record Game 1 twice to verify strict idempotency.
        await service.RecordFinishedGameAsync(db, g1);
        await service.RecordFinishedGameAsync(db, g1);
        await service.RecordFinishedGameAsync(db, g2);

        var summary = await service.GetSummaryAsync(db, currentUserId: bob.Id);
        Assert.Equal(2, summary.TotalFinishedGames);
        Assert.Equal(2, summary.TotalRankedPlayers);
        Assert.Equal(1, summary.TotalRankedBots);
        Assert.Equal("Alice", summary.TopPlayerName);
        Assert.Equal(40, summary.HighestSingleGameVp);
        Assert.Equal("Alice", summary.HighestVpHolderName);
        Assert.NotNull(summary.CurrentUserStanding);
        Assert.Equal(2, summary.CurrentUserStanding!.Rank);
        Assert.Equal("Bob", summary.CurrentUserStanding.DisplayName);

        var humans = await service.GetSliceAsync(db, isBot: false, skip: 0, take: 50);
        Assert.Equal(2, humans.TotalCount);
        Assert.Equal("Alice", humans.Items[0].DisplayName);
        Assert.Equal(1, humans.Items[0].Wins);
        Assert.Equal(2, humans.Items[0].GamesPlayed);
        Assert.Equal(50.0, humans.Items[0].WinRate);
        Assert.Equal(1.5, humans.Items[0].AverageRank);
        Assert.Equal(32.5, humans.Items[0].AverageVp);
        Assert.Equal(40, humans.Items[0].BestVp);

        var bots = await service.GetSliceAsync(db, isBot: true, skip: 0, take: 50);
        var rl9 = Assert.Single(bots.Items);
        Assert.Equal("RL-9", rl9.DisplayName);
        Assert.Equal(2, rl9.GamesPlayed);
        Assert.Equal(1, rl9.Wins);
        Assert.Equal(60, rl9.BestVp);

        // Rename Alice -> AliceRenamed updates stat row immediately.
        await service.UpdatePlayerDisplayNameAsync(db, alice.Id, "AliceRenamed");
        var renamedSummary = await service.GetSummaryAsync(db, currentUserId: alice.Id);
        Assert.Equal("AliceRenamed", renamedSummary.TopPlayerName);
        Assert.Equal("AliceRenamed", renamedSummary.CurrentUserStanding!.DisplayName);

        // Delete Game 2 (which held Alice's BestVp=40 and RL-9's BestVp=60): BestVp must recompute back to Game 1's values (25 and 10).
        await service.RevertDeletedGameAsync(db, g2);
        db.Games.Remove(g2);
        await db.SaveChangesAsync();

        var afterDelete = await service.GetSliceAsync(db, isBot: false, skip: 0, take: 50);
        var aliceAfter = afterDelete.Items.Single(p => p.PlayerKey == alice.Id);
        Assert.Equal(1, aliceAfter.GamesPlayed);
        Assert.Equal(1, aliceAfter.Wins);
        Assert.Equal(25, aliceAfter.BestVp);

        var botAfter = Assert.Single((await service.GetSliceAsync(db, isBot: true, skip: 0, take: 50)).Items);
        Assert.Equal(1, botAfter.GamesPlayed);
        Assert.Equal(0, botAfter.Wins);
        Assert.Equal(10, botAfter.BestVp);

        // Delete Game 1 too -> all stat rows removed cleanly when GamesPlayed hits 0.
        await service.RevertDeletedGameAsync(db, g1);
        db.Games.Remove(g1);
        await db.SaveChangesAsync();

        Assert.Empty((await service.GetSliceAsync(db, isBot: false, skip: 0, take: 50)).Items);
        Assert.Empty((await service.GetSliceAsync(db, isBot: true, skip: 0, take: 50)).Items);
    }

    [Fact]
    public async Task BackfillSlicingSearchCurrentUserRank_AndSqliteLeaderboardIndexUsage()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        var interceptor = new SqlCaptureInterceptor();
        var options = new DbContextOptionsBuilder<SqliteApplicationDbContext>()
            .UseSqlite(conn)
            .AddInterceptors(interceptor)
            .Options;

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new RankingsService(cache);

        // Migrate schema & verify backfill across 5 finished games in batches of 2.
        using (var seed = new SqliteApplicationDbContext(options))
        {
            await seed.Database.MigrateAsync();

            var u1 = new ApplicationUser { Id = "u-backfill-1", UserName = "BackfillHero", NormalizedUserName = "BACKFILLHERO" };
            seed.Users.Add(u1);

            for (int gIdx = 0; gIdx < 5; gIdx++)
            {
                var gId = Guid.NewGuid();
                seed.Games.Add(new Game
                {
                    Id = gId,
                    Name = $"Backfill #{gIdx}",
                    Status = GameStatus.Finished,
                    IsRankingProcessed = false,
                    FinishedAt = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(gIdx)
                });
                seed.Players.Add(new Player { Id = Guid.NewGuid(), GameId = gId, UserId = u1.Id, IsBot = false, Cash = 30 + gIdx * 10 });
            }

            // Seed 120 additional materialized players so we can test slicing, search, CurrentUserStanding, and index plan.
            for (int i = 0; i < 120; i++)
            {
                int wins = 120 - i;
                int games = 130;
                var stat = new PlayerRankingStat
                {
                    Id = Guid.NewGuid(),
                    PlayerKey = $"ranked-user-{i:D4}",
                    IsBot = false,
                    DisplayName = i == 75 ? "Target_100%_Player" : $"RankedPlayer_{i:D4}",
                    GamesPlayed = games,
                    Wins = wins,
                    RankSum = games * 2,
                    VpSum = games * 80,
                    BestVp = 100 + wins,
                    LastPlayedUtc = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(i)
                };
                stat.RecalculateDerivedMetrics();
                seed.PlayerRankingStats.Add(stat);
            }
            await seed.SaveChangesAsync();

            int backfilled = await service.BackfillUnprocessedGamesAsync(seed, NullLogger.Instance, batchSize: 2);
            Assert.Equal(5, backfilled);
            // Second pass is a no-op because IsRankingProcessed == true.
            Assert.Equal(0, await service.BackfillUnprocessedGamesAsync(seed, NullLogger.Instance, batchSize: 2));
        }

        using var read = new SqliteApplicationDbContext(options);

        // CurrentUserStanding for ranked-user-0075 (outside first 25-row slice!) returns exact global rank 76.
        var summary = await service.GetSummaryAsync(read, currentUserId: "ranked-user-0075");
        Assert.Equal(121, summary.TotalRankedPlayers);
        Assert.NotNull(summary.CurrentUserStanding);
        Assert.Equal(76, summary.CurrentUserStanding!.Rank);
        Assert.Equal("Target_100%_Player", summary.CurrentUserStanding.DisplayName);

        // Search escapes '%' and '_' wildcards literally.
        var searched = await service.GetSliceAsync(read, isBot: false, skip: 0, take: 25, search: "100%_Player");
        Assert.Equal(1, searched.TotalCount);
        Assert.Equal("Target_100%_Player", Assert.Single(searched.Items).DisplayName);

        // Default leaderboard slice uses IX_PlayerRankingStats_Leaderboard with no temp B-tree sort.
        interceptor.Commands.Clear();
        var slice = await service.GetSliceAsync(read, isBot: false, skip: 25, take: 25, sortBy: "rank", sortDir: "asc");
        Assert.Equal(121, slice.TotalCount);
        Assert.Equal(25, slice.Items.Count);
        Assert.Equal(26, slice.Items[0].Rank);
        Assert.Equal(50, slice.Items[^1].Rank);

        var sliceCmd = Assert.Single(interceptor.Commands, c =>
            c.Sql.Contains("ORDER BY", StringComparison.OrdinalIgnoreCase) &&
            c.Sql.Contains("LIMIT", StringComparison.OrdinalIgnoreCase));

        using var explain = conn.CreateCommand();
        explain.CommandText = "EXPLAIN QUERY PLAN " + sliceCmd.Sql;
        foreach (var (name, value) in sliceCmd.Parameters)
        {
            var p = explain.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            explain.Parameters.Add(p);
        }
        var planLines = new List<string>();
        using (var reader = await explain.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync()) planLines.Add(reader.GetString(3));
        }
        var fullPlan = string.Join("\n", planLines);
        Assert.Contains("IX_PlayerRankingStats_Leaderboard", fullPlan);
        Assert.DoesNotContain("USE TEMP B-TREE FOR ORDER BY", fullPlan, StringComparison.OrdinalIgnoreCase);

        // Also verify excludeForked: true hits IX_PlayerRankingStats_Leaderboard with no temp B-tree sort.
        // Warm the non-forked summary cache first (mirroring the excludeForked: false assertion above).
        var nonForkedSummary = await service.GetSummaryAsync(read, currentUserId: null, excludeForked: true);
        Assert.Equal(1, nonForkedSummary.TotalRankedPlayers);

        interceptor.Commands.Clear();
        var nonForkedSlice = await service.GetSliceAsync(read, isBot: false, skip: 0, take: 25, sortBy: "rank", sortDir: "asc", excludeForked: true);
        Assert.Equal(1, nonForkedSlice.TotalCount); // Only BackfillHero came from non-forked games (seeded stats had ExcludesForked=false)
        var nonForkedCmd = Assert.Single(interceptor.Commands, c =>
            c.Sql.Contains("ORDER BY", StringComparison.OrdinalIgnoreCase) &&
            c.Sql.Contains("LIMIT", StringComparison.OrdinalIgnoreCase));
        using var explainNonForked = conn.CreateCommand();
        explainNonForked.CommandText = "EXPLAIN QUERY PLAN " + nonForkedCmd.Sql;
        foreach (var (name, value) in nonForkedCmd.Parameters)
        {
            var p = explainNonForked.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            explainNonForked.Parameters.Add(p);
        }
        var nonForkedPlanLines = new List<string>();
        using (var reader = await explainNonForked.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync()) nonForkedPlanLines.Add(reader.GetString(3));
        }
        var nonForkedPlan = string.Join("\n", nonForkedPlanLines);
        Assert.Contains("IX_PlayerRankingStats_Leaderboard", nonForkedPlan);
        Assert.DoesNotContain("USE TEMP B-TREE FOR ORDER BY", nonForkedPlan, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExcludeForkedGames_SeparatesStats_RevertsCleanly_RenamesBothPartitions_AndBackfillsLegacyDb()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        var options = new DbContextOptionsBuilder<SqliteApplicationDbContext>()
            .UseSqlite(conn)
            .Options;

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new RankingsService(cache);

        var alice = new ApplicationUser { Id = "u-alice", UserName = "Alice", NormalizedUserName = "ALICE" };
        var bob = new ApplicationUser { Id = "u-bob", UserName = "Bob", NormalizedUserName = "BOB" };
        var forkOnlyUser = new ApplicationUser { Id = "u-forkonly", UserName = "ForkOnly", NormalizedUserName = "FORKONLY" };

        Guid normalGameId = Guid.NewGuid();
        Guid forkedGameId = Guid.NewGuid();

        using (var db = new SqliteApplicationDbContext(options))
        {
            await db.Database.MigrateAsync();
            db.Users.AddRange(alice, bob, forkOnlyUser);

            // Normal finished game: Alice wins (50 VP), Bob 2nd (20 VP), RL-9 3rd (10 VP).
            var normalGame = new Game
            {
                Id = normalGameId,
                Name = "Normal Game",
                Status = GameStatus.Finished,
                IsForked = false,
                FinishedAt = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc)
            };
            db.Games.Add(normalGame);
            db.Players.AddRange(
                new Player { Id = Guid.NewGuid(), GameId = normalGameId, UserId = alice.Id, IsBot = false, Cash = 50 },
                new Player { Id = Guid.NewGuid(), GameId = normalGameId, UserId = bob.Id, IsBot = false, Cash = 20 },
                new Player { Id = Guid.NewGuid(), GameId = normalGameId, IsBot = true, BotName = "RL-9", BotType = "RL-9", Cash = 10 }
            );
            db.NationStates.Add(new NationState { GameId = normalGameId, Nation = Nation.Russia, Power = 25 });

            // Forked finished game: ForkOnly wins (120 VP), Bob 2nd (90 VP), Alice 3rd (15 VP), RL-9 4th (5 VP).
            var forkedGame = new Game
            {
                Id = forkedGameId,
                Name = "Forked Game",
                Status = GameStatus.Finished,
                IsForked = true,
                FinishedAt = new DateTime(2026, 7, 2, 12, 0, 0, DateTimeKind.Utc)
            };
            db.Games.Add(forkedGame);
            db.Players.AddRange(
                new Player { Id = Guid.NewGuid(), GameId = forkedGameId, UserId = forkOnlyUser.Id, IsBot = false, Cash = 120 },
                new Player { Id = Guid.NewGuid(), GameId = forkedGameId, UserId = bob.Id, IsBot = false, Cash = 90 },
                new Player { Id = Guid.NewGuid(), GameId = forkedGameId, UserId = alice.Id, IsBot = false, Cash = 15 },
                new Player { Id = Guid.NewGuid(), GameId = forkedGameId, IsBot = true, BotName = "RL-9", BotType = "RL-9", Cash = 5 }
            );
            db.NationStates.Add(new NationState { GameId = forkedGameId, Nation = Nation.China, Power = 25 });

            await db.SaveChangesAsync();

            await service.RecordFinishedGameAsync(db, normalGame);
            await service.RecordFinishedGameAsync(db, forkedGame);

            // 1. All games (excludeForked: false): 2 finished games, 3 players, ForkOnly #1 with 120 VP.
            var allSummary = await service.GetSummaryAsync(db, currentUserId: forkOnlyUser.Id, excludeForked: false);
            Assert.Equal(2, allSummary.TotalFinishedGames);
            Assert.Equal(3, allSummary.TotalRankedPlayers);
            Assert.Equal(1, allSummary.TotalRankedBots);
            Assert.Equal("ForkOnly", allSummary.TopPlayerName);
            Assert.Equal(120, allSummary.HighestSingleGameVp);
            Assert.NotNull(allSummary.CurrentUserStanding);
            Assert.Equal(1, allSummary.CurrentUserStanding!.Rank);

            var allHumans = await service.GetSliceAsync(db, isBot: false, excludeForked: false);
            Assert.Equal(3, allHumans.TotalCount);
            Assert.Equal(2, allHumans.Items.Single(p => p.PlayerKey == bob.Id).GamesPlayed);
            Assert.Equal(90, allHumans.Items.Single(p => p.PlayerKey == bob.Id).BestVp);

            var allBots = await service.GetSliceAsync(db, isBot: true, excludeForked: false);
            Assert.Equal(2, Assert.Single(allBots.Items).GamesPlayed);

            // 2. Non-forked only (excludeForked: true): 1 finished game, 2 players (ForkOnly absent), Alice #1 with 50 VP.
            var nonForkedSummary = await service.GetSummaryAsync(db, currentUserId: forkOnlyUser.Id, excludeForked: true);
            Assert.Equal(1, nonForkedSummary.TotalFinishedGames);
            Assert.Equal(2, nonForkedSummary.TotalRankedPlayers);
            Assert.Equal(1, nonForkedSummary.TotalRankedBots);
            Assert.Equal("Alice", nonForkedSummary.TopPlayerName);
            Assert.Equal(50, nonForkedSummary.HighestSingleGameVp);
            Assert.Null(nonForkedSummary.CurrentUserStanding);

            var nonForkedHumans = await service.GetSliceAsync(db, isBot: false, excludeForked: true);
            Assert.Equal(2, nonForkedHumans.TotalCount);
            Assert.DoesNotContain(nonForkedHumans.Items, p => p.PlayerKey == forkOnlyUser.Id);
            Assert.Equal(1, nonForkedHumans.Items.Single(p => p.PlayerKey == bob.Id).GamesPlayed);
            Assert.Equal(20, nonForkedHumans.Items.Single(p => p.PlayerKey == bob.Id).BestVp);

            var nonForkedBots = await service.GetSliceAsync(db, isBot: true, excludeForked: true);
            Assert.Equal(1, Assert.Single(nonForkedBots.Items).GamesPlayed);

            // 3. Rename updates both partitions.
            await service.UpdatePlayerDisplayNameAsync(db, alice.Id, "AliceV2");
            Assert.Equal("AliceV2", (await service.GetSliceAsync(db, isBot: false, excludeForked: false)).Items.Single(p => p.PlayerKey == alice.Id).DisplayName);
            Assert.Equal("AliceV2", (await service.GetSliceAsync(db, isBot: false, excludeForked: true)).Items.Single(p => p.PlayerKey == alice.Id).DisplayName);

            // 4. Deleting the forked game removes ForkOnly from all-games and reverts Bob's all-games BestVp back to 20, leaving non-forked untouched.
            await service.RevertDeletedGameAsync(db, forkedGame);
            db.Games.Remove(forkedGame);
            await db.SaveChangesAsync();

            var allAfterDelete = await service.GetSliceAsync(db, isBot: false, excludeForked: false);
            Assert.Equal(2, allAfterDelete.TotalCount);
            Assert.DoesNotContain(allAfterDelete.Items, p => p.PlayerKey == forkOnlyUser.Id);
            Assert.Equal(20, allAfterDelete.Items.Single(p => p.PlayerKey == bob.Id).BestVp);

            var nonForkedAfterDelete = await service.GetSliceAsync(db, isBot: false, excludeForked: true);
            Assert.Equal(2, nonForkedAfterDelete.TotalCount);
            Assert.Equal(1, nonForkedAfterDelete.Items.Single(p => p.PlayerKey == alice.Id).GamesPlayed);

            // 5. Simulate legacy upgrade where only ExcludesForked=false rows exist from already-processed non-forked games.
            var nonForkedRows = await db.PlayerRankingStats.Where(r => r.ExcludesForked).ToListAsync();
            db.PlayerRankingStats.RemoveRange(nonForkedRows);
            await db.SaveChangesAsync();
            service.InvalidateCache();

            Assert.Empty((await service.GetSliceAsync(db, isBot: false, excludeForked: true)).Items);

            await service.BackfillUnprocessedGamesAsync(db, NullLogger.Instance, batchSize: 1);

            var upgradedNonForked = await service.GetSliceAsync(db, isBot: false, excludeForked: true);
            Assert.Equal(2, upgradedNonForked.TotalCount);
            Assert.Equal("AliceV2", upgradedNonForked.Items[0].DisplayName);
            Assert.Equal(1, upgradedNonForked.Items[0].Wins);
            Assert.Equal(50, upgradedNonForked.Items[0].BestVp);
        }
    }
}
