using Imperial2030.Server.Engine;
using Imperial2030.Server.Models;
using Imperial2030.Server.Helpers;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;

namespace Imperial2030.Server.Services.Bots.Strategies;

public class DefaultBotStrategy : BotStrategyBase
{
    private const int TaxPowerGainScoreWeight = 14;
    private const int TaxTreasuryGainScoreWeight = 3;
    private const int TaxBonusScoreWeight = 10;
    private const int TaxMultiplierCrossingInterestWeight = 6;
    private const int MaximumStandardTaxationScore = 170;
    private const int ExceptionalTaxationScore = 200;
    private const int EarlyFactoryTreasuryScore = 80;
    private const int EarlyFactoryShortfallScore = 60;
    private const int MidFactoryTreasuryScore = 65;
    private const int MidFactoryShortfallScore = 45;
    private const int LateFactoryTreasuryScore = 25;
    private const int EarlyFactoryPowerCeiling = 14;
    private const int EarlyFactoryCountCeiling = 3;
    private const int BaseManeuverScore = 30;
    private const int UnexpandedUnitManeuverBonus = 7;
    private const int MaxUnexpandedUnitBonusCount = 3;
    private const int OccupiedHomeCounterattackManeuverBonus = 30;
    private const int LeaderTargetManeuverBonus = 12;
    private const int MaximumManeuverRondelScore = 65;
    private const int InvestorNetCashScoreWeight = 7;
    private const int InvestorRivalLeaderPenaltyWeight = 2;
    private const int InvestorCardHolderBonus = 25;
    private const int InvestorCardNeutralScore = 15;
    private const int MaximumInvestorRondelScore = 115;
    private const int SurplusPassiveImportCap = 35;
    private const int PeacetimeSurplusProductionWeight = 5;
    private const int ProductionLandDangerBonus = 20;
    private const int ProductionNavalDangerBonus = 12;
    private const int OccupiedHomeImportBonus = 50;
    private const int LimitedProductionImportBonus = 20;
    private const int ImportDefenseDeficitBonus = 10;
    private const int MissingFactoryCapacityImportBonus = 20;
    private const int DirectThreatImportWeight = 500;
    private const int ReachOccupiedHomeImportWeight = 250;
    private const int ThreatenedUnitTypeImportWeight = 30;
    private const int BaseImportWeight = 10;
    private const int LowerUnitCountImportWeight = 10;
    // Above open-neutral capture (+110..119) so a single threatened defender holds its home city
    // against routine expansion, but below enemy-factory strikes (+160..169) so active counterattacks
    // still break passive turtling.
    private const int NeededHomeDefenderScoreBonus = 120;
    private const int MaximumEmergencyRondelScore = 150;
    private const int MaximumUnitsAboveFactoryCount = 3;
    private const double RondelSelectionTemperature = 10.0;
    // Calibrated to DefaultBotStrategy's 0..200 score scale (other heuristics use 0..30 with a penalty
    // of 2/M). At 25/M, paying 6M for any non-exceptional slot (including max 150 emergency Import or
    // Production) drops to <= 0, while 2M hops to high-yield Taxation/Factory remain viable; winning
    // game-ending Taxation still ignores cost in BotService.
    private const double RondelMoveCostScorePenalty = 25.0;

    // Leader-targeting & bond-valuation thresholds
    private const int LeaderVpWindow = 10;
    private const int LowOwnInterestThreshold = 1;
    private const int HighOwnInterestThreshold = 3;
    private const int HostilitySpareOwnInterestThreshold = 4;
    private const int EndgamePowerThreshold = 18;
    private const int HighPowerThreatThreshold = 18;
    private const int MidPowerThreatThreshold = 12;
    private const int MinorPowerThreatThreshold = 6;
    private const int DestroyFactoryMinPower = 10;
    private const int SwissBankStallMinPower = 14;
    private const int SwissBankLeaderForceStallPower = 16;
    private const int RivalFlagDangerWeight = 12;
    private const int OwnInvestedFlagPenalty = 35;
    private const int PeacefulContestedNeutralPenalty = 120;
    private const int PeacefulContestedStackPenalty = 80;
    private const int RedundantContestedStackPenalty = 60;
    private const int OwnInvestedFactoryPenalty = 60;
    private const int EndgameFactoryBlockadeBonus = 260;
    private const int HighThreatFactoryBlockadeBonus = 180;
    private const int MinorThreatFactoryBlockadeBonus = 70;
    private const int MaintainLeaderBlockadeBonus = 50;
    private const double EndgameStepFactorBlendWeight = 0.50;
    private const double EndgameContinuousFactorBlendWeight = 0.50;
    private const double EarlyMidBondMinScore = -2.0;
    private const int EndgameStepBlendMinPower = 15;
    private const int MaxProjectedLeaderGainPerLap = 7;
    private const double StalledNationPaceDiscount = 0.45;

    public override string Name => "Default";

    protected override bool ShouldApplyBaseEnemyFactoryBonus => false;

    public override double RondelMoveCostPenalty => RondelMoveCostScorePenalty;

    public override double GetRondelSelectionWeight(double candidateScore, double highestCandidateScore) =>
        Math.Exp((candidateScore - highestCandidateScore) / RondelSelectionTemperature);

