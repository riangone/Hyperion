using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiChatApp.Migrations
{
    /// <inheritdoc />
    public partial class PaperTradeTax : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "Tax",
                table: "PaperTrades",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Tax",
                table: "PaperTrades");
        }
    }
}
