using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgentFletch.Storage.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class HostAdmission : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Occurrence",
                table: "Occurrences");

            migrationBuilder.AddColumn<Guid>(
                name: "AdmittedOccurrence",
                table: "ScheduleChanges",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RunId",
                table: "ScheduleChanges",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ScheduleChanges_AdmittedOccurrence",
                table: "ScheduleChanges",
                column: "AdmittedOccurrence",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ScheduleChanges_RunId",
                table: "ScheduleChanges",
                column: "RunId",
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Admission",
                table: "ScheduleChanges",
                sql: "(AdmittedOccurrence IS NULL) = (RunId IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Occurrence",
                table: "Occurrences",
                sql: "State IN ('Planned','Waiting','Manual','Skipped','Superseded','Admitted')");

            migrationBuilder.AddForeignKey(
                name: "FK_ScheduleChanges_Occurrences_AdmittedOccurrence",
                table: "ScheduleChanges",
                column: "AdmittedOccurrence",
                principalTable: "Occurrences",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_ScheduleChanges_Runs_RunId",
                table: "ScheduleChanges",
                column: "RunId",
                principalTable: "Runs",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("Host admissions are forward-only. Restore a consistent pre-migration backup.");
    }
}
