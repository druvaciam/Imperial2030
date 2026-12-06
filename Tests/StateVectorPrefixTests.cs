using System.Collections.Concurrent;
using System.Reflection;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Server.Services.Bots.Strategies;
using Imperial2030.Tests.Fixtures;
using Xunit;

namespace Imperial2030.Tests;

/// <summary>
/// Every model trained so far learned on the 3172-float encoding frozen in
/// <see cref="LegacyStateEncoderV1"/>. Whatever the live encoder becomes - refactored for speed, or with
/// new inputs appended for a new generation - an older model is fed its prefix, so that prefix has to be
/// the frozen encoding exactly (.agents/AGENTS.md rule #17). Positions come from real training episodes
/// played with random legal actions, from the trainee's seat and from every other seat.
/// </summary>
public sealed class StateVectorPrefixTests
{
    private const int Episodes = 4;
    private const int StepsPerEpisode = 150;

    [Fact]
    public async Task TheLiveEncodingStartsWithTheFrozenEncodingInPlayedPositions()
    {
        var server = NewServer();
        var sessions = (ConcurrentDictionary<string, TcpTrainingServer.TrainingSession>)typeof(TcpTrainingServer)
            .GetField("_sessions", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var reset = typeof(TcpTrainingServer).GetMethod("HandleResetAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var step = typeof(TcpTrainingServer).GetMethod("HandleStepAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var trainingObservation = typeof(TcpTrainingServer).GetMethod("GetStateVector", BindingFlags.NonPublic | BindingFlags.Static)!;
        var decisionContext = typeof(TcpTrainingServer).GetMethod("DecisionContext", BindingFlags.NonPublic | BindingFlags.Static)!;
        RLDecisionContext DecisionContext(TcpTrainingServer.TrainingSession session) => (RLDecisionContext)decisionContext.Invoke(null, [session.Game, session])!;
        var live = new RLBotStrategy("StateVectorPrefix-NoModel");
        var random = new Random(20261121);
        int positions = 0;

        for (int episode = 0; episode < Episodes; episode++)
        {
            var request = new TcpTrainingServer.TcpRequest { Command = "reset", BotType = "RL-Prefix", Opponents = ["Random", "Default"] };
            var start = await (Task<TcpTrainingServer.ResetResponse>)reset.Invoke(server, [request])!;
            var mask = start.ActionMask;
            try
            {
                for (int s = 0; s < StepsPerEpisode; s++)
                {
                    var session = sessions[start.SessionId];
                    foreach (var seat in session.Game.Players)
                    {
                        // The trainee's seat is compared on exactly what training sends Python; every other
                        // seat on the live strategy's encoding of a question with no unit selected.
                        bool trainee = seat.Id == session.RLPlayerId;
                        // The selection the question shows: the unit being moved, during a maneuver only.
                        string? selected = trainee ? DecisionContext(session).SelectedTerritory : null;
                        float[] current = trainee
                            ? (float[])trainingObservation.Invoke(null, [session.Game, session])!
                            : live.GetStateVector(session.Game, seat, new RLDecisionContext(SelectedTerritory: null));
                        Assert.Equal(RLBotStrategy.StateSize, current.Length);
                        AssertPrefix(LegacyStateEncoderV1.Encode(session.Game, seat, selected), current, session.Game, seat);
                        positions++;
                    }

                    var legal = mask.Select((ok, a) => (ok, a)).Where(x => x.ok).Select(x => x.a).ToList();
                    Assert.NotEmpty(legal);
                    var next = new TcpTrainingServer.TcpRequest { Command = "step", SessionId = start.SessionId, Action = legal[random.Next(legal.Count)] };
                    var response = await (Task<TcpTrainingServer.StepResponse?>)step.Invoke(server, [next])!;
                    Assert.NotNull(response);
                    if (response!.Done) break;
                    mask = response.ActionMask;
                }
            }
            finally
            {
                RLBotStrategy.TrainingActionOverride.Value = null;
                sessions.TryRemove(start.SessionId, out _);
            }
        }

        Assert.True(positions > 500, $"only {positions} positions compared");
    }

    private static void AssertPrefix(float[] frozen, float[] current, Game game, Player seat)
    {
        Assert.Equal(LegacyStateEncoderV1.Size, frozen.Length);
        Assert.True(current.Length >= frozen.Length, $"live encoding is {current.Length} floats, shorter than the frozen {frozen.Length}");
        for (int i = 0; i < frozen.Length; i++)
        {
            if (frozen[i] != current[i])
            {
                Assert.Fail($"float {i} differs (frozen {frozen[i]}, live {current[i]}) for {seat.BotName} at turn {game.TurnCount}, " +
                            $"{game.CurrentTurnNation}, investor turn {game.IsInvestorTurn}, phase {game.CurrentManeuverPhase}");
            }
        }
    }

    private static TcpTrainingServer NewServer() => TrainingResetTests.NewServer();
}
