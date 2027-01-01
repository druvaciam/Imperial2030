using System.Text.Json;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;

namespace Imperial2030.Shared.Helpers;

public enum SpeechPriority
{
    Normal = 0,
    High = 1
}

public sealed record SpeechLine(string Text, SpeechPriority Priority);

/// <summary>
/// Converts logged <see cref="GameActionDto"/> entries into short, spoken English announcer phrases
/// for text-to-speech playback. Strips noisy bot suffixes (e.g. "Bot Alpha (RL-10)" -> "Alpha"),
/// omits end-of-turn/phase bookkeeping entries, and coalesces multi-payee interest bursts into one
/// sentence so audio keeps pace with live play and replays.
/// </summary>
public static class ActionSpeechFormatter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly Dictionary<string, string> TerritoryNamesById = TerritoryData.AllTerritories
        .ToDictionary(t => t.Id, t => t.Name.Replace('-', ' '), StringComparer.OrdinalIgnoreCase);

    // Bookkeeping actions that are always silent — players hear the next real move instead.
    private static readonly HashSet<string> SilentActionTypes = new(StringComparer.Ordinal)
    {
        "EndTurn",
        "EndPhase",
        "AutoEndPhase",
        "AutoSkipPhase",
        "JoinGame",
        "LeaveGame",
    };

    // Non-gameplay membership events that should not flush a held Rondel move waiting for its
    // immediate slot action (Taxation/Factory/Production/Import).
    private static readonly HashSet<string> PresenceActionTypes = new(StringComparer.Ordinal)
    {
        "JoinGame",
        "LeaveGame",
    };

    public static bool IsPresenceAction(string? actionType) =>
        actionType != null && PresenceActionTypes.Contains(actionType);

    // Negotiation / stance-toggle chatter skipped when voice falls behind and switches to
    // condensed catch-up mode (real Battle outcomes, DestroyFactory, and captures still speak).
    private static readonly HashSet<string> CondensedSkippedActionTypes = new(StringComparer.Ordinal)
    {
        "BattleResponse",
        "AllPartiesPeace",
        "ToggleHostility",
    };

    private const int MaxSpokenUnitLocations = 2;

    /// <summary>
    /// Returns true if <paramref name="action"/> is a Rondel Move onto a single-resolution slot
    /// (Taxation, Factory, Production, or Import) whose announcement can be held until the
    /// following slot action arrives so both speak as one combined sentence.
    /// </summary>
    public static bool IsDeferrableRondelMove(GameActionDto? action)
    {
        if (action == null || action.ActionType != "Move" || !action.Nation.HasValue)
            return false;
        var meta = Deserialize<RondelMoveMetadata>(action.Metadata);
        return meta != null && IsSingleResolutionRondelSlot(meta.TargetSlot);
    }

    /// <summary>
    /// Returns true if <paramref name="action"/> is a 2M Investor bonus payout that can be briefly
    /// held (for bots only) so it merges with the same player's immediate bond purchase or pass.
    /// </summary>
    public static bool IsDeferrableInvestorBonus(GameActionDto? action)
    {
        if (action == null || action.ActionType != "InvestorBonus"
            || !string.IsNullOrEmpty(action.Message)
            || string.IsNullOrWhiteSpace(action.PlayerName))
        {
            return false;
        }

        var meta = Deserialize<InvestorMetadata>(action.Metadata);
        return meta?.PaidAmount is > 0;
    }

    private static bool IsSingleResolutionRondelSlot(int targetSlot) =>
        targetSlot == RondelData.TaxationSlot
        || targetSlot == RondelData.FactorySlot
        || RondelData.IsProductionSlot(targetSlot)
        || targetSlot == RondelData.ImportSlot;

    /// <summary>
    /// Stateful wrapper around <see cref="FormatBatch"/> for live games where a bot's Rondel Move
    /// and its immediate slot resolution (Taxation, Factory, Production, Import) — or a bot's
    /// <c>InvestorBonus</c> and its immediate <c>Investment</c> — arrive seconds apart due to bot
    /// sub-step delays. When <paramref name="deferrablePlayerNames"/> is supplied, only actions
    /// logged for players in that set (i.e. bots) are ever deferred; human actions always speak
    /// immediately without deferral.
    /// </summary>
    public static List<SpeechLine> FormatBatchWithDeferredMove(
        IEnumerable<GameActionDto>? actions,
        ref GameActionDto? deferredRondelMove,
        IReadOnlyDictionary<string, string>? shortNames = null,
        bool keyEventsOnly = false,
        bool flushDeferred = false,
        bool condensed = false,
        IReadOnlySet<string>? deferrablePlayerNames = null)
    {
        var combined = new List<GameActionDto>();
        if (deferredRondelMove != null)
        {
            combined.Add(deferredRondelMove);
            deferredRondelMove = null;
        }
        if (actions != null)
        {
            foreach (var a in actions)
            {
                if (a != null) combined.Add(a);
            }
        }
        if (combined.Count == 0) return new List<SpeechLine>();

        combined = combined
            .OrderBy(a => a.OrderIndex)
            .ThenBy(a => a.Timestamp)
            .ToList();

        if (!flushDeferred)
        {
            int lastSignificantIdx = -1;
            for (int i = combined.Count - 1; i >= 0; i--)
            {
                if (!PresenceActionTypes.Contains(combined[i].ActionType))
                {
                    lastSignificantIdx = i;
                    break;
                }
            }

            if (lastSignificantIdx >= 0)
            {
                var candidate = combined[lastSignificantIdx];
                bool playerCanDefer = deferrablePlayerNames == null
                    || (!string.IsNullOrWhiteSpace(candidate.PlayerName) && deferrablePlayerNames.Contains(candidate.PlayerName));

                if (playerCanDefer && (IsDeferrableRondelMove(candidate) || IsDeferrableInvestorBonus(candidate)))
                {
                    deferredRondelMove = candidate;
                    combined.RemoveAt(lastSignificantIdx);
                }
            }
        }

        return FormatBatch(combined, shortNames, keyEventsOnly, condensed);
    }

    public static Dictionary<string, string> BuildShortNameLookup(IEnumerable<PlayerDto>? players)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (players == null) return map;

        var playerList = players.ToList();
        var badges = PlayerBadgeHelper.BuildMap(playerList);
        foreach (var p in playerList)
        {
            if (string.IsNullOrWhiteSpace(p.UserName)) continue;
            string shortName = badges.TryGetValue(p.Id, out var badge)
                ? badge.ShortName
                : CleanSpeakerName(p.UserName);
            map[p.UserName] = shortName;
        }
        return map;
    }

    /// <summary>
    /// Converts a batch of newly arrived actions into spoken English lines, skipping End/phase
    /// bookkeeping entries and aggregating related actions into single sentences:
    /// - Unit move + immediate Battle on the destination territory
    /// - Rondel move + its immediate slot resolution (Taxation, Factory, Production, Import)
    /// - InvestorBonus + same-player Investment
    /// - Consecutive FlagPlacements (takeovers and captures) for the same nation as one summary
    /// - Consecutive Investor interest payouts for the same nation
    /// </summary>
    public static List<SpeechLine> FormatBatch(
        IEnumerable<GameActionDto>? actions,
        IReadOnlyDictionary<string, string>? shortNames = null,
        bool keyEventsOnly = false,
        bool condensed = false)
    {
        var result = new List<SpeechLine>();
        if (actions == null) return result;

        // Strip silent End/phase/join/leave entries first so actions separated only by EndPhase
        // (e.g. MoveFleet -> AutoEndPhase -> FlagPlacement) become adjacent and aggregate cleanly.
        // In condensed catch-up mode, also strip battle/peace negotiation chatter so a nation's
        // maneuver actions remain contiguous and summarize cleanly into one sentence.
        var ordered = actions
            .Where(a => a != null
                && !SilentActionTypes.Contains(a.ActionType)
                && (!condensed || !IsCondensedSkippedAction(a)))
            .OrderBy(a => a.OrderIndex)
            .ThenBy(a => a.Timestamp)
            .ToList();

        var consumed = new bool[ordered.Count];

        for (int i = 0; i < ordered.Count; i++)
        {
            if (consumed[i]) continue;
            var action = ordered[i];

            // 1. Coalesce consecutive Investor interest lines belonging to the same nation so
            // 4 payees read as one crisp sentence instead of 4 repetitive ones.
            if (action.ActionType == "Investor" && TryParseInvestorPayment(action, out var firstInv) && IsCoalescableInterestType(firstInv.Type))
            {
                var nation = action.Nation;
                var parts = new List<string>();
                int j = i;
                while (j < ordered.Count
                    && !consumed[j]
                    && ordered[j].ActionType == "Investor"
                    && ordered[j].Nation == nation
                    && TryParseInvestorPayment(ordered[j], out var inv)
                    && IsCoalescableInterestType(inv.Type))
                {
                    consumed[j] = true;
                    parts.Add(FormatInterestFragment(inv, shortNames));
                    j++;
                }

                string nationLabel = nation.HasValue ? FormatNation(nation.Value) : "Nation";
                if (parts.Count == 1)
                {
                    result.Add(new SpeechLine($"{nationLabel} {FormatSingleInterest(firstInv, shortNames)}", SpeechPriority.Normal));
                }
                else if (parts.Count > 1)
                {
                    result.Add(new SpeechLine($"{nationLabel} pays interest: {string.Join(", ", parts)}.", SpeechPriority.Normal));
                }
                continue;
            }

            // 2. Aggregate Rondel Move + immediate slot resolution (Taxation/Factory/Production/Import)
            // for the same nation so "China to Taxation. China taxes for 14..." becomes one sentence.
            if (action.ActionType == "Move" && i + 1 < ordered.Count && !consumed[i + 1])
            {
                var next = ordered[i + 1];
                var moveMeta = Deserialize<RondelMoveMetadata>(action.Metadata);
                if (moveMeta != null && action.Nation.HasValue && next.Nation == action.Nation
                    && DoesActionMatchRondelSlot(next.ActionType, moveMeta.TargetSlot))
                {
                    var resolutionLine = FormatSingle(next, shortNames, keyEventsOnly);
                    if (resolutionLine != null && !string.IsNullOrWhiteSpace(resolutionLine.Text))
                    {
                        consumed[i] = true;
                        consumed[i + 1] = true;
                        result.Add(MergeRondelCostIntoResolution(action.Nation.Value, moveMeta.Cost, resolutionLine));
                        continue;
                    }
                }
            }

            // 2a. Aggregate InvestorBonus + immediate Investment (buy, upgrade, or pass) by the
            // same player into one sentence (e.g. "Alpha takes the 2 million bonus and buys Russia's 4 million bond.").
            if (action.ActionType == "InvestorBonus" && string.IsNullOrEmpty(action.Message)
                && !string.IsNullOrWhiteSpace(action.PlayerName)
                && i + 1 < ordered.Count && !consumed[i + 1])
            {
                var next = ordered[i + 1];
                if (next.ActionType == "Investment" && string.IsNullOrEmpty(next.Message)
                    && string.Equals(action.PlayerName, next.PlayerName, StringComparison.OrdinalIgnoreCase))
                {
                    var bonusMeta = Deserialize<InvestorMetadata>(action.Metadata);
                    if (bonusMeta?.PaidAmount is > 0)
                    {
                        var investmentLine = FormatSingle(next, shortNames, keyEventsOnly);
                        if (investmentLine != null && !string.IsNullOrWhiteSpace(investmentLine.Text))
                        {
                            consumed[i] = true;
                            consumed[i + 1] = true;
                            string playerLabel = FormatPlayer(action.PlayerName, shortNames);
                            result.Add(MergeInvestorBonusIntoInvestment(playerLabel, bonusMeta.PaidAmount.Value, investmentLine));
                            continue;
                        }
                    }
                }
            }

            // 2b. In condensed catch-up mode, collapse a nation's contiguous maneuver actions
            // (unit moves + flag placements) into one short summary sentence while preserving
            // real Battle and DestroyFactory outcomes.
            if (condensed && action.Nation.HasValue && string.IsNullOrEmpty(action.Message)
                && IsManeuverBlockAction(action.ActionType))
            {
                var nation = action.Nation.Value;
                var block = new List<GameActionDto>();
                for (int k = i; k < ordered.Count; k++)
                {
                    if (consumed[k]) continue;
                    var candidate = ordered[k];
                    if (candidate.Nation != nation || !string.IsNullOrEmpty(candidate.Message)
                        || !IsManeuverBlockAction(candidate.ActionType))
                    {
                        break;
                    }
                    consumed[k] = true;
                    block.Add(candidate);
                }

                result.AddRange(FormatCondensedManeuverBlock(nation, block, shortNames, keyEventsOnly));
                continue;
            }

            // 3. Aggregate MoveArmy / MoveFleet + matching immediate Battle for the same nation
            // and destination territory. FlagPlacements stay separate so all captures from a
            // maneuver phase announce consistently together at phase end (Step 4).
            if (!keyEventsOnly && (action.ActionType == "MoveArmy" || action.ActionType == "MoveFleet")
                && string.IsNullOrEmpty(action.Message) && action.Nation.HasValue)
            {
                var moveMeta = Deserialize<ActionMetadata>(action.Metadata);
                if (moveMeta?.FromTerritoryId != null && moveMeta.ToTerritoryId != null
                    && !string.Equals(moveMeta.FromTerritoryId, moveMeta.ToTerritoryId, StringComparison.OrdinalIgnoreCase)
                    && string.IsNullOrEmpty(moveMeta.DefendersStr))
                {
                    int battleIdx = -1;
                    ActionMetadata? battleMeta = null;

                    for (int k = i + 1; k < ordered.Count; k++)
                    {
                        if (consumed[k]) continue;
                        var candidate = ordered[k];
                        if (candidate.Nation != action.Nation || !IsManeuverBlockAction(candidate.ActionType))
                            break;

                        if (candidate.ActionType == "Battle" && string.IsNullOrEmpty(candidate.Message))
                        {
                            var bm = Deserialize<ActionMetadata>(candidate.Metadata);
                            if (bm != null && bm.IsResponse != true
                                && string.Equals(bm.TerritoryId, moveMeta.ToTerritoryId, StringComparison.OrdinalIgnoreCase))
                            {
                                battleIdx = k;
                                battleMeta = bm;
                                break;
                            }
                        }
                    }

                    if (battleMeta != null)
                    {
                        consumed[i] = true;
                        consumed[battleIdx] = true;
                        result.Add(FormatAggregatedMoveWithBattle(action, moveMeta, battleMeta));
                        continue;
                    }
                }
            }

            // 4. Coalesce consecutive FlagPlacements (enemy takeovers and unowned captures) for
            // the same nation into one end-of-phase summary sentence
            // (e.g. "Russia takes Ukraine from Europe and captures Turkey.").
            if (action.ActionType == "FlagPlacement" && string.IsNullOrEmpty(action.Message) && action.Nation.HasValue)
            {
                var firstFlag = Deserialize<FlagPlacementMetadata>(action.Metadata);
                if (firstFlag != null && !string.IsNullOrEmpty(firstFlag.TerritoryId))
                {
                    var takeovers = new List<(string Territory, Nation OldController)>();
                    var captures = new List<string>();
                    AddFlagEntry(firstFlag, takeovers, captures);
                    consumed[i] = true;

                    for (int k = i + 1; k < ordered.Count; k++)
                    {
                        if (consumed[k]) continue;
                        var next = ordered[k];
                        if (next.ActionType != "FlagPlacement" || !string.IsNullOrEmpty(next.Message) || next.Nation != action.Nation)
                            break;
                        var nextFlag = Deserialize<FlagPlacementMetadata>(next.Metadata);
                        if (nextFlag == null || string.IsNullOrEmpty(nextFlag.TerritoryId))
                            break;
                        consumed[k] = true;
                        AddFlagEntry(nextFlag, takeovers, captures);
                    }

                    result.Add(FormatFlagSummary(action.Nation.Value, takeovers, captures));
                    continue;
                }
            }

            consumed[i] = true;
            var line = FormatSingle(action, shortNames, keyEventsOnly, condensed);
            if (line != null && !string.IsNullOrWhiteSpace(line.Text))
            {
                result.Add(line);
            }
        }

        return result;
    }

    private static bool IsCondensedSkippedAction(GameActionDto action)
    {
        if (CondensedSkippedActionTypes.Contains(action.ActionType))
            return true;

        if ((action.ActionType == "MoveArmy" || action.ActionType == "MoveFleet")
            && string.IsNullOrEmpty(action.Message))
        {
            var meta = Deserialize<ActionMetadata>(action.Metadata);
            if (meta == null || meta.FromTerritoryId == null || meta.ToTerritoryId == null)
                return true;
            if (string.Equals(meta.FromTerritoryId, meta.ToTerritoryId, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrEmpty(meta.DefendersStr))
                return true;
        }

        return false;
    }

    private static List<SpeechLine> FormatCondensedManeuverBlock(
        Nation nation,
        List<GameActionDto> block,
        IReadOnlyDictionary<string, string>? shortNames,
        bool keyEventsOnly)
    {
        var lines = new List<SpeechLine>();
        var realMoves = new List<(string UnitWord, string ToTerritory)>();
        var captures = new List<string>();
        var takeovers = new List<(string Territory, Nation OldController)>();
        var combatActions = new List<GameActionDto>();

        foreach (var act in block)
        {
            switch (act.ActionType)
            {
                case "MoveArmy":
                case "MoveFleet":
                {
                    var meta = Deserialize<ActionMetadata>(act.Metadata);
                    if (meta?.FromTerritoryId == null || meta.ToTerritoryId == null) break;
                    if (string.Equals(meta.FromTerritoryId, meta.ToTerritoryId, StringComparison.OrdinalIgnoreCase)) break;
                    if (!string.IsNullOrEmpty(meta.DefendersStr)) break;
                    string unitWord = act.ActionType == "MoveFleet" ? "fleet" : "army";
                    realMoves.Add((unitWord, FormatTerritory(meta.ToTerritoryId)));
                    break;
                }
                case "FlagPlacement":
                {
                    var fm = Deserialize<FlagPlacementMetadata>(act.Metadata);
                    if (fm == null || string.IsNullOrEmpty(fm.TerritoryId)) break;
                    string territory = FormatTerritory(fm.TerritoryId);
                    if (fm.OldController.HasValue)
                        takeovers.Add((territory, fm.OldController.Value));
                    else
                        captures.Add(territory);
                    break;
                }
                case "Battle":
                case "DestroyFactory":
                    combatActions.Add(act);
                    break;
            }
        }

        string subject = FormatNation(nation);
        bool hasTakeover = takeovers.Count > 0;
        var summaryPriority = hasTakeover ? SpeechPriority.High : SpeechPriority.Normal;
        string? territoryClause = BuildCondensedTerritoryClause(captures, takeovers, participle: !keyEventsOnly && realMoves.Count > 0);

        if (!keyEventsOnly && realMoves.Count > 0)
        {
            if (realMoves.Count == 1)
            {
                var (unitWord, to) = realMoves[0];
                if (territoryClause == null)
                {
                    lines.Add(new SpeechLine($"{subject} moves {WithIndefiniteArticle(unitWord)} to {to}.", summaryPriority));
                }
                else if (takeovers.Count == 1 && captures.Count == 0 && string.Equals(takeovers[0].Territory, to, StringComparison.OrdinalIgnoreCase))
                {
                    lines.Add(new SpeechLine(
                        $"{subject} moves {WithIndefiniteArticle(unitWord)} to take {to} from {FormatNation(takeovers[0].OldController)}.",
                        SpeechPriority.High));
                }
                else if (captures.Count == 1 && takeovers.Count == 0 && string.Equals(captures[0], to, StringComparison.OrdinalIgnoreCase))
                {
                    lines.Add(new SpeechLine(
                        $"{subject} moves {WithIndefiniteArticle(unitWord)} to capture {to}.",
                        SpeechPriority.Normal));
                }
                else
                {
                    lines.Add(new SpeechLine($"{subject} moves {WithIndefiniteArticle(unitWord)}, {territoryClause}.", summaryPriority));
                }
            }
            else
            {
                string moveSummary = territoryClause == null
                    ? $"{subject} maneuvers {realMoves.Count} units."
                    : $"{subject} maneuvers {realMoves.Count} units, {territoryClause}.";
                lines.Add(new SpeechLine(moveSummary, summaryPriority));
            }
        }
        else if (territoryClause != null)
        {
            lines.Add(new SpeechLine($"{subject} {territoryClause}.", summaryPriority));
        }

        foreach (var combat in combatActions)
        {
            var combatLine = FormatSingle(combat, shortNames, keyEventsOnly, condensed: true);
            if (combatLine != null && !string.IsNullOrWhiteSpace(combatLine.Text))
            {
                lines.Add(combatLine);
            }
        }

        return lines;
    }

    private static string? BuildCondensedTerritoryClause(
        List<string> captures,
        List<(string Territory, Nation OldController)> takeovers,
        bool participle)
    {
        var clauses = new List<string>();
        if (takeovers.Count > 0)
        {
            string verb = participle ? "taking" : "takes";
            if (takeovers.Count == 1)
            {
                clauses.Add($"{verb} {takeovers[0].Territory} from {FormatNation(takeovers[0].OldController)}");
            }
            else if (takeovers.Count <= MaxSpokenUnitLocations)
            {
                clauses.Add($"{verb} {JoinNaturalList(takeovers.Select(t => t.Territory).ToList())}");
            }
            else
            {
                clauses.Add($"{verb} {takeovers.Count} enemy territories");
            }
        }

        if (captures.Count > 0)
        {
            string verb = participle ? "capturing" : "captures";
            if (captures.Count <= MaxSpokenUnitLocations)
            {
                clauses.Add($"{verb} {JoinNaturalList(captures)}");
            }
            else
            {
                clauses.Add($"{verb} {captures.Count} territories");
            }
        }

        return clauses.Count > 0 ? string.Join(" and ", clauses) : null;
    }

    private static bool IsManeuverBlockAction(string actionType) =>
        actionType is "MoveArmy" or "MoveFleet" or "Battle" or "BattleResponse" or "AllPartiesPeace"
            or "FlagPlacement" or "ToggleHostility" or "DestroyFactory";

    private static bool DoesActionMatchRondelSlot(string actionType, int targetSlot) =>
        (targetSlot == RondelData.TaxationSlot && actionType == "Taxation")
        || (targetSlot == RondelData.FactorySlot
            && actionType is "Factory" or "FactoryNoFunds" or "FactoryAllBuilt" or "FactoryBlockaded" or "FactoryDeclined")
        || (RondelData.IsProductionSlot(targetSlot)
            && actionType is "Production" or "ProductionNoFactories" or "ProductionBlockaded" or "ProductionAtUnitCap")
        || (targetSlot == RondelData.ImportSlot
            && actionType is "Import" or "ImportNoFunds" or "ImportNothing");

    private static SpeechLine MergeRondelCostIntoResolution(Nation nation, int cost, SpeechLine resolution)
    {
        if (cost <= 0) return resolution;

        string nationPrefix = FormatNation(nation) + " ";
        if (resolution.Text.StartsWith(nationPrefix, StringComparison.Ordinal))
        {
            string rest = resolution.Text[nationPrefix.Length..];
            return new SpeechLine($"{FormatNation(nation)} pays {cost} and {rest}", resolution.Priority);
        }

        return new SpeechLine($"{FormatNation(nation)} pays {cost}. {resolution.Text}", resolution.Priority);
    }

    private static SpeechLine MergeInvestorBonusIntoInvestment(string playerLabel, int bonusAmount, SpeechLine investment)
    {
        if (string.IsNullOrWhiteSpace(playerLabel)) return investment;

        string playerPrefix = playerLabel + " ";
        if (investment.Text.StartsWith(playerPrefix, StringComparison.Ordinal))
        {
            string rest = investment.Text[playerPrefix.Length..];
            return new SpeechLine($"{playerLabel} takes the {bonusAmount} million bonus and {rest}", investment.Priority);
        }

        return new SpeechLine($"{playerLabel} takes the {bonusAmount} million bonus. {investment.Text}", investment.Priority);
    }

    private static void AddFlagEntry(
        FlagPlacementMetadata flag,
        List<(string Territory, Nation OldController)> takeovers,
        List<string> captures)
    {
        string territory = FormatTerritory(flag.TerritoryId);
        if (flag.OldController.HasValue)
            takeovers.Add((territory, flag.OldController.Value));
        else
            captures.Add(territory);
    }

    private static SpeechLine FormatFlagSummary(
        Nation nation,
        List<(string Territory, Nation OldController)> takeovers,
        List<string> captures)
    {
        string subject = FormatNation(nation);
        var clauses = new List<string>();

        if (takeovers.Count > 0)
        {
            // Group takeovers by previous owner while preserving order so
            // "Ukraine (Europe), Turkey (Europe)" reads as "takes Ukraine and Turkey from Europe".
            var grouped = new List<(Nation OldController, List<string> Territories)>();
            foreach (var (territory, oldController) in takeovers)
            {
                int idx = grouped.FindIndex(g => g.OldController == oldController);
                if (idx >= 0)
                    grouped[idx].Territories.Add(territory);
                else
                    grouped.Add((oldController, new List<string> { territory }));
            }

            var takeoverParts = grouped
                .Select(g => $"{JoinNaturalList(g.Territories)} from {FormatNation(g.OldController)}")
                .ToList();
            clauses.Add($"takes {JoinNaturalList(takeoverParts)}");
        }

        if (captures.Count > 0)
        {
            clauses.Add($"captures {JoinNaturalList(captures)}");
        }

        var priority = takeovers.Count > 0 ? SpeechPriority.High : SpeechPriority.Normal;
        return new SpeechLine($"{subject} {string.Join(" and ", clauses)}.", priority);
    }

    private static SpeechLine FormatAggregatedMoveWithBattle(
        GameActionDto moveAction,
        ActionMetadata moveMeta,
        ActionMetadata battleMeta)
    {
        string subject = FormatNation(moveAction.Nation!.Value);
        string unitWord = moveAction.ActionType == "MoveFleet" ? "fleet" : "army";
        string from = FormatTerritory(moveMeta.FromTerritoryId!);
        string to = FormatTerritory(moveMeta.ToTerritoryId!);
        string def = battleMeta.DefenderNation.HasValue ? FormatNation(battleMeta.DefenderNation.Value) : "enemy";
        string battleClause = $"destroys {def}'s {FormatUnit(battleMeta.DefenderUnitType)}";
        return new SpeechLine(
            $"{subject} moves {WithIndefiniteArticle(unitWord)} from {from} to {to} and {battleClause}!",
            SpeechPriority.High);
    }

    private static string JoinNaturalList(List<string> items)
    {
        if (items.Count <= 1) return items.FirstOrDefault() ?? string.Empty;
        if (items.Count == 2) return $"{items[0]} and {items[1]}";
        return $"{string.Join(", ", items.Take(items.Count - 1))}, and {items[^1]}";
    }

    public static SpeechLine? FormatSingle(
        GameActionDto action,
        IReadOnlyDictionary<string, string>? shortNames = null,
        bool keyEventsOnly = false,
        bool condensed = false)
    {
        if (action == null || SilentActionTypes.Contains(action.ActionType))
            return null;

        string nationStr = action.Nation.HasValue ? FormatNation(action.Nation.Value) : string.Empty;
        string playerStr = FormatPlayer(action.PlayerName, shortNames);

        // Legacy raw message passthrough
        if (!string.IsNullOrEmpty(action.Message))
        {
            string prefix = !string.IsNullOrEmpty(nationStr) ? $"{nationStr}: " : string.Empty;
            return new SpeechLine($"{prefix}{action.Message.Trim()}", SpeechPriority.Normal);
        }

        switch (action.ActionType)
        {
            case "Move":
            {
                var meta = Deserialize<RondelMoveMetadata>(action.Metadata);
                if (meta == null) return null;
                string slot = RondelData.GetSlotName(meta.TargetSlot);
                string subject = !string.IsNullOrEmpty(nationStr) ? nationStr : playerStr;
                return meta.Cost > 0
                    ? new SpeechLine($"{subject} pays {meta.Cost} to move to {slot}.", SpeechPriority.Normal)
                    : new SpeechLine($"{subject} moves to {slot}.", SpeechPriority.Normal);
            }

            case "Taxation":
            {
                var meta = Deserialize<TaxationMetadata>(action.Metadata);
                if (meta == null) return null;
                string subject = !string.IsNullOrEmpty(nationStr) ? nationStr : playerStr;
                var extras = new List<string>();
                if (meta.PowerGain > 0) extras.Add($"{meta.PowerGain} power");
                if (meta.Bonus > 0) extras.Add($"a {meta.Bonus} million bonus");
                string gainSuffix = extras.Count > 0 ? $", gaining {string.Join(" and ", extras)}" : string.Empty;
                return new SpeechLine($"{subject} taxes for {meta.TotalRevenue}{gainSuffix}.", SpeechPriority.Normal);
            }

            case "Factory":
            {
                var meta = Deserialize<ActionMetadata>(action.Metadata);
                if (meta?.TerritoryId == null) return null;
                string subject = !string.IsNullOrEmpty(nationStr) ? nationStr : playerStr;
                string city = FormatTerritory(meta.TerritoryId);
                string personal = meta.PersonalContribution is > 0
                    ? $", paying {meta.PersonalContribution.Value} from pocket"
                    : string.Empty;
                return new SpeechLine($"{subject} builds a factory in {city}{personal}.", SpeechPriority.High);
            }

            case "DestroyFactory":
            {
                var meta = Deserialize<ActionMetadata>(action.Metadata);
                if (meta?.TerritoryId == null) return null;
                string attacker = !string.IsNullOrEmpty(nationStr) ? nationStr : playerStr;
                var factoryNation = meta.DefenderNation
                    ?? TerritoryData.AllTerritories.FirstOrDefault(t => t.Id == meta.TerritoryId)?.Nation;
                string ownerPart = factoryNation.HasValue ? $"{FormatNation(factoryNation.Value)}'s " : string.Empty;
                return new SpeechLine($"{attacker} destroys {ownerPart}factory in {FormatTerritory(meta.TerritoryId)}!", SpeechPriority.High);
            }

            case "Production":
            {
                var meta = Deserialize<ProductionMetadata>(action.Metadata);
                if (meta == null) return null;
                string subject = !string.IsNullOrEmpty(nationStr) ? nationStr : playerStr;
                if (meta.Units.Count > 0 && meta.Units.Count <= MaxSpokenUnitLocations)
                {
                    var cities = meta.Units.Select(u => FormatTerritory(u.TerritoryId)).Distinct();
                    return new SpeechLine($"{subject} produces in {string.Join(" and ", cities)}.", SpeechPriority.Normal);
                }
                string noun = meta.ProducedCount == 1 ? "unit" : "units";
                return new SpeechLine($"{subject} produces {meta.ProducedCount} {noun}.", SpeechPriority.Normal);
            }

            case "Import":
            {
                var meta = Deserialize<ImportMetadata>(action.Metadata);
                if (meta == null) return null;
                string subject = !string.IsNullOrEmpty(nationStr) ? nationStr : playerStr;
                string noun = meta.ImportedCount == 1 ? "unit" : "units";
                string personal = meta.PersonalContribution is > 0
                    ? $", paying {meta.PersonalContribution.Value} from pocket"
                    : string.Empty;
                if (meta.Units.Count > 0 && meta.Units.Count <= MaxSpokenUnitLocations)
                {
                    var items = meta.Units.Select(u => $"{WithIndefiniteArticle(FormatUnit(u.UnitType))} in {FormatTerritory(u.TerritoryId)}");
                    return new SpeechLine($"{subject} imports {string.Join(" and ", items)}{personal}.", SpeechPriority.Normal);
                }
                return new SpeechLine($"{subject} imports {meta.ImportedCount} {noun}{personal}.", SpeechPriority.Normal);
            }

            case "MoveArmy":
            case "MoveFleet":
            {
                if (keyEventsOnly) return null;
                var meta = Deserialize<ActionMetadata>(action.Metadata);
                if (meta?.FromTerritoryId == null || meta.ToTerritoryId == null) return null;

                string subject = !string.IsNullOrEmpty(nationStr) ? nationStr : playerStr;
                string unit = action.ActionType == "MoveFleet" ? "fleet" : "army";
                string from = FormatTerritory(meta.FromTerritoryId);
                string to = FormatTerritory(meta.ToTerritoryId);

                if (string.Equals(meta.FromTerritoryId, meta.ToTerritoryId, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                if (!string.IsNullOrEmpty(meta.DefendersStr))
                {
                    if (condensed) return null;
                    string stanceUnit = meta.IsHostileMove == true ? $"a hostile {unit}" : $"a peaceful {unit}";
                    return new SpeechLine($"{subject} moves {stanceUnit} to {to}, awaiting {FormatNationList(meta.DefendersStr)}.", SpeechPriority.High);
                }

                if (condensed)
                {
                    return new SpeechLine($"{subject} moves {WithIndefiniteArticle(unit)} to {to}.", SpeechPriority.Normal);
                }

                string unitPhrase = meta.IsHostileMove == true ? $"a hostile {unit}" : WithIndefiniteArticle(unit);
                return new SpeechLine($"{subject} moves {unitPhrase} from {from} to {to}.", SpeechPriority.Normal);
            }

            case "Battle":
            {
                var meta = Deserialize<ActionMetadata>(action.Metadata);
                if (meta?.TerritoryId == null) return null;
                string territory = FormatTerritory(meta.TerritoryId);
                if (meta.IsResponse == true)
                {
                    string def = meta.DefenderNation.HasValue ? FormatNation(meta.DefenderNation.Value) : nationStr;
                    string agg = meta.AggressorNation.HasValue ? FormatNation(meta.AggressorNation.Value) : "enemy";
                    return new SpeechLine($"Battle in {territory}! {def} fights {agg}'s {FormatUnit(meta.UnitType)}.", SpeechPriority.High);
                }
                else
                {
                    string attacker = !string.IsNullOrEmpty(nationStr) ? nationStr : playerStr;
                    string def = meta.DefenderNation.HasValue ? FormatNation(meta.DefenderNation.Value) : "enemy";
                    return new SpeechLine($"Battle in {territory}! {attacker} destroys {def}'s {FormatUnit(meta.DefenderUnitType)}.", SpeechPriority.High);
                }
            }

            case "BattleResponse":
            {
                if (condensed) return null;
                var meta = Deserialize<ActionMetadata>(action.Metadata);
                if (meta?.TerritoryId == null) return null;
                string responder = !string.IsNullOrEmpty(meta.RespondingNationStr)
                    ? FormatNationList(meta.RespondingNationStr)
                    : nationStr;
                return new SpeechLine($"{responder} agrees to peace in {FormatTerritory(meta.TerritoryId)}.", SpeechPriority.Normal);
            }

            case "AllPartiesPeace":
            {
                if (condensed) return null;
                var meta = Deserialize<ActionMetadata>(action.Metadata);
                if (meta?.TerritoryId == null) return null;
                return new SpeechLine($"Peace agreed in {FormatTerritory(meta.TerritoryId)}.", SpeechPriority.Normal);
            }

            case "FlagPlacement":
            {
                var meta = Deserialize<FlagPlacementMetadata>(action.Metadata);
                if (meta?.TerritoryId == null) return null;
                string territory = FormatTerritory(meta.TerritoryId);
                if (!meta.NewController.HasValue && meta.OldController.HasValue)
                {
                    return new SpeechLine($"{FormatNation(meta.OldController.Value)} loses its flag in {territory}.", SpeechPriority.High);
                }
                string subject = !string.IsNullOrEmpty(nationStr) ? nationStr : playerStr;
                return meta.OldController.HasValue
                    ? new SpeechLine($"{subject} takes {territory} from {FormatNation(meta.OldController.Value)}.", SpeechPriority.High)
                    : new SpeechLine($"{subject} captures {territory}.", SpeechPriority.Normal);
            }

            case "ToggleHostility":
            {
                if (keyEventsOnly || condensed) return null;
                var meta = Deserialize<HostilityMetadata>(action.Metadata);
                if (meta?.TerritoryId == null) return null;
                string subject = !string.IsNullOrEmpty(nationStr) ? nationStr : playerStr;
                string stance = meta.IsHostile ? "hostile" : "friendly";
                return new SpeechLine($"{subject}'s {FormatUnit(meta.UnitType)} in {FormatTerritory(meta.TerritoryId)} turns {stance}.", SpeechPriority.Normal);
            }

            case "Investment":
            {
                if (string.IsNullOrEmpty(action.Metadata))
                {
                    return new SpeechLine($"{playerStr} passes.", SpeechPriority.Normal);
                }
                var meta = Deserialize<InvestmentMetadata>(action.Metadata);
                if (meta == null) return null;

                string targetNation = FormatNationString(meta.Nation);
                string core = meta.TradeInCost.HasValue && meta.Cost.HasValue
                    ? $"{playerStr} upgrades {targetNation}'s bond to {meta.Cost.Value} million"
                    : meta.Cost.HasValue
                        ? $"{playerStr} buys {targetNation}'s {meta.Cost.Value} million bond"
                        : $"{playerStr} invests in {targetNation}";

                bool controlChanged = !string.IsNullOrEmpty(meta.NewControllerName)
                    && !string.Equals(meta.NewControllerName, meta.OldControllerName, StringComparison.Ordinal);

                if (controlChanged)
                {
                    string takeover = !string.IsNullOrEmpty(meta.OldControllerName)
                        ? $", taking {targetNation} from {FormatPlayer(meta.OldControllerName, shortNames)}!"
                        : $", taking control of {targetNation}!";
                    return new SpeechLine(core + takeover, SpeechPriority.High);
                }

                return new SpeechLine(core + ".", SpeechPriority.Normal);
            }

            case "InvestorBonus":
            {
                var meta = Deserialize<InvestorMetadata>(action.Metadata);
                if (meta?.PaidAmount is not > 0) return null;
                return new SpeechLine($"{playerStr} receives a {meta.PaidAmount.Value} million investor bonus.", SpeechPriority.Normal);
            }

            case "Investor":
            {
                var meta = Deserialize<InvestorMetadata>(action.Metadata);
                if (meta == null) return null;
                if (meta.Type == "PersonallyContributed" && meta.PersonalContribution is > 0)
                {
                    string payer = !string.IsNullOrEmpty(playerStr) ? playerStr : nationStr;
                    return new SpeechLine($"{payer} contributes {meta.PersonalContribution.Value} million from pocket.", SpeechPriority.Normal);
                }
                if (IsCoalescableInterestType(meta.Type))
                {
                    string label = !string.IsNullOrEmpty(nationStr) ? nationStr : "Nation";
                    return new SpeechLine($"{label} {FormatSingleInterest(meta, shortNames)}", SpeechPriority.Normal);
                }
                return null;
            }

            case "SwissBankResponse":
            {
                var meta = Deserialize<SwissBankResponseMetadata>(action.Metadata);
                if (meta == null) return null;
                string target = FormatNation(meta.Nation);
                return meta.IsForceStop
                    ? new SpeechLine($"{playerStr} forces {target} to stop on Investor!", SpeechPriority.High)
                    : new SpeechLine($"{playerStr} lets {target} pass.", SpeechPriority.Normal);
            }

            case "FactoryNoFunds":
                return new SpeechLine($"{nationStr} cannot afford a factory.", SpeechPriority.Normal);
            case "FactoryAllBuilt":
                return new SpeechLine($"{nationStr} has all factories built.", SpeechPriority.Normal);
            case "FactoryBlockaded":
                return new SpeechLine($"{nationStr}'s factories are blockaded.", SpeechPriority.Normal);
            case "FactoryDeclined":
                return new SpeechLine($"{nationStr} skips building a factory.", SpeechPriority.Normal);
            case "ImportNoFunds":
                return new SpeechLine($"{nationStr} has no funds to import.", SpeechPriority.Normal);
            case "ImportNothing":
                return new SpeechLine($"{nationStr} imports nothing.", SpeechPriority.Normal);
            case "ProductionNoFactories":
                return new SpeechLine($"{nationStr} has no factories to produce.", SpeechPriority.Normal);
            case "ProductionBlockaded":
                return new SpeechLine($"{nationStr}'s production is blockaded.", SpeechPriority.Normal);
            case "ProductionAtUnitCap":
                return new SpeechLine($"{nationStr} is at the unit cap.", SpeechPriority.Normal);
            case "ManeuverNoUnits":
                return new SpeechLine($"{nationStr} has no units to maneuver.", SpeechPriority.Normal);

            case "StartGame":
                return new SpeechLine("Game started.", SpeechPriority.High);
            case "PauseGame":
                return new SpeechLine("Game paused.", SpeechPriority.Normal);
            case "ResumeGame":
                return new SpeechLine("Game resumed.", SpeechPriority.Normal);

            default:
                return null;
        }
    }

    public static SpeechLine FormatYourTurnPrompt(Nation nation) =>
        new($"It is your move with {FormatNation(nation)}.", SpeechPriority.High);

    public static SpeechLine FormatInvestorTurnPrompt() =>
        new("Investor phase. It is your turn to invest.", SpeechPriority.High);

    public static SpeechLine FormatBattlePrompt(string territoryId) =>
        new($"Battle decision needed in {FormatTerritory(territoryId)}!", SpeechPriority.High);

    public static SpeechLine FormatSwissBankPrompt(Nation nation) =>
        new($"Swiss Bank decision on {FormatNation(nation)}.", SpeechPriority.High);

    /// <summary>
    /// Compares board units before and after an update and returns high-priority voice lines for
    /// any Great Power home province that transitioned between unoccupied and occupied by one or
    /// more hostile foreign armies (blocking production, taxation, import, rail, and factories).
    /// </summary>
    public static List<SpeechLine> FormatHomeOccupationChanges(
        IEnumerable<Unit>? previousUnits,
        IEnumerable<Unit>? nextUnits)
    {
        var lines = new List<SpeechLine>();
        if (previousUnits == null || nextUnits == null) return lines;

        var prevList = previousUnits as IReadOnlyList<Unit> ?? previousUnits.ToList();
        var nextList = nextUnits as IReadOnlyList<Unit> ?? nextUnits.ToList();

        var newlyOccupied = new List<(List<Nation> Occupiers, Nation HomeNation, string City)>();
        var freed = new List<(Nation HomeNation, string City)>();

        foreach (var territory in TerritoryData.AllTerritories)
        {
            if (!territory.Nation.HasValue) continue;
            var homeNation = territory.Nation.Value;

            bool wasOccupied = HasHostileForeignArmy(prevList, territory.Id, homeNation);
            var nextOccupiers = GetHostileForeignArmyNations(nextList, territory.Id, homeNation);
            bool isOccupied = nextOccupiers.Count > 0;

            if (!wasOccupied && isOccupied)
            {
                newlyOccupied.Add((nextOccupiers, homeNation, FormatTerritory(territory.Id)));
            }
            else if (wasOccupied && !isOccupied)
            {
                freed.Add((homeNation, FormatTerritory(territory.Id)));
            }
        }

        // Group newly occupied cities by identical occupier set + home nation so two cities taken
        // in one batch read naturally ("Russia occupies China's Beijing and Shanghai!").
        var occupiedGroups = new List<(List<Nation> Occupiers, Nation HomeNation, List<string> Cities)>();
        foreach (var item in newlyOccupied)
        {
            int idx = occupiedGroups.FindIndex(g =>
                g.HomeNation == item.HomeNation
                && g.Occupiers.Count == item.Occupiers.Count
                && g.Occupiers.SequenceEqual(item.Occupiers));
            if (idx >= 0)
                occupiedGroups[idx].Cities.Add(item.City);
            else
                occupiedGroups.Add((item.Occupiers, item.HomeNation, new List<string> { item.City }));
        }

        foreach (var group in occupiedGroups)
        {
            string occupiers = JoinNaturalList(group.Occupiers.Select(FormatNation).ToList());
            string verb = group.Occupiers.Count == 1 ? "occupies" : "occupy";
            string cities = JoinNaturalList(group.Cities);
            lines.Add(new SpeechLine($"{occupiers} {verb} {FormatNation(group.HomeNation)}'s {cities}!", SpeechPriority.High));
        }

        var freedGroups = new List<(Nation HomeNation, List<string> Cities)>();
        foreach (var item in freed)
        {
            int idx = freedGroups.FindIndex(g => g.HomeNation == item.HomeNation);
            if (idx >= 0)
                freedGroups[idx].Cities.Add(item.City);
            else
                freedGroups.Add((item.HomeNation, new List<string> { item.City }));
        }

        foreach (var group in freedGroups)
        {
            string cities = JoinNaturalList(group.Cities);
            string verb = group.Cities.Count == 1 ? "is" : "are";
            lines.Add(new SpeechLine($"{FormatNation(group.HomeNation)}'s {cities} {verb} freed from occupation!", SpeechPriority.High));
        }

        return lines;
    }

    private static bool HasHostileForeignArmy(IReadOnlyList<Unit> units, string territoryId, Nation homeNation)
    {
        for (int i = 0; i < units.Count; i++)
        {
            var u = units[i];
            if (u.UnitType == UnitType.Army && u.IsHostile && u.Nation != homeNation
                && string.Equals(u.TerritoryId, territoryId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static List<Nation> GetHostileForeignArmyNations(IReadOnlyList<Unit> units, string territoryId, Nation homeNation)
    {
        var nations = new List<Nation>();
        for (int i = 0; i < units.Count; i++)
        {
            var u = units[i];
            if (u.UnitType == UnitType.Army && u.IsHostile && u.Nation != homeNation
                && string.Equals(u.TerritoryId, territoryId, StringComparison.OrdinalIgnoreCase)
                && !nations.Contains(u.Nation))
            {
                nations.Add(u.Nation);
            }
        }
        nations.Sort();
        return nations;
    }

    public static SpeechLine FormatGameOverPrompt(string? winnerName, IReadOnlyDictionary<string, string>? shortNames = null)
    {
        if (string.IsNullOrWhiteSpace(winnerName))
            return new SpeechLine("Game over.", SpeechPriority.High);

        return new SpeechLine($"Game over. {FormatPlayer(winnerName, shortNames)} wins!", SpeechPriority.High);
    }

    public static SpeechLine FormatGameOverSummary(
        Nation? endingNation,
        IReadOnlyList<(string PlayerName, int Score)>? rankedStandings,
        IReadOnlyDictionary<string, string>? shortNames = null)
    {
        string opener = endingNation.HasValue
            ? $"Game over! {FormatNation(endingNation.Value)} reached {GameConstants.MaxPowerPoints} power."
            : "Game over!";

        if (rankedStandings == null || rankedStandings.Count == 0)
            return new SpeechLine(opener, SpeechPriority.High);

        string first = FormatPlayer(rankedStandings[0].PlayerName, shortNames);
        int score1 = rankedStandings[0].Score;

        if (rankedStandings.Count == 1)
            return new SpeechLine($"{opener} {first} wins with {score1} points!", SpeechPriority.High);

        string second = FormatPlayer(rankedStandings[1].PlayerName, shortNames);
        int score2 = rankedStandings[1].Score;
        bool tiedForFirst = score1 == score2;

        if (rankedStandings.Count == 2)
        {
            string summary = tiedForFirst
                ? $"{first} wins on tiebreaker with {score1} points over {second}."
                : $"{first} wins with {score1} points over {second} with {score2}.";
            return new SpeechLine($"{opener} {summary}", SpeechPriority.High);
        }

        string third = FormatPlayer(rankedStandings[2].PlayerName, shortNames);
        int score3 = rankedStandings[2].Score;
        string podium = tiedForFirst
            ? $"{first} wins on tiebreaker with {score1} points over {second}, followed by {third} with {score3}."
            : $"{first} wins with {score1} points, ahead of {second} with {score2} and {third} with {score3}.";
        return new SpeechLine($"{opener} {podium}", SpeechPriority.High);
    }

    private static bool TryParseInvestorPayment(GameActionDto action, out InvestorMetadata metadata)
    {
        metadata = Deserialize<InvestorMetadata>(action.Metadata)!;
        return metadata != null;
    }

    private static bool IsCoalescableInterestType(string? type) =>
        type is "InterestPaid" or "InterestPartial" or "UnableToPay";

    private static string FormatInterestFragment(InvestorMetadata inv, IReadOnlyDictionary<string, string>? shortNames)
    {
        string payee = FormatPlayer(inv.PayeeName, shortNames);
        return inv.Type switch
        {
            "InterestPaid" => $"{inv.PaidAmount ?? 0} to {payee}",
            "InterestPartial" => $"{inv.PaidAmount ?? 0} of {inv.ExpectedAmount ?? 0} to {payee}",
            "UnableToPay" => $"none to {payee}",
            _ => string.Empty
        };
    }

    private static string FormatSingleInterest(InvestorMetadata inv, IReadOnlyDictionary<string, string>? shortNames)
    {
        string payee = FormatPlayer(inv.PayeeName, shortNames);
        return inv.Type switch
        {
            "InterestPaid" => $"pays {payee} {inv.PaidAmount ?? 0} million.",
            "InterestPartial" => $"pays {payee} {inv.PaidAmount ?? 0} of {inv.ExpectedAmount ?? 0} million.",
            "UnableToPay" => $"cannot pay {payee}.",
            _ => string.Empty
        };
    }

    private static string FormatPlayer(string? rawName, IReadOnlyDictionary<string, string>? shortNames)
    {
        if (string.IsNullOrWhiteSpace(rawName) || string.Equals(rawName, GameConstants.SystemPlayerName, StringComparison.Ordinal))
            return string.Empty;

        if (shortNames != null && shortNames.TryGetValue(rawName, out var mapped) && !string.IsNullOrWhiteSpace(mapped))
            return mapped;

        return CleanSpeakerName(rawName);
    }

    private static string CleanSpeakerName(string rawName)
    {
        string trimmed = rawName.Trim();
        if (trimmed.StartsWith("Bot ", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 4)
        {
            trimmed = trimmed[4..].Trim();
        }
        int parenIdx = trimmed.IndexOf(" (", StringComparison.Ordinal);
        if (parenIdx > 0 && trimmed.EndsWith(')'))
        {
            trimmed = trimmed[..parenIdx].Trim();
        }
        return trimmed;
    }

    private static string FormatNation(Nation nation) => nation.ToString();

    private static string FormatNationString(string? nationName)
    {
        if (string.IsNullOrWhiteSpace(nationName)) return string.Empty;
        return Enum.TryParse<Nation>(nationName, ignoreCase: true, out var parsed)
            ? FormatNation(parsed)
            : nationName;
    }

    private static string FormatNationList(string joined)
    {
        var parts = joined.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => FormatNationString(p.Trim()));
        return string.Join(" and ", parts);
    }

    private static string FormatTerritory(string territoryId)
    {
        if (string.IsNullOrWhiteSpace(territoryId)) return string.Empty;
        return TerritoryNamesById.TryGetValue(territoryId, out var name) ? name : territoryId;
    }

    private static string FormatUnit(UnitType? unitType) => unitType == UnitType.Fleet ? "fleet" : "army";

    private static string WithIndefiniteArticle(string noun) =>
        noun.StartsWith("a", StringComparison.OrdinalIgnoreCase) ? $"an {noun}" : $"a {noun}";

    private static T? Deserialize<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }
}
