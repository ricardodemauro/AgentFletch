using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentFletch.Storage.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AgentReadScope : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Selection",
                table: "AgentRevisions",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Selection",
                table: "AgentRevisions");
        }
    }
}
