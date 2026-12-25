using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Imperial2030.Server.Controllers;
using Imperial2030.Server.Data;
using Imperial2030.Server.Hubs;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Server.Services.Bots;
using Imperial2030.Server.Services.Bots.Strategies;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Imperial2030.Tests
{
    public class LobbyPaginationTests : IDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly DbContextOptions<SqliteApplicationDbContext> _options;

        public LobbyPaginationTests()
        {
            _connection = new SqliteConnection("Data Source=:memory:");
            _connection.Open();
            _options = new DbContextOptionsBuilder<SqliteApplicationDbContext>()
                .UseSqlite(_connection)
                .Options;
        }

        public void Dispose()
        {
            _connection.Dispose();
        }

        private SqliteApplicationDbContext CreateContext() => new SqliteApplicationDbContext(_options);

        private static (GamesController Controller, Mock<IClientProxy> AllProxy, Mock<IClientProxy> GroupProxy) CreateController(
            ApplicationDbContext context,
            string? userId,
            string? userName = null,
            PresenceTracker? presenceTracker = null)
        {
            var mockHub = new Mock<IHubContext<GameHub>>();
            var mockClients = new Mock<IHubClients>();
            var allProxy = new Mock<IClientProxy>();
            var groupProxy = new Mock<IClientProxy>();

            mockHub.Setup(h => h.Clients).Returns(mockClients.Object);
            mockClients.Setup(c => c.All).Returns(allProxy.Object);
            mockClients.Setup(c => c.Group(It.IsAny<string>())).Returns(groupProxy.Object);

            var mockUserManager = new Mock<UserManager<ApplicationUser>>(
                new Mock<IUserStore<ApplicationUser>>().Object,
                null!, null!, null!, null!, null!, null!, null!, null!);

            var mockScopeFactory = new Mock<IServiceScopeFactory>();
            var botService = new BotService(
                mockScopeFactory.Object,
                mockHub.Object,
                new List<IBotStrategy> { new DefaultBotStrategy() },
                new Mock<ILogger<BotService>>().Object);

            var controller = new GamesController(
                context,
                mockUserManager.Object,
                mockHub.Object,
                presenceTracker ?? new PresenceTracker(),
                botService,
                new Mock<INotificationService>().Object);

            ClaimsPrincipal principal;
            if (userId != null)
            {
                var claims = new List<Claim>
                {
                    new Claim(ClaimTypes.NameIdentifier, userId),
                    new Claim(ClaimTypes.Name, userName ?? userId)
                };
                principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuthType"));
            }
            else
            {
                principal = new ClaimsPrincipal(new ClaimsIdentity());
            }

            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = principal }
            };

            return (controller, allProxy, groupProxy);
        }

        [Fact]
        public async Task GetPagedGames_With1500GamesInSqlite_PagesOrdersFiltersAndEscapesWildcards()
        {
            const int lobbyCount = 100;
            const int inProgressCount = 200;
            const int finishedCount = 1200;
            const int totalGames = lobbyCount + inProgressCount + finishedCount;
            const int myGamesCount = 37;
            const string myUserId = "user-alpha";

            using (var seedContext = CreateContext())
            {
                await seedContext.Database.MigrateAsync();

                // Verify the lobby indexes were created by the migration.
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND name IN ('IX_Games_Status_CreatedAt','IX_Games_CreatedAt','IX_Players_UserId_GameId');";
                var indexNames = new HashSet<string>();
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    while (await reader.ReadAsync()) indexNames.Add(reader.GetString(0));
                }
                Assert.Contains("IX_Games_Status_CreatedAt", indexNames);
                Assert.Contains("IX_Games_CreatedAt", indexNames);
                Assert.Contains("IX_Players_UserId_GameId", indexNames);

                seedContext.Users.Add(new ApplicationUser
                {
                    Id = myUserId,
                    UserName = "AlphaHost",
                    NormalizedUserName = "ALPHAHOST"
                });

                var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                var games = new List<Game>(totalGames);
                var players = new List<Player>(totalGames * 2);

                for (int i = 0; i < totalGames; i++)
                {
                    GameStatus status = i < lobbyCount
                        ? GameStatus.Lobby
                        : i < lobbyCount + inProgressCount
                            ? GameStatus.InProgress
                            : GameStatus.Finished;

                    string name = i switch
                    {
                        5 => "Alpha Special 005",
                        10 => "Match 100%_test",
                        11 => "Match 1000Xtest",
                        _ => $"Game #{i:D4}"
                    };

                    var game = new Game
                    {
                        Id = Guid.NewGuid(),
                        Name = name,
                        Status = status,
                        CreatedAt = baseTime.AddMinutes(i),
                        MaxPlayers = 6
                    };
                    games.Add(game);

                    if (i < myGamesCount)
                    {
                        players.Add(new Player
                        {
                            Id = Guid.NewGuid(),
                            GameId = game.Id,
                            UserId = myUserId,
                            IsHost = true,
                            IsBot = false
                        });
                    }
                    else
                    {
                        players.Add(new Player
                        {
                            Id = Guid.NewGuid(),
                            GameId = game.Id,
                            UserId = null,
                            IsHost = true,
                            IsBot = true,
                            BotName = "Bot Alpha"
                        });
                    }
                }

                seedContext.Games.AddRange(games);
                seedContext.Players.AddRange(players);
                await seedContext.SaveChangesAsync();
            }

            using var readContext = CreateContext();
            var (authedController, _, _) = CreateController(readContext, myUserId, "AlphaHost");
            var (anonController, _, _) = CreateController(readContext, userId: null);

            // Page 1: newest 24 Lobby games first (despite "Lobby" sorting last alphabetically).
            var page1 = (await authedController.GetPagedGames(page: 1, pageSize: GameConstants.DefaultLobbyPageSize)).Value;
            Assert.NotNull(page1);
            Assert.Equal(totalGames, page1!.TotalCount);
            Assert.Equal(63, page1.TotalPages);
            Assert.Equal(24, page1.Items.Count);
            Assert.False(page1.HasPreviousPage);
            Assert.True(page1.HasNextPage);
            Assert.All(page1.Items, g => Assert.Equal(GameStatus.Lobby, g.Status));
            Assert.True(page1.Items.Zip(page1.Items.Skip(1)).All(pair => pair.First.CreatedAt >= pair.Second.CreatedAt));

            // Page 5 (skip 96): last 4 Lobby games followed by newest 20 InProgress games.
            var page5 = (await authedController.GetPagedGames(page: 5, pageSize: 24)).Value;
            Assert.NotNull(page5);
            Assert.Equal(24, page5!.Items.Count);
            Assert.Equal(4, page5.Items.Take(4).Count(g => g.Status == GameStatus.Lobby));
            Assert.Equal(20, page5.Items.Skip(4).Count(g => g.Status == GameStatus.InProgress));

            // Last page (63): 1500 - 62*24 = 12 Finished games.
            var lastPage = (await authedController.GetPagedGames(page: 63, pageSize: 24)).Value;
            Assert.NotNull(lastPage);
            Assert.Equal(12, lastPage!.Items.Count);
            Assert.All(lastPage.Items, g => Assert.Equal(GameStatus.Finished, g.Status));
            Assert.True(lastPage.HasPreviousPage);
            Assert.False(lastPage.HasNextPage);

            // Beyond last page returns empty Items but preserves TotalCount.
            var beyondPage = (await authedController.GetPagedGames(page: 99, pageSize: 24)).Value;
            Assert.NotNull(beyondPage);
            Assert.Empty(beyondPage!.Items);
            Assert.Equal(totalGames, beyondPage.TotalCount);

            // Single-status filter: Finished only.
            var finishedOnly = (await authedController.GetPagedGames(
                page: 1, pageSize: 24, includeLobby: false, includeInProgress: false, includeFinished: true)).Value;
            Assert.NotNull(finishedOnly);
            Assert.Equal(finishedCount, finishedOnly!.TotalCount);
            Assert.Equal(24, finishedOnly.Items.Count);
            Assert.All(finishedOnly.Items, g => Assert.Equal(GameStatus.Finished, g.Status));

            // All status filters off -> empty result.
            var noneSelected = (await authedController.GetPagedGames(
                page: 1, pageSize: 24, includeLobby: false, includeInProgress: false, includeFinished: false)).Value;
            Assert.NotNull(noneSelected);
            Assert.Equal(0, noneSelected!.TotalCount);
            Assert.Empty(noneSelected.Items);

            // OnlyMine: authenticated sees their 37 games; anonymous sees 0 (must not match bots with UserId == null).
            var mine = (await authedController.GetPagedGames(page: 1, pageSize: 50, onlyMine: true)).Value;
            Assert.NotNull(mine);
            Assert.Equal(myGamesCount, mine!.TotalCount);
            Assert.Equal(myGamesCount, mine.Items.Count);
            Assert.All(mine.Items, g =>
            {
                Assert.True(g.IsCurrentUserInGame);
                Assert.True(g.IsCurrentUserHost);
                Assert.Equal("AlphaHost", g.HostName);
            });

            var anonMine = (await anonController.GetPagedGames(page: 1, pageSize: 24, onlyMine: true)).Value;
            Assert.NotNull(anonMine);
            Assert.Equal(0, anonMine!.TotalCount);
            Assert.Empty(anonMine.Items);

            // Case-insensitive search.
            var searchAlpha = (await authedController.GetPagedGames(page: 1, pageSize: 24, search: "alpha special")).Value;
            Assert.NotNull(searchAlpha);
            Assert.Equal(1, searchAlpha!.TotalCount);
            Assert.Equal("Alpha Special 005", Assert.Single(searchAlpha.Items).Name);

            // LIKE wildcard escaping: '%' and '_' match literally, not as SQL wildcards.
            var searchLiteral = (await authedController.GetPagedGames(page: 1, pageSize: 24, search: "100%_test")).Value;
            Assert.NotNull(searchLiteral);
            Assert.Equal(1, searchLiteral!.TotalCount);
            Assert.Equal("Match 100%_test", Assert.Single(searchLiteral.Items).Name);

            // PageSize clamping & non-positive page normalization.
            var clampedHigh = (await authedController.GetPagedGames(page: 0, pageSize: 500)).Value;
            Assert.NotNull(clampedHigh);
            Assert.Equal(1, clampedHigh!.Page);
            Assert.Equal(GameConstants.MaxLobbyPageSize, clampedHigh.PageSize);
            Assert.Equal(GameConstants.MaxLobbyPageSize, clampedHigh.Items.Count);

            var clampedLow = (await authedController.GetPagedGames(page: 1, pageSize: 0)).Value;
            Assert.NotNull(clampedLow);
            Assert.Equal(GameConstants.DefaultLobbyPageSize, clampedLow!.PageSize);
            Assert.Equal(GameConstants.DefaultLobbyPageSize, clampedLow.Items.Count);
        }

        [Fact]
        public async Task CreateGame_BroadcastsSanitizedGameCreatedWithoutJoinCodeOrHostFlags()
        {
            using var context = CreateContext();
            await context.Database.MigrateAsync();

            const string creatorId = "creator-user";
            context.Users.Add(new ApplicationUser
            {
                Id = creatorId,
                UserName = "Creator",
                NormalizedUserName = "CREATOR"
            });
            await context.SaveChangesAsync();

            var (controller, allProxy, _) = CreateController(context, creatorId, "Creator");

            GameDto? broadcastPayload = null;
            allProxy
                .Setup(p => p.SendCoreAsync("GameCreated", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
                .Callback<string, object?[], CancellationToken>((_, args, _) =>
                {
                    broadcastPayload = args.FirstOrDefault() as GameDto;
                })
                .Returns(Task.CompletedTask);

            var actionResult = await controller.CreateGame(new CreateGameRequest
            {
                Name = "Secret Lobby",
                MaxPlayers = 4,
                IsPrivate = true
            });

            var created = Assert.IsType<CreatedAtActionResult>(actionResult.Result);
            var creatorDto = Assert.IsType<GameDto>(created.Value);

            // Creator receives full private JoinCode and host/membership flags.
            Assert.False(string.IsNullOrEmpty(creatorDto.JoinCode));
            Assert.True(creatorDto.IsCurrentUserInGame);
            Assert.True(creatorDto.IsCurrentUserHost);

            // Lobby broadcast strips caller-specific private fields.
            Assert.NotNull(broadcastPayload);
            Assert.Equal(creatorDto.Id, broadcastPayload!.Id);
            Assert.Equal(creatorDto.Name, broadcastPayload.Name);
            Assert.Null(broadcastPayload.JoinCode);
            Assert.False(broadcastPayload.IsCurrentUserInGame);
            Assert.False(broadcastPayload.IsCurrentUserHost);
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
        public async Task GetPagedGames_DefaultMultiStatusQuery_UsesStatusCreatedAtIndexWithoutCaseSort()
        {
            var interceptor = new SqlCaptureInterceptor();
            var options = new DbContextOptionsBuilder<SqliteApplicationDbContext>()
                .UseSqlite(_connection)
                .AddInterceptors(interceptor)
                .Options;

            using (var seedContext = new SqliteApplicationDbContext(options))
            {
                await seedContext.Database.MigrateAsync();
                var t0 = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
                seedContext.Games.AddRange(
                    new Game { Id = Guid.NewGuid(), Name = "FinishedGame", Status = GameStatus.Finished, CreatedAt = t0.AddMinutes(3), MaxPlayers = 6 },
                    new Game { Id = Guid.NewGuid(), Name = "InProgressGame", Status = GameStatus.InProgress, CreatedAt = t0.AddMinutes(2), MaxPlayers = 6 },
                    new Game { Id = Guid.NewGuid(), Name = "LobbyGame", Status = GameStatus.Lobby, CreatedAt = t0.AddMinutes(1), MaxPlayers = 6 }
                );
                await seedContext.SaveChangesAsync();
            }

            interceptor.Commands.Clear();

            using var readContext = new SqliteApplicationDbContext(options);
            var (controller, _, _) = CreateController(readContext, userId: null);
            var result = (await controller.GetPagedGames(page: 1, pageSize: 24)).Value;

            Assert.NotNull(result);
            Assert.Equal(
                new[] { GameStatus.Lobby, GameStatus.InProgress, GameStatus.Finished },
                result!.Items.Select(g => g.Status).ToArray());

            var pageIdCommand = Assert.Single(interceptor.Commands, c =>
                c.Sql.Contains("ORDER BY", StringComparison.OrdinalIgnoreCase) &&
                c.Sql.Contains("LIMIT", StringComparison.OrdinalIgnoreCase));

            // Sorting via CASE WHEN prevents B-tree index usage and forces a full-table sort at 1M rows.
            Assert.DoesNotContain("CASE", pageIdCommand.Sql, StringComparison.OrdinalIgnoreCase);

            using var explainCmd = _connection.CreateCommand();
            explainCmd.CommandText = "EXPLAIN QUERY PLAN " + pageIdCommand.Sql;
            foreach (var (name, value) in pageIdCommand.Parameters)
            {
                var p = explainCmd.CreateParameter();
                p.ParameterName = name;
                p.Value = value ?? DBNull.Value;
                explainCmd.Parameters.Add(p);
            }

            var planLines = new List<string>();
            using (var reader = await explainCmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    planLines.Add(reader.GetString(3));
                }
            }
            var fullPlan = string.Join("\n", planLines);
            Assert.Contains("IX_Games_Status_CreatedAt", fullPlan);
            Assert.DoesNotContain("USE TEMP B-TREE FOR ORDER BY", fullPlan, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task GetPagedGames_InMemoryProvider_PreservesLobbyInProgressFinishedOrder()
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase($"LobbyOrder_{Guid.NewGuid()}")
                .Options;

            using var context = new ApplicationDbContext(options);
            var t0 = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
            context.Games.AddRange(
                new Game { Id = Guid.NewGuid(), Name = "FinishedGame", Status = GameStatus.Finished, CreatedAt = t0.AddMinutes(3), MaxPlayers = 6 },
                new Game { Id = Guid.NewGuid(), Name = "InProgressGame", Status = GameStatus.InProgress, CreatedAt = t0.AddMinutes(2), MaxPlayers = 6 },
                new Game { Id = Guid.NewGuid(), Name = "LobbyGame", Status = GameStatus.Lobby, CreatedAt = t0.AddMinutes(1), MaxPlayers = 6 }
            );
            await context.SaveChangesAsync();

            var (controller, _, _) = CreateController(context, userId: null);
            var result = (await controller.GetPagedGames(page: 1, pageSize: 24)).Value;

            Assert.NotNull(result);
            Assert.Equal(
                new[] { GameStatus.Lobby, GameStatus.InProgress, GameStatus.Finished },
                result!.Items.Select(g => g.Status).ToArray());
        }

        [Fact]
        public async Task GamesSchemaHasNameIndex_AndUnpagedGetGames_CapsAt200NewestGames()
        {
            const int totalSeeded = 250;
            const int expectedCap = 200;

            using (var seedContext = CreateContext())
            {
                await seedContext.Database.MigrateAsync();

                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND name='IX_Games_Name';";
                var nameIndex = (await cmd.ExecuteScalarAsync()) as string;
                Assert.Equal("IX_Games_Name", nameIndex);

                var baseTime = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
                for (int i = 0; i < totalSeeded; i++)
                {
                    seedContext.Games.Add(new Game
                    {
                        Id = Guid.NewGuid(),
                        Name = $"Game-{i:D4}",
                        Status = GameStatus.InProgress,
                        CreatedAt = baseTime.AddMinutes(i),
                        MaxPlayers = 6
                    });
                }
                await seedContext.SaveChangesAsync();
            }

            using var readContext = CreateContext();
            var (controller, _, _) = CreateController(readContext, userId: null);
            var games = (await controller.GetGames()).Value?.ToList();

            Assert.NotNull(games);
            Assert.Equal(expectedCap, games!.Count);
            Assert.Equal($"Game-{totalSeeded - 1:D4}", games[0].Name);
            Assert.Equal($"Game-{totalSeeded - expectedCap:D4}", games[^1].Name);
        }

        [Fact]
        public async Task GetPagedGames_OnlyActive_ReturnsOnlyInProgressGamesWithActivePlayersAndStampsActiveCount()
        {
            var activeOlderId = Guid.NewGuid();
            var activeNewerId = Guid.NewGuid();
            var idleInProgressId = Guid.NewGuid();
            var finishedViewedId = Guid.NewGuid();
            var lobbyWithPlayerId = Guid.NewGuid();

            using (var seedContext = CreateContext())
            {
                await seedContext.Database.MigrateAsync();

                var t0 = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);
                seedContext.Games.AddRange(
                    new Game { Id = activeOlderId, Name = "Live Older", Status = GameStatus.InProgress, CreatedAt = t0.AddMinutes(1), MaxPlayers = 6 },
                    new Game { Id = activeNewerId, Name = "Live Newer", Status = GameStatus.InProgress, CreatedAt = t0.AddMinutes(2), MaxPlayers = 6 },
                    new Game { Id = idleInProgressId, Name = "Idle InProgress", Status = GameStatus.InProgress, CreatedAt = t0.AddMinutes(3), MaxPlayers = 6 },
                    new Game { Id = finishedViewedId, Name = "Finished Viewed", Status = GameStatus.Finished, CreatedAt = t0.AddMinutes(4), MaxPlayers = 6 },
                    new Game { Id = lobbyWithPlayerId, Name = "Lobby Waiting", Status = GameStatus.Lobby, CreatedAt = t0.AddMinutes(5), MaxPlayers = 6 }
                );
                await seedContext.SaveChangesAsync();
            }

            var tracker = new PresenceTracker();
            // Two distinct players (one with two tabs) in activeOlderId.
            tracker.AddActivePlayer(activeOlderId.ToString(), "user-1", "conn-1a");
            tracker.AddActivePlayer(activeOlderId.ToString(), "user-1", "conn-1b");
            tracker.AddActivePlayer(activeOlderId.ToString(), "user-2", "conn-2");
            // One player in activeNewerId.
            tracker.AddActivePlayer(activeNewerId.ToString(), "user-3", "conn-3");
            // Players viewing Finished or sitting in Lobby must NOT qualify as "Playing Now".
            tracker.AddActivePlayer(finishedViewedId.ToString(), "user-4", "conn-4");
            tracker.AddActivePlayer(lobbyWithPlayerId.ToString(), "user-5", "conn-5");

            using var readContext = CreateContext();
            var (controller, _, _) = CreateController(readContext, userId: null, presenceTracker: tracker);

            // onlyActive=true returns only the 2 active InProgress games, newest first, with counts stamped.
            var activeOnly = (await controller.GetPagedGames(page: 1, pageSize: 24, onlyActive: true)).Value;
            Assert.NotNull(activeOnly);
            Assert.Equal(2, activeOnly!.TotalCount);
            Assert.Equal(new[] { activeNewerId, activeOlderId }, activeOnly.Items.Select(g => g.Id).ToArray());
            Assert.Equal(new[] { 1, 2 }, activeOnly.Items.Select(g => g.ActivePlayerCount).ToArray());

            // onlyActive=true with includeInProgress=false yields empty.
            var suppressed = (await controller.GetPagedGames(page: 1, pageSize: 24, includeInProgress: false, onlyActive: true)).Value;
            Assert.NotNull(suppressed);
            Assert.Equal(0, suppressed!.TotalCount);
            Assert.Empty(suppressed.Items);

            // Unfiltered GetPagedGames stamps ActivePlayerCount only on InProgress games.
            var allPaged = (await controller.GetPagedGames(page: 1, pageSize: 24, onlyActive: false)).Value;
            Assert.NotNull(allPaged);
            Assert.Equal(5, allPaged!.TotalCount);
            var pagedById = allPaged.Items.ToDictionary(g => g.Id, g => g.ActivePlayerCount);
            Assert.Equal(2, pagedById[activeOlderId]);
            Assert.Equal(1, pagedById[activeNewerId]);
            Assert.Equal(0, pagedById[idleInProgressId]);
            Assert.Equal(0, pagedById[finishedViewedId]);
            Assert.Equal(0, pagedById[lobbyWithPlayerId]);

            // Unpaged GetGames also stamps ActivePlayerCount consistently.
            var allUnpaged = (await controller.GetGames()).Value?.ToDictionary(g => g.Id, g => g.ActivePlayerCount);
            Assert.NotNull(allUnpaged);
            Assert.Equal(2, allUnpaged![activeOlderId]);
            Assert.Equal(1, allUnpaged[activeNewerId]);
            Assert.Equal(0, allUnpaged[finishedViewedId]);
            Assert.Equal(0, allUnpaged[lobbyWithPlayerId]);

            // Empty PresenceTracker short-circuits to empty result cleanly.
            var (emptyController, _, _) = CreateController(readContext, userId: null, presenceTracker: new PresenceTracker());
            var emptyResult = (await emptyController.GetPagedGames(page: 1, pageSize: 24, onlyActive: true)).Value;
            Assert.NotNull(emptyResult);
            Assert.Equal(0, emptyResult!.TotalCount);
            Assert.Empty(emptyResult.Items);
        }

        [Fact]
        public async Task GetPagedGames_PlayerFilter_MatchesHumansBotsAndImportsWithoutMatchingThrowawayImportUsers()
        {
            var hostAliceGameId = Guid.NewGuid();
            var participantAliceGameId = Guid.NewGuid();
            var botRl10GameId = Guid.NewGuid();
            var importedGameId = Guid.NewGuid();
            var wildcardPlayerGameId = Guid.NewGuid();
            var unrelatedGameId = Guid.NewGuid();

            using (var seedContext = CreateContext())
            {
                await seedContext.Database.MigrateAsync();

                var alice = new ApplicationUser { Id = "user-alice", UserName = "AliceSmith", NormalizedUserName = "ALICESMITH" };
                var bob = new ApplicationUser { Id = "user-bob", UserName = "BobHost", NormalizedUserName = "BOBHOST" };
                var wildUser = new ApplicationUser { Id = "user-wild", UserName = "100%_Winner", NormalizedUserName = "100%_WINNER" };
                var importThrowaway = new ApplicationUser { Id = "user-import-throwaway", UserName = "import_internal_secret", NormalizedUserName = "IMPORT_INTERNAL_SECRET" };
                seedContext.Users.AddRange(alice, bob, wildUser, importThrowaway);

                var t0 = new DateTime(2026, 4, 2, 0, 0, 0, DateTimeKind.Utc);
                seedContext.Games.AddRange(
                    new Game { Id = hostAliceGameId, Name = "Alpha Match", Status = GameStatus.InProgress, CreatedAt = t0.AddMinutes(1), MaxPlayers = 6 },
                    new Game { Id = participantAliceGameId, Name = "Beta Match", Status = GameStatus.Finished, CreatedAt = t0.AddMinutes(2), MaxPlayers = 6 },
                    new Game { Id = botRl10GameId, Name = "Bot Arena", Status = GameStatus.Finished, CreatedAt = t0.AddMinutes(3), MaxPlayers = 6 },
                    new Game { Id = importedGameId, Name = "Imported Replay", Status = GameStatus.Finished, CreatedAt = t0.AddMinutes(4), MaxPlayers = 6 },
                    new Game { Id = wildcardPlayerGameId, Name = "Wildcard Match", Status = GameStatus.Lobby, CreatedAt = t0.AddMinutes(5), MaxPlayers = 6 },
                    new Game { Id = unrelatedGameId, Name = "Unrelated Match", Status = GameStatus.Lobby, CreatedAt = t0.AddMinutes(6), MaxPlayers = 6 }
                );

                seedContext.Players.AddRange(
                    new Player { Id = Guid.NewGuid(), GameId = hostAliceGameId, UserId = alice.Id, IsHost = true, IsBot = false },
                    new Player { Id = Guid.NewGuid(), GameId = hostAliceGameId, IsHost = false, IsBot = true, BotName = "Bot Alpha (RL-9)", BotType = "RL-9" },

                    new Player { Id = Guid.NewGuid(), GameId = participantAliceGameId, UserId = bob.Id, IsHost = true, IsBot = false },
                    new Player { Id = Guid.NewGuid(), GameId = participantAliceGameId, UserId = alice.Id, IsHost = false, IsBot = false },

                    new Player { Id = Guid.NewGuid(), GameId = botRl10GameId, UserId = bob.Id, IsHost = true, IsBot = false },
                    new Player { Id = Guid.NewGuid(), GameId = botRl10GameId, IsHost = false, IsBot = true, BotName = "Bot Echo (RL-10)", BotType = "RL-10" },

                    // Imported game: IsBot=true with a throwaway UserId linked to importThrowaway and original name in BotName.
                    new Player { Id = Guid.NewGuid(), GameId = importedGameId, UserId = importThrowaway.Id, IsHost = true, IsBot = true, BotName = "HistoricChamp", BotType = "Default" },

                    new Player { Id = Guid.NewGuid(), GameId = wildcardPlayerGameId, UserId = wildUser.Id, IsHost = true, IsBot = false },

                    new Player { Id = Guid.NewGuid(), GameId = unrelatedGameId, UserId = bob.Id, IsHost = true, IsBot = false }
                );

                await seedContext.SaveChangesAsync();
            }

            using var readContext = CreateContext();
            var (controller, _, _) = CreateController(readContext, userId: "user-bob");

            // Case-insensitive partial match finds human whether Host or non-Host participant.
            var aliceGames = (await controller.GetPagedGames(page: 1, pageSize: 24, player: "alicesm")).Value;
            Assert.NotNull(aliceGames);
            Assert.Equal(2, aliceGames!.TotalCount);
            Assert.Contains(aliceGames.Items, g => g.Id == hostAliceGameId);
            Assert.Contains(aliceGames.Items, g => g.Id == participantAliceGameId);

            // Composes with game-name search and status filters.
            var aliceBeta = (await controller.GetPagedGames(page: 1, pageSize: 24, search: "Beta", player: "alice")).Value;
            Assert.NotNull(aliceBeta);
            Assert.Equal(1, aliceBeta!.TotalCount);
            Assert.Equal(participantAliceGameId, aliceBeta.Items[0].Id);

            // Matches bots by BotType and BotName.
            var rl10Games = (await controller.GetPagedGames(page: 1, pageSize: 24, player: "rl-10")).Value;
            Assert.NotNull(rl10Games);
            Assert.Equal(1, rl10Games!.TotalCount);
            Assert.Equal(botRl10GameId, rl10Games.Items[0].Id);

            var botEchoGames = (await controller.GetPagedGames(page: 1, pageSize: 24, player: "Bot Echo")).Value;
            Assert.NotNull(botEchoGames);
            Assert.Equal(1, botEchoGames!.TotalCount);
            Assert.Equal(botRl10GameId, botEchoGames.Items[0].Id);

            // Imported game matches original BotName, NOT throwaway ApplicationUser.UserName,
            // and exposes BotName as HostName instead of leaking the throwaway account name.
            var importedByName = (await controller.GetPagedGames(page: 1, pageSize: 24, player: "HistoricChamp")).Value;
            Assert.NotNull(importedByName);
            Assert.Equal(1, importedByName!.TotalCount);
            Assert.Equal(importedGameId, importedByName.Items[0].Id);
            Assert.Equal("HistoricChamp", importedByName.Items[0].HostName);

            var importedThrowaway = (await controller.GetPagedGames(page: 1, pageSize: 24, player: "import_internal")).Value;
            Assert.NotNull(importedThrowaway);
            Assert.Equal(0, importedThrowaway!.TotalCount);

            // Escapes SQL LIKE wildcards (% and _) so "100%_" only matches the literal username.
            var wildcardMatch = (await controller.GetPagedGames(page: 1, pageSize: 24, player: "100%_")).Value;
            Assert.NotNull(wildcardMatch);
            Assert.Equal(1, wildcardMatch!.TotalCount);
            Assert.Equal(wildcardPlayerGameId, wildcardMatch.Items[0].Id);

            // Composes with onlyMine (current user is BobHost, who is in participantAliceGameId but not hostAliceGameId).
            var mineWithAlice = (await controller.GetPagedGames(page: 1, pageSize: 24, onlyMine: true, player: "alice")).Value;
            Assert.NotNull(mineWithAlice);
            Assert.Equal(1, mineWithAlice!.TotalCount);
            Assert.Equal(participantAliceGameId, mineWithAlice.Items[0].Id);
        }
    }
}
