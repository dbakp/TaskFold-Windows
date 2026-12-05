using System.Text.Json.Nodes;

namespace Taskfold.Core;

public enum InsightsScope { Mine, Workspace }

/// <summary>One day in the Insights window, with how much of it the ledger covers.</summary>
public sealed record ActivityDay(string Id, DateOnly Date, int Count, MomentumCoverage Coverage, bool RestDay);

/// <summary>One counted completion: a task occurrence, the instant it was completed, and who completed it.</summary>
public sealed record ActivityCredit(string TaskId, string Lifecycle, long Version, DateTimeOffset Date, string ProjectId, string? Actor);

/// <summary>
/// Insights computed from the ledger exactly like the Mac's <c>InsightsReading</c>: a completion counts once per task occurrence,
/// reopening removes its credit from the original day, changing the completion time moves it, deletion keeps recorded credit,
/// and the epoch (<c>task_activity_epoch.recorded_from</c>) says from when the history can be trusted.
/// </summary>
public sealed class ActivityInsights
{
    public IReadOnlyList<ActivityDay> Days { get; private set; } = [];
    public IReadOnlyList<ActivityCredit> Credits { get; private set; } = [];
    public int Today { get; private set; }
    public int Week { get; private set; }
    public int Malformed { get; private set; }
    public DateTimeOffset? RecordedFrom { get; private set; }
    public bool HistoryIncomplete { get; private set; }
    public DateTimeOffset WindowStart { get; private set; }
    public DateTimeOffset WindowEnd { get; private set; }
    public DateTimeOffset WeekStart { get; private set; }
    public InsightsScope Scope { get; private set; }
    public bool HasHistory => RecordedFrom is not null;
    public bool Reliable => HasHistory && Malformed == 0;
    public int Total => Credits.Count;

    /// <summary>Start of a civil day in a zone (the first valid instant of that day when midnight does not exist).</summary>
    public static DateTimeOffset DayStart(DateOnly day, TimeZoneInfo zone)
    {
        for (var hour = 0; hour < 4; hour++) if (Civil.WallTime(day, hour, 0, zone) is { } t) return t;
        return new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
    }

    static string StateProject(JsonObject row, string key) => (row.Obj(key)?.Str("project_id") ?? "").ToLowerInvariant();

