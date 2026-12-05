using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>One day of recorded completions in an insights window.</summary>
public sealed record InsightsDay(string Id, DateOnly Date, int Count, bool Rest, bool IsToday, MomentumCoverage Coverage = MomentumCoverage.Recorded);

/// <summary>
/// Completions counted from finished tasks (a completion counts once per task occurrence, on the civil day of
/// <c>completed_at</c> in the goals' zone) when there is no ledger to read. <see cref="FromActivity"/> is what the app uses: it folds
/// the recorded history (the Mac's <c>InsightsReading</c>), so reopening, completion-time changes and deletion behave the same.
/// </summary>
public sealed record InsightsReading(IReadOnlyList<InsightsDay> Days, int Today, int Week, int Total, int Max, MomentumReading Momentum)
{
    /// <summary>The ledger fold behind this reading, when it was built from the recorded history.</summary>
    public ActivityInsights? Source { get; init; }
    /// <summary>The same window counting everyone's accessible work (the Mac's "Workspace" chart scope).</summary>
    public InsightsReading? Workspace { get; init; }
    /// <summary>Any recorded history exists (the epoch is set).</summary>
    public bool HasHistory { get; init; } = true;
    /// <summary>The history could be read without malformed rows.</summary>
    public bool Reliable { get; init; } = true;
    /// <summary>From when the history is recorded (days before are not known to be complete).</summary>
    public DateTimeOffset? RecordedFrom { get; init; }

    /// <summary>
    /// Builds the reading from the ledger exactly like the Mac: one fold over the rows for the whole Momentum window, personal
    /// credits (completed by this account) and, separately, every accessible credit for the Workspace scope.
    /// </summary>
    public static InsightsReading FromActivity(string account, IEnumerable<JsonObject> activity, IEnumerable<JsonObject> epoch, MomentumGoals goals,
        IEnumerable<string> accessibleProjects, DateTimeOffset now)
    {
        var rows = activity as IReadOnlyList<JsonObject> ?? activity.ToList();
        var epochRows = epoch as IReadOnlyList<JsonObject> ?? epoch.ToList();
        var projects = accessibleProjects as IReadOnlyList<string> ?? accessibleProjects.ToList();
        var mine = Convert(ActivityInsights.Read(account, rows, epochRows, goals, InsightsScope.Mine, null, projects, Core.Momentum.WindowDays, now), goals, now);
        var workspace = Convert(ActivityInsights.Read(account, rows, epochRows, goals, InsightsScope.Workspace, null, projects, Core.Momentum.WindowDays, now), goals, now);
        return mine with { Workspace = workspace };
    }

    static InsightsReading Convert(ActivityInsights a, MomentumGoals goals, DateTimeOffset now)
    {
        var today = Civil.Today(now, goals.Zone);
        var shown = a.Days.Select(d => new InsightsDay(d.Id, d.Date, d.Count, d.RestDay, d.Date == today, d.Coverage)).ToList();
        var momentum = new MomentumReading(a.Days.Select(d => new MomentumDayInput(d.Id, d.Date, d.Count, d.Coverage, d.RestDay)).ToList(), a.Total, a.Reliable);
        return new InsightsReading(shown, a.Today, a.Week, a.Total, shown.Count == 0 ? 0 : shown.Max(d => d.Count), momentum)
        { Source = a, HasHistory = a.HasHistory, Reliable = a.Reliable, RecordedFrom = a.RecordedFrom };
    }

    /// <summary>Builds the reading for the last <paramref name="windowDays"/> days (at most <see cref="Core.Momentum.WindowDays"/>).</summary>
    public static InsightsReading Build(IEnumerable<JsonObject> tasks, MomentumGoals goals, DateTimeOffset now, int windowDays = Core.Momentum.WindowDays)
    {
        var zone = goals.Zone;
        var today = Civil.Today(now, zone);
        var counts = new Dictionary<DateOnly, int>();
        var total = 0;
        DateOnly? first = null;
        foreach (var task in tasks)
        {
            if (!Row.MayComplete(task) || !Row.Completed(task) || Wire.ParseInstant(task.Str("completed_at")) is not { } at) continue;
            var day = Civil.Today(at, zone);
            if (day > today) continue;
            total++;
            counts[day] = counts.GetValueOrDefault(day) + 1;
            if (first is null || day < first) first = day;
        }
        var days = new List<MomentumDayInput>();
        var shown = new List<InsightsDay>();
        var window = Math.Clamp(windowDays, 1, Core.Momentum.WindowDays);
        for (var i = window - 1; i >= 0; i--)
        {
            var date = Civil.AddDays(today, -i) ?? today;
            var count = counts.GetValueOrDefault(date);
            var rest = goals.DailyTarget > 0 && goals.Target(date) is null;
            var coverage = first is { } f && date >= f ? MomentumCoverage.Recorded : MomentumCoverage.Untracked;
            days.Add(new MomentumDayInput(Civil.Key(date), date, count, coverage, rest));
            shown.Add(new InsightsDay(Civil.Key(date), date, count, rest, date == today));
        }
        var weekStart = goals.WeekStartOf(today);
        var week = counts.Where(p => p.Key >= weekStart && p.Key <= today).Sum(p => p.Value);
        var reading = new MomentumReading(days, total, true);
        return new InsightsReading(shown, counts.GetValueOrDefault(today), week, total, shown.Count == 0 ? 0 : shown.Max(d => d.Count), reading);
    }

