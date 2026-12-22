using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Imperial2030.Server.Migrations.SqlServerMigrations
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
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "PlayerRankingStats",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PlayerKey = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    IsBot = table.Column<bool>(type: "bit", nullable: false),
                    DisplayName = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    GamesPlayed = table.Column<int>(type: "int", nullable: false),
                    Wins = table.Column<int>(type: "int", nullable: false),
                    WinRate = table.Column<double>(type: "float", nullable: false),
                    RankSum = table.Column<long>(type: "bigint", nullable: false),
                    AverageRank = table.Column<double>(type: "float", nullable: false),
                    VpSum = table.Column<long>(type: "bigint", nullable: false),
                    AverageVp = table.Column<double>(type: "float", nullable: false),
                    BestVp = table.Column<int>(type: "int", nullable: false),
                    LastPlayedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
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
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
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