    public static ActivityInsights Read(string account, IEnumerable<JsonObject> activity, IEnumerable<JsonObject> epoch, MomentumGoals goals,
        InsightsScope scope = InsightsScope.Mine, string? projectId = null, IEnumerable<string>? accessibleProjects = null, int windowDays = 7, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.Now;
        var result = new ActivityInsights { Scope = scope };
        MomentumGoals valid;
        try { valid = goals.Validated(); } catch (MomentumFailureException) { valid = new MomentumGoals(goals.TimeZone); result.Malformed = 1; }
        var zone = valid.Zone;
        var today = Civil.Today(now, zone);
        var todayStart = DayStart(today, zone);
        var windowFirst = Civil.AddDays(today, -(Math.Clamp(windowDays, 1, 366) - 1)) ?? today;
        result.WindowStart = DayStart(windowFirst, zone);
        result.WindowEnd = DayStart(Civil.AddDays(today, 1) ?? today, zone);
        result.WeekStart = DayStart(valid.WeekStartOf(today), zone);
        if (string.IsNullOrEmpty(account) || result.Malformed > 0) return result;

        var epochRows = epoch.Where(r => r.Id() == "current").ToList();
        if (epochRows.Count == 1 && Wire.ParseInstant(epochRows[0].Str("recorded_from")) is { } from && from <= now) result.RecordedFrom = from;
        else if (epochRows.Count > 0) result.Malformed++;
        var root = result.RecordedFrom;

        var me = account.ToLowerInvariant();
        var accessible = (accessibleProjects ?? []).Select(p => p.ToLowerInvariant()).ToHashSet();
        var unique = new Dictionary<string, TaskActivity>();
        var blocked = new HashSet<string>();
        foreach (var row in activity)
        {
            var projects = new[] { StateProject(row, "before_state"), StateProject(row, "after_state") };
            if (row.StrOr("user_id").ToLowerInvariant() != me && !projects.Any(p => p.Length > 0 && accessible.Contains(p))) continue;
            if (TaskActivity.Parse(row) is not { } e) { result.Malformed++; continue; }
            if (e.RecordedAt > now || blocked.Contains(e.Id)) continue;
            if (unique.TryGetValue(e.Id, out var previous) && !previous.SameRow(e)) { unique.Remove(e.Id); blocked.Add(e.Id); result.Malformed++; }
            else unique[e.Id] = e;
        }

        var latest = new Dictionary<string, long>();
        var active = new Dictionary<string, ActivityCredit>();
        var deleted = new HashSet<string>();
        var lifecycles = new Dictionary<string, string>();
        var archived = new List<ActivityCredit>();
        var occurrences = new Dictionary<string, string>();
        if (root is not null)
        {
            foreach (var e in unique.Values.OrderBy(x => x.Sequence).ThenBy(x => x.Id, StringComparer.Ordinal))
            {
                if (e.RootContext is { } context)
                {
                    if (!context.Readable) { result.Malformed++; continue; }
                    if ((context.AfterGeneration ?? context.BeforeGeneration) is { } generation)
                    {
                        if (context.GenerationChanged || (occurrences.TryGetValue(e.TaskId, out var seen) && seen != generation))
                        {
                            // A new occurrence cannot inherit a prior counter or active completion; genuine earlier work stays as archived credit.
                            if (active.Remove(e.TaskId, out var credit)) archived.Add(credit);
                            latest.Remove(e.TaskId); deleted.Remove(e.TaskId);
                            lifecycles[e.TaskId] = "generation:" + generation;
                        }
                        occurrences[e.TaskId] = generation;
                    }
                }
                var created = e.Kinds.Contains(ActivityKind.Created);
                if (deleted.Contains(e.TaskId) && created) { deleted.Remove(e.TaskId); latest.Remove(e.TaskId); }
                if (created)
                {
                    if (active.ContainsKey(e.TaskId)) result.Malformed++;
                    lifecycles[e.TaskId] = e.Id;
                }
                if (latest.TryGetValue(e.TaskId, out var version) && e.CompletionVersion < version) continue;
                if (deleted.Contains(e.TaskId)) { if (!e.Kinds.Contains(ActivityKind.Deleted)) result.Malformed++; continue; }
                latest[e.TaskId] = e.CompletionVersion;
                if (e.RootContext is { } c2 && e.Before.Count > 0 && e.After.Count > 0 && c2.BeforeType != c2.AfterType)
                {
                    if (active.Remove(e.TaskId, out var credit)) archived.Add(credit);
                    latest.Remove(e.TaskId); lifecycles[e.TaskId] = "scope:" + e.Id;
                }
                if (e.Kinds.Contains(ActivityKind.Reopened) && e.WorkBefore && e.WorkAfter) active.Remove(e.TaskId);
                var sameOccurrence = e.RootContext?.GenerationChanged != true;
                if (e.Kinds.Contains(ActivityKind.Completed) && e.WorkBefore && e.WorkAfter && sameOccurrence)
                {
                    var date = Wire.ParseInstant(e.After.Str("completed_at")) ?? e.EffectiveAt;
                    var next = new ActivityCredit(e.TaskId, lifecycles.GetValueOrDefault(e.TaskId) ?? "existing:" + e.TaskId, e.CompletionVersion, date,
                        (e.After.Str("project_id") ?? "").ToLowerInvariant(), e.Actor?.ToLowerInvariant());
                    if (active.TryGetValue(e.TaskId, out var held) && held.Version == next.Version && held != next) result.Malformed++;
                    else active[e.TaskId] = next;
                }
                else if (e.Kinds.Contains(ActivityKind.CompletionTime) && active.TryGetValue(e.TaskId, out var credit) && e.After["completed"]?.GetValue<bool>() == true && e.WorkAfter && sameOccurrence)
                {
                    if (Wire.ParseInstant(e.After.Str("completed_at")) is { } date) active[e.TaskId] = credit with { Date = date, Version = e.CompletionVersion };
                    else { active.Remove(e.TaskId); result.Malformed++; }
                }
                if (e.Kinds.Contains(ActivityKind.Deleted))
                {
                    if (active.Remove(e.TaskId, out var gone)) archived.Add(gone);
                    deleted.Add(e.TaskId);
                }
            }
        }

        var project = projectId?.ToLowerInvariant();
        result.Credits = archived.Concat(active.Values)
            .Where(c => c.Date <= now && (scope == InsightsScope.Workspace || c.Actor == me) && (project is null || project == c.ProjectId))
            .OrderBy(c => c.Date).ThenBy(c => c.TaskId, StringComparer.Ordinal).ToList();
        result.Today = result.Credits.Count(c => c.Date >= todayStart && c.Date < result.WindowEnd);
        result.Week = result.Credits.Count(c => c.Date >= result.WeekStart && c.Date < result.WindowEnd);
        var counts = result.Credits.GroupBy(c => Civil.Today(c.Date, zone)).ToDictionary(g => g.Key, g => g.Count());
        var days = new List<ActivityDay>();
        for (var day = windowFirst; day <= today; day = Civil.AddDays(day, 1)!.Value)
        {
            var count = counts.GetValueOrDefault(day);
            var start = DayStart(day, zone); var end = DayStart(Civil.AddDays(day, 1)!.Value, zone);
            days.Add(new ActivityDay(Civil.Key(day), day, count, Coverage(start, end, root, result.HistoryIncomplete, count), !valid.ActiveWeekdays.Contains(Civil.Weekday(day) + 1)));
        }
        result.Days = days;
        return result;
    }

