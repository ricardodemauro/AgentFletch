using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentFletch.Storage.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class ScheduleLedger : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Schedules",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Owner = table.Column<Guid>(type: "TEXT", nullable: false),
                    ThreadId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Agent = table.Column<string>(type: "TEXT", nullable: false),
                    Binding = table.Column<string>(type: "TEXT", nullable: false),
                    State = table.Column<string>(type: "TEXT", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false),
                    Version = table.Column<long>(type: "INTEGER", nullable: false),
                    Generation = table.Column<long>(type: "INTEGER", nullable: false),
                    Cursor = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Schedules", x => x.Id);
                    table.CheckConstraint("CK_Schedule", "Version >= Revision AND Revision > 0 AND Generation >= 0 AND Generation <= Version AND State IN ('Pending','Paused','Planning','Archived')");
                    table.ForeignKey(
                        name: "FK_Schedules_Threads_ThreadId",
                        column: x => x.ThreadId,
                        principalTable: "Threads",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ScheduleRevisions",
                columns: table => new
                {
                    Schedule = table.Column<Guid>(type: "TEXT", nullable: false),
                    Number = table.Column<long>(type: "INTEGER", nullable: false),
                    Effective = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    Definition = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScheduleRevisions", x => new { x.Schedule, x.Number });
                    table.ForeignKey(
                        name: "FK_ScheduleRevisions_Schedules_Schedule",
                        column: x => x.Schedule,
                        principalTable: "Schedules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Occurrences",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Schedule = table.Column<Guid>(type: "TEXT", nullable: false),
                    Slot = table.Column<string>(type: "TEXT", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false),
                    State = table.Column<string>(type: "TEXT", nullable: false),
                    Resolved = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    Intended = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Adjustment = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Occurrences", x => x.Id);
                    table.CheckConstraint("CK_Occurrence", "State IN ('Planned','Waiting','Manual','Skipped','Superseded')");
                    table.ForeignKey(
                        name: "FK_Occurrences_ScheduleRevisions_Schedule_Revision",
                        columns: x => new { x.Schedule, x.Revision },
                        principalTable: "ScheduleRevisions",
                        principalColumns: new[] { "Schedule", "Number" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ScheduleChanges",
                columns: table => new
                {
                    Schedule = table.Column<Guid>(type: "TEXT", nullable: false),
                    Version = table.Column<long>(type: "INTEGER", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false),
                    Operation = table.Column<Guid>(type: "TEXT", nullable: false),
                    Digest = table.Column<string>(type: "TEXT", nullable: false),
                    TimerGeneration = table.Column<long>(type: "INTEGER", nullable: true),
                    Recorded = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    Receipt = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScheduleChanges", x => new { x.Schedule, x.Version });
                    table.ForeignKey(
                        name: "FK_ScheduleChanges_ScheduleRevisions_Schedule_Revision",
                        columns: x => new { x.Schedule, x.Revision },
                        principalTable: "ScheduleRevisions",
                        principalColumns: new[] { "Schedule", "Number" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Occurrences_Schedule_Revision",
                table: "Occurrences",
                columns: new[] { "Schedule", "Revision" });

            migrationBuilder.CreateIndex(
                name: "IX_Occurrences_Schedule_Slot",
                table: "Occurrences",
                columns: new[] { "Schedule", "Slot" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Occurrences_Schedule_State",
                table: "Occurrences",
                columns: new[] { "Schedule", "State" },
                unique: true,
                filter: "State IN ('Planned','Waiting')");

            migrationBuilder.CreateIndex(
                name: "IX_ScheduleChanges_Schedule_Operation",
                table: "ScheduleChanges",
                columns: new[] { "Schedule", "Operation" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ScheduleChanges_Schedule_Revision",
                table: "ScheduleChanges",
                columns: new[] { "Schedule", "Revision" });

            migrationBuilder.CreateIndex(
                name: "IX_ScheduleChanges_Schedule_TimerGeneration",
                table: "ScheduleChanges",
                columns: new[] { "Schedule", "TimerGeneration" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Schedules_Owner_Id",
                table: "Schedules",
                columns: new[] { "Owner", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_Schedules_ThreadId",
                table: "Schedules",
                column: "ThreadId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("Scheduling storage is forward-only. Restore a consistent pre-migration backup.");
    }
}
