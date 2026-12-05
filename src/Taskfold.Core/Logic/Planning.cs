using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>This Evening and Someday: two calm planning states that live beside a task's schedule.</summary>
public enum PlanningSlot
{
    /// <summary>This Evening.</summary>
    Evening,
    /// <summary>Someday.</summary>
    Someday,
}

/// <summary>Display helpers of <see cref="PlanningSlot"/>.</summary>
public static class PlanningSlotExtensions
{
    /// <summary>"This Evening" or "Someday".</summary>
    public static string Title(this PlanningSlot slot) => slot == PlanningSlot.Evening ? "This Evening" : "Someday";
    /// <summary>The SF Symbol name the Mac client uses.</summary>
    public static string Symbol(this PlanningSlot slot) => slot == PlanningSlot.Evening ? "moon.fill" : "moon.zzz";
}

/// <summary>The planning lists read for one civil day.</summary>
public sealed class PlanningState : IEquatable<PlanningState>
{
    /// <summary>The civil day the evening list is read for.</summary>
    public string Today { get; set; } = "";
    /// <summary>Ordered ids for <see cref="Today"/> only.</summary>
    public List<string> Evening { get; set; } = new();
    /// <summary>Someday ids, newest first.</summary>
    public List<string> Someday { get; set; } = new();
    /// <summary>Keys of valid evening rows for earlier days; removed with the next planning write.</summary>
    public List<string> ExpiredEveningKeys { get; set; } = new();

    /// <summary>Creates the state for a day.</summary>
    public PlanningState(string today) { Today = today; }

    /// <inheritdoc/>
    public bool Equals(PlanningState? o) => o is not null && Today == o.Today && Evening.SequenceEqual(o.Evening) && Someday.SequenceEqual(o.Someday) && ExpiredEveningKeys.SequenceEqual(o.ExpiredEveningKeys);
    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as PlanningState);
    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Today, Evening.Count, Someday.Count);
}

/// <summary>
/// This Evening and Someday. Both are per-account ordered id lists in the existing <c>view_orders</c> table
/// (<c>planning:someday</c>, newest first; <c>planning:evening:&lt;day&gt;</c>, manual order, valid only on that civil day).
/// A Someday task is only treated as such while it is open and undated, an Evening task only while it is open, due today or
/// earlier and listed for today, so a stale or lost list entry is harmless. Writes are returned as <see cref="RowEdit"/>s.
/// </summary>
public static class Planning
{
    /// <summary>The table.</summary>
    public const string Table = ViewOrderKeys.Table;
    /// <summary>Someday key.</summary>
    public const string SomedayKey = ViewOrderKeys.Someday;
    /// <summary>Evening key prefix.</summary>
    public const string EveningKeyPrefix = ViewOrderKeys.EveningPrefix;
    /// <summary>The server's <c>ids</c> limit.</summary>
    public const int MaxIds = ViewOrderKeys.MaxIds;
    /// <summary>The server's key limit in bytes.</summary>
    public const int MaxKeyBytes = ViewOrderKeys.MaxKeyBytes;
    /// <summary>Days after which a Someday idea is stale.</summary>
    public const int ReviewStaleDays = 30;
    /// <summary>Days between reviews.</summary>
    public const int ReviewIntervalDays = 7;

    /// <summary>Quick-add token <c>this evening</c> as whole words (a bare <c>evening</c> keeps its 7 PM clock meaning).</summary>
    public static string EveningPattern { get; } = @"(?<![\p{L}\p{N}_/.@#])this\s+evening(?![\p{L}\p{N}_/@]|:\d|\.[\p{L}\p{N}])";
    /// <summary>Quick-add token <c>someday</c> as a whole word.</summary>
    public static string SomedayPattern { get; } = @"(?<![\p{L}\p{N}_/.@#])someday(?![\p{L}\p{N}_/@]|:\d|\.[\p{L}\p{N}])";

    /// <summary>The key of an evening list.</summary>
    public static string EveningKey(string day) => ViewOrderKeys.Evening(day);
    /// <summary>True for every <c>planning:</c> key.</summary>
    public static bool IsPlanningKey(string key) => ViewOrderKeys.IsPlanningKey(key);

