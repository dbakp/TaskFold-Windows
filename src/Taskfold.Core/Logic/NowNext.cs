using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Raised when a focus-session command is invalid (Swift <c>FocusFailure</c>).</summary>
public sealed class NowNextFocusException(string message) : Exception(message);

/// <summary>
/// The part of the Swift <c>FocusSession</c> that NowNext reads: UTC milliseconds are the durable clock.
/// (Document encoding, resume and extend are not ported here.)
/// </summary>
public sealed class NowNextFocusSession
{
    /// <summary>Session status.</summary>
    public enum SessionStatus { Running, Paused, Stopped }

    /// <summary>2101-01-01 UTC in milliseconds.</summary>
    public const long MaximumTimestamp = 4_133_980_800_000;

    public string Id { get; private set; } = "";
    public string TaskId { get; private set; } = "";
    public int DurationSeconds { get; private set; }
    public long ElapsedMilliseconds { get; private set; }
    public long StartedAt { get; private set; }
    public long ChangedAt { get; private set; }
    public long? RunningSince { get; private set; }
    public SessionStatus Status { get; private set; }

    NowNextFocusSession() { }

    /// <summary>Starts a running session for a task id (a UUID) of 1..180 minutes.</summary>
    public NowNextFocusSession(string taskId, int minutes, DateTimeOffset now, string? id = null)
    {
        if (!Guid.TryParse(taskId, out _) || minutes is < 1 or > 180 || Milliseconds(now) is not { } time)
            throw new NowNextFocusException("Choose a task and a Focus duration from 1 to 180 minutes.");
        Id = (id ?? Guid.NewGuid().ToString("D")).ToLowerInvariant();
        TaskId = taskId.ToLowerInvariant();
        DurationSeconds = minutes * 60; ElapsedMilliseconds = 0;
        StartedAt = time; ChangedAt = time; RunningSince = time; Status = SessionStatus.Running;
    }

    /// <summary>Floored epoch milliseconds, nil outside 0..2101.</summary>
    public static long? Milliseconds(DateTimeOffset date)
    {
        var value = Math.Floor((date.UtcTicks - DateTime.UnixEpoch.Ticks) / (double)TimeSpan.TicksPerMillisecond);
        if (!double.IsFinite(value) || value < 0 || value > MaximumTimestamp) return null;
        return (long)value;
    }

    /// <summary>Elapsed milliseconds at <paramref name="now"/>, capped at the duration.</summary>
    public long Elapsed(DateTimeOffset now)
    {
        var limit = (long)DurationSeconds * 1000;
        if (Status != SessionStatus.Running || RunningSince is not { } run || Milliseconds(now) is not { } time) return ElapsedMilliseconds;
        return Math.Min(limit, ElapsedMilliseconds + Math.Max(0, time - run));
    }

    /// <summary>Seconds left.</summary>
    public double Remaining(DateTimeOffset now) => ((long)DurationSeconds * 1000 - Elapsed(now)) / 1000.0;

    /// <summary>True when no time is left.</summary>
    public bool Finished(DateTimeOffset now) => Remaining(now) == 0;

    NowNextFocusSession Copy() => (NowNextFocusSession)MemberwiseClone();

    long CommandTime(DateTimeOffset date)
    {
        if (Milliseconds(date) is not { } time) throw new NowNextFocusException("Check the device clock before changing this session.");
        return Math.Max(ChangedAt, time);
    }

    /// <summary>A paused copy.</summary>
    public NowNextFocusSession Paused(DateTimeOffset now)
    {
        if (Status != SessionStatus.Running) throw new NowNextFocusException("This session is already paused or ended.");
        var next = Copy(); next.ElapsedMilliseconds = Elapsed(now); next.ChangedAt = CommandTime(now);
        next.RunningSince = null; next.Status = SessionStatus.Paused; return next;
    }