    public override double ScoreRondelSlot(int slot, Game game, NationState ns, Player controller, int factories, int units)
    {
        return slot switch
        {
            1 => ScoreFactory(game, ns, controller, factories),              // Factory
            2 or 6 => units >= factories + MaximumUnitsAboveFactoryCount
                ? 0
                : ScoreProduction(game, ns, controller, factories, units),   // Production
            0 => ScoreTaxation(game, ns, controller),                        // Taxation
            3 or 7 => ScoreManeuverSlot(game, ns, controller, units),        // Maneuver
            5 => ScoreImport(game, ns, controller, factories, units),        // Import
            4 => ScoreInvestor(game, ns, controller),                        // Investor
            _ => 0
        };
    }

    public override bool RetreatFromBattle(Game game, PendingBattle battle)
    {
        var defNs = game.NationStates.FirstOrDefault(n => n.Nation == battle.RespondingNation);
        var defController = defNs?.ControllerId is Guid ctrlId
            ? game.Players.FirstOrDefault(p => p.Id == ctrlId)
            : null;
        if (defController == null) return true;

        var destDef = TerritoryData.AllTerritories.FirstOrDefault(t => t.Id == battle.TerritoryId);
        // Always fight to defend our own home provinces.
        if (destDef?.Nation == battle.RespondingNation) return false;

        bool sameController = game.NationStates.Any(n =>
            n.Nation == battle.AggressorNation && n.ControllerId == defController.Id);
        if (sameController) return true;

        int myInterestInAggressor = GetPlayerBondInterest(game, defController.Id, battle.AggressorNation);
        if (myInterestInAggressor >= HostilitySpareOwnInterestThreshold) return true;

        var playerVps = ComputePlayerVps(game);
        int maxOpponentVp = MaxOpponentVp(playerVps, defController.Id);
        double aggressorDanger = ComputeNationDanger(game, battle.AggressorNation, defController.Id, playerVps, maxOpponentVp);

        // Fight dangerous rivals where we hold little/no bond stake to slow their expansion.
        if (myInterestInAggressor <= LowOwnInterestThreshold && aggressorDanger >= 2.5)
        {
            return false;
        }

        // Defend our own neutral flag if we have surplus units or the rival is at least moderately strong.
        var ts = game.TerritoryStates.FirstOrDefault(t => t.TerritoryId == battle.TerritoryId);
        if (ts?.Controller == battle.RespondingNation)
        {
            int ownUnitsHere = game.Units.Count(u => u.Nation == battle.RespondingNation && u.TerritoryId == battle.TerritoryId);
            if (ownUnitsHere >= 2 || aggressorDanger >= 1.5) return false;
        }

        return true;
    }

    public override string? ChooseCityForFactory(Game game, Nation nation, List<Territory> validCities)
    {
        if (validCities.Count == 0) return null;

        int brownFactories = CountUsableFactories(game, nation, CityType.Brown);
        int blueFactories = CountUsableFactories(game, nation, CityType.LightBlue);
        bool preferBrown = brownFactories <= blueFactories;

        return validCities
            .OrderByDescending(city =>
            {
                int score = 0;
                if (preferBrown && city.CityType == CityType.Brown) score += 20;
                if (!preferBrown && city.CityType == CityType.LightBlue) score += 20;
                if (MapConnectivity.Adjacency.TryGetValue(city.Id, out var neighbors))
                {
                    int adjacentEnemies = game.Units.Count(u => u.Nation != nation && neighbors.Contains(u.TerritoryId));
                    score -= adjacentEnemies * 10;
                }
                return score;
            })
            .First()
            .Id;
    }

    public override bool DecideHostility(Game game, Unit unit, string targetId, Player controller, bool hasEnemy, bool isForeignHome)
    {
        if (!hasEnemy && !isForeignHome) return false;

        var destDef = TerritoryData.AllTerritories.FirstOrDefault(t => t.Id == targetId);
        // Always fight to clear invaders from our own home province.
        if (destDef?.Nation == unit.Nation) return true;

        var targetNations = new HashSet<Nation>();
        if (isForeignHome && destDef?.Nation is Nation homeOwner && homeOwner != unit.Nation)
        {
            targetNations.Add(homeOwner);
        }
        foreach (var enemyUnit in game.Units.Where(u => u.TerritoryId == targetId && u.Nation != unit.Nation))
        {
            targetNations.Add(enemyUnit.Nation);
        }

        if (targetNations.Count == 0) return base.DecideHostility(game, unit, targetId, controller, hasEnemy, isForeignHome);

        var friendlyNations = game.NationStates
            .Where(ns => ns.ControllerId == controller.Id)
            .Select(ns => ns.Nation)
            .ToHashSet();
        var opponentVps = ComputePlayerVps(game);
        int maxOpponentVp = MaxOpponentVp(opponentVps, controller.Id);

        // Spare nations where we hold heavy bond interest so we don't sabotage our own score.
        if (targetNations.All(n => friendlyNations.Contains(n) || GetPlayerBondInterest(game, controller.Id, n) >= HostilitySpareOwnInterestThreshold))
        {
            return false;
        }

        // Always go hostile against dangerous rivals where our own bond stake is small.
        foreach (var targetNation in targetNations)
        {
            if (friendlyNations.Contains(targetNation)) continue;
            int myInterest = GetPlayerBondInterest(game, controller.Id, targetNation);
            if (myInterest <= LowOwnInterestThreshold)
            {
                double danger = ComputeNationDanger(game, targetNation, controller.Id, opponentVps, maxOpponentVp);
                if (danger >= 2.0 || isForeignHome) return true;
            }
        }

        return targetNations.Any(n => !friendlyNations.Contains(n) && GetPlayerBondInterest(game, controller.Id, n) <= LowOwnInterestThreshold);
    }

