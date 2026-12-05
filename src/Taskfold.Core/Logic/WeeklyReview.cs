using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>The guided Weekly review steps.</summary>
public enum WeeklyReviewStep { Inbox, Slipped, Estimates, Projects, Someday, NextWeek }

/// <summary>Step metadata.</summary>
public static class WeeklyReviewStepInfo
{
    /// <summary>1-based and stable.</summary>
    public static int Number(this WeeklyReviewStep s) => (int)s + 1;
    /// <summary><c>weeklyReviewStep-&lt;number&gt;</c>.</summary>
    public static string Identifier(this WeeklyReviewStep s) => $"weeklyReviewStep-{s.Number()}";
    /// <summary>Display title.</summary>
    public static string Title(this WeeklyReviewStep s) => s switch
    {
        WeeklyReviewStep.Inbox => "Inbox",
        WeeklyReviewStep.Slipped => "Slipped last week",
        WeeklyReviewStep.Estimates => "Estimates",
        WeeklyReviewStep.Projects => "Next actions",
        WeeklyReviewStep.Someday => "Someday",
        _ => "Next week",
    };
    /// <summary>SF Symbol name used on Apple platforms.</summary>
    public static string Symbol(this WeeklyReviewStep s) => s switch
    {
        WeeklyReviewStep.Inbox => "tray",
        WeeklyReviewStep.Slipped => "arrow.uturn.forward",
        WeeklyReviewStep.Estimates => "timer",
        WeeklyReviewStep.Projects => "folder",
        WeeklyReviewStep.Someday => "moon.zzz",
        _ => "calendar",
    };
}

/// <summary>What the person did, for the done screen. Counts only; never a score.</summary>
public sealed class WeeklyReviewProgress
{
    public int InboxCleared { get; set; }
    public int Rescheduled { get; set; }
    public int MovedToSomeday { get; set; }
    public int Deleted { get; set; }
    public int ProjectsFixed { get; set; }
    public int SomedayReviewed { get; set; }
    public int Skipped { get; set; }

    public bool IsEmpty => InboxCleared + Rescheduled + MovedToSomeday + Deleted + ProjectsFixed + SomedayReviewed == 0;
    static string Count(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";
    public string Headline => IsEmpty ? "You’re up to date" : "Review finished";

    /// <summary>Short sentences for what changed. Empty when nothing did.</summary>
    public List<string> Lines
    {
        get
        {
            var result = new List<string>();
            if (InboxCleared > 0) result.Add(Count(InboxCleared, "inbox task sorted", "inbox tasks sorted"));
            if (Rescheduled > 0) result.Add(Count(Rescheduled, "slipped task rescheduled", "slipped tasks rescheduled"));
            if (MovedToSomeday > 0) result.Add(Count(MovedToSomeday, "task moved to Someday", "tasks moved to Someday"));
            if (Deleted > 0) result.Add(Count(Deleted, "task deleted", "tasks deleted"));
            if (ProjectsFixed > 0) result.Add(Count(ProjectsFixed, "project given a next action", "projects given a next action"));
            if (SomedayReviewed > 0) result.Add(Count(SomedayReviewed, "Someday idea reviewed", "Someday ideas reviewed"));
            return result;
        }
    }

    public string Summary => IsEmpty ? "Nothing needed changing this week." : string.Join(". ", Lines) + ".";
}

/// <summary>
/// The pure decisions of the guided Weekly review (last-reviewed row, due date, steps, slipped tasks, projects without a
/// next action). Not ported: the next-week load and the week-in-rings summary, which sit on the DayPlan capacity code.
/// </summary>
public static class WeeklyReview
{
    public const string Table = "view_orders";
    public const string Key = "weekly:review";
    public const int LookbackDays = 7;
    public const int NextWeekDays = 7;
    public const int IntervalDays = 7;
    /// <summary>Friday in Gregorian numbering (Sunday = 1).</summary>
    public const int DefaultReminderWeekday = 6;
    public const int DefaultReminderMinutes = 16 * 60;
    public const string ReminderIdentifier = "taskfold.weekly-review";

