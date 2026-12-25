using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Imperial2030.Server.Migrations.PostgresMigrations
{
    /// <inheritdoc />
    public partial class AddForkedRankingFilter : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PlayerRankingStats_IsBot_BestVp",
                table: "PlayerRankingStats");

            migrationBuilder.DropIndex(
                name: "IX_PlayerRankingStats_IsBot_DisplayName",
                table: "PlayerRankingStats");

            migrationBuilder.DropIndex(
                name: "IX_PlayerRankingStats_IsBot_PlayerKey",
                table: "PlayerRankingStats");

            migrationBuilder.DropIndex(
                name: "IX_PlayerRankingStats_Leaderboard",
                table: "PlayerRankingStats");

            migrationBuilder.AddColumn<bool>(
                name: "ExcludesForked",
                table: "PlayerRankingStats",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsForked",
                table: "Games",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_PlayerRankingStats_IsBot_ExcludesForked_BestVp",
                table: "PlayerRankingStats",
                columns: new[] { "IsBot", "ExcludesForked", "BestVp" },
                descending: new[] { false, false, true });

            migrationBuilder.CreateIndex(
                name: "IX_PlayerRankingStats_IsBot_ExcludesForked_DisplayName",
                table: "PlayerRankingStats",
                columns: new[] { "IsBot", "ExcludesForked", "DisplayName" });

            migrationBuilder.CreateIndex(
                name: "IX_PlayerRankingStats_IsBot_ExcludesForked_PlayerKey",
                table: "PlayerRankingStats",
                columns: new[] { "IsBot", "ExcludesForked", "PlayerKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlayerRankingStats_Leaderboard",
                table: "PlayerRankingStats",
                columns: new[] { "IsBot", "ExcludesForked", "Wins", "WinRate", "AverageRank", "AverageVp", "DisplayName" },
                descending: new[] { false, false, true, true, false, true, false });

            migrationBuilder.CreateIndex(
                name: "IX_Games_Status_IsForked",
                table: "Games",
                columns: new[] { "Status", "IsForked" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PlayerRankingStats_IsBot_ExcludesForked_BestVp",
                table: "PlayerRankingStats");

            migrationBuilder.DropIndex(
                name: "IX_PlayerRankingStats_IsBot_ExcludesForked_DisplayName",
                table: "PlayerRankingStats");

            migrationBuilder.DropIndex(
                name: "IX_PlayerRankingStats_IsBot_ExcludesForked_PlayerKey",
                table: "PlayerRankingStats");

            migrationBuilder.DropIndex(
                name: "IX_PlayerRankingStats_Leaderboard",
                table: "PlayerRankingStats");

            migrationBuilder.DropIndex(
                name: "IX_Games_Status_IsForked",
                table: "Games");

            migrationBuilder.DropColumn(
                name: "ExcludesForked",
                table: "PlayerRankingStats");

            migrationBuilder.DropColumn(
                name: "IsForked",
                table: "Games");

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
        }
    }
}