    public override bool ShouldDestroyFactory(Game game, Nation nation, string territoryId, Player controller)
    {
        var destDef = TerritoryData.AllTerritories.FirstOrDefault(t => t.Id == territoryId);
        if (destDef?.Nation is not Nation targetNation || targetNation == nation) return false;

        int myInterest = GetPlayerBondInterest(game, controller.Id, targetNation);
        if (myInterest > LowOwnInterestThreshold) return false;

        var targetNs = game.NationStates.FirstOrDefault(n => n.Nation == targetNation);
        if (targetNs == null) return false;

        var opponentVps = ComputePlayerVps(game);
        int maxOpponentVp = MaxOpponentVp(opponentVps, controller.Id);
        bool controlledByLeader = targetNs.ControllerId is Guid ctrlId
            && ctrlId != controller.Id
            && opponentVps.TryGetValue(ctrlId, out int ctrlVp)
            && ctrlVp >= maxOpponentVp - LeaderVpWindow;

        return targetNs.Power >= DestroyFactoryMinPower || controlledByLeader;
    }

    public override Bond? ChooseBondToBuy(Game game, Player actor, List<Nation> controlledNations, List<Bond> availableBonds)
    {
        if (availableBonds.Count == 0) return null;

        int maxPower = game.NationStates.Count > 0 ? game.NationStates.Max(n => n.Power) : 0;
        var playerVps = ComputePlayerVps(game);
        int maxOpponentVp = MaxOpponentVp(playerVps, actor.Id);

        Bond? bestBond = null;
        double bestScore = double.NegativeInfinity;

        foreach (var bond in availableBonds)
        {
            var (_, score) = EvaluateBestFundingForBond(game, actor, bond, maxPower, playerVps, maxOpponentVp);
            if (score > bestScore)
            {
                bestScore = score;
                bestBond = bond;
            }
        }

        // In endgame (any nation >= 18 Power), keep cash unless a bond has strictly positive expected VP.
        if (maxPower >= EndgamePowerThreshold)
        {
            return bestScore > 0.0 ? bestBond : null;
        }

        return bestScore > EarlyMidBondMinScore ? bestBond : null;
    }

    public override Bond? ChooseTradeIn(Game game, Player actor, Bond bond, List<Bond> candidates)
    {
        int maxPower = game.NationStates.Count > 0 ? game.NationStates.Max(n => n.Power) : 0;
        var playerVps = ComputePlayerVps(game);
        int maxOpponentVp = MaxOpponentVp(playerVps, actor.Id);

        Bond? bestTradeIn = null;
        double bestScore = double.NegativeInfinity;

        if (actor.Cash >= bond.Cost)
        {
            bestScore = ScoreBondPurchase(game, actor, bond, tradeIn: null, maxPower, playerVps, maxOpponentVp);
        }

        foreach (var candidate in candidates)
        {
            int netCost = bond.Cost - candidate.Cost;
            if (netCost > actor.Cash) continue;
            double score = ScoreBondPurchase(game, actor, bond, candidate, maxPower, playerVps, maxOpponentVp);
            if (score > bestScore)
            {
                bestScore = score;
                bestTradeIn = candidate;
            }
        }

        return bestTradeIn;
    }

