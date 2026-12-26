using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentFletch.Storage.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class Handoffs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RootId",
                table: "Threads",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ContinuationOf",
                table: "Runs",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Handoffs",
                columns: table => new
                {
                    ThreadId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RunId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CallId = table.Column<string>(type: "TEXT", nullable: false),
                    FromId = table.Column<string>(type: "TEXT", nullable: false),
                    ToId = table.Column<string>(type: "TEXT", nullable: false),
                    IsReturn = table.Column<bool>(type: "INTEGER", nullable: false),
                    Ordinals = table.Column<string>(type: "TEXT", nullable: false),
                    RemainingSwitches = table.Column<int>(type: "INTEGER", nullable: false),
                    RemainingQueuedRuns = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Handoffs", x => new { x.ThreadId, x.RunId });
                    table.ForeignKey(
                        name: "FK_Handoffs_Runs_ThreadId_RunId",
                        columns: x => new { x.ThreadId, x.RunId },
                        principalTable: "Runs",
                        principalColumns: new[] { "ThreadId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_Handoffs_ToolInvocations_RunId_CallId",
                        columns: x => new { x.RunId, x.CallId },
                        principalTable: "ToolInvocations",
                        principalColumns: new[] { "RunId", "CallId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Runs_ContinuationOf",
                table: "Runs",
                column: "ContinuationOf",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Runs_ThreadId_ContinuationOf",
                table: "Runs",
                columns: new[] { "ThreadId", "ContinuationOf" });

            migrationBuilder.CreateIndex(
                name: "IX_Handoffs_RunId_CallId",
                table: "Handoffs",
                columns: new[] { "RunId", "CallId" });

            migrationBuilder.AddForeignKey(
                name: "FK_Runs_Handoffs_ThreadId_ContinuationOf",
                table: "Runs",
                columns: new[] { "ThreadId", "ContinuationOf" },
                principalTable: "Handoffs",
                principalColumns: new[] { "ThreadId", "RunId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Runs_Handoffs_ThreadId_ContinuationOf",
                table: "Runs");

            migrationBuilder.DropTable(
                name: "Handoffs");

            migrationBuilder.DropIndex(
                name: "IX_Runs_ContinuationOf",
                table: "Runs");

            migrationBuilder.DropIndex(
                name: "IX_Runs_ThreadId_ContinuationOf",
                table: "Runs");

            migrationBuilder.DropColumn(
                name: "RootId",
                table: "Threads");

            migrationBuilder.DropColumn(
                name: "ContinuationOf",
                table: "Runs");
        }
    }
}
