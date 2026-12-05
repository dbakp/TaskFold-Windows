using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>One day of the Weekly review's next-week glance: planned work against free time.</summary>
public sealed record WeeklyDayLoad(string Day, DateOnly Date, DayPlanTotals Totals)
{
    /// <summary>How the day reads.</summary>
    public enum LoadState { Off, Clear, Comfortable, Full, Over }

    /// <summary>Off (no working hours), clear (nothing planned), over (more than free time), full (80 percent or more) or comfortable.</summary>
    public LoadState State
    {
        get
        {
            if (Totals.WorkingMinutes == 0) return LoadState.Off;
            if (Totals.TaskCount == 0) return LoadState.Clear;
            if (Totals.IsOver) return LoadState.Over;
            return Totals.Fraction >= 0.8 ? LoadState.Full : LoadState.Comfortable;
        }
    }

    /// <summary>Estimated minutes planned on the day.</summary>
    public int PlannedMinutes => Totals.EstimatedMinutes;
}

/// <summary>The next seven days' load (port of Swift <c>WeeklyLoad</c>).</summary>
public sealed record WeeklyLoad(IReadOnlyList<WeeklyDayLoad> Days)
{
    /// <summary>Total estimated minutes.</summary>
    public int PlannedMinutes => Days.Sum(d => d.Totals.EstimatedMinutes);
    /// <summary>Total free minutes.</summary>
    public int FreeMinutes => Days.Sum(d => d.Totals.FreeMinutes);
    /// <summary>Total planned tasks.</summary>
    public int TaskCount => Days.Sum(d => d.Totals.TaskCount);
    /// <summary>Planned tasks without an estimate.</summary>
    public int UnestimatedCount => Days.Sum(d => d.Totals.UnestimatedCount);
    /// <summary>Days over their free time.</summary>
    public List<WeeklyDayLoad> OverDays => Days.Where(d => d.State == WeeklyDayLoad.LoadState.Over).ToList();

    /// <summary>The day with the most estimated work (earlier day on a tie); null when nothing is estimated.</summary>
    public WeeklyDayLoad? Busiest => Days.Where(d => d.Totals.EstimatedMinutes > 0)
        .OrderByDescending(d => d.Totals.EstimatedMinutes).ThenBy(d => d.Day, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>Calm and specific. Never a score.</summary>
    public string Message()
    {
        if (TaskCount == 0) return "Nothing is planned for the next 7 days yet.";
        static string Name(WeeklyDayLoad d) => DueDateDisplay.WeekdayName(d.Date);
        var over = OverDays;
        if (over.Count > 0)
        {
            var first = over[0];
            if (over.Count == 1) return $"{Name(first)} looks full: about {DayPlan.Duration(first.Totals.OverMinutes)} more than your free time.";
            var worst = over.OrderByDescending(d => d.Totals.OverMinutes).First();
            return $"{over.Count} days look full, most of all {Name(worst)}. Spread some work out if you can.";
        }
        if (Busiest is { State: WeeklyDayLoad.LoadState.Full } busiest) return $"{Name(busiest)} is your fullest day. The rest of the week has room.";
        return $"The week looks comfortable: {DayPlan.Duration(PlannedMinutes)} planned, {DayPlan.Duration(FreeMinutes)} free.";
    }
}

/// <summary>One day of the current week on the Weekly review intro.</summary>
public sealed record WeekDayRing(DateOnly Date, string Key, string Letter, string Name, string Title, TodayRing Ring, bool IsToday, bool IsDayOff, int SlippedMinutes);

/// <summary>The current week as seven rings plus one honest summary line and one sentence.</summary>
public sealed record WeekSummary(IReadOnlyList<WeekDayRing> Days, int PlannedMinutes, int DoneMinutes, string RangeLabel)
{
    /// <summary>Tasks planned on the seven days, estimated or not.</summary>
    public int TaskCount => Days.Sum(d => d.Ring.TaskCount);
    /// <summary>At least one planned task has an estimate.</summary>
    public bool HasEstimates => PlannedMinutes > 0;
    /// <summary>No task is planned all week.</summary>
    public bool IsEmpty => TaskCount == 0;
    /// <summary>The line shown for an empty week.</summary>
    public string EmptyLine => "Nothing planned this week yet.";
    /// <summary>The bold figure, "19h 40m" or "3 tasks".</summary>
    public string Figure => HasEstimates ? DayPlan.Duration(DoneMinutes) : (TaskCount == 1 ? "1 task" : $"{TaskCount} tasks");
    /// <summary>The text beside the figure.</summary>
    public string Rest => HasEstimates ? $"done of {DayPlan.Duration(PlannedMinutes)} planned" : "planned · add estimates to see the hours";
    /// <summary>"This week · 9–15 Nov".</summary>
    public string Caption => "This week · " + RangeLabel;