    public override double ScoreManeuverDestination(Game game, Unit unit, string destinationId, Player controller)
    {
        double score = base.ScoreManeuverDestination(game, unit, destinationId, controller);
        var destination = TerritoryData.AllTerritories.FirstOrDefault(territory => territory.Id == destinationId);
        var friendlyNations = game.NationStates
            .Where(ns => ns.ControllerId == controller.Id)
            .Select(ns => ns.Nation)
            .ToHashSet();

        // 1. Home-province garrison defense (preserved intact).
        if (unit.UnitType == UnitType.Army && destination?.Nation == unit.Nation)
        {
            var homeDefense = HomeDefenseHelper.Assess(game, unit.Nation, controller.Id)
                .First(province => string.Equals(
                    province.Territory.Id,
                    destinationId,
                    StringComparison.OrdinalIgnoreCase));
            bool moverAlreadyDefendsDestination = string.Equals(
                unit.TerritoryId,
                destinationId,
                StringComparison.OrdinalIgnoreCase);
            int defendersAfterMove = homeDefense.FriendlyArmyDefenders + (moverAlreadyDefendsDestination ? 0 : 1);

            int targetGarrison = homeDefense.ThreateningArmyOccupiers > 0
                ? homeDefense.LandThreat
                : Math.Min(homeDefense.LandThreat, MaxPassiveHomeGarrisonPerProvince);

            // Sequential maneuver releases surplus armies first. Keep at most one passive defender per
            // threatened unoccupied home province (matching occupiers if already invaded) so multi-front
            // or overseas threats don't pin an entire army at home while offensive targets sit open.
            if (targetGarrison > 0 && defendersAfterMove <= targetGarrison)
            {
                score += NeededHomeDefenderScoreBonus;
            }
            return score;
        }

        var playerVps = ComputePlayerVps(game);
        int maxOpponentVp = MaxOpponentVp(playerVps, controller.Id);
        var ts = game.TerritoryStates.FirstOrDefault(t => t.TerritoryId == destinationId);

        // 2. Leader-aware enemy factory occupation (replaces base class 50/50 coin flip).
        bool isEnemyFactory = ts != null && ts.HasFactory
            && destination?.Nation is Nation factoryOwner
            && !friendlyNations.Contains(factoryOwner);
        if (isEnemyFactory && destination?.Nation is Nation targetFactoryNation)
        {
            int myInterest = GetPlayerBondInterest(game, controller.Id, targetFactoryNation);
            if (myInterest >= HighOwnInterestThreshold)
            {
                score -= OwnInvestedFactoryPenalty;
            }
            else if (myInterest <= LowOwnInterestThreshold)
            {
                var targetNs = game.NationStates.FirstOrDefault(n => n.Nation == targetFactoryNation);
                int targetPower = targetNs?.Power ?? 0;
                int maxGamePower = game.NationStates.Count > 0 ? game.NationStates.Max(n => n.Power) : 0;
                double danger = ComputeNationDanger(game, targetFactoryNation, controller.Id, playerVps, maxOpponentVp);
                if (targetPower >= HighPowerThreatThreshold)
                {
                    score += EndgameFactoryBlockadeBonus + danger * 10.0;
                }
                else if (targetPower >= MidPowerThreatThreshold || danger >= 3.0)
                {
                    score += HighThreatFactoryBlockadeBonus + danger * 10.0;
                }
                else if (targetPower >= MinorPowerThreatThreshold)
                {
                    score += MinorThreatFactoryBlockadeBonus + danger * 8.0;
                }
                else if (maxGamePower < MidPowerThreatThreshold)
                {
                    // Early game before any nation pulls ahead: striking an undefended rival factory is still strong.
                    score += NeededHomeDefenderScoreBonus + 30;
                }
            }
        }

        // Maintain existing hostile blockade on a dangerous rival's home province.
        if (destinationId == unit.TerritoryId && unit.IsHostile
            && destination?.Nation is Nation occupiedNation
            && !friendlyNations.Contains(occupiedNation))
        {
            int myInterest = GetPlayerBondInterest(game, controller.Id, occupiedNation);
            double danger = ComputeNationDanger(game, occupiedNation, controller.Id, playerVps, maxOpponentVp);
            if (myInterest <= LowOwnInterestThreshold && danger >= 3.0)
            {
                score += MaintainLeaderBlockadeBonus;
            }
        }

        // 3. Leader-aware neutral flag targeting: prioritize taking flags from the strongest rival nation(s),
        // and never pile armies peacefully into a contested neutral where we spare the occupying nation.
        bool isNeutral = destination != null && !destination.Nation.HasValue;
        if (isNeutral)
        {
            if (ts?.Controller is Nation flagOwner && !friendlyNations.Contains(flagOwner))
            {
                int myInterest = GetPlayerBondInterest(game, controller.Id, flagOwner);
                if (myInterest >= HighOwnInterestThreshold)
                {
                    score -= OwnInvestedFlagPenalty;
                }
                else
                {
                    double danger = ComputeNationDanger(game, flagOwner, controller.Id, playerVps, maxOpponentVp);
                    score += danger * RivalFlagDangerWeight;
                }
            }

            var foreignUnitsHere = game.Units
                .Where(u => u.TerritoryId == destinationId && !friendlyNations.Contains(u.Nation))
                .ToList();
            if (foreignUnitsHere.Count > 0)
            {
                bool willFightHere = DecideHostility(game, unit, destinationId, controller, hasEnemy: true, isForeignHome: false);
                int ownUnitsAlreadyHere = game.Units.Count(u =>
                    u.TerritoryId == destinationId
                    && u.Id != unit.Id
                    && friendlyNations.Contains(u.Nation));
                if (!willFightHere)
                {
                    // Per Imperial-2030-Rules.pdf p.10, entering a foreign-occupied neutral peacefully
                    // cannot capture its flag; cancel the base contested-neutral bonus and stop stacking.
                    score -= PeacefulContestedNeutralPenalty;
                    if (ownUnitsAlreadyHere > 0)
                    {
                        score -= PeacefulContestedStackPenalty;
                    }
                }
                else if (ownUnitsAlreadyHere >= foreignUnitsHere.Count + 1)
                {
                    score -= RedundantContestedStackPenalty;
                }
            }
        }

        return score;
    }

    private static double ScoreTaxation(Game game, NationState nationState, Player controller)
    {
        var preview = TaxationHelper.PreviewTaxation(game, nationState);
        int actualPowerGain = Math.Min(
            preview.ExpectedPowerGain,
            Math.Max(0, GameConstants.MaxPowerPoints - nationState.Power));

        // Endgame check: never end the game on purpose if a rival would win; strongly prioritize if we win.
        if (nationState.Power + preview.ExpectedPowerGain >= GameConstants.MaxPowerPoints)
        {
            return TaxationHelper.IsProjectedWinningGameEndingTaxation(game, nationState, controller)
                ? ExceptionalTaxationScore
                : 0;
        }

        // Score what Taxation will actually deliver. Power is the lasting victory-value gain, while
        // treasury and the controller's cash bonus are both immediately spendable resources.
        int oldFactor = RondelData.GetPowerFactor(nationState.Power);
        int newFactor = RondelData.GetPowerFactor(nationState.Power + actualPowerGain);
        int myInterest = GetPlayerBondInterest(game, controller.Id, nationState.Nation);
        int crossingBonus = Math.Max(0, newFactor - oldFactor) * myInterest * TaxMultiplierCrossingInterestWeight;

        double score = actualPowerGain * TaxPowerGainScoreWeight
            + preview.ExpectedTreasuryGain * TaxTreasuryGainScoreWeight
            + preview.ExpectedBonus * TaxBonusScoreWeight
            + crossingBonus;

        // A taxation result at this ceiling is strategically dominant even when the homeland needs
        // units. Softmax still leaves every positive candidate possible, but makes this choice overwhelming.
        return actualPowerGain >= 10
            && preview.ExpectedTreasuryGain >= 7
            && preview.ExpectedBonus >= 5
                ? ExceptionalTaxationScore
                : Math.Min(MaximumStandardTaxationScore, score);
    }

