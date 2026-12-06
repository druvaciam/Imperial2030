using System.Collections.Concurrent;
using System.Reflection;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Server.Services.Bots;
using Imperial2030.Server.Services.Bots.Strategies;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Imperial2030.Tests;

/// <summary>
/// A training step's reward has to judge the agent's own move, from the position it moved in - not the
/// board after its action has already been carried out, and not the board after every opponent has
/// taken a turn too.
/// </summary>
public sealed class TrainingRewardTimingTests
{
    /// <summary>Keeps every line the training server logs, so a test can ask which penalty fired.</summary>
    private sealed class CapturingLogger : ILogger<TcpTrainingServer>
    {
        public readonly List<string> Lines = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }

    /// <summary>Moves its armies out of Brazil and does nothing else: an opponent whose turn is predictable.</summary>
    private sealed class LeavesBrazilStrategy : DefaultBotStrategy
    {
        public const string BotType = "LeavesBrazil";
        public override string Name => BotType;

        public override double ScoreRondelSlot(int slot, Game game, NationState ns, Player controller, int factories, int units)
            => slot == RondelData.ManeuverSlot1 ? 1000 : -1000;

        public override double ScoreManeuverDestination(Game game, Unit unit, string destinationId, Player controller)
        {
            var home = TerritoryData.AllTerritories.FirstOrDefault(t => t.Id == destinationId)?.Nation;
            return home == Nation.Brazil ? -1000 : 1000;
        }

        public override bool DetermineHostility(bool hasEnemy, bool isForeignHome) => false;
    }

    private static Game NewGame(Guid rlPlayerId)
    {
        var game = new Game
        {
            Id = Guid.NewGuid(),
            Name = "RL_Training_RewardTiming",
            Status = GameStatus.InProgress,
            CurrentTurnNation = Nation.Brazil,
            TurnCount = 5,
            Players = new List<Player>
            {
                new() { Id = rlPlayerId, IsBot = true, BotType = "RL-4", BotName = "Trainee", Cash = 10 },
                // Needed for the relative score the reward is built on.
                new() { Id = Guid.NewGuid(), IsBot = false, UserId = "score-opponent", Cash = 0 }
            },
            NationStates = Enum.GetValues<Nation>().Select(n => new NationState
            {
                Nation = n,
                ControllerId = rlPlayerId,
                RondelPosition = RondelData.TaxationSlot
            }).ToList(),
            TerritoryStates = new List<TerritoryState>(),
            Units = new List<Unit>(),
            Bonds = new List<Bond>(),
            Actions = new List<GameAction>()
        };
        return game;
    }

    private static Unit Army(Nation nation, string territoryId, bool hostile = false)
        => new() { Id = Guid.NewGuid(), Nation = nation, UnitType = UnitType.Army, TerritoryId = territoryId, IsHostile = hostile };

    private static (TcpTrainingServer Server, CapturingLogger Log) NewServer(params IBotStrategy[] extra)
    {
        var hub = new Mock<IHubContext<Imperial2030.Server.Hubs.GameHub>>();
        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns(new Mock<IClientProxy>().Object);
        hub.Setup(h => h.Clients).Returns(clients.Object);

        var strategies = new List<IBotStrategy> { new DefaultBotStrategy() };
        strategies.AddRange(extra);
        var botService = new BotService(new Mock<IServiceScopeFactory>().Object, hub.Object, strategies,
            new Mock<ILogger<BotService>>().Object) { SkipDelays = true };

        var log = new CapturingLogger();
        return (new TcpTrainingServer(botService, log), log);
    }

