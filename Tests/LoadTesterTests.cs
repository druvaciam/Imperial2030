using Imperial2030.LoadTester;
using Imperial2030.Server.Services;
using Imperial2030.Shared.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Imperial2030.Tests;

public class LoadTesterTests : IClassFixture<RealAuthWebApplicationFactory<Program>>
{
    private readonly RealAuthWebApplicationFactory<Program> _factory;

    public LoadTesterTests(RealAuthWebApplicationFactory<Program> factory) => _factory = factory;

    [Fact]
    public void LoadTestConfig_ParsesMinBotsAndRequiredBots()
    {
        var defaults = LoadTestConfig.Parse(Array.Empty<string>());
        Assert.Equal(3, defaults.MinBotEnemies);
        Assert.Equal(new[] { "RL-6", "RL-5", "Default" }, defaults.RequiredBots);

        var custom = LoadTestConfig.Parse(new[] { "--min-bots", "4", "--required-bots", "RL-6,RL-5,RL-4,Default", "--max-players", "6" });
        Assert.Equal(4, custom.MinBotEnemies);
        Assert.Equal(new[] { "RL-6", "RL-5", "RL-4", "Default" }, custom.RequiredBots);
    }

    [Fact]
    public void DtoToGameMapper_MapsBondsControllersAndPendingState()
    {
        var p1Id = Guid.NewGuid();
        var p2Id = Guid.NewGuid();
        var b1Id = Guid.NewGuid();
        var bAvailId = Guid.NewGuid();
        var unitId = Guid.NewGuid();

        var dto = new GameDetailDto
        {
            Id = Guid.NewGuid(),
            Name = "LT-RL7-1",
            Status = GameStatus.InProgress,
            TurnCount = 12,
            CurrentTurnNation = Nation.China,
            InvestorCardHolderId = p2Id,
            IsInvestorTurn = false,
            ManeuverState = new ManeuverState { Phase = ManeuverPhase.Armies },
            PendingBattleTerritoryId = "Beijing",
            PendingBattleAggressorNation = Nation.Russia,
            PendingBattleDefenders = new List<Nation> { Nation.China },
            PendingSwissBankForceNation = Nation.India,
            PendingSwissBankResponders = new List<Guid> { p2Id },
            Players = new List<PlayerDto>
            {
                new()
                {
                    Id = p1Id, UserId = "u1", UserName = "rl-7_Player1", IsHost = true, Cash = 9, IsBot = false,
                    Bonds = new List<BondDto> { new() { Id = b1Id, Nation = Nation.China, Cost = 4, Interest = 2, HolderName = "rl-7_Player1" } }
                },
                new() { Id = p2Id, UserId = "bot-1", UserName = "Bot Alpha (RL-6)", IsHost = false, Cash = 5, IsBot = true }
            },
            AvailableBonds = new List<BondDto>
            {
                new() { Id = bAvailId, Nation = Nation.Russia, Cost = 2, Interest = 1 }
            },
            NationStates = new List<NationStateDto>
            {
                new() { Nation = Nation.China, Treasury = 7, Power = 4, RondelPosition = 3, ControllerId = p1Id, HasMovedThisTurn = true }
            },
            Territories = new List<TerritoryStateDto>
            {
                new() { TerritoryId = "Beijing", HasFactory = true, Controller = Nation.China }
            },
            Units = new List<Unit>
            {
                new() { Id = unitId, Nation = Nation.China, UnitType = UnitType.Army, TerritoryId = "Beijing", IsHostile = false, HasMoved = false }
            }
        };

        var game = DtoToGameMapper.Map(dto, "RL-7");

        Assert.Equal(dto.Id, game.Id);
        Assert.Equal(ManeuverPhase.Armies, game.CurrentManeuverPhase);
        Assert.Equal(2, game.Players.Count);
        Assert.Equal(2, game.Bonds.Count);
        var heldBond = game.Bonds.Single(b => b.Id == b1Id);
        Assert.Equal(p1Id, heldBond.HolderId);
        Assert.NotNull(heldBond.Holder);
        var bankBond = game.Bonds.Single(b => b.Id == bAvailId);
        Assert.Null(bankBond.HolderId);
        var china = game.NationStates.Single(ns => ns.Nation == Nation.China);
        Assert.Equal(p1Id, china.ControllerId);
        Assert.NotNull(china.Controller);
        Assert.Equal("RL-6", game.Players.Single(p => p.Id == p2Id).BotType);
        Assert.Equal("RL-7", game.Players.Single(p => p.Id == p1Id).BotType);
        Assert.Single(game.PendingBattleDefenders, Nation.China);
        Assert.Single(game.PendingSwissBankResponders, p2Id);
    }

    [Fact]
    public void ServerMonitor_ParseSample_ParsesDockerStatsLoadAndMemory()
    {
        const string sampleOutput = """
            imperial2030-pg-app-1|42.50%|285.4MiB / 1.79GiB
            imperial2030-pg-postgres-1|11.20%|1.05GiB / 1.79GiB
            imperial2030-pg-nginx-1|1.40%|18.5MiB / 1.79GiB
            ---LOAD---
            0.84 0.62 0.45 2/210 12345
            ---MEM---
            1832 612
            """;

        var parsed = ServerMonitor.ParseSample(sampleOutput);

        Assert.Equal(42.5, parsed.AppCpuPct);
        Assert.Equal(285.4, parsed.AppMemMiB);
        Assert.Equal(11.2, parsed.PgCpuPct);
        Assert.Equal(1075.2, parsed.PgMemMiB);
        Assert.Equal(1.4, parsed.NginxCpuPct);
        Assert.Equal(18.5, parsed.NginxMemMiB);
        Assert.Equal(0.84, parsed.HostLoad1m);
        Assert.Equal(612, parsed.HostMemUsedMiB);
        Assert.Equal(1832, parsed.HostMemTotalMiB);
    }