    private double ScoreFactory(Game game, NationState ns, Player controller, int factories)
    {
        if (!CanBuildFactory(game, ns.Nation) || !CanFundFactoryWithPersonalShortfall(game, ns, controller))
        {
            return 0;
        }

        int maxPower = game.NationStates.Count > 0 ? game.NationStates.Max(n => n.Power) : 0;
        bool hasTreasury = ns.Treasury >= GameConstants.FactoryCost;

        if (maxPower >= EndgamePowerThreshold)
        {
            // Late in the game, don't spend personal cash on a factory that will barely pay back.
            return hasTreasury ? LateFactoryTreasuryScore : 0;
        }

        if (maxPower < EarlyFactoryPowerCeiling && factories <= EarlyFactoryCountCeiling)
        {
            return hasTreasury ? EarlyFactoryTreasuryScore : EarlyFactoryShortfallScore;
        }

        return hasTreasury ? MidFactoryTreasuryScore : MidFactoryShortfallScore;
    }

    private double ScoreManeuverSlot(Game game, NationState ns, Player controller, int units)
    {
        if (!HasExpandableTargets(game, ns.Nation, controller)) return 0;

        int flags = game.TerritoryStates.Count(ts => ts.Controller == ns.Nation);
        int unexpandedUnits = Math.Min(MaxUnexpandedUnitBonusCount, Math.Max(0, units - flags));
        int maxPower = game.NationStates.Count > 0 ? game.NationStates.Max(n => n.Power) : 0;

        var defense = HomeDefenseHelper.Assess(game, ns.Nation, controller.Id);
        bool occupiedHome = defense.Any(province => province.IsOccupied);
        bool hasOwnArmy = game.Units.Any(u => u.Nation == ns.Nation && u.UnitType == UnitType.Army);

        double score = BaseManeuverScore
            + unexpandedUnits * UnexpandedUnitManeuverBonus
            + (occupiedHome && hasOwnArmy ? OccupiedHomeCounterattackManeuverBonus : 0)
            + (maxPower >= MidPowerThreatThreshold ? LeaderTargetManeuverBonus : 0);
        return Math.Min(MaximumManeuverRondelScore, score);
    }

    private static double ScoreInvestor(Game game, NationState nationState, Player controller)
    {
        var preview = InvestorHelper.PreviewInterestPayment(game, nationState, controller);
        bool holdsInvestorCard = game.InvestorCardHolderId == controller.Id;
        if (preview.NetControllerCashDelta <= 0)
        {
            return holdsInvestorCard && preview.NetControllerCashDelta == 0 && controller.Cash >= 6
                ? InvestorCardNeutralScore
                : 0;
        }

        var playerVps = ComputePlayerVps(game);
        int maxOpponentVp = MaxOpponentVp(playerVps, controller.Id);
        int rivalLeaderInterest = game.Bonds
            .Where(b => b.Nation == nationState.Nation
                && b.HolderId is Guid hid
                && hid != controller.Id
                && playerVps.TryGetValue(hid, out int vp)
                && vp >= maxOpponentVp - LeaderVpWindow)
            .Sum(b => b.Interest);
        int paidToRivalLeaders = Math.Min(nationState.Treasury, rivalLeaderInterest);

        double score = preview.NetControllerCashDelta * InvestorNetCashScoreWeight
            + (holdsInvestorCard ? InvestorCardHolderBonus : 0)
            - paidToRivalLeaders * InvestorRivalLeaderPenaltyWeight;
        return Math.Clamp(score, 0, MaximumInvestorRondelScore);
    }

    private double ScoreProduction(Game game, NationState nationState, Player controller, int factories, int units)
    {
        int yield = EstimateProductionYield(game, nationState.Nation);
        if (yield == 0) return 0;

        var defense = HomeDefenseHelper.Assess(game, nationState.Nation, controller.Id);
        int usableArmyFactories = CountUsableFactories(game, nationState.Nation, CityType.Brown);
        int usableFleetFactories = CountUsableFactories(game, nationState.Nation, CityType.LightBlue);
        int landDeficit = defense.Sum(province => province.LandDefenseDeficit);
        int navalThreat = defense.Sum(province => province.AdjacentEnemyFleets);

        // Once we already field at least one unit per factory and face no immediate home threat,
        // taper off peacetime Production so Default prioritizes Maneuver, Taxation, and Factory.
        if (landDeficit == 0 && navalThreat == 0 && units >= factories)
        {
            int remainingCap = Math.Max(0, factories + MaximumUnitsAboveFactoryCount - units);
            return remainingCap * PeacetimeSurplusProductionWeight;
        }

        return Math.Min(MaximumEmergencyRondelScore, yield * 8
            + Math.Min(landDeficit, usableArmyFactories) * ProductionLandDangerBonus
            + Math.Min(navalThreat, usableFleetFactories) * ProductionNavalDangerBonus);
    }

