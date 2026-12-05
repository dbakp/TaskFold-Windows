using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>What a <c>view_orders</c> row key means.</summary>
public enum ViewOrderKind
{
    /// <summary>Manual order of a list scope: <c>scope:&lt;preferenceKey&gt;</c> (today, inbox, upcoming, all, completed, project:id, label:id, view:id).</summary>
    ManualScope,
    /// <summary>Manual order of a project group: <c>group:&lt;project&gt;:&lt;section|none&gt;</c>.</summary>
    ManualGroup,
    /// <summary>Manual order inside one planner day: the bare <c>yyyy-MM-dd</c> key.</summary>
    ManualDay,
    /// <summary><c>planning:someday</c>.</summary>
    Someday,
    /// <summary><c>planning:evening:&lt;day&gt;</c>.</summary>
    Evening,
    /// <summary><c>planning:day:&lt;day&gt;</c>.</summary>
    PlannedDay,
    /// <summary><c>planning:shutdown:&lt;day&gt;</c> (empty marker).</summary>
    Shutdown,
    /// <summary><c>planning:brief:&lt;day&gt;</c> (dismissal marker).</summary>
    Brief,
    /// <summary><c>planning:habits</c>.</summary>
    Habits,
    /// <summary><c>actual:&lt;taskId&gt;</c> (tracked time sessions).</summary>
    Actual,
    /// <summary><c>weekly:review</c>.</summary>
    WeeklyReview,
    /// <summary><c>widget-note:&lt;taskId&gt;</c>.</summary>
    WidgetNote,
    /// <summary>A key this client does not understand: preserve it, never write or delete it.</summary>
    Unknown,
}

/// <summary>
/// Keys of the overloaded per-account <c>view_orders</c> table (<c>id</c> = key up to 300 bytes, <c>ids</c> = up to 10,000 strings)
/// and helpers to read and write the <c>ids</c> array while keeping every other column the server or another client wrote.
/// </summary>
public static class ViewOrderKeys
{
    /// <summary>The table.</summary>
    public const string Table = "view_orders";
    /// <summary>Server limit of <c>ids</c>; a list that cannot fit is refused, never truncated.</summary>
    public const int MaxIds = 10_000;
    /// <summary>Server limit of the key in bytes.</summary>
    public const int MaxKeyBytes = 300;
    /// <summary>Key prefix of manual scope orders.</summary>
    public const string ScopePrefix = "scope:";
    /// <summary>Key prefix of project group orders.</summary>
    public const string GroupPrefix = "group:";
    /// <summary>Key of the Someday list.</summary>
    public const string Someday = "planning:someday";
    /// <summary>Key prefix of the evening list.</summary>
    public const string EveningPrefix = "planning:evening:";
    /// <summary>Key prefix of a planned-day record.</summary>
    public const string PlannedDayPrefix = "planning:day:";
    /// <summary>Key prefix of a shutdown marker.</summary>
    public const string ShutdownPrefix = "planning:shutdown:";
    /// <summary>Key prefix of a brief dismissal.</summary>
    public const string BriefPrefix = "planning:brief:";
    /// <summary>Key of the habits list.</summary>
    public const string Habits = "planning:habits";
    /// <summary>Key prefix of tracked time.</summary>
    public const string ActualPrefix = "actual:";
    /// <summary>Key of the weekly review marker.</summary>
    public const string WeeklyReview = "weekly:review";
    /// <summary>Key prefix of a pinned widget note.</summary>
    public const string WidgetNotePrefix = "widget-note:";

    /// <summary>Manual order of a scope; <paramref name="preferenceKey"/> is e.g. <c>inbox</c> or <c>project:&lt;id&gt;</c>.</summary>
    public static string Scope(string preferenceKey) => ScopePrefix + preferenceKey;
    /// <summary>Manual order of a project's tasks in one section (<c>none</c> for tasks without a section).</summary>
    public static string Group(string projectId, string? sectionId) => GroupPrefix + projectId + ":" + (string.IsNullOrEmpty(sectionId) ? "none" : sectionId);
    /// <summary>Manual order of a planner day (the day key itself).</summary>
    public static string Day(DateOnly day) => Civil.Key(day);
    /// <summary>This Evening for a day.</summary>
    public static string Evening(string day) => EveningPrefix + day;
    /// <summary>The planned-today record for a day.</summary>
    public static string PlannedDay(string day) => PlannedDayPrefix + day;
    /// <summary>The shutdown marker for a day.</summary>
    public static string Shutdown(string day) => ShutdownPrefix + day;
    /// <summary>The brief dismissal for a day.</summary>
    public static string Brief(string day) => BriefPrefix + day;
    /// <summary>The tracked-time row of a task (task id lower-cased).</summary>
    public static string Actual(string taskId) => ActualPrefix + taskId.ToLowerInvariant();
    /// <summary>The pin row of a task note.</summary>
    public static string WidgetNote(string taskId) => WidgetNotePrefix + taskId;