    [Fact]
    public void ReportGenerator_WritesValidHtmlAndJsonMilestone()
    {
        var metrics = new MetricsCollector();
        metrics.SetProvisionedAccounts(10);
        metrics.IncrementActiveGames();
        metrics.RecordHttp("/api/games/{id}", "GET", 200, 45.2);
        metrics.RecordHttp("/api/games/{id}/move", "POST", 200, 120.5);
        metrics.RecordServerSample(new ServerMetricSample(DateTime.UtcNow, 30, 250, 8, 90, 1, 15, 0.5, 420, 1832));

        var snapshot = metrics.CreateSnapshot(10);
        string tempDir = Path.Combine(Path.GetTempPath(), $"imperial2030_lt_test_{Guid.NewGuid():N}");
        try
        {
            var (htmlPath, jsonPath) = ReportGenerator.WriteMilestoneReport(snapshot, tempDir);
            Assert.True(File.Exists(htmlPath));
            Assert.True(File.Exists(jsonPath));
            Assert.True(File.Exists(Path.Combine(tempDir, "report_latest.html")));

            string html = File.ReadAllText(htmlPath);
            Assert.Contains("Milestone 10 Games", html);
            Assert.Contains("<svg", html);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RlTurnDriver_PlaysFullGameToCompletionOverRestApi()
    {
        var botService = _factory.Services.GetRequiredService<BotService>();
        bool previousSkipDelays = botService.SkipDelays;
        botService.SkipDelays = true;

        try
        {
            using var httpClient = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false
            });
            var metrics = new MetricsCollector();
            using var api = new ApiClient(httpClient, metrics);

            string userName = $"rl-7_Test_{Guid.NewGuid():N}"[..20];
            string email = $"{userName}@test.local";
            var reg = await api.RegisterAsync(userName, email, LoadTestConfig.DefaultPassword, CancellationToken.None);
            Assert.True(reg.Ok, $"Register failed: {reg.StatusCode} {reg.Error}");

            var login = await api.LoginAsync(userName, LoadTestConfig.DefaultPassword, CancellationToken.None);
            Assert.True(login.Ok && !string.IsNullOrEmpty(login.Data?.Token), $"Login failed: {login.StatusCode} {login.Error}");
            var session = AccountProvisioner.ParseJwtSession(userName, login.Data!.Token!);
            Assert.False(string.IsNullOrWhiteSpace(session.UserId));

            var create = await api.CreateGameAsync("LT-RL7-E2E", maxPlayers: 4, session.Token, CancellationToken.None);
            Assert.True(create.Ok && create.Data != null, $"Create failed: {create.StatusCode} {create.Error}");
            var gameId = create.Data!.Id;

            for (int i = 0; i < 3; i++)
            {
                var addBot = await api.AddBotAsync(gameId, "Default", session.Token, CancellationToken.None);
                Assert.True(addBot.Ok, $"AddBot failed: {addBot.StatusCode} {addBot.Error}");
            }

            var start = await api.StartGameAsync(gameId, session.Token, CancellationToken.None);
            Assert.True(start.Ok, $"Start failed: {start.StatusCode} {start.Error}");

            // Use RL-7 if present locally (copied from Server/), otherwise RL-6/Default in CI.
            string modelName = File.Exists(Path.Combine(AppContext.BaseDirectory, "RL-7.onnx")) ? "RL-7" : "RL-6";
            var driver = new RlTurnDriver(api, modelName);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            GameDetailDto? finalDto = null;
            int driverActions = 0;
            int consecutiveErrors = 0;

            while (!cts.IsCancellationRequested)
            {
                var detail = await api.GetGameAsync(gameId, session.Token, cts.Token);
                Assert.True(detail.Ok && detail.Data != null, $"GetGame failed: {detail.StatusCode} {detail.Error}");
                var dto = detail.Data!;

                if (dto.Status == GameStatus.Finished)
                {
                    finalDto = dto;
                    break;
                }

                var step = await driver.TryActAsync(gameId, dto, session.UserId, session.Token, cts.Token);
                if (step.Outcome == TurnStepOutcome.Acted)
                {
                    driverActions++;
                    consecutiveErrors = 0;
                }
                else if (step.Outcome == TurnStepOutcome.Error)
                {
                    consecutiveErrors++;
                    Assert.True(consecutiveErrors < 5, $"Repeated driver errors: {step.Detail}");
                    await Task.Delay(50, cts.Token);
                }
                else
                {
                    // Let background BotService complete bot turns.
                    await Task.Delay(25, cts.Token);
                }
            }

            Assert.NotNull(finalDto);
            Assert.Equal(GameStatus.Finished, finalDto!.Status);
            Assert.True(DtoToGameMapper.DeriveTurnCount(finalDto) > 0, "Expected game to advance turns before finishing.");
            Assert.True(driverActions > 0, "Expected RlTurnDriver to play at least one action.");
        }
        finally
        {
            botService.SkipDelays = previousSkipDelays;
        }
    }
}