    public static bool IsKey(string key) => key == Key;

    /// <summary>Tolerant read. A row of another account, a malformed value or no row reads as never reviewed.</summary>
    public static DateTimeOffset? LastReviewed(IReadOnlyList<JsonObject> rows, string account)
    {
        if (account.Length == 0) return null;
        var row = rows.FirstOrDefault(r => r.Id() == Key);
        if (row is null || row.StrOr("user_id").ToLowerInvariant() != account.ToLowerInvariant()) return null;
        if (row.Arr("ids") is not { Count: > 0 } ids || ids[0] is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.String) return null;
        return DateTimeOffset.TryParseExact(v.GetValue<string>(), "yyyy-MM-dd'T'HH:mm:ssK", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var t) ? t : null;
    }

    /// <summary>The change that stamps a finished review. Refuses another workspace's row.</summary>
    public static Mutation MarkReviewed(DateTimeOffset now, IReadOnlyList<JsonObject> rows, string account)
    {
        if (account.Length == 0) throw new BreakdownFailureException("Open your workspace before finishing a review.");
        var existing = rows.FirstOrDefault(r => r.Id() == Key);
        if (existing is not null && existing.StrOr("user_id").ToLowerInvariant() != account.ToLowerInvariant())
            throw new BreakdownFailureException("This review record belongs to another workspace.");
        return new Mutation
        {
            Table = Table, RecordId = Key, Method = existing is null ? Mutation.Post : Mutation.Patch,
            Fields = new JsonObject { ["id"] = Key, ["user_id"] = account, ["ids"] = new JsonArray(Wire.Instant(now)) },
        };
    }

    /// <summary>Whole calendar days since the last review, null when never reviewed.</summary>
    public static int? DaysSince(DateTimeOffset? last, DateTimeOffset now, TimeZoneInfo zone)
        => last is { } l ? Math.Max(0, Civil.DaysBetween(Civil.Today(l, zone), Civil.Today(now, zone))) : null;

    /// <summary>True when never reviewed or reviewed at least 7 calendar days ago.</summary>
    public static bool IsDue(DateTimeOffset? lastReviewed, DateTimeOffset now, TimeZoneInfo zone)
        => DaysSince(lastReviewed, now, zone) is not { } days || days >= IntervalDays;

    /// <summary>"Last review: never", "Reviewed today", "Reviewed yesterday", "Reviewed 3 days ago".</summary>
    public static string StatusText(DateTimeOffset? lastReviewed, DateTimeOffset now, TimeZoneInfo zone)
        => DaysSince(lastReviewed, now, zone) switch { null => "Last review: never", 0 => "Reviewed today", 1 => "Reviewed yesterday", { } d => $"Reviewed {d} days ago" };

    /// <summary>The next time the weekly reminder fires: the first <paramref name="weekday"/> (Gregorian, Sunday = 1) at <paramref name="minutes"/> strictly after <paramref name="now"/>.</summary>
    public static DateTimeOffset? NextReminder(DateTimeOffset now, int weekday, int minutes, TimeZoneInfo zone)
    {
        if (weekday is < 1 or > 7 || minutes is < 0 or >= 1440) return null;
        var today = Civil.Today(now, zone);
        for (var i = 0; i <= 14; i++)
        {
            if (Civil.AddDays(today, i) is not { } day || Civil.Weekday(day) + 1 != weekday) continue;
            if (Civil.WallTime(day, minutes / 60, minutes % 60, zone) is { } t && t > now) return t;
        }
        return null;
    }

    /// <summary>The steps worth showing, in order. Empty steps are left out; Next week always stays.</summary>
    public static List<WeeklyReviewStep> Steps(int inbox, int slipped, bool estimatesReliable, int projectsWithoutNext, int somedayStale)
    {
        var result = new List<WeeklyReviewStep>();
        if (inbox > 0) result.Add(WeeklyReviewStep.Inbox);
        if (slipped > 0) result.Add(WeeklyReviewStep.Slipped);
        if (estimatesReliable) result.Add(WeeklyReviewStep.Estimates);
        if (projectsWithoutNext > 0) result.Add(WeeklyReviewStep.Projects);
        if (somedayStale > 0) result.Add(WeeklyReviewStep.Someday);
        result.Add(WeeklyReviewStep.NextWeek);
        return result;
    }