    private double ScoreImport(Game game, NationState nationState, Player controller, int factories, int units)
    {
        bool canAffordImport = nationState.Treasury > 0
            || CanFundNextImportWithPersonalShortfall(game, nationState, controller, personalSpentSoFar: 0);
        if (!canAffordImport || !HasLegalImport(game, nationState.Nation)) return 0;

        var defense = HomeDefenseHelper.Assess(game, nationState.Nation, controller.Id);
        int landDeficit = defense.Sum(province => province.LandDefenseDeficit);
        int navalThreat = defense.Sum(province => province.AdjacentEnemyFleets);
        int occupiedHomes = defense.Count(province => province.IsOccupied);
        bool homelandInDanger = landDeficit > 0 || occupiedHomes > 0 || navalThreat > 0;
        if (!homelandInDanger)
        {
            // Avoid burning treasury on peacetime imports once we already have a baseline military.
            return units < factories ? BaseImportWeight : 0;
        }

        int usableArmyFactories = CountUsableFactories(game, nationState.Nation, CityType.Brown);
        int usableFleetFactories = CountUsableFactories(game, nationState.Nation, CityType.LightBlue);
        int usableFactories = usableArmyFactories + usableFleetFactories;
        int missingFactoryCapacity = Math.Max(0, landDeficit - usableArmyFactories)
            + Math.Max(0, navalThreat - usableFleetFactories);

        double score = BaseImportWeight
            + occupiedHomes * OccupiedHomeImportBonus
            + (usableFactories <= 2 ? LimitedProductionImportBonus : 0)
            + (landDeficit + navalThreat) * ImportDefenseDeficitBonus
            + missingFactoryCapacity * MissingFactoryCapacityImportBonus;

        // When Production capacity is the reason Import matters, keep Import clearly ahead of what those
        // factories could produce this turn. The ceiling leaves exceptional Taxation dominant.
        if (occupiedHomes > 0 || usableFactories <= 2 || missingFactoryCapacity > 0)
        {
            score = Math.Max(score, ScoreProduction(game, nationState, controller, factories, units) + LimitedProductionImportBonus);
        }

        // When no enemy actually occupies a home province and we already field plenty of units,
        // cap Import so Default prioritizes Taxation/Factory/Maneuver instead of over-importing.
        if (occupiedHomes == 0 && units >= factories + 1)
        {
            return Math.Min(SurplusPassiveImportCap, score);
        }

        return Math.Min(MaximumEmergencyRondelScore, score);
    }

    public override bool ShouldForceSwissBankStop(Game game, Player responder, Nation nation)
    {
        if (base.ShouldForceSwissBankStop(game, responder, nation)) return true;

        // Force-stop a surging rival leader nation to drain its treasury / force out-of-pocket interest
        // or delay it from reaching Taxation.
        var ns = game.NationStates.FirstOrDefault(n => n.Nation == nation);
        if (ns == null || ns.Power < SwissBankStallMinPower || ns.ControllerId == responder.Id) return false;

        var playerVps = ComputePlayerVps(game);
        int maxOpponentVp = MaxOpponentVp(playerVps, responder.Id);
        bool controlledByLeader = ns.ControllerId is Guid ctrlId
            && playerVps.TryGetValue(ctrlId, out int ctrlVp)
            && ctrlVp >= maxOpponentVp - LeaderVpWindow;
        if (!controlledByLeader) return false;

        int owedToOthers = game.Bonds
            .Where(b => b.Nation == nation && b.HolderId.HasValue && b.HolderId != ns.ControllerId)
            .Sum(b => b.Interest);
        return ns.Treasury < owedToOthers || ns.Power >= SwissBankLeaderForceStallPower;
    }

    private static Dictionary<Guid, int> ComputePlayerVps(Game game)
    {
        var multByNation = game.NationStates.ToDictionary(
            ns => ns.Nation,
            ns => RondelData.GetPowerFactor(ns.Power));
        var result = new Dictionary<Guid, int>(game.Players.Count);
        foreach (var player in game.Players)
        {
            int bondVp = game.Bonds
                .Where(b => b.HolderId == player.Id)
                .Sum(b => b.Interest * multByNation.GetValueOrDefault(b.Nation, 0));
            result[player.Id] = player.Cash + bondVp;
        }
        return result;
    }

    private static int MaxOpponentVp(Dictionary<Guid, int> playerVps, Guid actorId)
    {
        int max = 0;
        foreach (var (playerId, vp) in playerVps)
        {
            if (playerId != actorId && vp > max) max = vp;
        }
        return max;
    }

    private static int GetPlayerBondInterest(Game game, Guid playerId, Nation nation)
        => game.Bonds.Where(b => b.HolderId == playerId && b.Nation == nation).Sum(b => b.Interest);

    private static double ComputeNationDanger(
        Game game,
        Nation nation,
        Guid actorId,
        Dictionary<Guid, int> playerVps,
        int maxOpponentVp)
    {
        var ns = game.NationStates.FirstOrDefault(n => n.Nation == nation);
        if (ns == null) return 0.0;

        double danger = ns.Power / 5.0; // 0.0 .. 5.0 from Power alone
        if (ns.ControllerId is Guid ctrlId && ctrlId != actorId
            && playerVps.TryGetValue(ctrlId, out int ctrlVp)
            && ctrlVp >= maxOpponentVp - LeaderVpWindow)
        {
            danger += 2.0;
        }

        int leaderInterest = game.Bonds
            .Where(b => b.Nation == nation && b.HolderId is Guid hid && hid != actorId
                && playerVps.TryGetValue(hid, out int vp) && vp >= maxOpponentVp - LeaderVpWindow)
            .Sum(b => b.Interest);
        danger += Math.Min(3.0, leaderInterest * 0.2);

        return danger;
    }

