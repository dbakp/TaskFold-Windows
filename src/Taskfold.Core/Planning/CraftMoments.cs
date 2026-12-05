namespace Taskfold.Core;

/// <summary>
/// The figures of Today's ring that the craft moments need. Seam: the planning module's TodayRing maps onto this
/// (planned minutes, done minutes, task count, done count).
/// </summary>
public sealed record CraftRing(int PlannedMinutes, int DoneMinutes, int TaskCount, int DoneCount);

/// <summary>"Day done" text, from the day's ring.</summary>
public sealed record CraftDayDone(int PlannedMinutes, int DoneMinutes, int TaskCount)
{
    /// <summary>"Day done", bold.</summary>
    public string Lead => "Day done";
    /// <summary>" · 4h 30m planned, 4h 45m done"; a day without estimates says " · 3 tasks done".</summary>
    public string Rest => PlannedMinutes > 0
        ? $" · {CraftMoments.Duration(PlannedMinutes)} planned, {CraftMoments.Duration(DoneMinutes)} done"
        : $" · {TaskCount} {(TaskCount == 1 ? "task" : "tasks")} done";
    /// <summary>Lead plus rest.</summary>
    public string Text => Lead + Rest;
    /// <summary>Spoken form.</summary>
    public string Spoken => PlannedMinutes > 0
        ? $"Day done. {CraftMoments.SpokenDuration(PlannedMinutes)} planned, {CraftMoments.SpokenDuration(DoneMinutes)} done"
        : $"Day done. {TaskCount} {(TaskCount == 1 ? "task" : "tasks")} done";
}

/// <summary>Whether and how the ring close plays.</summary>
public sealed record CraftRingClose(bool Sound, bool Animate = true, double GoalToastDelay = CraftMoments.GoalToastDelay);

/// <summary>How the ring closes; movement is off with Reduce Motion.</summary>
public sealed record CraftRingClosePlan(bool UsesMovement, double CloseDuration, double CheckDelay, double CheckDuration, bool DrawsCheck);

/// <summary>Kind of fold animation.</summary>
public enum CraftFoldKind
{
    /// <summary>Rotate about the top edge.</summary>
    Rotate,
    /// <summary>Fade only (Reduce Motion).</summary>
    Fade
}

/// <summary>The fold of a completed row.</summary>
public sealed record CraftFoldPlan(CraftFoldKind Kind, double Duration, double Perspective, double EndAngle)
{
    /// <summary>Rotation in degrees at progress 0..1, eased in; always 0 for a fade.</summary>
    public double Angle(double progress)
    {
        if (Kind != CraftFoldKind.Rotate) return 0;
        var t = Math.Min(1, Math.Max(0, progress));
        return EndAngle * t * t;
    }
}

/// <summary>What Today shows when nothing is due and nothing was completed today.</summary>
public sealed record CraftEmptyToday(string Title, string Line, bool OffersInbox, bool OffersSomeday)
{
    /// <summary>Title and line, for VoiceOver.</summary>
    public string Spoken => Title + " " + Line;
}

/// <summary>
/// Craft moments: the ring that closes, the fold and an empty Today. Only platform-neutral decisions and words.
/// Self-contained: no dependency on the other planning files.
/// </summary>
public static class CraftMoments
{
    /// <summary>The daily-goal toast waits this long when it fires on the ring-closing completion.</summary>
    public const double GoalToastDelay = 2;
    /// <summary>A completed row lingers this long before the fold starts.</summary>
    public const double LingerDuration = 0.45;

    /// <summary>"4h 30m" (same rule as DayPlan.duration).</summary>
    public static string Duration(int minutes)
    {
        minutes = Math.Max(0, minutes); int h = minutes / 60, m = minutes % 60;
        if (h == 0) return $"{m}m";
        return m == 0 ? $"{h}h" : $"{h}h {m}m";
    }

