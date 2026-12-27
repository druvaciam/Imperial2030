using Imperial2030.Shared.Models;

namespace Imperial2030.Shared.Helpers;

public enum PlayerBadgeShape
{
    Diamond = 0,
    Circle = 1,
    Hexagon = 2,
    Square = 3,
    Triangle = 4,
    Shield = 5
}

public sealed record PlayerBadge(
    int SeatIndex,
    string Color,
    string Monogram,
    PlayerBadgeShape Shape,
    string ShortName);

/// <summary>
/// Assigns each seated player a deterministic visual badge (high-contrast color, geometric shape,
/// collision-free 2-char monogram, and compact display name) so the sidebar Players list, the
/// compact map HUD, and the 6 bottom Nation Cards on the map link players to controlled nations
/// at a glance.
/// </summary>
public static class PlayerBadgeHelper
{
    public const string BadgeFillColor = "#141824";
    public const double TriangleMonogramOffsetY = 1.8;

    private static readonly string[] PaletteColors =
    {
        "#22d3ee", // Seat 0: Cyan
        "#fbbf24", // Seat 1: Amber Gold
        "#fb7185", // Seat 2: Coral Rose
        "#4ade80", // Seat 3: Emerald
        "#c084fc", // Seat 4: Violet
        "#fb923c", // Seat 5: Orange
    };

    private static readonly PlayerBadgeShape[] PaletteShapes =
    {
        PlayerBadgeShape.Diamond,
        PlayerBadgeShape.Circle,
        PlayerBadgeShape.Hexagon,
        PlayerBadgeShape.Square,
        PlayerBadgeShape.Triangle,
        PlayerBadgeShape.Shield,
    };

    /// <summary>
    /// Normalized 24x24 SVG polygon points / path data for each badge shape (centered at 12,12).
    /// Used identically by both inline HTML badges and SVG overlays on the 1200x841 board map.
    /// </summary>
    public const string DiamondPoints = "12,1.5 22.5,12 12,22.5 1.5,12";
    public const string HexagonPoints = "12,1.5 21.1,6.75 21.1,17.25 12,22.5 2.9,17.25 2.9,6.75";
    public const string TrianglePoints = "12,1.8 22.4,20.8 1.6,20.8";
    public const string ShieldPath = "M12,1.5 L21.5,5.2 V12.4 C21.5,17.8 17.2,21.2 12,22.8 C6.8,21.2 2.5,17.8 2.5,12.4 V5.2 Z";

    public static Dictionary<Guid, PlayerBadge> BuildMap(IEnumerable<PlayerDto>? players)
    {
        var result = new Dictionary<Guid, PlayerBadge>();
        if (players == null) return result;

        // Deterministic ordering matching GameRoom's Players panel (OrderBy(p => p.Id)).
        var ordered = players.OrderBy(p => p.Id).ToList();

        // Precompute stripped display names so we only drop parentheticals like "(RL-10)" when the
        // remaining short name is unique among seated players.
        var strippedNames = ordered.Select(p => StripBotPrefix(p.UserName)).ToList();
        var baseNames = strippedNames.Select(StripTrailingParenthetical).ToList();
        var baseNameCounts = baseNames
            .GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var usedMonograms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < ordered.Count; i++)
        {
            var player = ordered[i];
            string color = PaletteColors[i % PaletteColors.Length];
            var shape = PaletteShapes[i % PaletteShapes.Length];

            string shortName = baseNameCounts.TryGetValue(baseNames[i], out int count) && count == 1
                ? baseNames[i]
                : strippedNames[i];

            string monogram = BuildUniqueMonogram(baseNames[i], i, usedMonograms);
            usedMonograms.Add(monogram);

            result[player.Id] = new PlayerBadge(i, color, monogram, shape, shortName);
        }

        return result;
    }

    private static string StripBotPrefix(string? rawName)
    {
        string trimmed = (rawName ?? string.Empty).Trim();
        if (trimmed.StartsWith("Bot ", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 4)
        {
            string rest = trimmed[4..].Trim();
            if (!string.IsNullOrEmpty(rest)) return rest;
        }
        return string.IsNullOrEmpty(trimmed) ? "?" : trimmed;
    }

    private static string StripTrailingParenthetical(string name)
    {
        int parenIdx = name.IndexOf(" (", StringComparison.Ordinal);
        if (parenIdx > 0 && name.EndsWith(')'))
        {
            string prefix = name[..parenIdx].Trim();
            if (!string.IsNullOrEmpty(prefix)) return prefix;
        }
        return name;
    }

    private static string BuildUniqueMonogram(string name, int seatIndex, HashSet<string> usedMonograms)
    {
        string candidate = ExtractBaseMonogram(name, seatIndex);
        if (!usedMonograms.Contains(candidate)) return candidate;

        // Disambiguate collisions using the 1-based seat number while keeping 2 characters max.
        string seatDigit = (seatIndex + 1).ToString();
        string firstChar = candidate.Length > 0 ? candidate[..1] : "P";
        string numbered = $"{firstChar}{seatDigit}";
        if (!usedMonograms.Contains(numbered)) return numbered;

        return $"P{seatDigit}";
    }

    private static string ExtractBaseMonogram(string name, int seatIndex)
    {
        var words = name
            .Split(new[] { ' ', '_', '-', '.' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string(w.Where(char.IsLetterOrDigit).ToArray()))
            .Where(w => w.Length > 0)
            .ToList();

        if (words.Count == 0) return $"P{seatIndex + 1}";

        if (words.Count >= 2)
        {
            return $"{char.ToUpperInvariant(words[0][0])}{char.ToUpperInvariant(words[1][0])}";
        }

        string single = words[0];
        if (single.Length >= 2)
        {
            // Keep trailing digit for names like "player1" -> "P1" so numbered human accounts stay distinct.
            char last = single[^1];
            if (char.IsDigit(last) && char.IsLetter(single[0]))
            {
                return $"{char.ToUpperInvariant(single[0])}{last}";
            }
            return $"{char.ToUpperInvariant(single[0])}{char.ToUpperInvariant(single[1])}";
        }

        return char.ToUpperInvariant(single[0]).ToString();
    }
}
