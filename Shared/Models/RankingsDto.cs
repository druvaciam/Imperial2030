using System;
using System.Collections.Generic;

namespace Imperial2030.Shared.Models;

public class PlayerRankingDto
{
    public int Rank { get; set; }
    public string PlayerKey { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool IsBot { get; set; }
    public int GamesPlayed { get; set; }
    public int Wins { get; set; }
    public double WinRate { get; set; }
    public double AverageRank { get; set; }
    public double AverageVp { get; set; }
    public int BestVp { get; set; }
    public DateTime? LastPlayedUtc { get; set; }
}

public class RankingsSummaryDto
{
    public int TotalFinishedGames { get; set; }
    public int TotalRankedPlayers { get; set; }
    public int TotalRankedBots { get; set; }
    public string? TopPlayerName { get; set; }
    public int TopPlayerWins { get; set; }
    public double TopPlayerWinRate { get; set; }
    public int HighestSingleGameVp { get; set; }
    public string? HighestVpHolderName { get; set; }
    public DateTime GeneratedAtUtc { get; set; }
    public PlayerRankingDto? CurrentUserStanding { get; set; }
}

public class RankingsSliceDto
{
    public int TotalCount { get; set; }
    public int Skip { get; set; }
    public List<PlayerRankingDto> Items { get; set; } = new();
}