    /// <summary>The civil day in the zone; Evening expires when this value changes.</summary>
    public static string Day(DateTimeOffset instant, TimeZoneInfo zone) => TaskPlanner.DayKey(instant, zone);

    /// <summary>Fields that clear a task's schedule, the same as "Remove Date": due_date, due_time, time_zone, scheduled_at all null.</summary>
    public static JsonObject ClearedSchedule() => new() { ["due_date"] = null, ["due_time"] = null, ["time_zone"] = null, ["scheduled_at"] = null };

    // Reading

    /// <summary>Tolerant read of one list row. Rows of other accounts, malformed values and duplicates are ignored.</summary>
    public static List<string> Ids(JsonObject? row, string account)
    {
        var result = new List<string>();
        if (row is null || account.Length == 0 || row.StrOr("user_id") != account || row["ids"] is not JsonArray values) return result;
        var seen = new HashSet<string>();
        foreach (var value in values)
        {
            if (value is not JsonValue v || v.GetValueKind() != JsonValueKind.String) continue;
            var id = v.GetValue<string>();
            if (id.Length == 0 || !seen.Add(id)) continue;
            result.Add(id);
            if (result.Count == MaxIds) break;
        }
        return result;
    }

    /// <summary>Reads the Someday list and today's evening list; lists of earlier days are reported as expired.</summary>
    public static PlanningState State(IEnumerable<JsonObject> rows, string account, string today)
    {
        var state = new PlanningState(today);
        var firstByKey = new Dictionary<string, JsonObject>();
        foreach (var row in rows) if (IsPlanningKey(row.Id())) firstByKey.TryAdd(row.Id(), row);
        state.Someday = Ids(firstByKey.GetValueOrDefault(SomedayKey), account);
        state.Evening = Ids(firstByKey.GetValueOrDefault(EveningKey(today)), account);
        state.ExpiredEveningKeys = firstByKey.Keys.Where(key =>
        {
            if (!key.StartsWith(EveningKeyPrefix, StringComparison.Ordinal) || firstByKey[key].StrOr("user_id") != account) return false;
            var day = key[EveningKeyPrefix.Length..];
            return Civil.Parse(day) is not null && string.CompareOrdinal(day, today) < 0;
        }).OrderBy(k => k, StringComparer.Ordinal).ToList();
        return state;
    }

    /// <summary>The ids listed under Someday for this account, without checking the tasks.</summary>
    public static HashSet<string> ListedSomeday(IEnumerable<JsonObject> rows, string account)
        => new(Ids(rows.FirstOrDefault(r => r.Id() == SomedayKey), account));

    /// <summary>Open, ordinary, top-level work. Headings, unsupported kinds and checklist children never enter either state.</summary>
    public static bool Eligible(JsonObject task) => task.Id().Length > 0 && Row.MayComplete(task) && !Row.Completed(task) && !LegacySubtaskIds.IsReference(task.Id());

    /// <summary>A repeating task keeps its schedule.</summary>
    public static bool IsRepeating(JsonObject task) => Row.FlagOf(task["is_recurring"]);

    /// <summary>Someday is "listed and still undated"; scheduling a task anywhere (even on an older client) releases it.</summary>
    public static bool IsSomeday(JsonObject task, ISet<string> listed, TimeZoneInfo zone)
        => listed.Contains(task.Id()) && Eligible(task) && TaskPlanner.PlannedDay(task, zone).Length == 0;

    /// <summary>Hidden from dated and inbox lists: listed, open, no due date and no scheduled instant (two field reads).</summary>
    public static bool Hides(JsonObject task, ISet<string> listed)
        => listed.Contains(task.Id()) && !Row.Completed(task) && task.StrOr("due_date").Length == 0 && task.StrOr("scheduled_at").Length == 0;

    /// <summary>An evening task: listed for today, eligible and planned today or earlier.</summary>
    public static bool IsEvening(JsonObject task, PlanningState state, TimeZoneInfo zone)
    {
        if (!state.Evening.Contains(task.Id()) || !Eligible(task)) return false;
        var day = TaskPlanner.PlannedDay(task, zone);
        return day.Length > 0 && string.CompareOrdinal(day, state.Today) <= 0;
    }

    static Dictionary<string, int> Rank(IReadOnlyList<string> ids)
    {
        var rank = new Dictionary<string, int>();
        for (var i = 0; i < ids.Count; i++) rank.TryAdd(ids[i], i);
        return rank;
    }

