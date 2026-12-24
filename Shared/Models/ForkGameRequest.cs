using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using Imperial2030.Shared.Constants;

namespace Imperial2030.Shared.Models;

public class ForkGameRequest
{
    /// <summary>0-based index into the source game's ordered action list.</summary>
    public int ActionIndex { get; set; }

    [MaxLength(GameConstants.MaxGameNameLength)]
    public string? Name { get; set; }

    /// <summary>
    /// 0-based seating-order index the current user takes over as human host, or null to fork an all-bot game.
    /// </summary>
    public int? HumanSeatIndex { get; set; }

    /// <summary>
    /// Optional per-seat bot strategy override (keyed by 0-based seating-order index). Omitted bot seats
    /// preserve their original BotType when available or fall back to RL-Best / Default.
    /// </summary>
    public Dictionary<int, string>? SeatBotTypes { get; set; }

    public bool IsPrivate { get; set; } = false;

    /// <summary>
    /// When true, the forked game starts paused and allows other signed-in players to claim any bot seat.
    /// </summary>
    public bool AllowSeatTakeover { get; set; } = false;
}
