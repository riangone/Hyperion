using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiChatApp.Migrations
{
    /// <inheritdoc />
    public partial class PaperUsMarket : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PaperMarketNotes_UserId_Date",
                table: "PaperMarketNotes");

            migrationBuilder.DropIndex(
                name: "IX_PaperDailySummaries_UserId_Date",
                table: "PaperDailySummaries");

            migrationBuilder.DropIndex(
                name: "IX_PaperAccounts_UserId_Mode",
                table: "PaperAccounts");

            migrationBuilder.AddColumn<string>(
                name: "Market",
                table: "PaperMarketNotes",
                type: "TEXT",
                nullable: false,
                defaultValue: "JP");

            migrationBuilder.AddColumn<string>(
                name: "Market",
                table: "PaperDailySummaries",
                type: "TEXT",
                nullable: false,
                defaultValue: "JP");

            migrationBuilder.AddColumn<string>(
                name: "Market",
                table: "PaperAccounts",
                type: "TEXT",
                nullable: false,
                defaultValue: "JP");

            migrationBuilder.CreateIndex(
                name: "IX_PaperMarketNotes_UserId_Market_Date",
                table: "PaperMarketNotes",
                columns: new[] { "UserId", "Market", "Date" });

            migrationBuilder.CreateIndex(
                name: "IX_PaperDailySummaries_UserId_Market_Date",
                table: "PaperDailySummaries",
                columns: new[] { "UserId", "Market", "Date" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaperAccounts_UserId_Market_Mode",
                table: "PaperAccounts",
                columns: new[] { "UserId", "Market", "Mode" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PaperMarketNotes_UserId_Market_Date",
                table: "PaperMarketNotes");

            migrationBuilder.DropIndex(
                name: "IX_PaperDailySummaries_UserId_Market_Date",
                table: "PaperDailySummaries");

            migrationBuilder.DropIndex(
                name: "IX_PaperAccounts_UserId_Market_Mode",
                table: "PaperAccounts");

            migrationBuilder.DropColumn(
                name: "Market",
                table: "PaperMarketNotes");

            migrationBuilder.DropColumn(
                name: "Market",
                table: "PaperDailySummaries");

            migrationBuilder.DropColumn(
                name: "Market",
                table: "PaperAccounts");

            migrationBuilder.CreateIndex(
                name: "IX_PaperMarketNotes_UserId_Date",
                table: "PaperMarketNotes",
                columns: new[] { "UserId", "Date" });

            migrationBuilder.CreateIndex(
                name: "IX_PaperDailySummaries_UserId_Date",
                table: "PaperDailySummaries",
                columns: new[] { "UserId", "Date" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaperAccounts_UserId_Mode",
                table: "PaperAccounts",
                columns: new[] { "UserId", "Mode" },
                unique: true);
        }
    }
}
