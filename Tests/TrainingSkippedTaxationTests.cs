using System;
using System.Collections.Generic;
using Imperial2030.Server.Models;
using Imperial2030.Server.Services;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Xunit;

namespace Imperial2030.Tests;

/// <summary>
/// A rondel move that walks the marker past Taxation gives up the taxation it could have stopped on -
/// and the space it passed is nearer than the one it paid to reach, so it was affordable by definition
/// (Imperial-2030-Rules.pdf p.6: the first three spaces are free and each further space costs more).
/// The reward function penalises wasted visits to Factory, Production, Import and Maneuver but had
/// nothing for this, which is the shape of the losses measured for RL-5: 25 of 62 chances at a 5+ power
/// taxation went elsewhere, ~30 power a game.
/// </summary>
public class TrainingSkippedTaxationTests
{
    private const int Taxation = RondelData.TaxationSlot;      // 0
    private const int Factory = RondelData.FactorySlot;        // 1
    private const int Production1 = RondelData.ProductionSlot1;// 2
    private const int Maneuver1 = RondelData.ManeuverSlot1;    // 3
    private const int Investor = RondelData.InvestorSlot;      // 4
    private const int Import = RondelData.ImportSlot;          // 5
    private const int Maneuver2 = RondelData.ManeuverSlot2;    // 7

    [Fact]
    public void WalkingPastAValuableTaxationIsPenalised()
    {
        // Import -> Maneuver 1 is five spaces and passes Taxation on the way.
        Assert.True(TcpTrainingServer.SkippedValuableTaxation(Import, Maneuver1, expectedTaxPowerGain: 5));
        Assert.True(TcpTrainingServer.SkippedValuableTaxation(Maneuver2, Factory, expectedTaxPowerGain: 9));
    }

    [Fact]
    public void StoppingOnTaxationIsNotSkippingIt()
    {
        Assert.False(TcpTrainingServer.SkippedValuableTaxation(Import, Taxation, expectedTaxPowerGain: 8));
    }

    [Fact]
    public void AMoveThatNeverReachesTaxationIsNotSkippingIt()
    {
        // Production 1 -> Investor stops two spaces short of Taxation.
        Assert.False(TcpTrainingServer.SkippedValuableTaxation(Production1, Investor, expectedTaxPowerGain: 8));
        // Leaving Taxation is not passing it: the marker has to go all the way round to reach it again.
        Assert.False(TcpTrainingServer.SkippedValuableTaxation(Taxation, Maneuver1, expectedTaxPowerGain: 8));
    }

    /// <summary>
    /// Production sits on two spaces (2 and 6) and Maneuver on two (3 and 7), so one of each pair is
    /// always nearer. Paying to reach the farther one buys the same action for more money. Seen live:
    /// China paid 3M for Taxation -> Production 2 with Production 1 two spaces away and free.
    /// </summary>
    [Fact]
    public void PayingToReachTheFartherOfTwoIdenticalSpacesIsPenalised()
    {
        Assert.True(TcpTrainingServer.PaidForTheFartherTwinSlot(Taxation, RondelData.ProductionSlot2, power: 4));
        Assert.True(TcpTrainingServer.PaidForTheFartherTwinSlot(Factory, Maneuver2, power: 0));
    }

    [Fact]
    public void ReachingTheNearerOfTheTwoIsFine()
    {
        Assert.False(TcpTrainingServer.PaidForTheFartherTwinSlot(Taxation, Production1, power: 4));
        Assert.False(TcpTrainingServer.PaidForTheFartherTwinSlot(Factory, Maneuver1, power: 0));
    }

    [Fact]
    public void TheFartherOneIsFineWhenItCostsNoMoreOrTheNearerIsWhereTheMarkerStands()
    {
        // Both within the three free spaces (p.6): the farther one is no more expensive.
        Assert.False(TcpTrainingServer.PaidForTheFartherTwinSlot(Maneuver1, RondelData.ProductionSlot2, power: 0));
        // Standing on Production 1: it is not an alternative, staying is not a move.
        Assert.False(TcpTrainingServer.PaidForTheFartherTwinSlot(Production1, RondelData.ProductionSlot2, power: 9));
        // Not one of the paired spaces at all.
        Assert.False(TcpTrainingServer.PaidForTheFartherTwinSlot(Maneuver2, Import, power: 9));
    }

    [Fact]
    public void TaxationWorthLittleIsNotWorthStoppingFor()
    {
        Assert.False(TcpTrainingServer.SkippedValuableTaxation(Import, Maneuver1, expectedTaxPowerGain: 4));
        Assert.False(TcpTrainingServer.SkippedValuableTaxation(Import, Maneuver1, expectedTaxPowerGain: 0));
        Assert.Equal(5, TcpTrainingServer.SkippedTaxationPowerThreshold);
    }

    [Fact]
    public void SkippedTaxationPenaltyScalesWithPowerGainAndPersonalBonus()
    {
        float atThreshold = TcpTrainingServer.ComputeSkippedTaxationPenalty(expectedTaxPowerGain: 5, expectedTaxBonus: 0);
        float brazilCase = TcpTrainingServer.ComputeSkippedTaxationPenalty(expectedTaxPowerGain: 9, expectedTaxBonus: 5);
        float maxCase = TcpTrainingServer.ComputeSkippedTaxationPenalty(expectedTaxPowerGain: 10, expectedTaxBonus: 5);

        Assert.Equal(TcpTrainingServer.SkippedTaxationPenalty, atThreshold);
        Assert.True(brazilCase > atThreshold * 2f,
            $"Expected skipping +9 power / +5M bonus ({brazilCase}) to be penalized far more than the +5/0M baseline ({atThreshold}).");
        Assert.True(maxCase > brazilCase);
    }

