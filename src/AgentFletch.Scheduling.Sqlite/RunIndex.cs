using System.Globalization;
using Microsoft.EntityFrameworkCore;

namespace AgentFletch.Scheduling.Sqlite;

public sealed partial class SqliteScheduleLedger
{
    public sealed record RunIndex(Guid Schedule, Guid Run, string Agent, bool Manual, DateTimeOffset Planned);

    // SQLite stores these admission instants in UTC text with optional fractional
    // seconds. Compare the original values, including ties, without rounding to
    // SQLite datetime() precision. The cursor itself must belong to this owner.
    public async Task<IReadOnlyList<RunIndex>> RunsAsync(Guid owner, Guid? schedule, string? agent, DateOnly? day,
        bool? manual, Guid? before, int limit, CancellationToken token = default)
    {
        if (owner == Guid.Empty || limit is < 1 or > 100 || agent?.Length > 256) throw new ArgumentException();
        using var db = store.OpenContext();
        var date = day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return await db.Database.SqlQuery<RunIndex>($"""
            SELECT c.Schedule, c.RunId AS Run, s.Agent, (substr(o.Slot, 1, 7) = 'manual/') AS Manual,
                   o.Resolved AS Planned
              FROM ScheduleChanges c
              JOIN Schedules s ON s.Id = c.Schedule
              JOIN Occurrences o ON o.Id = c.AdmittedOccurrence AND o.Schedule = c.Schedule AND o.Revision = c.Revision
             WHERE s.Owner = {owner} AND c.RunId IS NOT NULL AND o.State = 'Admitted'
               AND ({schedule} IS NULL OR c.Schedule = {schedule})
               AND ({agent} IS NULL OR s.Agent = {agent})
               AND ({date} IS NULL OR substr(c.Recorded, 1, 10) = {date})
               AND ({manual} IS NULL OR (substr(o.Slot, 1, 7) = 'manual/') = {manual})
               AND ({before} IS NULL OR (c.Recorded, c.Schedule, c.Version) <
                   (SELECT x.Recorded, x.Schedule, x.Version FROM ScheduleChanges x
                       JOIN Schedules y ON y.Id = x.Schedule WHERE x.RunId = {before} AND y.Owner = {owner}))
             ORDER BY c.Recorded DESC, c.Schedule DESC, c.Version DESC
             LIMIT {limit}
            """).ToListAsync(token);
    }
}