    /// <summary>How much of a day the ledger covers: recorded from before it, partial from within it, untracked from after it.</summary>
    public static MomentumCoverage Coverage(DateTimeOffset start, DateTimeOffset end, DateTimeOffset? root, bool incomplete, int count)
    {
        var value = root is not { } from ? MomentumCoverage.Untracked : from >= end ? MomentumCoverage.Untracked : from > start ? MomentumCoverage.Partial : MomentumCoverage.Recorded;
        if (value == MomentumCoverage.Untracked && count > 0) value = MomentumCoverage.Partial;
        if (incomplete && value == MomentumCoverage.Recorded) value = MomentumCoverage.Partial;
        return value;
    }
}

/// <summary>One line in a project's recorded activity.</summary>
public sealed record ActivityLine(TaskActivity Event, string Title, string Actor, JsonObject? Task);

/// <summary>Events recorded together (one write or server transaction by one person), shown as one expandable row.</summary>
public sealed record ActivityGroup(string Id, IReadOnlyList<TaskActivity> Events)
{
    public string Title
    {
        get
        {
            if (Events.All(e => e.Kinds.Count == 1 && e.Kinds[0] == ActivityKind.Completed)) return "Completed together";
            if (Events.All(e => e.Kinds.Count == 1 && e.Kinds[0] == ActivityKind.Reopened)) return "Reopened together";
            return "Changes recorded together";
        }
    }

    public static bool NewestFirst(TaskActivity a, TaskActivity b)
        => a.RecordedAt != b.RecordedAt ? a.RecordedAt > b.RecordedAt : a.Sequence != b.Sequence ? a.Sequence > b.Sequence : string.CompareOrdinal(a.Id, b.Id) < 0;

    public static IReadOnlyList<ActivityGroup> Reading(IEnumerable<TaskActivity> source)
    {
        var buckets = new Dictionary<string, List<TaskActivity>>();
        var order = new List<string>();
        foreach (var e in source)
        {
            var key = e.Operation is { } op && !string.IsNullOrEmpty(e.Actor)
                ? "operation-" + Digest.Sha256Hex(string.Join("\u001f", op.Origin, op.Id, e.Actor.ToLowerInvariant()))
                : "event-" + e.Id;
            if (!buckets.TryGetValue(key, out var list)) { buckets[key] = list = []; order.Add(key); }
            list.Add(e);
        }
        return buckets.Select(p => new ActivityGroup(p.Key, p.Value.OrderBy(e => e, Comparer<TaskActivity>.Create((x, y) => NewestFirst(x, y) ? -1 : NewestFirst(y, x) ? 1 : 0)).ToList()))
            .OrderBy(g => g.Events[0], Comparer<TaskActivity>.Create((x, y) => NewestFirst(x, y) ? -1 : NewestFirst(y, x) ? 1 : 0)).ToList();
    }
}

