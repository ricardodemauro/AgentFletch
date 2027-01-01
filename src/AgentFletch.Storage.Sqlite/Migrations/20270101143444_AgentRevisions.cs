using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentFletch.Storage.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AgentRevisions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AgentRevisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false),
                    Binding = table.Column<string>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    Instructions = table.Column<string>(type: "TEXT", nullable: false),
                    ProfileId = table.Column<string>(type: "TEXT", nullable: false),
                    Archived = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentRevisions", x => new { x.Id, x.Revision });
                });

            migrationBuilder.CreateIndex(
                name: "IX_AgentRevisions_Binding",
                table: "AgentRevisions",
                column: "Binding",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("Agent revisions are forward-only. Restore a consistent pre-migration backup.");
    }
}