    /// <summary>True for every <c>planning:</c> key.</summary>
    public static bool IsPlanningKey(string key) => key.StartsWith("planning:", StringComparison.Ordinal);

    /// <summary>Classifies a key; the second element is the day, scope key, task id or group part after the prefix.</summary>
    public static (ViewOrderKind Kind, string Argument) Classify(string key)
    {
        if (key == Someday) return (ViewOrderKind.Someday, "");
        if (key == Habits) return (ViewOrderKind.Habits, "");
        if (key == WeeklyReview) return (ViewOrderKind.WeeklyReview, "");
        foreach (var (prefix, kind) in new[]
        {
            (EveningPrefix, ViewOrderKind.Evening), (PlannedDayPrefix, ViewOrderKind.PlannedDay), (ShutdownPrefix, ViewOrderKind.Shutdown),
            (BriefPrefix, ViewOrderKind.Brief), (ActualPrefix, ViewOrderKind.Actual), (WidgetNotePrefix, ViewOrderKind.WidgetNote),
            (ScopePrefix, ViewOrderKind.ManualScope), (GroupPrefix, ViewOrderKind.ManualGroup),
        })
            if (key.StartsWith(prefix, StringComparison.Ordinal)) return (kind, key[prefix.Length..]);
        if (key.Length == 10 && Civil.Parse(key) is not null) return (ViewOrderKind.ManualDay, key);
        return (ViewOrderKind.Unknown, key);
    }

    /// <summary>Splits a <c>group:</c> key into project and section (<c>none</c> stays the string "none").</summary>
    public static (string Project, string Section)? ParseGroup(string key)
    {
        if (!key.StartsWith(GroupPrefix, StringComparison.Ordinal)) return null;
        var rest = key[GroupPrefix.Length..];
        var cut = rest.LastIndexOf(':');
        return cut <= 0 ? null : (rest[..cut], rest[(cut + 1)..]);
    }

    /// <summary>Strings of the row's <c>ids</c> in order (non-strings skipped; no account check, no de-duplication).</summary>
    public static List<string> ReadIds(JsonObject? row) => row?.Strings("ids") ?? new List<string>();

    /// <summary>The row with <c>ids</c> replaced and every other column (unknown fields, <c>updated_at</c>) kept; a clone of <paramref name="row"/> or a new row.</summary>
    public static JsonObject WithIds(JsonObject? row, string key, string account, IEnumerable<string> ids)
    {
        var result = row?.Clone() ?? new JsonObject();
        result["id"] = key; result["user_id"] = account;
        result["ids"] = Rec.ArrayOf(ids);
        return result;
    }

    /// <summary>
    /// A write of one list: POST when the row is new, PATCH otherwise, carrying only <c>id</c>, <c>user_id</c> and <c>ids</c>.
    /// Refuses a key over 300 bytes, a list over 10,000 ids and a row owned by another account.
    /// </summary>
    public static RowEdit Upsert(string key, IEnumerable<string> ids, IReadOnlyList<JsonObject> rows, string account, string fullMessage = "This planning list could not be saved.")
    {
        var list = ids as IList<string> ?? ids.ToList();
        if (Encoding.UTF8.GetByteCount(key) > MaxKeyBytes) throw new PlannerFailure("This planning list could not be saved.");
        if (list.Count > MaxIds) throw new PlannerFailure(fullMessage);
        var existing = rows.FirstOrDefault(r => r.Id() == key);
        if (existing is not null && existing.StrOr("user_id") != account) throw new PlannerFailure("This planning list belongs to another workspace.");
        var fields = new JsonObject { ["id"] = key, ["user_id"] = account, ["ids"] = Rec.ArrayOf(list) };
        var after = existing?.Clone() ?? new JsonObject();
        foreach (var (k, v) in fields) after[k] = v?.DeepClone();
        return new RowEdit
        {
            Table = Table, RecordId = key, Method = existing is null ? Mutation.Post : Mutation.Patch, Fields = fields,
            Before = existing?.Clone(), After = after,
        };
    }