    /// <summary>Splits Today's rows (already due today or earlier) into the regular list and the evening list, in manual order.</summary>
    public static (List<JsonObject> Regular, List<JsonObject> Evening) Partition(IReadOnlyList<JsonObject> rows, PlanningState state, TimeZoneInfo zone)
    {
        if (state.Evening.Count == 0) return (rows.ToList(), new());
        var rank = Rank(state.Evening);
        var regular = new List<JsonObject>(); var evening = new List<JsonObject>();
        foreach (var row in rows) if (rank.ContainsKey(row.Id()) && IsEvening(row, state, zone)) evening.Add(row); else regular.Add(row);
        return (regular, evening.OrderBy(r => rank.GetValueOrDefault(r.Id(), int.MaxValue)).ToList());
    }

    /// <summary>Someday tasks in list order. <paramref name="tasks"/> is the set the caller is willing to show.</summary>
    public static List<JsonObject> SomedayTasks(IEnumerable<JsonObject> tasks, PlanningState state, TimeZoneInfo zone)
    {
        var listed = new HashSet<string>(state.Someday);
        var rank = Rank(state.Someday);
        return tasks.Where(t => IsSomeday(t, listed, zone)).OrderBy(t => rank.GetValueOrDefault(t.Id(), int.MaxValue)).ToList();
    }

    /// <summary>The saved list without ids that are gone, completed or no longer in the state. Order is preserved.</summary>
    public static List<string> Pruned(PlanningSlot slot, IEnumerable<string> ids, IEnumerable<JsonObject> tasks, PlanningState state, TimeZoneInfo zone)
    {
        var byId = new Dictionary<string, JsonObject>();
        foreach (var t in tasks) byId.TryAdd(t.Id(), t);
        var seen = new HashSet<string>();
        return ids.Where(id =>
        {
            if (!byId.TryGetValue(id, out var task) || !Eligible(task) || !seen.Add(id)) return false;
            var day = TaskPlanner.PlannedDay(task, zone);
            return slot == PlanningSlot.Someday ? day.Length == 0 : day.Length > 0 && string.CompareOrdinal(day, state.Today) <= 0;
        }).ToList();
    }

    // Writing

    static RowEdit Upsert(string key, IEnumerable<string> ids, IReadOnlyList<JsonObject> rows, string account)
        => ViewOrderKeys.Upsert(key, ids, rows, account, "Someday is full. Schedule or delete a few tasks before adding more.");

    static List<RowEdit> ExpiredCleanup(PlanningState state, IReadOnlyList<JsonObject> rows, string account)
        => state.ExpiredEveningKeys.Select(key => rows.FirstOrDefault(r => r.Id() == key && r.StrOr("user_id") == account))
            .Where(r => r is not null).Select(r => ViewOrderKeys.Remove(r!)).ToList();

    static void RequireAccount(string account)
    {
        if (account.Length == 0) throw new PlannerFailure("Open your workspace before planning tasks.");
    }

    static Dictionary<string, JsonObject> ById(IEnumerable<JsonObject> tasks)
    {
        var byId = new Dictionary<string, JsonObject>();
        foreach (var t in tasks) byId.TryAdd(t.Id(), t);
        return byId;
    }

    /// <summary>
    /// Moves tasks into This Evening without touching their due dates. Only open tasks due today or earlier qualify.
    /// <paramref name="before"/> places them ahead of that evening task, otherwise at the end.
    /// </summary>
    public static List<RowEdit> MoveToEvening(IReadOnlyList<string> ids, IReadOnlyList<JsonObject> tasks, IReadOnlyList<JsonObject> rows, string account, string today, TimeZoneInfo zone, string? before = null)
    {
        RequireAccount(account);
        var state = State(rows, account, today);
        var byId = ById(tasks);
        var seen = new HashSet<string>();
        var moving = ids.Where(id =>
        {
            if (!byId.TryGetValue(id, out var task) || !Eligible(task) || !seen.Add(id)) return false;
            var day = TaskPlanner.PlannedDay(task, zone);
            return day.Length > 0 && string.CompareOrdinal(day, today) <= 0;
        }).ToList();
        if (moving.Count == 0) throw new PlannerFailure("This Evening is for tasks due today or earlier.");
        var order = Pruned(PlanningSlot.Evening, state.Evening, tasks, state, zone).Where(i => !moving.Contains(i)).ToList();
        var at = before is not null ? order.IndexOf(before) : -1;
        order.InsertRange(at >= 0 ? at : order.Count, moving);
        var result = ExpiredCleanup(state, rows, account);
        result.Add(Upsert(EveningKey(today), order, rows, account));
        return result;
    }