/// <summary>
/// What the ledger says about one project over the last seven days, plus its timeline. Counts follow the Mac's
/// <c>ProjectPulseReading</c> (events are counted by when they were recorded, and a re-incarnated or retyped row never counts as completion).
/// </summary>
public sealed class ProjectActivity
{
    public IReadOnlyList<TaskActivity> Events { get; private set; } = [];
    public IReadOnlyList<TaskActivity> Timeline { get; private set; } = [];
    public int Malformed { get; private set; }
    public int Completions { get; private set; }
    public int Reopens { get; private set; }
    public int Additions { get; private set; }
    public int MovedIn { get; private set; }
    public int MovedOut { get; private set; }
    public DateTimeOffset Start { get; private set; }
    public DateTimeOffset End { get; private set; }
    public DateTimeOffset? RecordedFrom { get; private set; }
    public IReadOnlyList<InsightsDay> Last7 { get; private set; } = [];
    public bool HasHistory => RecordedFrom is not null;
    /// <summary>The history does not reach back over the whole week.</summary>
    public bool Partial => RecordedFrom is not { } from || from > Start;

    public static ProjectActivity Read(string project, IEnumerable<JsonObject> activity, IEnumerable<JsonObject> epoch, DateTimeOffset now, TimeZoneInfo zone)
    {
        var result = new ProjectActivity();
        var today = Civil.Today(now, zone);
        result.End = ActivityInsights.DayStart(Civil.AddDays(today, 1) ?? today, zone);
        result.Start = ActivityInsights.DayStart(Civil.AddDays(today, -6) ?? today, zone);
        var epochRows = epoch.Where(r => r.Id() == "current").ToList();
        if (epochRows.Count == 1 && Wire.ParseInstant(epochRows[0].Str("recorded_from")) is { } from && from <= now) result.RecordedFrom = from;

        var seen = new HashSet<string>();
        var events = new List<TaskActivity>();
        foreach (var row in activity)
        {
            if (TaskActivity.Parse(row) is not { } e) { result.Malformed++; continue; }
            if (!seen.Add(e.Id) || !e.Involves(project)) continue;
            if (e.RootContext is { Readable: false }) result.Malformed++;
            events.Add(e);
        }
        events.Sort((a, b) => a.Sequence != b.Sequence ? b.Sequence.CompareTo(a.Sequence) : string.CompareOrdinal(b.Id, a.Id));
        result.Events = events;
        result.Timeline = events.Where(e => e.RecordedAt <= now).OrderBy(e => e, Comparer<TaskActivity>.Create((x, y) => ActivityGroup.NewestFirst(x, y) ? -1 : ActivityGroup.NewestFirst(y, x) ? 1 : 0)).ToList();

        var recent = events.Where(e => e.RecordedAt >= result.Start && e.RecordedAt < result.End && e.RecordedAt <= now).ToList();
        bool before(TaskActivity e) => string.Equals(e.Before.Str("project_id"), project, StringComparison.OrdinalIgnoreCase);
        bool after(TaskActivity e) => string.Equals(e.After.Str("project_id"), project, StringComparison.OrdinalIgnoreCase);
        bool sameOccurrence(TaskActivity e) => e.RootContext?.GenerationChanged != true;
        var completions = recent.Where(e => e.Kinds.Contains(ActivityKind.Completed) && sameOccurrence(e) && e.WorkBefore && e.WorkAfter && after(e)).ToList();
        result.Completions = completions.Count;
        result.Reopens = recent.Count(e => e.Kinds.Contains(ActivityKind.Reopened) && sameOccurrence(e) && e.WorkBefore && e.WorkAfter && before(e));
        result.Additions = recent.Count(e => e.Kinds.Contains(ActivityKind.Created) && e.WorkAfter && after(e));
        result.MovedIn = recent.Count(e => !before(e) && after(e) && e.WorkAfter && e.Kinds.Contains(ActivityKind.Moved));
        result.MovedOut = recent.Count(e => before(e) && !after(e) && e.WorkBefore && e.Kinds.Contains(ActivityKind.Moved));

        var counts = completions.GroupBy(e => Civil.Today(e.RecordedAt, zone)).ToDictionary(g => g.Key, g => g.Count());
        result.Last7 = Enumerable.Range(0, 7).Select(i => Civil.AddDays(today, i - 6) ?? today)
            .Select(d => new InsightsDay(Civil.Key(d), d, counts.GetValueOrDefault(d), false, d == today)).ToList();
        return result;
    }