    /// <summary>A DELETE of one row.</summary>
    public static RowEdit Remove(JsonObject row) => new()
    {
        Table = Table, RecordId = row.Id(), Method = Mutation.Delete, Fields = new JsonObject(), Before = row.Clone(), After = null,
    };

    /// <summary>The rows after applying an edit to this table (POST/PATCH merge into the row with that id, DELETE removes it). Other tables are untouched.</summary>
    public static List<JsonObject> Apply(IEnumerable<JsonObject> rows, RowEdit edit)
    {
        var list = rows.ToList();
        if (edit.Table != Table) return list;
        var index = list.FindIndex(r => r.Id() == edit.RecordId);
        if (edit.Method == Mutation.Delete) { if (index >= 0) list.RemoveAt(index); return list; }
        var merged = index >= 0 ? list[index].Clone() : new JsonObject();
        foreach (var (k, v) in edit.Fields) merged[k] = v?.DeepClone();
        if (index >= 0) list[index] = merged; else list.Add(merged);
        return list;
    }
}

/// <summary>
/// Day placement and the app's default list order (Swift <c>DayPlacement</c>): priority bands first, the user's manual order
/// inside each band, and drops that stay within the dragged task's band.
/// </summary>
public static class DayPlacement
{
    /// <summary>The table the manual orders live in.</summary>
    public const string Table = ViewOrderKeys.Table;

    /// <summary>
    /// Ordinary order upserts are POST with <c>id</c> and <c>user_id</c> filled in, which stays compatible with legacy rows.
    /// A workflow's existing-order edit must keep PATCH (<paramref name="keepPatch"/>). Other tables and deletes pass through.
    /// </summary>
    public static RowEdit Preparing(RowEdit input, string account, bool keepPatch = false)
    {
        if (input.Table != Table || input.Method == Mutation.Delete) return input;
        var change = new RowEdit
        {
            Id = input.Id, Table = input.Table, RecordId = input.RecordId, Method = keepPatch ? input.Method : Mutation.Post,
            Fields = input.Fields.Clone(), Before = input.Before?.Clone(), After = input.After?.Clone(), InsertOnly = input.InsertOnly, Baseline = input.Baseline?.Clone(),
        };
        change.Fields["id"] = change.RecordId; change.Fields["user_id"] = account;
        if (change.After is not null) { change.After["id"] = change.RecordId; change.After["user_id"] = account; }
        return change;
    }

    /// <summary><see cref="Preparing(RowEdit, string, bool)"/> for a queued <see cref="Mutation"/>.</summary>
    public static Mutation Preparing(Mutation input, string account, bool keepPatch = false)
    {
        if (input.Table != Table || input.Method == Mutation.Delete) return input;
        var change = Mutation.FromJson(input.ToJson());
        if (!keepPatch) change.Method = Mutation.Post;
        change.Fields["id"] = change.RecordId; change.Fields["user_id"] = account;
        return change;
    }

    /// <summary>Subtasks are rows with their own <c>child_order</c>, so a project order is arranged like any other.</summary>
    public static List<JsonObject> ArrangedOutline(IReadOnlyList<JsonObject> tasks, IReadOnlyList<string> ids) => Arranged(tasks, ids);

    static Dictionary<string, int> Ranks(IReadOnlyList<string> ids)
    {
        var ranks = new Dictionary<string, int>();
        for (var i = 0; i < ids.Count; i++) ranks.TryAdd(ids[i], i);
        return ranks;
    }

    /// <summary>Manual order only: listed ids first in list order, the rest after in source order.</summary>
    public static List<JsonObject> Ordered(IReadOnlyList<JsonObject> tasks, IReadOnlyList<string> ids)
    {
        var ranks = Ranks(ids);
        return tasks.Select((t, i) => (Task: t, Rank: ranks.TryGetValue(t.Id(), out var r) ? r : ids.Count + i, Position: i))
            .OrderBy(x => x.Rank).ThenBy(x => x.Position).Select(x => x.Task).ToList();
    }