    /// <summary>The day with the most planned time (first on a tie) when at least two days have planned work.</summary>
    public WeekDayRing? FullestDay => Days.Count(d => d.Ring.PlannedMinutes > 0) < 2 ? null
        : Days.OrderByDescending(d => d.Ring.PlannedMinutes).ThenBy(d => d.Date).First();

    /// <summary>Up to two past days that left the most work open; the second only when it slipped at least half as much as the first.</summary>
    public List<WeekDayRing> SlippedDays
    {
        get
        {
            var ranked = Days.Where(d => d.SlippedMinutes > 0).OrderByDescending(d => d.SlippedMinutes).ThenBy(d => d.Date).ToList();
            if (ranked.Count == 0) return new();
            var top = ranked[0];
            return ranked.Take(2).Where(d => d.SlippedMinutes * 2 >= top.SlippedMinutes).OrderBy(d => d.Date).ToList();
        }
    }

    /// <summary>"Tuesday was your fullest day. Wednesday and Friday slipped the most."; parts that do not apply are left out.</summary>
    public string? Sentence
    {
        get
        {
            var fullest = FullestDay; var slipped = SlippedDays; var parts = new List<string>();
            if (fullest is not null && slipped.Count == 1 && slipped[0].Key == fullest.Key) parts.Add($"{fullest.Name} was your fullest day and slipped the most.");
            else
            {
                if (fullest is not null) parts.Add($"{fullest.Name} was your fullest day.");
                if (slipped.Count > 0) parts.Add(string.Join(" and ", slipped.Select(d => d.Name)) + " slipped the most.");
            }
            return parts.Count == 0 ? null : string.Join(" ", parts);
        }
    }
}

/// <summary>Weekly review readings that need the day planner (the next-week load and the current week's rings).</summary>
public static class WeeklyReviewReadings
{
    /// <summary>The 7 days after today: estimated work against working hours minus timed calendar events (<see cref="DayPlan.Totals"/>).</summary>
    public static WeeklyLoad Load(IReadOnlyList<JsonObject> tasks, IReadOnlyList<PlannerEvent> events, WorkingHours? hours, DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = Civil.Today(now, zone);
        var days = new List<WeeklyDayLoad>();
        for (var offset = 1; offset <= WeeklyReview.NextWeekDays; offset++)
        {
            if (Civil.AddDays(today, offset) is not { } date) continue;
            days.Add(new WeeklyDayLoad(TaskPlanner.DayKey(date), date, DayPlan.Totals(tasks, events, date, hours, zone)));
        }
        return new WeeklyLoad(days);
    }

    /// <summary>
    /// The week containing <paramref name="now"/> (first weekday 1 = Sunday ... 7 = Saturday). A day slipped when it has passed and
    /// estimated work due on it is still open. Names are English; the shell may localise them.
    /// </summary>
    public static WeekSummary Week(IReadOnlyList<JsonObject> tasks, IReadOnlyList<PlannerEvent> events, WorkingHours? hours, DateTimeOffset now, TimeZoneInfo zone, int firstWeekday = 2)
    {
        var todayDate = Civil.Today(now, zone);
        var todayKey = Civil.Key(todayDate);
        var dates = DayPlan.WeekDays(todayDate, firstWeekday);
        var rings = DayPlan.Rings(dates, tasks, events, hours, zone);
        var culture = CultureInfo.InvariantCulture;
        var days = dates.Select(date =>
        {
            var key = Civil.Key(date);
            var ring = rings.TryGetValue(key, out var r) ? r : DayPlan.Ring(date, new List<JsonObject>(), events, hours, zone);
            var name = DueDateDisplay.WeekdayName(date);
            return new WeekDayRing(date, key, name[..1], name, $"{name} {date.Day} {date.ToString("MMM", culture)}", ring, key == todayKey,
                hours is not null && !ring.HasWorkingHours, string.CompareOrdinal(key, todayKey) < 0 ? Math.Max(0, ring.PlannedMinutes - ring.DoneMinutes) : 0);
        }).ToList();
        var range = "";
        if (dates.Count > 0)
        {
            var first = dates[0]; var last = dates[^1];
            range = first.Month == last.Month ? $"{first.Day}–{last.Day} {last.ToString("MMM", culture)}"
                : $"{first.Day} {first.ToString("MMM", culture)} – {last.Day} {last.ToString("MMM", culture)}";
        }
        return new WeekSummary(days, days.Sum(d => d.Ring.PlannedMinutes), days.Sum(d => d.Ring.DoneMinutes), range);
    }
}