    private static (Bond? TradeIn, double Score) EvaluateBestFundingForBond(
        Game game,
        Player actor,
        Bond bond,
        int maxPower,
        Dictionary<Guid, int> playerVps,
        int maxOpponentVp)
    {
        Bond? bestTradeIn = null;
        double bestScore = double.NegativeInfinity;

        if (actor.Cash >= bond.Cost)
        {
            bestScore = ScoreBondPurchase(game, actor, bond, tradeIn: null, maxPower, playerVps, maxOpponentVp);
        }

        foreach (var candidate in InvestorEngine.TradeInCandidates(game, actor, bond))
        {
            double score = ScoreBondPurchase(game, actor, bond, candidate, maxPower, playerVps, maxOpponentVp);
            if (score > bestScore)
            {
                bestScore = score;
                bestTradeIn = candidate;
            }
        }

        return (bestTradeIn, bestScore);
    }

    private static double ScoreBondPurchase(
        Game game,
        Player actor,
        Bond bond,
        Bond? tradeIn,
        int maxPower,
        Dictionary<Guid, int> playerVps,
        int maxOpponentVp)
    {
        var ns = game.NationStates.FirstOrDefault(n => n.Nation == bond.Nation);
        if (ns == null) return double.NegativeInfinity;

        int netCost = bond.Cost - (tradeIn?.Cost ?? 0);
        int netInterest = bond.Interest - (tradeIn?.Interest ?? 0);
        if (netCost > actor.Cash || netInterest <= 0) return double.NegativeInfinity;

        // Project endgame multiplier from current power + expected remaining taxations paced by the
        // leading nation(s)' actual tax yield. Discount future growth for stalled nations far behind.
        int currentFactor = RondelData.GetPowerFactor(ns.Power);
        int rawLeaderGainPerLap = game.NationStates
            .Where(n => n.Power >= maxPower - 3)
            .Select(n => Math.Max(4, TaxChart.GetPowerGain(
                TaxationRules.ComputeRevenue(
                    TaxationHelper.CountUnblockedFactories(game, n.Nation),
                    game.TerritoryStates.Count(ts => ts.Controller == n.Nation)))))
            .DefaultIfEmpty(6)
            .Max();
        int leaderGainPerLap = maxPower >= EndgameStepBlendMinPower
            ? rawLeaderGainPerLap
            : Math.Min(MaxProjectedLeaderGainPerLap, rawLeaderGainPerLap);
        double remainingLaps = Math.Max(0.0, (GameConstants.MaxPowerPoints - maxPower) / (double)leaderGainPerLap);
        int unblockedFactories = TaxationHelper.CountUnblockedFactories(game, bond.Nation);
        int flags = game.TerritoryStates.Count(ts => ts.Controller == bond.Nation);
        int expectedRevenue = TaxationRules.ComputeRevenue(unblockedFactories, flags);
        int expectedGainPerLap = Math.Max(2, TaxChart.GetPowerGain(expectedRevenue));
        double paceDiscount = (maxPower >= MidPowerThreatThreshold && ns.Power < maxPower - 8)
            ? StalledNationPaceDiscount
            : 1.0;
        double projectedPower = Math.Min(GameConstants.MaxPowerPoints, ns.Power + expectedGainPerLap * remainingLaps * paceDiscount);
        double continuousFactor = projectedPower / RondelData.PowerPerFactorPoint;
        double projectedFactor = maxPower >= EndgameStepBlendMinPower
            ? Math.Max(
                currentFactor,
                EndgameStepFactorBlendWeight * RondelData.GetPowerFactor((int)Math.Floor(projectedPower))
                    + EndgameContinuousFactorBlendWeight * continuousFactor)
            : Math.Max(currentFactor, continuousFactor);

        // Core expected net VP return (bonds vs keeping 1 VP per 1M cash).
        double score = netInterest * projectedFactor - netCost;

        // Early/mid-game dividend compounding value before endgame.
        if (maxPower < EndgamePowerThreshold)
        {
            double gameRemainingFraction = Math.Max(0.0, (GameConstants.MaxPowerPoints - maxPower) / (double)GameConstants.MaxPowerPoints);
            score += netInterest * (1.1 + 0.04 * Math.Min(20, ns.Treasury)) * gameRemainingFraction;
        }

        // Strongly reward piggybacking on surging high-power nations racing toward x4/x5.
        if (ns.Power >= 14)
        {
            score += netInterest * (ns.Power >= 19 ? 1.4 : 0.8);
        }

        // Control-steal and control-defense bonuses ONLY on genuinely strong nations (power >= 10).
        int myCurrentCredit = game.Bonds.Where(b => b.HolderId == actor.Id && b.Nation == bond.Nation).Sum(b => b.Cost);
        int myNewCredit = myCurrentCredit + netCost;
        int bestRivalCredit = game.Bonds
            .Where(b => b.Nation == bond.Nation && b.HolderId.HasValue && b.HolderId != actor.Id)
            .GroupBy(b => b.HolderId!.Value)
            .Select(g => g.Sum(b => b.Cost))
            .DefaultIfEmpty(0)
            .Max();

        bool takesControl = ns.ControllerId != actor.Id && myNewCredit > bestRivalCredit;
        bool defendsStrongControl = ns.ControllerId == actor.Id && ns.Power >= 10 && myCurrentCredit <= bestRivalCredit + 4;
        if (projectedFactor >= 2.5)
        {
            if (takesControl && ns.Power >= 10)
            {
                bool stealingFromLeader = ns.ControllerId is Guid oldCtrl
                    && playerVps.TryGetValue(oldCtrl, out int oldVp)
                    && oldVp >= maxOpponentVp - LeaderVpWindow;
                score += 4.0 + projectedFactor * 1.5 + (stealingFromLeader ? 4.0 : 0.0);
            }
            else if (defendsStrongControl)
            {
                score += 2.5;
            }
        }

        return score;
    }