    /// <summary>
    /// The app's default order: priority bands (P1 first) and, inside each band, the user's manual order. Rows missing from the
    /// manual list follow it in source order; duplicate rows keep their source order.
    /// </summary>
    public static List<JsonObject> Arranged(IReadOnlyList<JsonObject> tasks, IReadOnlyList<string> ids)
    {
        var ranks = Ranks(ids);
        return tasks.Select((t, i) => (Task: t, Priority: Row.Priority(t), Rank: ranks.TryGetValue(t.Id(), out var r) ? r : ids.Count + i, Position: i))
            .OrderBy(x => x.Priority).ThenBy(x => x.Rank).ThenBy(x => x.Position).Select(x => x.Task).ToList();
    }

    /// <summary>
    /// Keeps a drop inside the dragged task's priority band. A slot among other priorities snaps to the end of the task's
    /// own band (which is also where a newly re-prioritised task lands).
    /// </summary>
    public static string? Constrained(string? before, int priority, IReadOnlyList<JsonObject> tasks)
    {
        if (before is not null && tasks.FirstOrDefault(t => t.Id() == before) is { } target)
        {
            var p = Row.Priority(target);
            if (p == priority) return before;
            // Aimed above the band: top of the band. Aimed below it: fall through to the band's end.
            if (p < priority) return tasks.FirstOrDefault(t => Row.Priority(t) >= priority)?.Id();
        }
        return tasks.FirstOrDefault(t => Row.Priority(t) > priority)?.Id();
    }

    /// <summary>
    /// Dropping a task on a planner day: the schedule PATCH (when the day or clock changes) and the day's order row.
    /// Nothing for a completed task or a day that is not a real date.
    /// </summary>
    public static List<RowEdit> Changes(JsonObject task, string day, IReadOnlyList<string> orderedIds, string? before, TimeZoneInfo zone)
    {
        var changes = new List<RowEdit>();
        if (Row.Completed(task) || Civil.Parse(day) is null) return changes;
        var ids = orderedIds.Where(i => i != task.Id()).ToList();
        var index = before is not null && ids.IndexOf(before) is var at && at >= 0 ? at : ids.Count;
        ids.Insert(index, task.Id());
        var fields = TaskPlanner.DayFields(task, day, zone);
        if (fields.Count > 0) changes.Add(RowEdit.Patch(task, fields));
        var order = new JsonObject { ["id"] = day, ["ids"] = Rec.ArrayOf(ids) };
        changes.Add(new RowEdit { Table = Table, RecordId = day, Method = Mutation.Patch, Fields = order });
        return changes;
    }
}

/// <summary>Raised by <see cref="OrganizationOrder"/> when a list changed under an edit.</summary>
public sealed class StaleListException : InvalidOperationException
{
    /// <summary>Creates the exception with the standard message.</summary>
    public StaleListException() : base("This list changed. Reopen it before rearranging items.") { }
}

/// <summary>Ordering of projects, sections, saved views and favorites through <c>order_index</c> and the ORDER command.</summary>
public static class OrganizationOrder
{
    static readonly HashSet<string> Allowed = new() { "projects", "sections", "saved_views", "favorites" };

    /// <summary>An offline ORDER intent: the wanted id order and, for sections, the project.</summary>
    public sealed record Command(IReadOnlyList<string> Ids, string? ProjectId)
    {
        /// <summary>True when the row is in this command's scope.</summary>
        public bool Contains(JsonObject row) => ProjectId is null || row.StrOr("project_id") == ProjectId;

        /// <summary>
        /// The rows with <c>order_index</c> rewritten: removed rows stay removed and additions not in the intent keep their
        /// relative order at the end.
        /// </summary>
        public List<JsonObject> ApplyingTo(IReadOnlyList<JsonObject> rows)
        {
            var scoped = rows.Where(Contains).ToList();
            var wanted = new HashSet<string>(Ids);
            var existing = new HashSet<string>(scoped.Select(r => r.Id()));
            var complete = Ids.Where(existing.Contains).Concat(Sorted(scoped).Select(r => r.Id()).Where(i => !wanted.Contains(i))).ToList();
            var positions = new Dictionary<string, int>();
            for (var i = 0; i < complete.Count; i++) positions[complete[i]] = i;
            return rows.Select(row =>
            {
                var copy = row.Clone();
                if (Contains(row) && positions.TryGetValue(row.Id(), out var p)) copy["order_index"] = Row.Num(p);
                return copy;
            }).ToList();
        }
    }

