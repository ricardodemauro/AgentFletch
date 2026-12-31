using System.Globalization;

namespace AgentFletch.Scheduling;

public enum GapPolicy { Skip, FirstValidMinute }
public enum RepeatPolicy { Earlier, Later }
public enum Adjustment { None, Shifted, Earlier, Later }

/// <summary>Logical slot identity, independent of revision, firing time and run ID.</summary>
public sealed record OccurrenceKey
{
    public Guid ScheduleId { get; }
    public string Slot { get; }

    internal OccurrenceKey(Guid scheduleId, string slot) => (ScheduleId, Slot) = (scheduleId, slot);

    public static OccurrenceKey Manual(Guid scheduleId, Guid requestId) =>
        scheduleId == Guid.Empty || requestId == Guid.Empty
            ? throw new ArgumentException("Schedule and manual request IDs are required.")
            : new(scheduleId, $"manual/{requestId:N}");
}

/// <summary>Resolved retains the chosen offset. Intended is the original wall label for calendar slots.</summary>
public sealed record PlannedSlot(OccurrenceKey Key, DateTimeOffset Resolved, DateTime? Intended, Adjustment Adjustment);

/// <summary>Pure planning for one revision. The caller confines cursors to active revision boundaries.</summary>
public abstract class Recurrence
{
    private readonly Guid _scheduleId;

    private Recurrence(Guid scheduleId)
    {
        if (scheduleId == Guid.Empty) throw new ArgumentException("Schedule ID required.", nameof(scheduleId));
        _scheduleId = scheduleId;
    }

    public static Recurrence Every(Guid scheduleId, DateTimeOffset anchor, int minutes) =>
        new Interval(scheduleId, anchor.ToUniversalTime(), minutes);

    /// <summary>Pass all seven weekdays for daily schedules.</summary>
    public static Recurrence Weekly(Guid scheduleId, string zone, TimeOnly time,
        IEnumerable<DayOfWeek> days, GapPolicy gap, RepeatPolicy repeat) =>
        new Calendar(scheduleId, zone, time, days, gap, repeat);

    /// <summary>Next five instants strictly after the supplied instant.</summary>
    public IReadOnlyList<PlannedSlot> Preview(DateTimeOffset after) => Find(after, forward: true, 5);

    /// <summary>Only the newest due candidate in (cursor, now] within the inclusive lookback.
    /// Zero disables catch-up. The ledger still checks claims, grants and prior admissions.</summary>
    public PlannedSlot? LatestMissed(DateTimeOffset cursor, DateTimeOffset now, TimeSpan lookback)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(lookback, TimeSpan.Zero);
        if (now <= cursor || lookback == TimeSpan.Zero) return null;
        var last = Find(now, forward: false, 1).SingleOrDefault();
        return last != null && last.Resolved > cursor && now - last.Resolved <= lookback ? last : null;
    }

    private protected abstract IReadOnlyList<PlannedSlot> Find(DateTimeOffset pivot, bool forward, int count);

    private sealed class Interval : Recurrence
    {
        private readonly DateTimeOffset _anchor;
        private readonly long _period;

        public Interval(Guid id, DateTimeOffset anchor, int minutes) : base(id)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minutes);
            _anchor = anchor;
            _period = minutes * TimeSpan.TicksPerMinute;
        }

        private protected override IReadOnlyList<PlannedSlot> Find(DateTimeOffset pivot, bool forward, int count)
        {
            if (pivot < _anchor && !forward) return [];
            var index = pivot < _anchor ? 0 : (pivot - _anchor).Ticks / _period + (forward ? 1 : 0);
            var result = new PlannedSlot[count];
            for (var i = 0; i < count; i++)
            {
                var instant = _anchor.AddTicks(checked((index + i) * _period));
                var key = new OccurrenceKey(_scheduleId, "utc/" + instant.UtcTicks.ToString(CultureInfo.InvariantCulture));
                result[i] = new(key, instant, null, Adjustment.None);
            }
            return result;
        }
    }

    private sealed class Calendar : Recurrence
    {
        private readonly TimeZoneInfo _zone;
        private readonly TimeOnly _time;
        private readonly HashSet<DayOfWeek> _days;
        private readonly GapPolicy _gap;
        private readonly RepeatPolicy _repeat;

        public Calendar(Guid id, string zone, TimeOnly time, IEnumerable<DayOfWeek> days,
            GapPolicy gap, RepeatPolicy repeat) : base(id)
        {
            _days = [.. days];
            if (_days.Count == 0 || _days.Any(day => !Enum.IsDefined(day)) ||
                !Enum.IsDefined(gap) || !Enum.IsDefined(repeat) || time.Ticks % TimeSpan.TicksPerMinute != 0)
                throw new ArgumentException("Choose weekdays, whole minutes and explicit transition policies.");
            _zone = TimeZoneInfo.GetSystemTimeZones().SingleOrDefault(z => z.HasIanaId && z.Id == zone)
                ?? throw new ArgumentException("Choose an installed IANA zone.", nameof(zone));
            _time = time;
            _gap = gap;
            _repeat = repeat;
        }

        private protected override IReadOnlyList<PlannedSlot> Find(DateTimeOffset pivot, bool forward, int count)
        {
            // A fold can cross midnight. Start at the extreme possible local
            // date for this instant, using DateTimeOffset's +/-14 hour bounds.
            var bound = pivot.UtcTicks + (forward ? -14 : 14) * TimeSpan.TicksPerHour;
            var start = DateOnly.FromDateTime(new DateTime(Math.Clamp(bound, 0, DateTime.MaxValue.Ticks)));
            var result = new List<PlannedSlot>(count);
            // Even a weekly rule skipping a gap must finish within a bounded scan.
            for (var i = 0; i < 56; i++)
            {
                var date = start.AddDays(forward ? i : -i);
                if (!_days.Contains(date.DayOfWeek)) continue;
                var intended = date.ToDateTime(_time);
                var wall = intended;
                if (_zone.IsInvalidTime(wall))
                {
                    if (_gap == GapPolicy.Skip) continue;
                    do
                    {
                        wall = wall.AddMinutes(1);
                        if (wall.Date != intended.Date) throw new InvalidOperationException("Unsupported date transition.");
                    } while (_zone.IsInvalidTime(wall));
                }
                var adjustment = wall == intended ? Adjustment.None : Adjustment.Shifted;
                var offset = _zone.GetUtcOffset(wall);
                if (_zone.IsAmbiguousTime(wall))
                {
                    var offsets = _zone.GetAmbiguousTimeOffsets(wall);
                    var earlier = _repeat == RepeatPolicy.Earlier;
                    offset = earlier ? offsets.Max() : offsets.Min();
                    adjustment = earlier ? Adjustment.Earlier : Adjustment.Later;
                }
                var resolved = new DateTimeOffset(wall, offset);
                if (!TimeZoneInfo.ConvertTime(resolved, _zone).EqualsExact(resolved))
                    throw new InvalidOperationException("Unsupported zone transition.");
                if ((resolved > pivot) != forward) continue;
                if (result.Count > 0 && resolved <= result[^1].Resolved)
                    throw new InvalidOperationException("Overlapping schedule slots.");
                var label = intended.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture);
                result.Add(new(new(_scheduleId, $"wall/{_zone.Id}/{label}"), resolved, intended, adjustment));
                if (result.Count == count) return result;
            }
            throw new InvalidOperationException("No supported occurrence within the planning horizon.");
        }
    }
}
