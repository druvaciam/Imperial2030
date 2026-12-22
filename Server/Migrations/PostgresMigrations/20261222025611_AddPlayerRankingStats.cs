using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Imperial2030.Server.Migrations.PostgresMigrations
{
    /// <inheritdoc />
    public partial class AddPlayerRankingStats : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsRankingProcessed",
                table: "Games",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "PlayerRankingStats",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PlayerKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    IsBot = table.Column<bool>(type: "boolean", nullable: false),
                    DisplayName = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    GamesPlayed = table.Column<int>(type: "integer", nullable: false),
                    Wins = table.Column<int>(type: "integer", nullable: false),
                    WinRate = table.Column<double>(type: "double precision", nullable: false),
                    RankSum = table.Column<long>(type: "bigint", nullable: false),
                    AverageRank = table.Column<double>(type: "double precision", nullable: false),
                    VpSum = table.Column<long>(type: "bigint", nullable: false),
                    AverageVp = table.Column<double>(type: "double precision", nullable: false),
                    BestVp = table.Column<int>(type: "integer", nullable: false),
                    LastPlayedUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlayerRankingStats", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Games_Status_IsRankingProcessed",
                table: "Games",
                columns: new[] { "Status", "IsRankingProcessed" });

            migrationBuilder.CreateIndex(
                name: "IX_PlayerRankingStats_IsBot_BestVp",
                table: "PlayerRankingStats",
                columns: new[] { "IsBot", "BestVp" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "IX_PlayerRankingStats_IsBot_DisplayName",
                table: "PlayerRankingStats",
                columns: new[] { "IsBot", "DisplayName" });

            migrationBuilder.CreateIndex(
                name: "IX_PlayerRankingStats_IsBot_PlayerKey",
                table: "PlayerRankingStats",
                columns: new[] { "IsBot", "PlayerKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlayerRankingStats_Leaderboard",
                table: "PlayerRankingStats",
                columns: new[] { "IsBot", "Wins", "WinRate", "AverageRank", "AverageVp", "DisplayName" },
                descending: new[] { false, true, true, false, true, false });

            // Trigram GIN index accelerates full substring ILIKE '%term%' player name searches at 1M+ rows.
            migrationBuilder.Sql("CREATE EXTENSION IF NOT EXISTS pg_trgm;");
            migrationBuilder.Sql("CREATE INDEX IF NOT EXISTS \"IX_PlayerRankingStats_DisplayName_Trgm\" ON \"PlayerRankingStats\" USING gin (\"DisplayName\" gin_trgm_ops);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX IF EXISTS \"IX_PlayerRankingStats_DisplayName_Trgm\";");

            migrationBuilder.DropTable(
                name: "PlayerRankingStats");

            migrationBuilder.DropIndex(
                name: "IX_Games_Status_IsRankingProcessed",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "IsRankingProcessed",
                table: "Games");
        }
    }
}