    /// <summary>Returns tasks to the regular Today list.</summary>
    public static List<RowEdit> RemoveFromEvening(IReadOnlyList<string> ids, IReadOnlyList<JsonObject> tasks, IReadOnlyList<JsonObject> rows, string account, string today, TimeZoneInfo zone)
    {
        RequireAccount(account);
        var state = State(rows, account, today);
        if (!ids.Any(state.Evening.Contains)) return ExpiredCleanup(state, rows, account);
        var order = Pruned(PlanningSlot.Evening, state.Evening, tasks, state, zone).Where(i => !ids.Contains(i)).ToList();
        var result = ExpiredCleanup(state, rows, account);
        result.Add(Upsert(EveningKey(today), order, rows, account));
        return result;
    }

    /// <summary>Re-ranks the evening list. Ids not currently in the evening list are ignored; nothing is written when the order is unchanged.</summary>
    public static List<RowEdit> ReorderEvening(IReadOnlyList<string> ordered, IReadOnlyList<JsonObject> tasks, IReadOnlyList<JsonObject> rows, string account, string today, TimeZoneInfo zone)
    {
        RequireAccount(account);
        var state = State(rows, account, today);
        var valid = Pruned(PlanningSlot.Evening, state.Evening, tasks, state, zone);
        var known = new HashSet<string>(valid);
        var order = ordered.Where(known.Contains).ToList();
        var order2 = order.Concat(valid.Where(i => !order.Contains(i))).ToList();
        if (order2.SequenceEqual(state.Evening)) return new();
        var result = ExpiredCleanup(state, rows, account);
        result.Add(Upsert(EveningKey(today), order2, rows, account));
        return result;
    }

    /// <summary>
    /// Files tasks under Someday: the due date is cleared (the task PATCH and the list update commit together, so one undo
    /// restores both) and any evening entry is dropped. Repeating tasks keep their schedule and are skipped.
    /// </summary>
    public static List<RowEdit> MoveToSomeday(IReadOnlyList<string> ids, IReadOnlyList<JsonObject> tasks, IReadOnlyList<JsonObject> rows, string account, string today, TimeZoneInfo zone)
    {
        RequireAccount(account);
        var state = State(rows, account, today);
        var byId = ById(tasks);
        var seen = new HashSet<string>();
        var moving = new List<JsonObject>();
        foreach (var id in ids)
            if (byId.TryGetValue(id, out var task) && Eligible(task) && !IsRepeating(task) && seen.Add(id)) moving.Add(task);
        if (moving.Count == 0) throw new PlannerFailure("Repeating tasks keep their schedule, so they can’t move to Someday.");
        var movingIds = moving.Select(t => t.Id()).ToList();
        var list = Pruned(PlanningSlot.Someday, state.Someday, tasks, state, zone).Where(i => !movingIds.Contains(i)).ToList();
        var changes = new List<RowEdit>();
        foreach (var task in moving)
        {
            var fields = new JsonObject();
            foreach (var (key, value) in ClearedSchedule())
                if (task.StrOr(key).Length > 0) fields[key] = value;
            if (fields.Count > 0) changes.Add(RowEdit.Patch(task, fields));
        }
        changes.AddRange(ExpiredCleanup(state, rows, account));
        if (movingIds.Any(state.Evening.Contains))
        {
            var order = Pruned(PlanningSlot.Evening, state.Evening, tasks, state, zone).Where(i => !movingIds.Contains(i)).ToList();
            changes.Add(Upsert(EveningKey(today), order, rows, account));
        }
        changes.Add(Upsert(SomedayKey, movingIds.Concat(list), rows, account));
        return changes;
    }

