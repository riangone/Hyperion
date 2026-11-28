using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiChatApp.Migrations
{
    /// <inheritdoc />
    public partial class PaperTradingHoldAccount : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PaperAccounts_UserId",
                table: "PaperAccounts");

            migrationBuilder.AddColumn<decimal>(
                name: "PeakPrice",
                table: "PaperPositions",
                type: "TEXT",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<string>(
                name: "Mode",
                table: "PaperAccounts",
                type: "TEXT",
                nullable: false,
                defaultValue: "ai");

            migrationBuilder.CreateIndex(
                name: "IX_PaperAccounts_UserId_Mode",
                table: "PaperAccounts",
                columns: new[] { "UserId", "Mode" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PaperAccounts_UserId_Mode",
                table: "PaperAccounts");

            migrationBuilder.DropColumn(
                name: "PeakPrice",
                table: "PaperPositions");

            migrationBuilder.DropColumn(
                name: "Mode",
                table: "PaperAccounts");

            migrationBuilder.CreateIndex(
                name: "IX_PaperAccounts_UserId",
                table: "PaperAccounts",
                column: "UserId",
                unique: true);
        }
    }
}