    public override List<(UnitType Type, string TerritoryId)> ChooseImports(
        Game game,
        NationState nationState,
        int maxImport,
        List<Territory> homeTerritories)
    {
        var imports = new List<(UnitType Type, string TerritoryId)>();
        var nation = nationState.Nation;
        var defense = HomeDefenseHelper.Assess(game, nation, nationState.ControllerId);
        int armies = game.Units.Count(unit => unit.Nation == nation && unit.UnitType == UnitType.Army);
        int fleets = game.Units.Count(unit => unit.Nation == nation && unit.UnitType == UnitType.Fleet);
        bool preferArmyForFactoryBalance = CountUsableFactories(game, nation, CityType.Brown)
            < CountUsableFactories(game, nation, CityType.LightBlue);
        var safeHomes = homeTerritories.Where(territory => !game.Units.Any(unit =>
            unit.UnitType == UnitType.Army
            && unit.IsHostile
            && unit.Nation != nation
            && string.Equals(unit.TerritoryId, territory.Id, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        while (imports.Count < maxImport)
        {
            var candidates = new List<(UnitType Type, string TerritoryId, double Weight)>();
            int plannedArmies = imports.Count(imported => imported.Type == UnitType.Army);
            int plannedFleets = imports.Count(imported => imported.Type == UnitType.Fleet);
            bool landDanger = defense.Any(province => province.LandDefenseDeficit > 0 || province.IsOccupied);
            bool navalDanger = defense.Any(province => province.AdjacentEnemyFleets > 0);

            foreach (var territory in safeHomes)
            {
                var province = defense.First(item => string.Equals(
                    item.Territory.Id,
                    territory.Id,
                    StringComparison.OrdinalIgnoreCase));

                bool canImportArmy = armies + plannedArmies < NationData.GetMaxArmies(nation);
                if (canImportArmy)
                {
                    int plannedHere = imports.Count(imported => imported.Type == UnitType.Army
                        && string.Equals(imported.TerritoryId, territory.Id, StringComparison.OrdinalIgnoreCase));
                    int remainingDirectDeficit = Math.Max(0, province.LandDefenseDeficit - plannedHere);
                    int reachableOccupations = defense.Count(occupied => occupied.IsOccupied
                        && HomeDefenseHelper.CanArmyReach(game, nation, territory.Id, occupied.Territory.Id));
                    double weight = BaseImportWeight
                        + (armies + plannedArmies < fleets + plannedFleets ? LowerUnitCountImportWeight : 0)
                        + (preferArmyForFactoryBalance ? ThreatenedUnitTypeImportWeight : 0)
                        + (landDanger ? ThreatenedUnitTypeImportWeight : 0)
                        + remainingDirectDeficit * DirectThreatImportWeight
                        + reachableOccupations * ReachOccupiedHomeImportWeight;
                    candidates.Add((UnitType.Army, territory.Id, weight));
                }

                bool canImportFleet = fleets + plannedFleets < NationData.GetMaxFleets(nation)
                    && territory.CityType == CityType.LightBlue;
                if (canImportFleet)
                {
                    int plannedHere = imports.Count(imported => imported.Type == UnitType.Fleet
                        && string.Equals(imported.TerritoryId, territory.Id, StringComparison.OrdinalIgnoreCase));
                    int remainingNavalThreat = Math.Max(0, province.AdjacentEnemyFleets - plannedHere);
                    double weight = BaseImportWeight
                        + (fleets + plannedFleets < armies + plannedArmies ? LowerUnitCountImportWeight : 0)
                        + (navalDanger ? ThreatenedUnitTypeImportWeight : 0)
                        + remainingNavalThreat * DirectThreatImportWeight;
                    candidates.Add((UnitType.Fleet, territory.Id, weight));
                }
            }

            if (candidates.Count == 0) break;
            double roll = Random.Shared.NextDouble() * candidates.Sum(candidate => candidate.Weight);
            double cumulative = 0;
            var selected = candidates[^1];
            foreach (var candidate in candidates)
            {
                cumulative += candidate.Weight;
                if (roll <= cumulative)
                {
                    selected = candidate;
                    break;
                }
            }

            imports.Add((selected.Type, selected.TerritoryId));
        }

        return imports;
    }

    private static int CountUsableFactories(Game game, Nation nation, CityType cityType)
    {
        return game.TerritoryStates.Count(state => state.HasFactory
            && TerritoryData.AllTerritories.Any(territory => territory.Id == state.TerritoryId
                && territory.Nation == nation
                && territory.CityType == cityType)
            && !game.Units.Any(unit => unit.TerritoryId == state.TerritoryId
                && unit.UnitType == UnitType.Army
                && unit.Nation != nation
                && unit.IsHostile));
    }

    private static bool HasLegalImport(Game game, Nation nation)
    {
        bool armyAvailable = game.Units.Count(unit => unit.Nation == nation && unit.UnitType == UnitType.Army)
            < NationData.GetMaxArmies(nation);
        bool fleetAvailable = game.Units.Count(unit => unit.Nation == nation && unit.UnitType == UnitType.Fleet)
            < NationData.GetMaxFleets(nation);

        return TerritoryData.AllTerritories.Any(territory => territory.Nation == nation
            && !game.Units.Any(unit => unit.TerritoryId == territory.Id
                && unit.UnitType == UnitType.Army
                && unit.Nation != nation
                && unit.IsHostile)
            && (armyAvailable
                || (fleetAvailable && territory.CityType == CityType.LightBlue)));
    }
}
