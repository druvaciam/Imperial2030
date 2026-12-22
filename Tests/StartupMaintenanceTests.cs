using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Imperial2030.Server.Data;
using Imperial2030.Server.Models;
using Imperial2030.Shared.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Imperial2030.Tests;

public class StartupMaintenanceTests
{
    [Fact]
    public async Task RemoveAbandonedGamesAsync_SqliteRelational_DeletesInBatchesCascadingChildrenAndPreservesFreshAndFinished()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        // Enforce SQLite foreign-key cascade deletes just like real relational servers.
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            pragma.ExecuteNonQuery();
        }

        var options = new DbContextOptionsBuilder<SqliteApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        var now = DateTime.UtcNow;
        var expiredTime = now - StartupMaintenance.AbandonedGameRetention - TimeSpan.FromDays(1);
        var freshTime = now - TimeSpan.FromDays(1);

        var expiredIds = new List<Guid>();
        var keptIds = new List<Guid>();

        using (var seedCtx = new SqliteApplicationDbContext(options))
        {
            await seedCtx.Database.MigrateAsync();

            // 25 expired Lobby/InProgress games (forces 4 batches at batchSize = 7: 7 + 7 + 7 + 4).
            for (int i = 0; i < 25; i++)
            {
                var g = new Game
                {
                    Id = Guid.NewGuid(),
                    Name = $"Expired-{i:D2}",
                    Status = i % 2 == 0 ? GameStatus.InProgress : GameStatus.Lobby,
                    CreatedAt = expiredTime.AddMinutes(i),
                    MaxPlayers = 6
                };
                seedCtx.Games.Add(g);
                seedCtx.Players.Add(new Player
                {
                    Id = Guid.NewGuid(),
                    GameId = g.Id,
                    IsBot = true,
                    BotName = "Bot Alpha",
                    IsHost = true
                });
                seedCtx.NationStates.Add(new NationState
                {
                    Id = Guid.NewGuid(),
                    GameId = g.Id,
                    Nation = Nation.Russia
                });
                expiredIds.Add(g.Id);
            }

            // 3 fresh InProgress games + 3 expired Finished games -> all 6 must be preserved.
            for (int i = 0; i < 3; i++)
            {
                var fresh = new Game
                {
                    Id = Guid.NewGuid(),
                    Name = $"Fresh-{i:D2}",
                    Status = GameStatus.InProgress,
                    CreatedAt = freshTime.AddMinutes(i),
                    MaxPlayers = 6
                };
                var finished = new Game
                {
                    Id = Guid.NewGuid(),
                    Name = $"OldFinished-{i:D2}",
                    Status = GameStatus.Finished,
                    CreatedAt = expiredTime.AddMinutes(-10 - i),
                    FinishedAt = expiredTime.AddMinutes(-5 - i),
                    WinnerName = "Winner",
                    MaxPlayers = 6
                };
                seedCtx.Games.AddRange(fresh, finished);
                seedCtx.Players.Add(new Player { Id = Guid.NewGuid(), GameId = fresh.Id, IsBot = true, BotName = "Bot Fresh", IsHost = true });
                seedCtx.Players.Add(new Player { Id = Guid.NewGuid(), GameId = finished.Id, IsBot = true, BotName = "Bot Done", IsHost = true });
                keptIds.Add(fresh.Id);
                keptIds.Add(finished.Id);
            }

            await seedCtx.SaveChangesAsync();
        }

        using (var cleanupCtx = new SqliteApplicationDbContext(options))
        {
            int removed = await StartupMaintenance.RemoveAbandonedGamesAsync(
                cleanupCtx,
                NullLogger.Instance,
                batchSize: 7);

            Assert.Equal(25, removed);
        }

        using (var verifyCtx = new SqliteApplicationDbContext(options))
        {
            var remainingIds = await verifyCtx.Games.Select(g => g.Id).ToListAsync();
            Assert.Equal(6, remainingIds.Count);
            Assert.All(expiredIds, id => Assert.DoesNotContain(id, remainingIds));
            Assert.All(keptIds, id => Assert.Contains(id, remainingIds));

            // Cascade delete removed child rows for all 25 expired games.
            Assert.Equal(6, await verifyCtx.Players.CountAsync());
            Assert.Equal(0, await verifyCtx.NationStates.CountAsync());
        }
    }

    [Fact]
    public async Task RemoveAbandonedGamesAsync_InMemory_DeletesInBatchesAndPreservesFreshAndFinished()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"StartupCleanup_{Guid.NewGuid()}")
            .Options;

        var now = DateTime.UtcNow;
        var expiredTime = now - StartupMaintenance.AbandonedGameRetention - TimeSpan.FromDays(2);

        using var ctx = new ApplicationDbContext(options);
        for (int i = 0; i < 15; i++)
        {
            ctx.Games.Add(new Game
            {
                Id = Guid.NewGuid(),
                Name = $"Old-{i:D2}",
                Status = GameStatus.InProgress,
                CreatedAt = expiredTime.AddMinutes(i),
                MaxPlayers = 6
            });
        }
        ctx.Games.Add(new Game
        {
            Id = Guid.NewGuid(),
            Name = "Fresh",
            Status = GameStatus.Lobby,
            CreatedAt = now.AddHours(-1),
            MaxPlayers = 6
        });
        ctx.Games.Add(new Game
        {
            Id = Guid.NewGuid(),
            Name = "OldFinished",
            Status = GameStatus.Finished,
            CreatedAt = expiredTime,
            WinnerName = "Champ",
            MaxPlayers = 6
        });
        await ctx.SaveChangesAsync();

        int removed = await StartupMaintenance.RemoveAbandonedGamesAsync(ctx, NullLogger.Instance, batchSize: 4);
        Assert.Equal(15, removed);

        var remainingNames = await ctx.Games.Select(g => g.Name).ToListAsync();
        Assert.Equal(2, remainingNames.Count);
        Assert.Contains("Fresh", remainingNames);
        Assert.Contains("OldFinished", remainingNames);
    }
}
