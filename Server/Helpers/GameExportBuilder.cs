using System.Text.Json;
using Imperial2030.Server.Models;
using Imperial2030.Shared.Models;

namespace Imperial2030.Server.Helpers;

/// <summary>
/// The file the game's Export button downloads and its Import reads back: the game's action log, in
/// order. Shared by GamesController.ExportGame and the training server (halted sessions, recorded
/// evaluation games), so every export imports the same way.
/// </summary>
public static class GameExportBuilder
{
    public static GameExportDto Build(Game game) => new()
    {
        FormatVersion = 1,
        OriginalGameId = game.Id,
        OriginalGameName = game.Name,
        ExportedAt = DateTime.UtcNow,
        Actions = game.Actions
            .OrderBy(a => a.OrderIndex).ThenBy(a => a.Timestamp)
            .Select(a => new GameActionDto
            {
                Id = a.Id,
                OrderIndex = a.OrderIndex,
                Timestamp = a.Timestamp,
                PlayerName = a.PlayerName,
                Nation = a.Nation,
                ActionType = a.ActionType,
                Message = a.Message,
                Metadata = a.Metadata ?? string.Empty
            }).ToList()
    };

    public static string ToJson(Game game) =>
        JsonSerializer.Serialize(Build(game), new JsonSerializerOptions { WriteIndented = true });
}