    /// <summary>
    /// Open, ordinary, top-level tasks planned in the 7 days before today and still open; held tasks and read-only tasks
    /// are left out. Order: priority, nearest deadline, oldest date.
    /// </summary>
    public static List<JsonObject> Slipped(IReadOnlyList<JsonObject> tasks, string today, ISet<string>? held, TimeZoneInfo zone, Func<JsonObject, bool>? isEditable = null)
    {
        isEditable ??= _ => true;
        if (Civil.Parse(today) is not { } todayDate || today.Length != 10 || Civil.AddDays(todayDate, -LookbackDays) is not { } from) return new List<JsonObject>();
        var first = Civil.Key(from);
        var rows = tasks.Where(task =>
        {
            if (!SmartReschedule.Eligible(task) || (held?.Contains(task.Id()) ?? false) || !isEditable(task)) return false;
            var day = SmartReschedule.PlannedDay(task, zone);
            return day.Length > 0 && string.CompareOrdinal(day, first) >= 0 && string.CompareOrdinal(day, today) < 0;
        }).ToList();
        return SmartReschedule.Prioritised(rows, zone);
    }

    /// <summary>
    /// Active personal projects with no open, undated task. Archived projects (including children of archived ones), shared
    /// team projects and Someday-filed tasks do not count. Sorted by name.
    /// </summary>
    public static List<JsonObject> ProjectsWithoutNextAction(IReadOnlyList<JsonObject> projects, IReadOnlyList<JsonObject> tasks, ISet<string>? someday, string account, TimeZoneInfo zone)
    {
        var archived = ArchivedIds(projects);
        var withNext = new HashSet<string>();
        foreach (var task in tasks)
            if (SmartReschedule.Eligible(task) && !(someday?.Contains(task.Id()) ?? false) && SmartReschedule.PlannedDay(task, zone).Length == 0)
            {
                var project = task.StrOr("project_id");
                if (project.Length > 0) withNext.Add(project);
            }
        return projects.Where(p => p.Id().Length > 0 && !archived.Contains(p.Id()) && p.IsNull("team_id") && !withNext.Contains(p.Id())
                && (p.StrOr("user_id").Length == 0 || p.StrOr("user_id").ToLowerInvariant() == account.ToLowerInvariant()))
            .OrderBy(p => p.StrOr("name"), Comparer<string>.Create((a, b) => string.Compare(a, b, CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.NumericOrdering)))
            .ToList();
    }

    /// <summary>Ids of archived projects and of everything below an archived ancestor (Swift <c>ProjectOrganization.archivedIDs</c>).</summary>
    public static HashSet<string> ArchivedIds(IReadOnlyList<JsonObject> projects)
    {
        var rows = new Dictionary<string, JsonObject>();
        foreach (var p in projects) rows.TryAdd(p.Id(), p);
        var results = new Dictionary<string, bool>();
        foreach (var start in projects)
        {
            if (results.ContainsKey(start.Id())) continue;
            var cursor = start.Id(); var path = new List<string>(); var seen = new HashSet<string>(); var hidden = false;
            while (rows.TryGetValue(cursor, out var row))
            {
                if (results.TryGetValue(cursor, out var saved)) { hidden = saved; break; }
                if (!seen.Add(cursor)) { hidden = true; break; }
                path.Add(cursor);
                if (Row.FlagOf(row["is_archived"])) { hidden = true; break; }
                var parent = row.StrOr("parent_id");
                if (parent.Length == 0) break;
                if (!rows.ContainsKey(parent)) { hidden = Row.FlagOf(row["ancestor_archived"]); break; }
                cursor = parent;
            }
            foreach (var id in path) results[id] = hidden;
        }
        return results.Where(kv => kv.Value).Select(kv => kv.Key).ToHashSet();
    }
}
