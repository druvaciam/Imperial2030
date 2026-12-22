namespace Imperial2030.Shared.Constants;

public static class GameConstants
{
    // Player-name recorded on a logged GameAction when it has no single human/bot actor to attribute to
    // (a purely system-computed consequence) or when the real identity couldn't be resolved. Centralized
    // here instead of scattered "System" string literals so every read site (GameReplayService's actor
    // resolution, diagnostics, UI) agrees on the exact value.
    public const string SystemPlayerName = "System";

    // Maximum persisted length of Game.Name, mirrored by its [MaxLength] attribute. Referenced rather than
    // repeated as a literal so the import-time name builder (GamesController.BuildImportedGameName, which
    // has to truncate to fit) can't drift out of sync with the column and start failing inserts.
    public const int MaxGameNameLength = 50;

    // Imperial-2030-Rules.pdf p.4: "2 to 6 players" (6 nation flag cards).
    public const int MinPlayers = 2;
    public const int MaxPlayers = 6;

    // A nation reaching this many power points ends the game immediately (Imperial 2030 rules, "Object of
    // the Game / End of the Game"), and it is also the top of the scoring track, so power is clamped here.
    public const int MaxPowerPoints = 25;

    /// <summary>
    /// What one factory costs to build, in millions. Imperial-2030-Rules.pdf p.7: "The nation pays 5
    /// million into the bank and the appropriate factory is placed on the game board in the chosen city."
    ///
    /// Shared because it was previously written out three times - a local const in GamesController, a
    /// private const in TcpTrainingServer (where the RL reward tiers are derived from it), and a bare 5
    /// in BotService's affordability check. Three copies of a rulebook number is three chances to change
    /// two of them.
    /// </summary>
    public const int FactoryCost = 5;

    /// <summary>
    /// What one imported unit costs, in millions. Imperial-2030-Rules.pdf p.8: a nation may buy up to
    /// three units at 1 million each on the Import space.
    /// </summary>
    public const int ImportUnitCost = 1;

    /// <summary>How many units one Import action may buy. Same p.8 sentence: "up to three units".</summary>
    public const int MaxImportUnits = 3;

    // Role claim carried by tokens from AuthController.GuestLogin. A guest is a throwaway identity with no
    // backing ApplicationUser row, so it may browse and spectate but not create or join games.
    //
    // Centralized because this one string is load-bearing in two places that MUST agree: Program.cs's
    // OnTokenValidated skips its user-store existence check for this role (a guest has no row to find),
    // and every `User.IsInRole(...)` gate in GamesController refuses guest writes. When these were
    // separate "Guest" literals and only one side knew about the role, guest tokens authenticated
    // nowhere and the authorization gates became unreachable.
    public const string GuestRole = "Guest";

    /// <summary>
    /// Authorization policy for endpoints no guest may reach. Applied wholesale to ManeuverController,
    /// whose every action is a game move; GamesController stays per-action, because some of its endpoints
    /// (browsing the lobby) are deliberately open to guests.
    /// </summary>
    public const string NotGuestPolicy = "NotGuest";

    // Lobby pagination bounds. DefaultLobbyPageSize (24) divides evenly across the 1-, 2-, 3-, and 4-column
    // Bootstrap card grids in Lobby.razor so full pages never leave a ragged trailing row.
    public const int DefaultLobbyPageSize = 24;
    public const int MaxLobbyPageSize = 100;

    // Hard row cap on the legacy unpaged [AllowAnonymous] GET /api/games endpoint so a single call
    // cannot scan or serialize tens of thousands of rows with correlated subqueries.
    public const int MaxUnpagedGamesLimit = 200;

    // Bounded length for Game.Status (stored via enum-to-string conversion). SQL Server refuses to index
    // nvarchar(max) columns, so bounding the column enables the (Status, CreatedAt) composite index.
    public const int MaxGameStatusLength = 32;

    // Structured HubException prefixes returned by GameHub.JoinGameGroup when hardware-scaled
    // live-spectator limits are reached, parsed by GameRoom.razor for localized user feedback.
    public const string ObserverLimitGamePrefix = "OBSERVER_LIMIT_GAME:";
    public const string ObserverLimitServerPrefix = "OBSERVER_LIMIT_SERVER:";

    // Bot-type alias pointing to the server's currently designated strongest RL ONNX model
    // (selected by default in the game lobby UI and used as a fallback when an in-progress
    // game references an RL model no longer present on the server).
    public const string BestRlBotType = "RL-Best";

    // Account management & external authentication constants shared across Client and Server.
    public const int MaxUserNameLength = 50;
    public const string GoogleLoginProvider = "Google";

    // Rankings dashboard slicing & materialized-stat column bounds.
    public const int DefaultRankingsSliceSize = 50;
    public const int MaxRankingsSliceSize = 100;
    public const int MaxRankingPlayerKeyLength = 128;
    public const int MaxRankingDisplayNameLength = 64;
}