    /// <summary>The window's last <paramref name="days"/> days.</summary>
    public IReadOnlyList<InsightsDay> Last(int days) => Days.Skip(Math.Max(0, Days.Count - days)).ToList();

    /// <summary>The sum of completions over <paramref name="days"/>.</summary>
    public int Sum(int days) => Last(days).Sum(d => d.Count);
}

/// <summary>One task shown under "Needs attention".</summary>
public sealed record PulseAttention(string TaskId, string Title, string Line, bool Overdue);

/// <summary>Counts for one project: what is open, what is late and what moved lately.</summary>
public sealed record ProjectPulse(string ProjectId, string Name, int Total, int Completed, int Overdue, int DueSoon, int Added7, int Completed7,
    IReadOnlyList<InsightsDay> Last7, IReadOnlyList<PulseAttention> Attention)
{
    /// <summary>The recorded activity for this project (counts, bars and timeline) when the ledger was supplied.</summary>
    public ProjectActivity? Activity { get; init; }

    /// <summary>Open task count.</summary>
    public int Open => Total - Completed;
    /// <summary>Share of tasks done, 0..1.</summary>
    public double Progress => Total == 0 ? 0 : (double)Completed / Total;

    /// <summary>Reads one project. Headings and non-task rows are ignored.</summary>
    public static ProjectPulse Read(JsonObject project, IEnumerable<JsonObject> tasks, DateTimeOffset now, TimeZoneInfo zone, IEnumerable<JsonObject> activity, IEnumerable<JsonObject> epoch)
    {
        var plain = Read(project, tasks, now, zone);
        var history = ProjectActivity.Read(project.Id(), activity, epoch, now, zone);
        return plain with { Added7 = history.Additions, Completed7 = history.Completions, Last7 = history.Last7, Activity = history };
    }

    /// <summary>Reads one project from the task rows alone (completion dates), with no ledger.</summary>
    public static ProjectPulse Read(JsonObject project, IEnumerable<JsonObject> tasks, DateTimeOffset now, TimeZoneInfo zone)
    {
        var id = project.Id();
        var today = Civil.Today(now, zone);
        var mine = tasks.Where(t => Row.MayComplete(t) && string.Equals(t.StrOr("project_id"), id, StringComparison.OrdinalIgnoreCase)).ToList();
        var completed = mine.Where(Row.Completed).ToList();
        var counts = new Dictionary<DateOnly, int>();
        foreach (var t in completed)
            if (Wire.ParseInstant(t.Str("completed_at")) is { } at) { var d = Civil.Today(at, zone); counts[d] = counts.GetValueOrDefault(d) + 1; }
        var last7 = Enumerable.Range(0, 7).Select(i => Civil.AddDays(today, i - 6) ?? today)
            .Select(d => new InsightsDay(Civil.Key(d), d, counts.GetValueOrDefault(d), false, d == today)).ToList();
        var attention = new List<(DateOnly Sort, PulseAttention Item)>();
        var overdue = 0; var soon = 0;
        foreach (var t in mine.Where(t => !Row.Completed(t)))
        {
            var due = Row.Due(t); var deadline = Row.Deadline(t);
            var late = due is { } p && p < today;
            var near = deadline is { } dl && dl >= today && dl <= (Civil.AddDays(today, 7) ?? today);
            if (late) overdue++;
            if (near) soon++;
            if (!late && !near) continue;
            var line = deadline is { } dd ? "Deadline " + dd.ToString("d MMM", System.Globalization.CultureInfo.InvariantCulture) : "Planned " + due!.Value.ToString("d MMM", System.Globalization.CultureInfo.InvariantCulture);
            attention.Add((deadline ?? due!.Value, new PulseAttention(t.Id(), Row.Title(t), line, late)));
        }
        var added = mine.Count(t => Wire.ParseInstant(t.Str("created_at")) is { } c && c >= now.AddDays(-7));
        return new ProjectPulse(id, project.StrOr("name"), mine.Count, completed.Count, overdue, soon, added,
            last7.Sum(d => d.Count), last7, attention.OrderBy(a => a.Sort).Select(a => a.Item).ToList());
    }
}

/// <summary>Seconds-as-text helpers for the focus screens.</summary>
public static class DailyText
{
    /// <summary>"24:09" or "1:02:09" for a remaining or elapsed time.</summary>
    public static string Clock(double seconds)
    {
        var total = (int)Math.Max(0, Math.Ceiling(seconds));
        var h = total / 3600; var m = total % 3600 / 60; var s = total % 60;
        return h > 0 ? $"{h}:{m:00}:{s:00}" : $"{m:00}:{s:00}";
    }

    /// <summary>The Today header's summary line, "3 of 5 done · 4h 30m planned".</summary>
    public static string Summary(TodayRing ring)
    {
        var parts = new List<string>();
        if (ring.TaskCount > 0) parts.Add($"{ring.DoneCount} of {ring.TaskCount} done");
        if (ring.PlannedMinutes > 0) parts.Add(DayPlan.Duration(ring.PlannedMinutes) + " planned");
        if (ring.UnestimatedCount > 0 && ring.PlannedMinutes == 0) parts.Add(ring.UnestimatedCount == 1 ? "1 without an estimate" : $"{ring.UnestimatedCount} without estimates");
        return string.Join(" · ", parts);
    }
}