    /// <summary>The ORDER command carried by a queued mutation (<see cref="Mutation.OrderIds"/> and project).</summary>
    public static Command? CommandOf(Mutation change) => change.OrderIds is null ? null : new Command(change.OrderIds, change.OrderProject);

    /// <summary>True when the mutation is a well-formed ORDER command (unique, non-empty ids, first id is the record, project only for sections).</summary>
    public static bool Valid(Mutation change)
    {
        if (CommandOf(change) is not { } command || change.Method != Mutation.Order || change.Fields.Count != 0 || !Allowed.Contains(change.Table)) return false;
        if (command.Ids.Count == 0 || command.Ids.Count > 10000 || new HashSet<string>(command.Ids).Count != command.Ids.Count) return false;
        if (command.Ids.Any(i => i.Length == 0) || change.RecordId != command.Ids[0]) return false;
        return change.Table == "sections" ? !string.IsNullOrEmpty(command.ProjectId) : command.ProjectId is null;
    }

    /// <summary>The ORDER mutation for a new order, or none when nothing changes. Throws <see cref="StaleListException"/> when the rows do not match the ids.</summary>
    public static List<Mutation> Order(string table, IReadOnlyList<JsonObject> rows, IReadOnlyList<string> ids, string? projectId = null)
    {
        if (Changes(table, rows, ids).Count == 0) return new();
        var change = new Mutation { Table = table, RecordId = ids[0], Method = Mutation.Order, Fields = new JsonObject(), OrderIds = ids.ToList(), OrderProject = projectId };
        if (!Valid(change) || (table == "sections" && !rows.All(r => r.StrOr("project_id") == projectId))) throw new StaleListException();
        return new() { change };
    }

    /// <summary>Applies an offline ORDER intent to local rows (see <see cref="Command.ApplyingTo"/>): listed ids take their positions, unlisted rows follow, deleted ids are skipped.</summary>
    public static List<JsonObject> Apply(IReadOnlyList<JsonObject> rows, IReadOnlyList<string> ids, string? projectId = null)
        => new Command(ids, projectId).ApplyingTo(rows);

    /// <summary>Rows by <c>order_index</c> then id.</summary>
    public static List<JsonObject> Sorted(IEnumerable<JsonObject> rows)
        => rows.OrderBy(r => Row.IntegerOf(r["order_index"])).ThenBy(r => r.Id(), StringComparer.Ordinal).ToList();

    /// <summary>The <c>order_index</c> PATCHes (one per row whose index changes) that put the rows in the id order. Throws <see cref="StaleListException"/> unless ids and rows are the same set.</summary>
    public static List<RowEdit> Changes(string table, IReadOnlyList<JsonObject> rows, IReadOnlyList<string> ids)
    {
        if (!Allowed.Contains(table) || new HashSet<string>(ids).Count != ids.Count || new HashSet<string>(rows.Select(r => r.Id())).Count != rows.Count
            || rows.Count != ids.Count || !new HashSet<string>(rows.Select(r => r.Id())).SetEquals(ids)) throw new StaleListException();
        var existing = rows.ToDictionary(r => r.Id());
        var result = new List<RowEdit>();
        for (var index = 0; index < ids.Count; index++)
        {
            var row = existing[ids[index]];
            var order = Row.Num(index);
            var old = row.TryGetPropertyValue("order_index", out var o) ? o : null;
            if (Row.Eq(old, order)) continue;
            var after = row.Clone(); after["order_index"] = Row.Num(index);
            result.Add(new RowEdit
            {
                Table = table, RecordId = ids[index], Method = Mutation.Patch, Fields = new JsonObject { ["order_index"] = Row.Num(index) },
                Before = row, After = after, Baseline = new JsonObject { ["order_index"] = old?.DeepClone() },
            });
        }
        return result;
    }
}
