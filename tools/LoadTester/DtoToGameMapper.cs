using Imperial2030.Server.Models;
using Imperial2030.Shared.Models;

namespace Imperial2030.LoadTester;

/// <summary>
/// Reconstructs an in-memory <see cref="Game"/> graph from a REST <see cref="GameDetailDto"/>
/// so local <see cref="Imperial2030.Server.Services.Bots.Strategies.RLBotStrategy"/> and engine
/// legality helpers operate on the exact state representation the ONNX model was trained on.
/// </summary>
public static class DtoToGameMapper
{
    public static int DeriveTurnCount(GameDetailDto dto)
    {
        if (dto.TurnCount > 0) return dto.TurnCount;
        if (dto.Actions == null || dto.Actions.Count == 0) return 0;
        return dto.Actions.Count(a => a.ActionType is "EndTurn" or "Taxation");
    }

    public static Game Map(GameDetailDto dto, string localModelType = LoadTestConfig.DefaultModelName)
    {
        var game = new Game
        {
            Id = dto.Id,
            Name = dto.Name,
            Status = dto.Status,
            CreatedAt = dto.CreatedAt,
            FinishedAt = dto.FinishedAt,
            MaxPlayers = dto.MaxPlayers,
            IsPrivate = dto.IsPrivate,
            JoinCode = dto.JoinCode,
            TurnCount = DeriveTurnCount(dto),
            CurrentTurnNation = dto.CurrentTurnNation,
            VariantBonusOnlyForTaxIncreases = dto.VariantBonusOnlyForTaxIncreases,
            WinnerName = dto.WinnerName,
            IsPaused = dto.IsPaused,
            InvestorCardHolderId = dto.InvestorCardHolderId,
            IsInvestorTurn = dto.IsInvestorTurn,
            ActingPlayerId = dto.ActingPlayerId,
            CurrentManeuverPhase = dto.ManeuverState?.Phase ?? ManeuverPhase.None,
            PendingBattleTerritoryId = dto.PendingBattleTerritoryId,
            PendingBattleAggressorNation = dto.PendingBattleAggressorNation,
            PendingBattleDefenders = dto.PendingBattleDefenders?.ToList() ?? new List<Nation>(),
            PendingSwissBankForceNation = dto.PendingSwissBankForceNation,
            PendingSwissBankResponders = dto.PendingSwissBankResponders?.ToList() ?? new List<Guid>()
        };

        var playersById = new Dictionary<Guid, Player>(dto.Players.Count);
        foreach (var pDto in dto.Players)
        {
            var player = new Player
            {
                Id = pDto.Id,
                GameId = dto.Id,
                UserId = pDto.IsBot ? null : pDto.UserId,
                IsHost = pDto.IsHost,
                Cash = pDto.Cash,
                IsBot = pDto.IsBot,
                BotName = pDto.UserName,
                BotType = pDto.IsBot ? ExtractBotType(pDto.UserName) : localModelType
            };
            game.Players.Add(player);
            playersById[player.Id] = player;

            foreach (var bDto in pDto.Bonds)
            {
                game.Bonds.Add(new Bond
                {
                    Id = bDto.Id,
                    GameId = dto.Id,
                    Nation = bDto.Nation,
                    Cost = bDto.Cost,
                    Interest = bDto.Interest,
                    HolderId = player.Id,
                    Holder = player
                });
            }
        }

        foreach (var bDto in dto.AvailableBonds)
        {
            game.Bonds.Add(new Bond
            {
                Id = bDto.Id,
                GameId = dto.Id,
                Nation = bDto.Nation,
                Cost = bDto.Cost,
                Interest = bDto.Interest,
                HolderId = null,
                Holder = null
            });
        }

        foreach (var nsDto in dto.NationStates)
        {
            playersById.TryGetValue(nsDto.ControllerId ?? Guid.Empty, out var controller);
            game.NationStates.Add(new NationState
            {
                Id = Guid.NewGuid(),
                GameId = dto.Id,
                Nation = nsDto.Nation,
                Treasury = nsDto.Treasury,
                Power = nsDto.Power,
                RondelPosition = nsDto.RondelPosition,
                ControllerId = nsDto.ControllerId,
                Controller = controller,
                HasBuiltThisTurn = nsDto.HasBuiltThisTurn,
                TaxRevenue = nsDto.TaxRevenue,
                PreviousTaxRevenue = nsDto.PreviousTaxRevenue,
                HasMovedThisTurn = nsDto.HasMovedThisTurn,
                HasProducedThisTurn = nsDto.HasProducedThisTurn,
                HasImportedThisTurn = nsDto.HasImportedThisTurn
            });
        }

        foreach (var tDto in dto.Territories)
        {
            game.TerritoryStates.Add(new TerritoryState
            {
                Id = Guid.NewGuid(),
                GameId = dto.Id,
                TerritoryId = tDto.TerritoryId,
                HasFactory = tDto.HasFactory,
                Controller = tDto.Controller
            });
        }

        foreach (var u in dto.Units)
        {
            // Clone so local simulation (e.g., ImportEngine.PlaceOne) never mutates the DTO list.
            game.Units.Add(new Unit
            {
                Id = u.Id,
                GameId = dto.Id,
                Nation = u.Nation,
                UnitType = u.UnitType,
                TerritoryId = u.TerritoryId,
                IsHostile = u.IsHostile,
                HasMoved = u.HasMoved,
                HasConvoyed = u.HasConvoyed
            });
        }

        return game;
    }

    private static string ExtractBotType(string userName)
    {
        int open = userName.LastIndexOf('(');
        int close = userName.LastIndexOf(')');
        if (open >= 0 && close > open + 1)
        {
            return userName.Substring(open + 1, close - open - 1).Trim();
        }
        return "Default";
    }
}
