using AgentFletch.Scheduling;

namespace AgentFletch.UnitTests;

public class RecurrenceTests
{
    private static readonly Guid Id = new("00000000-0000-0000-0000-000000000001");
    private static readonly DayOfWeek[] Daily = Enum.GetValues<DayOfWeek>();

    private static DateTimeOffset Utc(int month, int day, int hour, int minute = 0) =>
        new(2026, month, day, hour, minute, 0, TimeSpan.Zero);

    [Fact]
    public void IntervalUsesAnchorAndLatestOnlyAcrossLongDowntime()
    {
        var rule = Recurrence.Every(Id, DateTimeOffset.UnixEpoch, 15);
        var cursor = Utc(3, 8, 6, 59);
        var slots = rule.Preview(cursor);
        Assert.Equal([Utc(3, 8, 7), Utc(3, 8, 7, 15), Utc(3, 8, 7, 30), Utc(3, 8, 7, 45), Utc(3, 8, 8)],
            slots.Select(slot => slot.Resolved));
        var now = Utc(3, 8, 8, 14);
        var window = TimeSpan.FromMinutes(14);
        Assert.Equal(slots[^1], rule.LatestMissed(DateTimeOffset.UnixEpoch, now, window));
        Assert.Null(rule.LatestMissed(cursor, now.AddTicks(1), window));
        Assert.Null(rule.LatestMissed(slots[^1].Resolved, now, window));
        Assert.Null(rule.LatestMissed(now, cursor, window));
        Assert.Null(rule.LatestMissed(cursor, slots[^1].Resolved, TimeSpan.Zero));
        Assert.Equal(slots[^1].Key, Recurrence.Every(Id, Utc(3, 8, 8), 60).Preview(cursor)[0].Key);
    }

    [Fact]
    public void GapPreservesIntendedSlotAcrossPolicyAndRuleEdits()
    {
        var before = Utc(3, 8, 6, 59);
        Recurrence Rule(GapPolicy gap, DayOfWeek[] days, int hour = 2, int minute = 30) =>
            Recurrence.Weekly(Id, "America/New_York", new(hour, minute), days, gap, RepeatPolicy.Earlier);
        var daily = Rule(GapPolicy.FirstValidMinute, Daily);
        var shifted = daily.Preview(before)[0];
        Assert.Equal(Utc(3, 8, 7), shifted.Resolved);
        Assert.Equal(TimeSpan.FromHours(-4), shifted.Resolved.Offset);
        Assert.Equal(new DateTime(2026, 3, 8, 2, 30, 0), shifted.Intended);
        Assert.Equal(Adjustment.Shifted, shifted.Adjustment);
        Assert.Equal(shifted, daily.LatestMissed(before, Utc(3, 8, 8), TimeSpan.FromHours(1)));
        Assert.Equal(shifted.Key, Rule(GapPolicy.FirstValidMinute, [DayOfWeek.Sunday]).Preview(before)[0].Key);
        Assert.NotEqual(shifted.Key, Rule(GapPolicy.FirstValidMinute, Daily, 3, 0).Preview(before)[0].Key);
        Assert.Equal(Utc(3, 9, 6, 30), Rule(GapPolicy.Skip, Daily).Preview(before)[0].Resolved);
    }

    [Fact]
    public void RepeatChoosesOneInstantAndRespectsExclusiveCursorBetweenFolds()
    {
        Recurrence Rule(RepeatPolicy repeat) => Recurrence.Weekly(Id, "America/New_York", new(1, 30),
            [DayOfWeek.Sunday, DayOfWeek.Tuesday], GapPolicy.Skip, repeat);
        var first = Rule(RepeatPolicy.Earlier);
        var start = Utc(11, 1, 5);
        var between = Utc(11, 1, 6);
        var earlier = first.Preview(start)[0];
        var later = Rule(RepeatPolicy.Later).Preview(between)[0];
        Assert.Equal(Utc(11, 1, 5, 30), earlier.Resolved);
        Assert.Equal(Utc(11, 1, 6, 30), later.Resolved);
        Assert.Equal(earlier.Key, later.Key);
        Assert.Equal(Utc(11, 3, 6, 30), first.Preview(between)[0].Resolved);
        Assert.Equal(earlier, first.LatestMissed(start, between, TimeSpan.FromHours(1)));
        Assert.Null(Rule(RepeatPolicy.Later).LatestMissed(start, between, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void MidnightRollbackCanPlaceAFutureSlotOnYesterdayAndAPastSlotOnTomorrow()
    {
        // St. John's moved from Sunday 00:01 back to Saturday 23:01 at 02:31 UTC.
        var midnight = new DateTimeOffset(2010, 11, 7, 0, 0, 0, TimeSpan.Zero);
        var saturday = Recurrence.Weekly(Id, "America/St_Johns", new(23, 30),
            [DayOfWeek.Saturday], GapPolicy.Skip, RepeatPolicy.Later);
        var sunday = Recurrence.Weekly(Id, "America/St_Johns", default,
            [DayOfWeek.Sunday], GapPolicy.Skip, RepeatPolicy.Earlier);
        Assert.Equal(midnight.AddHours(3), saturday.Preview(midnight.AddMinutes(150))[0].Resolved);
        var missed = sunday.LatestMissed(midnight.AddMinutes(149), midnight.AddMinutes(152), TimeSpan.FromHours(1));
        Assert.Equal(midnight.AddMinutes(150), missed?.Resolved);
    }

    [Fact]
    public void ManualKeysAreScheduleScopedAndDistinctFromUtcAndCalendarSlots()
    {
        var request = new Guid("00000000-0000-0000-0000-000000000002");
        var manual = OccurrenceKey.Manual(Id, request);
        var start = Utc(1, 1, 0);
        var elapsed = Recurrence.Every(Id, start, 60).Preview(start)[0];
        var wall = Recurrence.Weekly(Id, "UTC", new(1, 0), Daily, GapPolicy.Skip, RepeatPolicy.Earlier).Preview(start)[0];
        Assert.Equal(elapsed.Resolved, wall.Resolved);
        Assert.Equal(manual, OccurrenceKey.Manual(Id, request));
        Assert.Distinct([manual, OccurrenceKey.Manual(Id, Id), OccurrenceKey.Manual(request, request), elapsed.Key, wall.Key]);
    }

    [Fact]
    public void RejectsAmbiguousConfigurationBeforePlanning()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Recurrence.Every(Id, DateTimeOffset.UnixEpoch, 0));
        Assert.Throws<ArgumentException>(() => OccurrenceKey.Manual(Id, Guid.Empty));
        Assert.Throws<ArgumentException>(() => Recurrence.Weekly(Id, "Eastern Standard Time", default, Daily, GapPolicy.Skip, RepeatPolicy.Earlier));
        Assert.Throws<ArgumentException>(() => Recurrence.Weekly(Id, "UTC", default, [], GapPolicy.Skip, RepeatPolicy.Earlier));
        Assert.Throws<ArgumentException>(() => Recurrence.Weekly(Id, "UTC", new(1, 0, 1), Daily, GapPolicy.Skip, RepeatPolicy.Earlier));
    }
}