    [Fact]
    public void TaxationRewardScalesWithPowerGainAndBonusEvenWhenNetTreasuryIsNegative()
    {
        float wasted = TcpTrainingServer.ComputeTaxationReward(
            actualPowerGain: 0, expectedTaxBonus: 0, expectedTaxTreasuryGain: -2, powerBenefitsController: true);
        float modest = TcpTrainingServer.ComputeTaxationReward(
            actualPowerGain: 6, expectedTaxBonus: 1, expectedTaxTreasuryGain: 1, powerBenefitsController: true);
        float brazilCase = TcpTrainingServer.ComputeTaxationReward(
            actualPowerGain: 9, expectedTaxBonus: 5, expectedTaxTreasuryGain: -3, powerBenefitsController: true);
        float opponentDominatesBonds = TcpTrainingServer.ComputeTaxationReward(
            actualPowerGain: 9, expectedTaxBonus: 5, expectedTaxTreasuryGain: -3, powerBenefitsController: false);

        Assert.Equal(-5.0f, wasted);
        Assert.True(brazilCase > modest,
            $"Expected +9 power / +5M bonus / -3M treasury ({brazilCase}) to outscore +6 power / +1M bonus / +1M treasury ({modest}).");
        Assert.True(opponentDominatesBonds < brazilCase,
            "Power gain bonus should not be credited when an opponent holds strictly more interest in the nation.");
    }

    [Fact]
    public void PowerBenefitsControllerReflectsBondInterestLeadership()
    {
        var rlId = Guid.NewGuid();
        var oppId = Guid.NewGuid();
        var game = new Game
        {
            Players = new List<Player>
            {
                new() { Id = rlId },
                new() { Id = oppId }
            },
            Bonds = new List<Bond>
            {
                new() { Nation = Nation.Brazil, HolderId = rlId, Cost = 9, Interest = 4 },
                new() { Nation = Nation.Brazil, HolderId = oppId, Cost = 6, Interest = 3 }
            }
        };

        Assert.True(TcpTrainingServer.PowerBenefitsController(game, Nation.Brazil, rlId));

        // If the opponent also picks up the 4M (+2) bond, they hold +5 interest vs RL's +4.
        game.Bonds.Add(new Bond { Nation = Nation.Brazil, HolderId = oppId, Cost = 4, Interest = 2 });
        Assert.False(TcpTrainingServer.PowerBenefitsController(game, Nation.Brazil, rlId));
    }

    [Fact]
    public void PaidRondelMovePenaltyTargetsUnrecoveredCashSpendWithoutDoubleCounting()
    {
        // Free move, winning game-end Taxation, self-funding Tax/Investor, or already-penalized moves get 0.
        Assert.Equal(0f, TcpTrainingServer.ComputePaidRondelMovePenalty(moveCost: 0, directCashReturn: 0, isWinningGameEndingTaxation: false, alreadyPenalized: false));
        Assert.Equal(0f, TcpTrainingServer.ComputePaidRondelMovePenalty(moveCost: 6, directCashReturn: 0, isWinningGameEndingTaxation: true, alreadyPenalized: false));
        Assert.Equal(0f, TcpTrainingServer.ComputePaidRondelMovePenalty(moveCost: 2, directCashReturn: 5, isWinningGameEndingTaxation: false, alreadyPenalized: false));
        Assert.Equal(0f, TcpTrainingServer.ComputePaidRondelMovePenalty(moveCost: 6, directCashReturn: 0, isWinningGameEndingTaxation: false, alreadyPenalized: true));

        // Unrecovered personal cash spent on non-wasted rondel jumps scales with net spend and caps cleanly.
        float paid1M = TcpTrainingServer.ComputePaidRondelMovePenalty(moveCost: 1, directCashReturn: 0, isWinningGameEndingTaxation: false, alreadyPenalized: false);
        float paid3M = TcpTrainingServer.ComputePaidRondelMovePenalty(moveCost: 3, directCashReturn: 0, isWinningGameEndingTaxation: false, alreadyPenalized: false);
        float paid6M = TcpTrainingServer.ComputePaidRondelMovePenalty(moveCost: 6, directCashReturn: 0, isWinningGameEndingTaxation: false, alreadyPenalized: false);
        float partialOffset = TcpTrainingServer.ComputePaidRondelMovePenalty(moveCost: 6, directCashReturn: 2, isWinningGameEndingTaxation: false, alreadyPenalized: false);
        float capped = TcpTrainingServer.ComputePaidRondelMovePenalty(moveCost: 15, directCashReturn: 0, isWinningGameEndingTaxation: false, alreadyPenalized: false);

        Assert.Equal(TcpTrainingServer.PaidRondelMovePenaltyPerNetMillion, paid1M);
        Assert.Equal(3 * TcpTrainingServer.PaidRondelMovePenaltyPerNetMillion, paid3M);
        Assert.Equal(6 * TcpTrainingServer.PaidRondelMovePenaltyPerNetMillion, paid6M);
        Assert.Equal(4 * TcpTrainingServer.PaidRondelMovePenaltyPerNetMillion, partialOffset);
        Assert.Equal(TcpTrainingServer.MaxPaidRondelMovePenalty, capped);
    }
}
