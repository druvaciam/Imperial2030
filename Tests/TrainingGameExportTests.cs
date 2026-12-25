using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Imperial2030.Server.Controllers;
using Imperial2030.Server.Data;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Server.Services.Bots.Strategies;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;
using static Imperial2030.Tests.TrainingResetTests;

namespace Imperial2030.Tests;

/// <summary>
/// train.py saves one evaluation game per evaluation so it can be imported into the game and watched.
/// The reset asks for it ("recordGame"); the step that ends the game returns it in the same format the
/// game's Export button produces.
/// </summary>
public sealed class TrainingGameExportTests
{
    private const int MaxSteps = 3000;

    [Fact]
    public async Task ARecordedEpisodeEndsWithAGameTheImportReplaysToTheSameResult()
    {
        var (finalGame, export) = await PlayToTheEnd(recordGame: true, seed: 20261121);

        Assert.False(string.IsNullOrEmpty(export));
        var dto = JsonSerializer.Deserialize<GameExportDto>(export!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.NotNull(dto);
        Assert.Equal(finalGame.Id, dto!.OriginalGameId);
        Assert.NotEmpty(dto.Actions);

        var importContext = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var controller = ImportController(importContext);
        var result = await controller.ImportGame(dto);
        if (result.Result is ObjectResult failed && failed is not OkObjectResult)
        {
            Assert.Fail($"ImportGame failed ({failed.StatusCode}): {failed.Value}");
        }
        var imported = Assert.IsType<GameDto>(Assert.IsType<OkObjectResult>(result.Result).Value);

        var importedGame = await importContext.Games.AsNoTracking().FirstAsync(g => g.Id == imported.Id);
        Assert.Equal(GameStatus.Finished, importedGame.Status);
        Assert.Equal(finalGame.TurnCount, importedGame.TurnCount);
        var importedNations = await importContext.NationStates.AsNoTracking()
            .Where(n => n.GameId == importedGame.Id).OrderBy(n => n.Nation).ToListAsync();
        foreach (var original in finalGame.NationStates.OrderBy(n => n.Nation))
        {
            var copy = importedNations.Single(n => n.Nation == original.Nation);
            Assert.Equal(original.Power, copy.Power);
            Assert.Equal(original.Treasury, copy.Treasury);
        }
    }

    [Fact]
    public async Task ImportingPrivateExport_ClearsIsPrivateSoReplayRemainsViewable()
    {
        var (_, export) = await PlayToTheEnd(recordGame: true, seed: 20261121);
        Assert.False(string.IsNullOrEmpty(export));

        var dto = JsonSerializer.Deserialize<GameExportDto>(export!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var startAction = dto.Actions.First(a => a.ActionType == "StartGame");
        var setupMeta = JsonSerializer.Deserialize<GameSetupMetadata>(startAction.Metadata, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        setupMeta.IsPrivate = true;
        startAction.Metadata = JsonSerializer.Serialize(setupMeta);

        var importContext = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var controller = ImportController(importContext);
        var result = await controller.ImportGame(dto);
        if (result.Result is ObjectResult failed && failed is not OkObjectResult)
        {
            Assert.Fail($"ImportGame failed ({failed.StatusCode}): {failed.Value}");
        }
        var imported = Assert.IsType<GameDto>(Assert.IsType<OkObjectResult>(result.Result).Value);
        var importedGame = await importContext.Games.AsNoTracking().FirstAsync(g => g.Id == imported.Id);

        Assert.False(imported.IsPrivate);
        Assert.False(importedGame.IsPrivate);
    }

    [Fact]
    public async Task AnEpisodeNotAskedToRecordReturnsNoGame()
    {
        var (_, export) = await PlayToTheEnd(recordGame: false, seed: 7);
        Assert.Null(export);
    }

    /// <summary>Plays one training episode with random legal actions; returns the game and the final step's export.</summary>
    private static async Task<(Game Game, string? Export)> PlayToTheEnd(bool recordGame, int seed)
    {
        var server = NewServer();
        var sessions = (ConcurrentDictionary<string, TcpTrainingServer.TrainingSession>)typeof(TcpTrainingServer)
            .GetField("_sessions", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var reset = typeof(TcpTrainingServer).GetMethod("HandleResetAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var step = typeof(TcpTrainingServer).GetMethod("HandleStepAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var random = new Random(seed);

        var request = new TcpTrainingServer.TcpRequest
        {
            Command = "reset", BotType = "RL-Export", Opponents = ["Random", "Default"], PlayerCount = 6, RecordGame = recordGame
        };
        var start = await (Task<TcpTrainingServer.ResetResponse>)reset.Invoke(server, [request])!;
        var game = sessions[start.SessionId].Game;
        var mask = start.ActionMask;
        try
        {
            for (int s = 0; s < MaxSteps; s++)
            {
                var legal = mask.Select((ok, a) => (ok, a)).Where(x => x.ok).Select(x => x.a).ToList();
                Assert.NotEmpty(legal);
                var next = new TcpTrainingServer.TcpRequest { Command = "step", SessionId = start.SessionId, Action = legal[random.Next(legal.Count)] };
                var response = await (Task<TcpTrainingServer.StepResponse?>)step.Invoke(server, [next])!;
                Assert.NotNull(response);
                if (response!.Done)
                {
                    Assert.Equal(GameStatus.Finished, game.Status);
                    return (game, response.GameExport);
                }
                Assert.Null(response.GameExport);
                mask = response.ActionMask;
            }
            throw new Xunit.Sdk.XunitException($"The episode did not finish in {MaxSteps} steps.");
        }
        finally
        {
            RLBotStrategy.TrainingActionOverride.Value = null;
            sessions.TryRemove(start.SessionId, out _);
        }
    }

    private static GamesController ImportController(ApplicationDbContext context)
    {
        var hub = new Mock<IHubContext<Imperial2030.Server.Hubs.GameHub>>();
        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns(new Mock<IClientProxy>().Object);
        clients.Setup(c => c.All).Returns(new Mock<IClientProxy>().Object);
        hub.Setup(h => h.Clients).Returns(clients.Object);

        // A real UserManager: the import creates a throwaway user per seat and looks them up again while
        // it replays (see TestImportFromExportedJson).
        var userManager = new UserManager<ApplicationUser>(
            new Microsoft.AspNetCore.Identity.EntityFrameworkCore.UserStore<ApplicationUser>(context),
            Microsoft.Extensions.Options.Options.Create(new IdentityOptions()),
            new PasswordHasher<ApplicationUser>(),
            new List<IUserValidator<ApplicationUser>>(),
            new List<IPasswordValidator<ApplicationUser>>(),
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            null!,
            new Mock<ILogger<UserManager<ApplicationUser>>>().Object);
        var botService = new BotService(new Mock<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>().Object, hub.Object,
            [new DefaultBotStrategy()], new Mock<ILogger<BotService>>().Object) { SkipDelays = true };

        var controller = new GamesController(context, userManager, hub.Object, new Mock<PresenceTracker>().Object,
            botService, new Mock<INotificationService>().Object);
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "importing-user"), new Claim(ClaimTypes.Name, "importing-user")], "Test"))
        };
        controller.ControllerContext = new ControllerContext(new ActionContext(httpContext, new Microsoft.AspNetCore.Routing.RouteData(),
            new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor()));
        return controller;
    }
}
