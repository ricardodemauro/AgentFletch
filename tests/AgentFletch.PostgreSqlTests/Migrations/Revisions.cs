using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AgentFletch.PostgreSqlTests.Migrations;

// Freeze the reviewed PostgreSQL DDL. Never reconstruct an old migration from a later model.
[DbContext(typeof(Probe))]
[Migration(Id)]
public sealed class Revisions : Migration
{
    internal const string Id = "20270102190000_Revisions";
    internal static string Sql
    {
        get
        {
            using var reader = new StreamReader(typeof(Revisions).Assembly.GetManifestResourceStream("Revisions.sql")!);
            return reader.ReadToEnd();
        }
    }

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Sql);
    protected override void Down(MigrationBuilder migrationBuilder) => throw new NotSupportedException("Restore a stopped backup.");
}
