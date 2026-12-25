using System;
using System.ComponentModel.DataAnnotations;
using Imperial2030.Shared.Constants;

namespace Imperial2030.Server.Models;

/// <summary>
/// Materialized per-player (or per-bot-type) ranking aggregates maintained incrementally whenever a
/// game finishes, is deleted, or a player renames. Enables O(log N) indexed leaderboard slicing and
/// current-user rank calculation at 1,000,000+ users without scanning Games/Players/Bonds.
/// </summary>
public class PlayerRankingStat
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>ASP.NET Identity UserId for human players, or BotType (e.g. "RL-9") for bots.</summary>
    [Required]
    [MaxLength(GameConstants.MaxRankingPlayerKeyLength)]
    public string PlayerKey { get; set; } = string.Empty;

    public bool IsBot { get; set; }

    /// <summary>
    /// False for aggregates across all finished games; true for aggregates excluding forked games.
    /// </summary>
    public bool ExcludesForked { get; set; }

    [Required]
    [MaxLength(GameConstants.MaxRankingDisplayNameLength)]
    public string DisplayName { get; set; } = string.Empty;

    public int GamesPlayed { get; set; }
    public int Wins { get; set; }
    public double WinRate { get; set; }

    /// <summary>Exact sum of 1-based placements across all finished games (prevents rounding drift).</summary>
    public long RankSum { get; set; }
    public double AverageRank { get; set; }

    /// <summary>Exact sum of final Victory Points across all finished games (prevents rounding drift).</summary>
    public long VpSum { get; set; }
    public double AverageVp { get; set; }

    public int BestVp { get; set; }
    public DateTime LastPlayedUtc { get; set; }

    public void RecalculateDerivedMetrics()
    {
        if (GamesPlayed <= 0)
        {
            WinRate = 0.0;
            AverageRank = 0.0;
            AverageVp = 0.0;
            return;
        }

        WinRate = Math.Round((double)Wins / GamesPlayed * 100.0, 1);
        AverageRank = Math.Round((double)RankSum / GamesPlayed, 2);
        AverageVp = Math.Round((double)VpSum / GamesPlayed, 1);
    }
}