    /// <summary>The kinds as the timeline names them: a row that changed type reads "Type changed", not completed or reopened.</summary>
    public static string TitleOf(TaskActivity e)
    {
        var kinds = e.Kinds.ToList();
        if (e.RootContext is { Readable: true, BeforeType: { } bt, AfterType: { } at } && bt != at)
            return string.Join(" · ", kinds.Where(k => k is not (ActivityKind.Completed or ActivityKind.Reopened)).Select(k => k.Title()).Append("Type changed"));
        return string.Join(" · ", kinds.Select(k => k.Title()));
    }

    /// <summary>Who did it ("You", a collaborator's name, "Collaborator" or "Name unavailable") and the task as it is now, when still reachable.</summary>
    public static (string Actor, JsonObject? Task) Context(TaskActivity e, string project, IEnumerable<JsonObject> tasks, IEnumerable<JsonObject> projects, IEnumerable<JsonObject> members, string account)
    {
        var accessible = projects.Select(p => p.Id().ToLowerInvariant()).ToHashSet();
        if (string.IsNullOrEmpty(account) || !e.Involves(project) || !accessible.Contains(project.ToLowerInvariant())) return ("Name unavailable", null);
        string actor;
        if (e.Actor is { } a && string.Equals(a, account, StringComparison.OrdinalIgnoreCase)) actor = "You";
        else if (e.Actor is { } other)
        {
            var name = members.FirstOrDefault(m => string.Equals(m.Str("user_id") ?? m.Id(), other, StringComparison.OrdinalIgnoreCase))?.StrOr("display_name").Trim() ?? "";
            actor = name.Length == 0 ? "Collaborator" : name;
        }
        else actor = "Name unavailable";
        var matches = tasks.Where(t => string.Equals(t.Id(), e.TaskId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count != 1) return (actor, null);
        var current = matches[0];
        var pid = current.StrOr("project_id");
        var reachable = pid.Length == 0 ? string.Equals(current.StrOr("user_id"), account, StringComparison.OrdinalIgnoreCase) : accessible.Contains(pid.ToLowerInvariant());
        if (!reachable) return (actor, null);
        if (e.RootContext is { } context)
        {
            var generation = context.AfterGeneration ?? context.BeforeGeneration;
            if (!context.Readable || generation == TaskRootActivityContext.LegacyGeneration
                || !string.Equals(current.StrOr("user_id"), e.Owner, StringComparison.OrdinalIgnoreCase)
                || generation != TaskRootActivityContext.Uuid(current.Str("task_generation"))) return (actor, null);
        }
        return (actor, current);
    }

    /// <summary>Where a state put the task: the project's name, "Inbox" or "Another project".</summary>
    public static string Place(JsonObject state, IEnumerable<JsonObject> projects)
    {
        var id = state.Str("project_id");
        if (string.IsNullOrEmpty(id)) return "Inbox";
        return projects.FirstOrDefault(p => string.Equals(p.Id(), id, StringComparison.OrdinalIgnoreCase))?.StrOr("name") ?? "Another project";
    }
}
