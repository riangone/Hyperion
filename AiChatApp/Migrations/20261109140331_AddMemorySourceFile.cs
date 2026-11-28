using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiChatApp.Migrations
{
    /// <inheritdoc />
    public partial class AddMemorySourceFile : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SourceFile",
                table: "LongTermMemories",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_LongTermMemories_UserId_SourceFile",
                table: "LongTermMemories",
                columns: new[] { "UserId", "SourceFile" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_LongTermMemories_UserId_SourceFile",
                table: "LongTermMemories");

            migrationBuilder.DropColumn(
                name: "SourceFile",
                table: "LongTermMemories");
        }
    }
}
