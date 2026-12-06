using System;
using System.Collections.Generic;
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
            string? userName = null)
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
                new PresenceTracker(),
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
    }
}