    /// <summary>A stopped copy.</summary>
    public NowNextFocusSession Stopped(DateTimeOffset now)
    {
        if (Status == SessionStatus.Stopped) throw new NowNextFocusException("This session has already ended.");
        var next = Copy(); next.ElapsedMilliseconds = Elapsed(now); next.ChangedAt = CommandTime(now);
        next.RunningSince = null; next.Status = SessionStatus.Stopped; return next;
    }
}

/// <summary>The running Focus block shown by <see cref="NowNext"/>.</summary>
public sealed record NowNextFocus(string TaskId, string Title, double Remaining, bool Paused);

/// <summary>The next timed block or untimed task shown by <see cref="NowNext"/>.</summary>
public sealed record NowNextNext(string TaskId, string Title, string? Time, bool InProgress);

/// <summary>Resolved menu bar item: a Focus session, the next task, or nothing.</summary>
public sealed record NowNextItem
{
    /// <summary>Which of the cases this is.</summary>
    public enum ItemKind { Focus, Next, Clear }

    public ItemKind Kind { get; init; }
    public NowNextFocus? Focus { get; init; }
    public NowNextNext? Next { get; init; }

    public static NowNextItem OfFocus(NowNextFocus value) => new() { Kind = ItemKind.Focus, Focus = value };
    public static NowNextItem OfNext(NowNextNext value) => new() { Kind = ItemKind.Next, Next = value };
    public static readonly NowNextItem Clear = new() { Kind = ItemKind.Clear };
}

/// <summary>
/// What the menu bar shows at a glance: the running Focus session, otherwise the next timed block, otherwise the next
/// task due today. Pure: it reads a Focus session and task rows and never writes.
/// </summary>
public static class NowNext
{
    sealed record Timed(JsonObject Task, DateTimeOffset Start, DateTimeOffset End);

    /// <summary>Resolves the current item at <paramref name="now"/> in <paramref name="zone"/>.</summary>
    public static NowNextItem Resolve(NowNextFocusSession? focus, IReadOnlyList<JsonObject> tasks, DateTimeOffset now, TimeZoneInfo zone)
    {
        var open = tasks.Where(t => Row.MayComplete(t) && !Row.Completed(t) && t.Id().Length > 0).ToList();
        if (focus is not null && focus.Status != NowNextFocusSession.SessionStatus.Stopped && !focus.Finished(now))
        {
            var task = open.FirstOrDefault(t => t.Id().ToLowerInvariant() == focus.TaskId.ToLowerInvariant());
            if (task is not null)
                return NowNextItem.OfFocus(new NowNextFocus(task.Id(), DisplayTitle(task), focus.Remaining(now), focus.Status == NowNextFocusSession.SessionStatus.Paused));
        }
        var todayDay = Civil.Today(now, zone);
        var today = Civil.Key(todayDay);
        var todays = open.Where(t => t.StrOr("due_date") == today).ToList();
        var timed = new List<Timed>();
        foreach (var task in todays)
        {
            if (Clock(task.StrOr("due_time"), todayDay, zone) is not { } start) continue;
            timed.Add(new Timed(task, start, start.AddSeconds((Row.DurationMinutes(task) ?? 0) * 60.0)));
        }
        // In progress first, then the soonest upcoming block.
        Timed? running = null;
        foreach (var item in timed.Where(t => t.Start <= now && t.End > now))
            if (running is null || item.Start > running.Start) running = item;
        if (running is not null)
            return NowNextItem.OfNext(new NowNextNext(running.Task.Id(), DisplayTitle(running.Task), running.Task.Str("due_time"), true));
        var upcoming = timed.Where(t => t.Start > now)
            .OrderBy(t => t.Start).ThenBy(t => t.Task.Id(), StringComparer.Ordinal).FirstOrDefault();
        if (upcoming is not null)
            return NowNextItem.OfNext(new NowNextNext(upcoming.Task.Id(), DisplayTitle(upcoming.Task), upcoming.Task.Str("due_time"), false));
        var untimed = todays.Where(t => Clock(t.StrOr("due_time"), todayDay, zone) is null)
            .OrderBy(Row.Priority).ThenBy(t => Row.Title(t).ToLowerInvariant(), StringComparer.Ordinal).ThenBy(t => t.Id(), StringComparer.Ordinal).FirstOrDefault();
        if (untimed is not null) return NowNextItem.OfNext(new NowNextNext(untimed.Id(), DisplayTitle(untimed), null, false));
        // Timed blocks that already passed today are still due today; show the most recent one.
        Timed? late = null;
        foreach (var item in timed) if (late is null || late.Start < item.Start) late = item;
        if (late is not null) return NowNextItem.OfNext(new NowNextNext(late.Task.Id(), DisplayTitle(late.Task), late.Task.Str("due_time"), false));
        return NowNextItem.Clear;
    }

