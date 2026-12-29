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

    private static bool IsSingleResolutionRondelSlot(int targetSlot) =>
        targetSlot == RondelData.TaxationSlot
        || targetSlot == RondelData.FactorySlot
        || RondelData.IsProductionSlot(targetSlot)
        || targetSlot == RondelData.ImportSlot;

    /// <summary>
    /// Stateful wrapper around <see cref="FormatBatch"/> for live games where a Rondel Move and its
    /// immediate slot resolution (Taxation, Factory, Production, Import) arrive seconds apart (e.g.
    /// due to bot turn delays). Holds a trailing single-resolution Rondel Move in
    /// <paramref name="deferredRondelMove"/> until the matching slot action, an <c>EndTurn</c>, any
    /// interrupting event (such as crossing Investor), or <paramref name="flushDeferred"/> arrives.
    /// </summary>
    public static List<SpeechLine> FormatBatchWithDeferredMove(
        IEnumerable<GameActionDto>? actions,
        ref GameActionDto? deferredRondelMove,
        IReadOnlyDictionary<string, string>? shortNames = null,
        bool keyEventsOnly = false,
        bool flushDeferred = false)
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

            if (lastSignificantIdx >= 0 && IsDeferrableRondelMove(combined[lastSignificantIdx]))
            {
                deferredRondelMove = combined[lastSignificantIdx];
                combined.RemoveAt(lastSignificantIdx);
            }
        }

        return FormatBatch(combined, shortNames, keyEventsOnly);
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
    /// - Unit move + immediate Battle and/or FlagPlacement on the destination territory
    /// - Rondel move + its immediate slot resolution (Taxation, Factory, Production, Import)
    /// - Consecutive standalone FlagPlacements for the same nation
    /// - Consecutive Investor interest payouts for the same nation
    /// </summary>
    public static List<SpeechLine> FormatBatch(
        IEnumerable<GameActionDto>? actions,
        IReadOnlyDictionary<string, string>? shortNames = null,
        bool keyEventsOnly = false)
    {
        var result = new List<SpeechLine>();
        if (actions == null) return result;

        // Strip silent End/phase/join/leave entries first so actions separated only by EndPhase
        // (e.g. MoveFleet -> AutoEndPhase -> FlagPlacement) become adjacent and aggregate cleanly.
        var ordered = actions
            .Where(a => a != null && !SilentActionTypes.Contains(a.ActionType))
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

            // 3. Aggregate MoveArmy / MoveFleet + matching Battle and/or FlagPlacement for the same
            // nation and destination territory within this maneuver block.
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
                    int flagIdx = -1;
                    FlagPlacementMetadata? flagMeta = null;

                    for (int k = i + 1; k < ordered.Count; k++)
                    {
                        if (consumed[k]) continue;
                        var candidate = ordered[k];
                        if (candidate.Nation != action.Nation || !IsManeuverBlockAction(candidate.ActionType))
                            break;

                        if (battleIdx < 0 && candidate.ActionType == "Battle" && string.IsNullOrEmpty(candidate.Message))
                        {
                            var bm = Deserialize<ActionMetadata>(candidate.Metadata);
                            if (bm != null && bm.IsResponse != true
                                && string.Equals(bm.TerritoryId, moveMeta.ToTerritoryId, StringComparison.OrdinalIgnoreCase))
                            {
                                battleIdx = k;
                                battleMeta = bm;
                            }
                        }
                        else if (flagIdx < 0 && candidate.ActionType == "FlagPlacement" && string.IsNullOrEmpty(candidate.Message))
                        {
                            var fm = Deserialize<FlagPlacementMetadata>(candidate.Metadata);
                            if (fm != null && string.Equals(fm.TerritoryId, moveMeta.ToTerritoryId, StringComparison.OrdinalIgnoreCase))
                            {
                                flagIdx = k;
                                flagMeta = fm;
                            }
                        }

                        if (battleIdx >= 0 && flagIdx >= 0) break;
                    }

                    if (battleMeta != null || flagMeta != null)
                    {
                        consumed[i] = true;
                        if (battleIdx >= 0) consumed[battleIdx] = true;
                        if (flagIdx >= 0) consumed[flagIdx] = true;
                        result.Add(FormatAggregatedMove(action, moveMeta, battleMeta, flagMeta));
                        continue;
                    }
                }
            }

            // 4. Coalesce consecutive standalone unowned FlagPlacements for the same nation
            // (e.g. "Russia captures Ukraine and Turkey.").
            if (action.ActionType == "FlagPlacement" && string.IsNullOrEmpty(action.Message) && action.Nation.HasValue)
            {
                var firstFlag = Deserialize<FlagPlacementMetadata>(action.Metadata);
                if (firstFlag != null && !string.IsNullOrEmpty(firstFlag.TerritoryId) && !firstFlag.OldController.HasValue)
                {
                    var captured = new List<string> { FormatTerritory(firstFlag.TerritoryId) };
                    consumed[i] = true;
                    for (int k = i + 1; k < ordered.Count; k++)
                    {
                        if (consumed[k]) continue;
                        var next = ordered[k];
                        if (next.ActionType != "FlagPlacement" || !string.IsNullOrEmpty(next.Message) || next.Nation != action.Nation)
                            break;
                        var nextFlag = Deserialize<FlagPlacementMetadata>(next.Metadata);
                        if (nextFlag == null || string.IsNullOrEmpty(nextFlag.TerritoryId) || nextFlag.OldController.HasValue)
                            break;
                        consumed[k] = true;
                        captured.Add(FormatTerritory(nextFlag.TerritoryId));
                    }

                    string subject = FormatNation(action.Nation.Value);
                    result.Add(new SpeechLine($"{subject} captures {JoinNaturalList(captured)}.", SpeechPriority.Normal));
                    continue;
                }
            }

            consumed[i] = true;
            var line = FormatSingle(action, shortNames, keyEventsOnly);
            if (line != null && !string.IsNullOrWhiteSpace(line.Text))
            {
                result.Add(line);
            }
        }

        return result;
    }

    private static bool IsManeuverBlockAction(string actionType) =>
        actionType is "MoveArmy" or "MoveFleet" or "Battle" or "BattleResponse" or "AllPartiesPeace"
            or "FlagPlacement" or "ToggleHostility" or "DestroyFactory";

    private static bool DoesActionMatchRondelSlot(string actionType, int targetSlot) =>
        (targetSlot == RondelData.TaxationSlot && actionType == "Taxation")
        || (targetSlot == RondelData.FactorySlot && actionType == "Factory")
        || (RondelData.IsProductionSlot(targetSlot) && actionType == "Production")
        || (targetSlot == RondelData.ImportSlot && actionType == "Import");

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

    private static SpeechLine FormatAggregatedMove(
        GameActionDto moveAction,
        ActionMetadata moveMeta,
        ActionMetadata? battleMeta,
        FlagPlacementMetadata? flagMeta)
    {
        string subject = FormatNation(moveAction.Nation!.Value);
        string unitWord = moveAction.ActionType == "MoveFleet" ? "fleet" : "army";
        string unitPhrase = moveMeta.IsHostileMove == true
            ? $"a hostile {unitWord}"
            : WithIndefiniteArticle(unitWord);
        string from = FormatTerritory(moveMeta.FromTerritoryId!);
        string to = FormatTerritory(moveMeta.ToTerritoryId!);

        if (battleMeta != null)
        {
            string def = battleMeta.DefenderNation.HasValue ? FormatNation(battleMeta.DefenderNation.Value) : "enemy";
            string battleClause = $"destroys {def}'s {FormatUnit(battleMeta.DefenderUnitType)}";
            if (flagMeta != null)
            {
                string takeClause = flagMeta.OldController.HasValue
                    ? $"takes it from {FormatNation(flagMeta.OldController.Value)}"
                    : "captures it";
                return new SpeechLine(
                    $"{subject} moves {WithIndefiniteArticle(unitWord)} from {from} to {to}, {battleClause}, and {takeClause}!",
                    SpeechPriority.High);
            }
            return new SpeechLine(
                $"{subject} moves {WithIndefiniteArticle(unitWord)} from {from} to {to} and {battleClause}!",
                SpeechPriority.High);
        }

        if (flagMeta != null)
        {
            if (flagMeta.OldController.HasValue)
            {
                return new SpeechLine(
                    $"{subject} moves {unitPhrase} from {from} to take {to} from {FormatNation(flagMeta.OldController.Value)}.",
                    SpeechPriority.High);
            }
            return new SpeechLine(
                $"{subject} moves {unitPhrase} from {from} to capture {to}.",
                SpeechPriority.Normal);
        }

        return new SpeechLine($"{subject} moves {unitPhrase} from {from} to {to}.", SpeechPriority.Normal);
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
        bool keyEventsOnly = false)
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
                    return new SpeechLine($"{subject}'s {unit} holds {to}.", SpeechPriority.Normal);
                }

                if (!string.IsNullOrEmpty(meta.DefendersStr))
                {
                    string stanceUnit = meta.IsHostileMove == true ? $"a hostile {unit}" : $"a peaceful {unit}";
                    return new SpeechLine($"{subject} moves {stanceUnit} to {to}, awaiting {FormatNationList(meta.DefendersStr)}.", SpeechPriority.High);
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
                var meta = Deserialize<ActionMetadata>(action.Metadata);
                if (meta?.TerritoryId == null) return null;
                string responder = !string.IsNullOrEmpty(meta.RespondingNationStr)
                    ? FormatNationList(meta.RespondingNationStr)
                    : nationStr;
                return new SpeechLine($"{responder} agrees to peace in {FormatTerritory(meta.TerritoryId)}.", SpeechPriority.Normal);
            }

            case "AllPartiesPeace":
            {
                var meta = Deserialize<ActionMetadata>(action.Metadata);
                if (meta?.TerritoryId == null) return null;
                return new SpeechLine($"Peace agreed in {FormatTerritory(meta.TerritoryId)}.", SpeechPriority.Normal);
            }

            case "FlagPlacement":
            {
                var meta = Deserialize<FlagPlacementMetadata>(action.Metadata);
                if (meta?.TerritoryId == null) return null;
                string subject = !string.IsNullOrEmpty(nationStr) ? nationStr : playerStr;
                string territory = FormatTerritory(meta.TerritoryId);
                return meta.OldController.HasValue
                    ? new SpeechLine($"{subject} takes {territory} from {FormatNation(meta.OldController.Value)}.", SpeechPriority.High)
                    : new SpeechLine($"{subject} captures {territory}.", SpeechPriority.Normal);
            }

            case "ToggleHostility":
            {
                if (keyEventsOnly) return null;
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