    /// <summary>Releases tasks from the Someday list (after they are scheduled). The caller supplies the schedule change.</summary>
    public static List<RowEdit> RemoveFromSomeday(IReadOnlyList<string> ids, IReadOnlyList<JsonObject> tasks, IReadOnlyList<JsonObject> rows, string account, string today, TimeZoneInfo zone)
    {
        RequireAccount(account);
        var state = State(rows, account, today);
        if (!ids.Any(state.Someday.Contains)) return new();
        var released = new HashSet<string>(ids);
        var list = Pruned(PlanningSlot.Someday, state.Someday, tasks.Where(t => !released.Contains(t.Id())).ToList(), state, zone);
        return new() { Upsert(SomedayKey, list, rows, account) };
    }

    /// <summary>A new task created with a planning token. <paramref name="task"/> is the caller's own pending creation.</summary>
    public static List<RowEdit> FilingNewTask(JsonObject task, PlanningSlot slot, IReadOnlyList<JsonObject> tasks, IReadOnlyList<JsonObject> rows, string account, string today, TimeZoneInfo zone)
    {
        var known = tasks.Where(t => t.Id() != task.Id()).Append(task).ToList();
        if (slot == PlanningSlot.Evening) return MoveToEvening(new[] { task.Id() }, known, rows, account, today, zone);
        // The task is created undated already; only the list entry is written.
        RequireAccount(account);
        var state = State(rows, account, today);
        var list = Pruned(PlanningSlot.Someday, state.Someday, known, state, zone).Where(i => i != task.Id()).ToList();
        return new() { Upsert(SomedayKey, new[] { task.Id() }.Concat(list), rows, account) };
    }

    // Review

    /// <summary>A gentle weekly prompt about ideas that have waited more than 30 days.</summary>
    public sealed record ReviewPrompt(IReadOnlyList<string> StaleIds)
    {
        /// <summary>Number of stale ideas.</summary>
        public int Count => StaleIds.Count;
        /// <summary>"1 idea has been here for over a month." or "N ideas ...".</summary>
        public string Message => Count == 1 ? "1 idea has been here for over a month." : $"{Count} ideas have been here for over a month.";
    }

    /// <summary>
    /// Only while something has waited more than 30 days and the last review (kept on this device) is a week or more old.
    /// <c>created_at</c> is the age proxy; no notification is ever scheduled.
    /// </summary>
    public static ReviewPrompt? Review(IEnumerable<JsonObject> someday, DateTimeOffset now, DateTimeOffset? lastReviewed, TimeZoneInfo zone)
    {
        if (lastReviewed is { } last && now < PlannerClock.AddCalendarDays(last, ReviewIntervalDays, zone)) return null;
        var stale = StaleIds(someday, now, zone);
        return stale.Count == 0 ? null : new ReviewPrompt(stale);
    }

    /// <summary>Someday ideas that have waited more than <see cref="ReviewStaleDays"/>, in the order given.</summary>
    public static List<string> StaleIds(IEnumerable<JsonObject> someday, DateTimeOffset now, TimeZoneInfo zone)
    {
        var cutoff = PlannerClock.AddCalendarDays(now, -ReviewStaleDays, zone);
        return someday.Where(t => TaskPlanning.Instant(t.StrOr("created_at")) is { } created && created < cutoff).Select(t => t.Id()).ToList();
    }
}

/// <summary>Recognises the synthetic ids of legacy checklist children (<c>subtask:&lt;base64 json path&gt;</c>).</summary>
public static class LegacySubtaskIds
{
    /// <summary>Trees nested deeper than this were never readable.</summary>
    public const int ReadableDepth = 32;
    const string Prefix = "subtask:";

    /// <summary>True when the id is a legacy child reference: a base64 JSON array of 2..33 non-empty strings.</summary>
    public static bool IsReference(string id)
    {
        if (!id.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        try
        {
            var bytes = Convert.FromBase64String(id[Prefix.Length..]);
            var path = JsonSerializer.Deserialize<string[]>(bytes);
            return path is not null && path.Length >= 2 && path.Length <= ReadableDepth + 1 && path.All(p => p.Length > 0);
        }
        catch (FormatException) { return false; }
        catch (JsonException) { return false; }
    }

    /// <summary>The reference for a root id followed by child keys.</summary>
    public static string Reference(IEnumerable<string> path)
        => Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(path.ToArray())));
}
