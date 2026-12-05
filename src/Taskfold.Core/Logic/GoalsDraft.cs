namespace Taskfold.Core;

/// <summary>
/// What the goals editor holds while it is open (the Mac's <c>ProductivityGoalsEditor</c> draft): daily and weekly goals with
/// their on/off switches, active days, the week's first day, the saved time zone and vacation mode with an optional last day.
/// <see cref="Apply"/> turns it into validated goals with the Mac's messages; unknown stored fields are kept.
/// </summary>
public sealed record GoalsDraft(bool Daily, int DailyTarget, bool Weekly, int WeeklyTarget, IReadOnlySet<int> ActiveDays, int WeekStart, string TimeZone, bool Vacation, string? VacationUntil)
{
    public const int DefaultDaily = 5, DefaultWeekly = 20;

    /// <summary>The draft for stored goals. A switched-off goal keeps the default number so turning it on starts sensibly.</summary>
    public static GoalsDraft From(MomentumGoals goals, DateTimeOffset now)
    {
        var on = goals.VacationStatusAt(now) is VacationStatus.On;
        return new GoalsDraft(goals.DailyTarget > 0, goals.DailyTarget > 0 ? goals.DailyTarget : DefaultDaily, goals.WeeklyTarget > 0, goals.WeeklyTarget > 0 ? goals.WeeklyTarget : DefaultWeekly,
            goals.ActiveWeekdays.ToHashSet(), goals.WeekStart, goals.TimeZone, on, on ? goals.VacationUntil : null);
    }

    /// <summary>The goals this draft describes, applied over <paramref name="current"/>. Throws <see cref="MomentumFailureException"/> with the Mac's wording.</summary>
    public MomentumGoals Apply(MomentumGoals current, DateTimeOffset now)
    {
        if (Daily && DailyTarget is < 1 or > 10000) throw new MomentumFailureException("Use a daily goal between 1 and 10,000, or turn it off.");
        if (Weekly && WeeklyTarget is < 1 or > 10000) throw new MomentumFailureException("Use a weekly goal between 1 and 10,000, or turn it off.");
        var goals = current.Copy();
        goals.DailyTarget = Daily ? DailyTarget : 0;
        goals.WeeklyTarget = Weekly ? WeeklyTarget : 0;
        goals.ActiveWeekdays = [.. ActiveDays];
        goals.WeekStart = WeekStart;
        goals.TimeZone = TimeZone;
        var running = goals.VacationStatusAt(now) is VacationStatus.On;
        if (Vacation)
        {
            if (!running || VacationUntil != goals.VacationUntil) goals.StartVacation(VacationUntil, now);
        }
        else if (running) goals.EndVacation(now);
        return goals.Validated();
    }

    /// <summary>Every time zone the machine knows, as the IANA names the goals store (so the Mac and Windows agree), with <paramref name="current"/> and UTC included.</summary>
    public static IReadOnlyList<string> ZoneChoices(string current)
    {
        var ids = new SortedSet<string>(StringComparer.Ordinal) { "UTC" };
        if (current.Length > 0) ids.Add(current);
        foreach (var zone in TimeZoneInfo.GetSystemTimeZones())
        {
            if (zone.HasIanaId) ids.Add(zone.Id);
            else if (TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana)) ids.Add(iana);
        }
        return ids.Where(id => Civil.Zone(id) is not null).ToList();
    }
}
