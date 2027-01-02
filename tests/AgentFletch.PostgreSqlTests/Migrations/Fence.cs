using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AgentFletch.PostgreSqlTests.Migrations;

// Freeze the reviewed PostgreSQL DDL. Never reconstruct an old migration from a later model.
[DbContext(typeof(Probe))]
[Migration(Id)]
public sealed class Fence : Migration
{
    internal const string Id = "20270102140000_Fence";
    internal static string Sql
    {
        get
        {
            using var reader = new StreamReader(typeof(Fence).Assembly.GetManifestResourceStream("Fence.sql")!);
            return reader.ReadToEnd();
        }
    }

    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Sql);
    protected override void Down(MigrationBuilder migrationBuilder) => throw new NotSupportedException("Restore a stopped backup.");
}
