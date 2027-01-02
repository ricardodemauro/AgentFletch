using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentFletch.Storage.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class ScheduleReservations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ScheduleReservations",
                columns: table => new
                {
                    Occurrence = table.Column<Guid>(type: "TEXT", nullable: false),
                    Schedule = table.Column<Guid>(type: "TEXT", nullable: false),
                    Version = table.Column<long>(type: "INTEGER", nullable: false),
                    Run = table.Column<Guid>(type: "TEXT", nullable: false),
                    Grant = table.Column<Guid>(type: "TEXT", nullable: false),
                    Account = table.Column<Guid>(type: "TEXT", nullable: false),
                    Terms = table.Column<string>(type: "TEXT", nullable: false),
                    Ordinal = table.Column<int>(type: "INTEGER", nullable: false),
                    Estimate = table.Column<long>(type: "INTEGER", nullable: false),
                    Reserved = table.Column<long>(type: "INTEGER", nullable: false),
                    State = table.Column<string>(type: "TEXT", nullable: false),
                    Input = table.Column<int>(type: "INTEGER", nullable: true),
                    Output = table.Column<int>(type: "INTEGER", nullable: true),
                    Debit = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScheduleReservations", x => x.Occurrence);
                    table.CheckConstraint("CK_Reservation", "Ordinal > 0 AND Estimate >= 0 AND Reserved >= Estimate AND ((State IN ('Reserved','Marked','Uncertain','Unsent') AND Input IS NULL AND Output IS NULL AND Debit IS NULL) OR (State = 'Settled' AND Input IS NOT NULL AND Output IS NOT NULL AND Debit IS NOT NULL AND Input >= 0 AND Output >= 0 AND Debit >= 0 AND Debit <= Reserved))");
                    table.ForeignKey(
                        name: "FK_ScheduleReservations_ScheduleChanges_Schedule_Version",
                        columns: x => new { x.Schedule, x.Version },
                        principalTable: "ScheduleChanges",
                        principalColumns: new[] { "Schedule", "Version" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ScheduleReservations_Account",
                table: "ScheduleReservations",
                column: "Account",
                unique: true,
                filter: "State IN ('Reserved','Marked','Uncertain')");

            migrationBuilder.CreateIndex(
                name: "IX_ScheduleReservations_Grant_Ordinal",
                table: "ScheduleReservations",
                columns: new[] { "Grant", "Ordinal" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ScheduleReservations_Run",
                table: "ScheduleReservations",
                column: "Run",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ScheduleReservations_Schedule_Version",
                table: "ScheduleReservations",
                columns: new[] { "Schedule", "Version" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("Reservations are forward-only. Restore a consistent pre-migration backup.");
    }
}