    /// <summary>"1 hour 30 minutes" (same rule as DayPlan.spoken).</summary>
    public static string SpokenDuration(int minutes)
    {
        minutes = Math.Max(0, minutes); int h = minutes / 60, m = minutes % 60;
        var parts = new List<string>();
        if (h > 0) parts.Add(h == 1 ? "1 hour" : $"{h} hours");
        if (m > 0 || h == 0) parts.Add(m == 1 ? "1 minute" : $"{m} minutes");
        return string.Join(" ", parts);
    }

    /// <summary>Non-null once every task planned for today is done.</summary>
    public static CraftDayDone? DayDone(CraftRing ring)
        => ring.TaskCount > 0 && ring.DoneCount >= ring.TaskCount ? new CraftDayDone(ring.PlannedMinutes, ring.DoneMinutes, ring.TaskCount) : null;

    /// <summary>
    /// "Tomorrow: 4 tasks, first at 9:00." <paramref name="tomorrowPlan"/> is DayPlan.todayTasks for tomorrow, already
    /// restricted to rows without a parent; <paramref name="start"/> gives a task's start (TaskPlanning.start) and
    /// <paramref name="clock"/> formats a time (ClockFormat).
    /// </summary>
    public static string TomorrowLine(IReadOnlyList<System.Text.Json.Nodes.JsonObject> tomorrowPlan, Func<System.Text.Json.Nodes.JsonObject, DateTimeOffset?> start, Func<DateTimeOffset, string> clock)
    {
        if (tomorrowPlan.Count == 0) return "Nothing is planned for tomorrow yet.";
        var count = $"{tomorrowPlan.Count} {(tomorrowPlan.Count == 1 ? "task" : "tasks")}";
        var starts = tomorrowPlan.Select(start).Where(s => s.HasValue).Select(s => s!.Value).ToList();
        if (starts.Count == 0) return $"Tomorrow: {count}.";
        return $"Tomorrow: {count}, first at {clock(starts.Min())}.";
    }

    /// <summary>Per-account key holding the day on which the ring last closed.</summary>
    public static string RingCloseKey(string account) => "lastRingClose." + account;

    /// <summary>Whether the completion just saved closes the ring, once per day.</summary>
    public static CraftRingClose? RingClose(bool isDone, string today, string? lastClosedDay, bool soundEnabled)
        => isDone && today.Length > 0 && lastClosedDay != today ? new CraftRingClose(soundEnabled) : null;

    /// <summary>Derived-from-state trigger: previous ring for today with open tasks becomes done while the app is active.</summary>
    public static CraftRingClose? RingClose(CraftRing? previous, string? previousDay, CraftRing current, string today, string? lastClosedDay, bool soundEnabled, bool appActive)
    {
        if (!appActive || previous is null || previousDay != today || previous.TaskCount <= 0 || DayDone(previous) is not null) return null;
        return RingClose(DayDone(current) is not null, today, lastClosedDay, soundEnabled);
    }

    /// <summary>Ring close animation plan.</summary>
    public static CraftRingClosePlan RingClosePlan(bool reduceMotion)
        => reduceMotion ? new CraftRingClosePlan(false, 0.2, 0, 0.2, true) : new CraftRingClosePlan(true, 0.6, 0.6, 0.3, true);

    /// <summary>Fold animation plan.</summary>
    public static CraftFoldPlan FoldPlan(bool reduceMotion)
        => reduceMotion ? new CraftFoldPlan(CraftFoldKind.Fade, 0.15, 0, 0) : new CraftFoldPlan(CraftFoldKind.Rotate, 0.26, 400, -90);

    /// <summary>The empty Today's words.</summary>
    public static CraftEmptyToday EmptyToday(int inboxCount, int somedayCount)
    {
        var line = "Nothing is due.";
        if (inboxCount >= 1) line += inboxCount == 1 ? " 1 task in Inbox is waiting for a day." : $" {inboxCount} tasks in Inbox are waiting for a day.";
        return new CraftEmptyToday("A clear day.", line, inboxCount >= 1, somedayCount >= 1);
    }
}