    private static async Task<TcpTrainingServer.StepResponse?> Step(TcpTrainingServer server, Game game, Guid rlPlayerId, params int[] actions)
    {
        var sessions = (ConcurrentDictionary<string, TcpTrainingServer.TrainingSession>)typeof(TcpTrainingServer)
            .GetField("_sessions", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var sessionId = Guid.NewGuid().ToString();
        sessions[sessionId] = new TcpTrainingServer.TrainingSession { Game = game, RLPlayerId = rlPlayerId };
        var method = typeof(TcpTrainingServer).GetMethod("HandleStepAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        try
        {
            TcpTrainingServer.StepResponse? last = null;
            foreach (int action in actions)
            {
                var request = new TcpTrainingServer.TcpRequest { Command = "step", SessionId = sessionId, Action = action };
                last = await (Task<TcpTrainingServer.StepResponse?>)method.Invoke(server, [request])!;
            }
            return last;
        }
        finally
        {
            RLBotStrategy.TrainingActionOverride.Value = null;
            sessions.TryRemove(sessionId, out _);
        }
    }

    /// <summary>
    /// A Production that builds the nation's last army is a Production that worked. The check used to
    /// count units after the units were built - 8 of 8 - and punish the move as "wasted".
    /// </summary>
    [Fact]
    public async Task AProductionThatFillsTheLastSlotIsNotPunishedAsWasted()
    {
        var rlPlayerId = Guid.NewGuid();
        var game = NewGame(rlPlayerId);
        game.TerritoryStates.Add(new TerritoryState { TerritoryId = "Brasilia", HasFactory = true });
        for (int i = 0; i < NationData.GetMaxArmies(Nation.Brazil) - 1; i++) game.Units.Add(Army(Nation.Brazil, "Peru"));
        var (server, log) = NewServer();

        await Step(server, game, rlPlayerId, 1); // Taxation -> Production (one space ahead of Factory)

        Assert.Equal(NationData.GetMaxArmies(Nation.Brazil), game.Units.Count(u => u.Nation == Nation.Brazil));
        Assert.DoesNotContain(log.Lines, line => line.Contains("Wasted Production"));
    }

    /// <summary>The same check still catches a Production that could not build anything.</summary>
    [Fact]
    public async Task AProductionAtTheCapIsStillPunishedAsWasted()
    {
        var rlPlayerId = Guid.NewGuid();
        var game = NewGame(rlPlayerId);
        game.TerritoryStates.Add(new TerritoryState { TerritoryId = "Brasilia", HasFactory = true });
        for (int i = 0; i < NationData.GetMaxArmies(Nation.Brazil); i++) game.Units.Add(Army(Nation.Brazil, "Peru"));
        var (server, log) = NewServer();

        await Step(server, game, rlPlayerId, 1);

        Assert.Contains(log.Lines, line => line.Contains("Wasted Production"));
    }

    /// <summary>
    /// An opponent walking its army out of the agent's home on its own turn is not something the agent
    /// did. It used to be paid as home relief (+15), because the count was taken after every opponent
    /// had moved.
    /// </summary>
    [Fact]
    public async Task AnOpponentLeavingTheAgentsHomeOnItsOwnTurnIsNotRewardedAsHomeRelief()
    {
        var rlPlayerId = Guid.NewGuid();
        var game = NewGame(rlPlayerId);
        var opponent = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = LeavesBrazilStrategy.BotType, BotName = "Leaver", Cash = 0 };
        game.Players.Add(opponent);
        game.NationStates.Single(ns => ns.Nation == Nation.USA).ControllerId = opponent.Id;
        game.TerritoryStates.Add(new TerritoryState { TerritoryId = "Brasilia", HasFactory = true });
        var intruder = Army(Nation.USA, "Manaus", hostile: true);
        game.Units.Add(intruder);
        var (server, _) = NewServer(new LeavesBrazilStrategy());

        var response = await Step(server, game, rlPlayerId, 1); // Brazil produces; then the USA takes its turn

        Assert.NotEqual("Manaus", intruder.TerritoryId); // the opponent really did leave, during its own turn
        Assert.True(response!.Reward < TcpTrainingServer.HomeReliefReward,
            $"reward {response.Reward} includes home relief the agent did nothing for");
    }

    /// <summary>
    /// A unit kept in a foreign home province may stand up there or stay lying down (p.10: the government
    /// "has to decide whether the army is hostile or friendly"). The agent is asked, and its answer is
    /// carried out - the same posture-and-stay a live game makes (BotService.BotStayAndDecideHostility).
    /// </summary>
    [Theory]
    [InlineData(RLBotStrategy.HostileAction, true)]
    [InlineData(RLBotStrategy.FriendlyAction, false)]
    public async Task StayingInAForeignHomeProvinceAsksWhetherToStandUp(int answer, bool standsUp)
    {
        var (server, _) = NewServer();

        var (asking, waiting, rlPlayerId) = ArmyInNewYork();
        var asked = await Step(server, asking, rlPlayerId, 0, 126); // Production -> Maneuver, then keep the army where it is
        Assert.NotNull(asked);
        Assert.Equal([RLBotStrategy.HostileAction, RLBotStrategy.FriendlyAction],
                     asked!.ActionMask.Select((ok, a) => (ok, a)).Where(x => x.ok).Select(x => x.a));
        Assert.False(waiting.IsHostile); // nothing happens before the answer

        var (answering, army, answeringPlayerId) = ArmyInNewYork();
        await Step(server, answering, answeringPlayerId, 0, 126, answer);
        Assert.Equal(standsUp, army.IsHostile);
    }

    /// <summary>The agent governs Brazil from Production, with a lying Brazilian army in New York, which another player's USA owns.</summary>
    private static (Game Game, Unit Army, Guid RlPlayerId) ArmyInNewYork()
    {
        var rlPlayerId = Guid.NewGuid();
        var game = NewGame(rlPlayerId);
        game.NationStates.Single(ns => ns.Nation == Nation.Brazil).RondelPosition = RondelData.ProductionSlot1;
        var army = Army(Nation.Brazil, "NewYork", hostile: false);
        game.Units.Add(army);
        var other = new Player { Id = Guid.NewGuid(), IsBot = true, BotType = "Default", BotName = "Other", Cash = 0 };
        game.Players.Add(other);
        game.NationStates.Single(ns => ns.Nation == Nation.USA).ControllerId = other.Id;
        return (game, army, rlPlayerId);
    }

    /// <summary>
    /// A nation's first rondel move is still a move: a first move onto Maneuver with nothing to move is
    /// as wasted as any later one. It used to escape every wasted-space penalty because the check needed
    /// a previous position.
    /// </summary>
    [Fact]
    public async Task AWastedFirstRondelMoveIsPunishedLikeAnyOther()
    {
        var rlPlayerId = Guid.NewGuid();
        var game = NewGame(rlPlayerId);
        game.NationStates.Single(ns => ns.Nation == Nation.Brazil).RondelPosition = null;
        var (server, log) = NewServer();

        await Step(server, game, rlPlayerId, 2); // first placement: action 2 lands on Maneuver (space 3)

        Assert.Equal(RondelData.ManeuverSlot1, game.NationStates.Single(ns => ns.Nation == Nation.Brazil).RondelPosition);
        Assert.Contains(log.Lines, line => line.Contains("Wasted Maneuver"));
    }
}