    /// <summary>The task a quick action (complete, start focus, snooze) applies to, if any.</summary>
    public static string? TaskId(NowNextItem item) => item.Kind switch { NowNextItem.ItemKind.Focus => item.Focus!.TaskId, NowNextItem.ItemKind.Next => item.Next!.TaskId, _ => null };

    /// <summary>"18m", "1h 05m", "45s": remaining time rounded up so it never reads 0 while the timer still runs.</summary>
    public static string RemainingText(double seconds)
    {
        var total = (int)Math.Max(0, Math.Ceiling(seconds));
        if (total < 60) return $"{total}s";
        var minutes = (total + 59) / 60;
        return minutes < 60 ? $"{minutes}m" : string.Create(CultureInfo.InvariantCulture, $"{minutes / 60}h {minutes % 60:00}m");
    }

    /// <summary>The optional title next to the menu bar icon, e.g. "▸ Write report · 18m".</summary>
    public static string? CompactTitle(NowNextItem item, int limit = 24)
    {
        switch (item.Kind)
        {
            case NowNextItem.ItemKind.Clear: return null;
            case NowNextItem.ItemKind.Focus:
                var f = item.Focus!;
                return "▸ " + Truncated(f.Title, limit) + " · " + (f.Paused ? "paused " : "") + RemainingText(f.Remaining);
            default:
                var n = item.Next!;
                return (n.InProgress ? "▸ " : "") + (n.Time is { } t ? t + " " : "") + Truncated(n.Title, limit);
        }
    }

    /// <summary>One spoken line for VoiceOver and the menu's header.</summary>
    public static string Summary(NowNextItem item)
    {
        switch (item.Kind)
        {
            case NowNextItem.ItemKind.Clear: return "Nothing due today";
            case NowNextItem.ItemKind.Focus:
                var f = item.Focus!;
                return $"Focusing on {f.Title}, {RemainingText(f.Remaining)} left" + (f.Paused ? ", paused" : "");
            default:
                var n = item.Next!;
                return (n.InProgress ? "Now: " : "Next: ") + n.Title + (n.Time is { } t ? $" at {t}" : "");
        }
    }

    /// <summary>Cuts to <paramref name="limit"/> characters (grapheme clusters) with an ellipsis.</summary>
    public static string Truncated(string text, int limit)
    {
        var info = new StringInfo(text);
        if (limit <= 1 || info.LengthInTextElements <= limit) return text;
        return TrimSpaces(info.SubstringByTextElements(0, limit - 1)) + "…";
    }

    internal static string TrimSpaces(string s)
    {
        static bool Space(char c) => c == '\t' || char.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
        var a = 0; var b = s.Length;
        while (a < b && Space(s[a])) a++;
        while (b > a && Space(s[b - 1])) b--;
        return s[a..b];
    }

    static string DisplayTitle(JsonObject task)
    {
        var title = Row.Title(task).Trim();
        return title.Length == 0 ? "Untitled task" : title;
    }

    static DateTimeOffset? Clock(string text, DateOnly day, TimeZoneInfo zone)
    {
        var parts = new List<int>();
        foreach (var piece in text.Split(':', StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(piece, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) parts.Add(n);
        if (parts.Count < 2 || parts[0] is < 0 or > 23 || parts[1] is < 0 or > 59) return null;
        return Civil.WallTime(day, parts[0], parts[1], zone);
    }
}
