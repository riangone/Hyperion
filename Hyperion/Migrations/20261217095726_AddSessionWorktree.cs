using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hyperion.Migrations
{
    /// <inheritdoc />
    public partial class AddSessionWorktree : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BranchName",
                table: "ChatSessions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WorktreePath",
                table: "ChatSessions",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BranchName",
                table: "ChatSessions");

            migrationBuilder.DropColumn(
                name: "WorktreePath",
                table: "ChatSessions");
        }
    }
}
