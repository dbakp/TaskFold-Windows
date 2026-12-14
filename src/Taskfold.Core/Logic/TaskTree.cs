using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Why a tree edit was refused (the Swift <c>TaskTree.Failure.Code</c>).</summary>
public enum TaskTreeFailureCode { MissingParent, SelfParent, Cycle, TooDeep, DifferentContainer, ChildrenRemain, NoPreviousSibling, NotNested, UnknownTask }

/// <summary>A refused tree edit. <see cref="ServerCode"/> is the Postgres error the server raises for the same violation.</summary>
public sealed class TaskTreeException : Exception
{
    /// <summary>The violated rule.</summary>
    public TaskTreeFailureCode Code { get; }
    /// <summary>The task the rule was violated for.</summary>
    public string TaskId { get; }

    /// <summary>Creates the failure.</summary>
    public TaskTreeException(TaskTreeFailureCode code, string taskId, string message) : base(message) { Code = code; TaskId = taskId; }

    /// <summary><c>23503</c> for a missing parent, else null (for queue conflict mapping).</summary>
    public string? ServerCode => Code == TaskTreeFailureCode.MissingParent ? "23503" : null;
}

/// <summary>One planned change of fields on one existing task (Swift <c>TaskTree.Edit</c>).</summary>
public sealed class TreeEdit
{
    /// <summary>Id of the task.</summary>
    public string Id { get; }
    /// <summary>Columns to change (a JSON null node clears the column).</summary>
    public JsonObject Fields { get; }

    /// <summary>Creates an edit (the fields object is kept as given).</summary>
    public TreeEdit(string id, JsonObject fields) { Id = id; Fields = fields; }

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is TreeEdit e && e.Id == Id && Row.Eq(e.Fields, Fields);
    /// <inheritdoc/>
    public override int GetHashCode() => Id.GetHashCode();
    /// <inheritdoc/>
    public override string ToString() => Id + " " + Rec.Text(Fields);
}

/// <summary>Where a moved task lands among its new siblings.</summary>
public readonly record struct TreePosition(TreePositionKind Kind, string? Anchor = null)
{
    /// <summary>First sibling.</summary>
    public static TreePosition First => new(TreePositionKind.First);
    /// <summary>Last sibling.</summary>
    public static TreePosition Last => new(TreePositionKind.Last);
    /// <summary>Directly after a sibling.</summary>
    public static TreePosition After(string id) => new(TreePositionKind.After, id);
    /// <summary>Directly before a sibling.</summary>
    public static TreePosition Before(string id) => new(TreePositionKind.Before, id);
}

/// <summary>Kinds of <see cref="TreePosition"/>.</summary>
public enum TreePositionKind { First, Last, After, Before }

/// <summary>A completion plan plus the one-step inverse (Swift <c>TaskTree.CompletionPlan</c> with <c>mutations</c>/<c>inverse</c>/<c>cascaded</c>).</summary>
public sealed class TreeCompletionPlan
{
    /// <summary>Edits in send order (the task itself first).</summary>
    public List<RowEdit> Edits { get; set; } = new();
    /// <summary>Restores every touched field and deletes created rows deepest first, so one Undo reverses the whole commit.</summary>
    public List<RowEdit> Inverse { get; set; } = new();
    /// <summary>Descendants completed (or ancestors reopened) in addition to the task itself.</summary>
    public List<string> Cascaded { get; set; } = new();

    /// <summary>The shared plan shape (without the inverse).</summary>
    public CompletionPlan ToPlan() => new() { Edits = Edits, Cascaded = Cascaded };
}

/// <summary>
/// Child tasks are ordinary <c>tasks</c> rows that point at their parent with <c>parent_id</c> and sit in a sibling order
/// given by <c>child_order</c>. Pure: reads and produces rows and <see cref="RowEdit"/>s, never the clock. A task's depth is
/// its number of ancestors (a root has depth 0); at most <see cref="MaximumAncestors"/> are allowed, counting the moved subtree.
/// </summary>
public sealed class TaskTree
{
    /// <summary>Maximum number of ancestors a task may have.</summary>
    public const int MaximumAncestors = 10;
    /// <summary>A gap between two neighbouring <c>child_order</c> values below this triggers a renumbering.</summary>
    public const double RenumberGap = 1e-6;

    readonly Dictionary<string, JsonObject> byId = new();
    readonly List<string> order = new();
    readonly Dictionary<string, string> parents = new();
    readonly Dictionary<string, List<string>> kids = new();

    /// <summary>Case-insensitive id key.</summary>
    public static string Key(string id) => id.ToLowerInvariant();

    /// <summary>Lowercased <c>parent_id</c>, or null when empty.</summary>
    public static string? ParentKey(JsonObject record)
    {
        var value = record.StrOr("parent_id");
        return value.Length == 0 ? null : Key(value);
    }

    /// <summary><c>child_order</c> when it is a finite number.</summary>
    public static double? ChildOrder(JsonObject record)
        => Row.NumberOf(record.TryGetPropertyValue("child_order", out var v) ? v : null) is { } d && double.IsFinite(d) ? d : null;

    /// <summary>Sibling order: <c>child_order, created_at, id</c> (a missing order sorts last).</summary>
    static int Compare(JsonObject a, JsonObject b)
    {
        var x = ChildOrder(a) ?? double.PositiveInfinity;
        var y = ChildOrder(b) ?? double.PositiveInfinity;
        if (x != y) return x < y ? -1 : 1;
        var c = a.StrOr("created_at"); var d = b.StrOr("created_at");
        if (c != d) return string.CompareOrdinal(c, d);
        return string.CompareOrdinal(Key(a.Id()), Key(b.Id()));
    }

    /// <summary>Indexes the rows. The first row of a duplicated id wins; a row whose parent is missing becomes a root.</summary>
    public TaskTree(IEnumerable<JsonObject> tasks)
    {
        foreach (var row in tasks)
        {
            if (row.Id().Length == 0) continue;
            var k = Key(row.Id());
            if (byId.TryAdd(k, row)) order.Add(k);
        }
        var grouped = new Dictionary<string, List<JsonObject>>();
        foreach (var k in order)
        {
            var row = byId[k];
            if (ParentKey(row) is not { } p || p == k || !byId.ContainsKey(p)) continue;
            parents[k] = p;
            if (!grouped.TryGetValue(p, out var list)) grouped[p] = list = new List<JsonObject>();
            list.Add(row);
        }
        foreach (var (p, list) in grouped)
        {
            list.Sort(Compare);
            kids[p] = list.Select(r => Key(r.Id())).ToList();
        }
    }

    /// <summary>True when at least one task has a (present) parent.</summary>
    public bool HasAnyChildren => parents.Count > 0;

    /// <summary>The row of an id (case-insensitive).</summary>
    public JsonObject? Task(string id) => byId.TryGetValue(Key(id), out var r) ? r : null;

    /// <summary>A task is a root when it has no parent, or its parent is not in the data (an orphan is shown as a root).</summary>
    public List<JsonObject> Roots => order.Where(k => !parents.ContainsKey(k)).Select(k => byId[k]).ToList();

    /// <summary>All indexed rows in first-seen order.</summary>
    public List<JsonObject> Rows => order.Select(k => byId[k]).ToList();

    /// <summary>Children in sibling order.</summary>
    public List<JsonObject> Children(string id) => KidKeys(id).Select(k => byId[k]).ToList();

    /// <summary>Ids of the children (as stored) in sibling order.</summary>
    public List<string> ChildIds(string id) => KidKeys(id).Select(k => byId[k].Id()).ToList();

    List<string> KidKeys(string id) => kids.TryGetValue(Key(id), out var l) ? l : new List<string>();

    /// <summary>Id of the parent as stored, null for a root.</summary>
    public string? ParentId(string id) => parents.TryGetValue(Key(id), out var p) && byId.TryGetValue(p, out var r) ? r.Id() : null;

    /// <summary>The parent row, null for a root.</summary>
    public JsonObject? Parent(string id) => parents.TryGetValue(Key(id), out var p) && byId.TryGetValue(p, out var r) ? r : null;

    /// <summary>True when the task has at least one child.</summary>
    public bool HasChildren(string id) => KidKeys(id).Count > 0;

    /// <summary>Ancestors nearest first. Stops at a cycle.</summary>
    public List<JsonObject> Ancestors(string id)
    {
        var result = new List<JsonObject>();
        var cursor = Key(id);
        var seen = new HashSet<string> { cursor };
        while (parents.TryGetValue(cursor, out var p) && seen.Add(p) && byId.TryGetValue(p, out var row)) { result.Add(row); cursor = p; }
        return result;
    }

    /// <summary>Root first, excluding the task itself.</summary>
    public List<JsonObject> Breadcrumb(string id) { var a = Ancestors(id); a.Reverse(); return a; }

    /// <summary>Number of ancestors.</summary>
    public int Depth(string id) => Ancestors(id).Count;

    /// <summary>Pre-order (parents before children), siblings in order.</summary>
    public List<JsonObject> Descendants(string id)
    {
        var result = new List<JsonObject>();
        var seen = new HashSet<string> { Key(id) };
        void Visit(string k)
        {
            if (!kids.TryGetValue(k, out var list)) return;
            foreach (var child in list)
            {
                if (!seen.Add(child)) continue;
                if (byId.TryGetValue(child, out var row)) result.Add(row);
                Visit(child);
            }
        }
        Visit(Key(id));
        return result;
    }

    /// <summary>Levels below the task (0 for a leaf).</summary>
    public int Height(string id)
    {
        var seen = new HashSet<string> { Key(id) };
        int Level(string k)
        {
            var best = 0;
            if (!kids.TryGetValue(k, out var list)) return best;
            foreach (var child in list) if (seen.Add(child)) best = Math.Max(best, 1 + Level(child));
            return best;
        }
        return Level(Key(id));
    }

    /// <summary>Every completable descendant, counting open and finished ones. Headings are context, not work.</summary>
    public (int Completed, int Total) ChildProgress(string id) => Progress(Descendants(id));

    /// <summary>The same count over direct children only.</summary>
    public (int Completed, int Total) DirectChildProgress(string id) => Progress(Children(id));

    static (int Completed, int Total) Progress(IEnumerable<JsonObject> rows)
    {
        var work = rows.Where(Row.MayComplete).ToList();
        return (work.Count(Row.Completed), work.Count);
    }

    // ---- Applying edits (shared by validation, completion and undo) ----

    /// <summary>
    /// Applies planned edits to rows in order and returns the new list; the inputs are never modified. A POST over an
    /// existing row merges unless it is insert-only; a PATCH merges; a DELETE removes. Other tables are ignored.
    /// </summary>
    public static List<JsonObject> Apply(IEnumerable<RowEdit> changes, IReadOnlyList<JsonObject> tasks)
    {
        var rows = tasks.ToList();
        var index = new Dictionary<string, int>();
        var removed = new HashSet<int>();
        for (var i = 0; i < rows.Count; i++) index.TryAdd(Key(rows[i].Id()), i);
        foreach (var change in changes)
        {
            if (change.Table != "tasks") continue;
            var k = Key(change.RecordId);
            switch (change.Method)
            {
                case Mutation.Post:
                    if (index.TryGetValue(k, out var pi)) { if (!change.InsertOnly) rows[pi] = Merge(rows[pi], change.Fields); }
                    else
                    {
                        var row = change.Fields.Clone();
                        if (row.Id().Length == 0) row["id"] = change.RecordId;
                        rows.Add(row); index[k] = rows.Count - 1;
                    }
                    break;
                case Mutation.Patch:
                    if (index.TryGetValue(k, out var ti)) rows[ti] = Merge(rows[ti], change.Fields);
                    break;
                case Mutation.Delete:
                    if (index.TryGetValue(k, out var di)) { removed.Add(di); index.Remove(k); }
                    break;
            }
        }
        return removed.Count == 0 ? rows : rows.Where((_, i) => !removed.Contains(i)).ToList();
    }

    /// <summary>A copy of <paramref name="row"/> with <paramref name="fields"/> merged over it.</summary>
    internal static JsonObject Merge(JsonObject row, JsonObject fields)
    {
        var copy = row.Clone();
        foreach (var (k, v) in fields) copy[k] = v?.DeepClone();
        return copy;
    }

    /// <summary>Turns tree edits into PATCH edits with baselines captured from the rows.</summary>
    public static List<RowEdit> Edits(IEnumerable<TreeEdit> edits, IReadOnlyList<JsonObject> tasks)
    {
        var rows = new Dictionary<string, JsonObject>();
        foreach (var t in tasks) rows.TryAdd(Key(t.Id()), t);
        var result = new List<RowEdit>();
        foreach (var edit in edits)
        {
            var edit2 = new RowEdit { RecordId = edit.Id, Method = Mutation.Patch, Fields = edit.Fields.Clone() };
            if (rows.TryGetValue(Key(edit.Id), out var row))
            {
                edit2.Baseline = CompletionRevision.EditBaseline(edit.Fields, row);
                edit2.Before = row; edit2.After = Merge(row, edit.Fields);
            }
            result.Add(edit2);
        }
        return result;
    }

    // ---- Validation ----

    static readonly HashSet<string> Structural = ["parent_id", "child_order", "project_id", "section_id", "user_id"];

    /// <summary>
    /// Mirrors the server guard so local mode and the offline queue stay safe: the parent exists, no cycle, at most ten
    /// ancestors counting the moved subtree's height, and the same project and section (or the same <c>user_id</c> when
    /// there is no project). Throws the first violation; changes that cannot affect structure pass quickly.
    /// </summary>
    /// <exception cref="TaskTreeException">The first violated rule.</exception>
    public static void Validate(IReadOnlyList<RowEdit> changes, IReadOnlyList<JsonObject> tasks)
    {
        var relevant = changes.Where(c => c.Table == "tasks" && (c.Method != Mutation.Patch || c.Fields.Any(f => Structural.Contains(f.Key)))).ToList();
        if (relevant.Count == 0) return;
        var introduces = relevant.Any(c => c.Method != Mutation.Delete && Row.TextOf(c.Fields.TryGetPropertyValue("parent_id", out var v) ? v : null).Length > 0);
        if (!introduces && !tasks.Any(t => t.StrOr("parent_id").Length > 0)) return;
        // A parent's project/section move carries its subtree (the server cascades), so judge the result after that.
        var all = changes.Concat(Edits(CascadeLocal(changes, tasks), tasks)).ToList();
        var after = Apply(all, tasks);
        var tree = new TaskTree(after);
        var present = new HashSet<string>(after.Select(r => Key(r.Id())));
        var before = new TaskTree(tasks);
        foreach (var change in relevant)
        {
            if (change.Method == Mutation.Delete)
            {
                if (before.Children(change.RecordId).Any(c => present.Contains(Key(c.Id()))))
                    throw new TaskTreeException(TaskTreeFailureCode.ChildrenRemain, change.RecordId, "Delete this task's subtasks together with it.");
                continue;
            }
            if (tree.Task(change.RecordId) is not { } row) continue;
            var id = row.Id();
            if (ParentKey(row) is { } p)
            {
                if (p == Key(id)) throw new TaskTreeException(TaskTreeFailureCode.SelfParent, id, "A task cannot be its own parent.");
                if (!tree.byId.TryGetValue(p, out var parent)) throw new TaskTreeException(TaskTreeFailureCode.MissingParent, id, "The parent task no longer exists.");
                var seen = new HashSet<string> { Key(id) };
                var cursor = p;
                while (true)
                {
                    if (!seen.Add(cursor)) throw new TaskTreeException(TaskTreeFailureCode.Cycle, id, "A task cannot be moved inside its own subtasks.");
                    if (!tree.byId.TryGetValue(cursor, out var cur) || ParentKey(cur) is not { } next || !tree.byId.ContainsKey(next)) break;
                    cursor = next;
                }
                if (!SameContainer(row, parent))
                    throw new TaskTreeException(TaskTreeFailureCode.DifferentContainer, id, "A subtask must stay in its parent's project and section.");
                if (tree.Depth(id) + tree.Height(id) > MaximumAncestors)
                    throw new TaskTreeException(TaskTreeFailureCode.TooDeep, id, $"Subtasks can be nested at most {MaximumAncestors} levels deep.");
            }
            foreach (var child in tree.Children(id))
                if (!SameContainer(child, row))
                    throw new TaskTreeException(TaskTreeFailureCode.DifferentContainer, child.Id(), "Subtasks must move together with their parent.");
        }
    }

    static bool SameContainer(JsonObject child, JsonObject parent)
    {
        var project = child.StrOr("project_id");
        if (project != parent.StrOr("project_id")) return false;
        if (project.Length == 0) return Key(child.StrOr("user_id")) == Key(parent.StrOr("user_id"));
        return child.StrOr("section_id") == parent.StrOr("section_id");
    }

    // ---- Fractional ordering ----

    /// <summary>The order between two neighbours (either may be missing).</summary>
    public static double Midpoint(double? lower, double? upper) => (lower, upper) switch
    {
        (null, null) => 1,
        ({ } l, null) => l + 1,
        (null, { } u) => u - 1,
        ({ } l, { } u) => (l + u) / 2,
    };

    /// <summary>The order that appends after the current last child.</summary>
    public double NextOrder(string parent)
    {
        var values = Children(parent).Select(ChildOrder).Where(v => v.HasValue).Select(v => v!.Value).ToList();
        return (values.Count == 0 ? 0 : values.Max()) + 1;
    }

    static JsonObject Fields(params (string Key, JsonNode? Value)[] pairs)
    {
        var o = new JsonObject();
        foreach (var (k, v) in pairs) o[k] = v;
        return o;
    }

    /// <summary>
    /// Plans where <paramref name="id"/> lands among the children of <paramref name="parent"/> (null makes it a root;
    /// a root has no <c>child_order</c>). When the neighbours are closer than <see cref="RenumberGap"/> every sibling
    /// is renumbered 1..n.
    /// </summary>
    public List<TreeEdit> Placement(string id, string? parent, TreePosition? position = null)
    {
        var pos = position ?? TreePosition.Last;
        if (parent is null) return new() { new TreeEdit(id, Fields(("parent_id", null), ("child_order", null))) };
        var me = Key(id);
        var siblings = KidKeys(parent).Where(k => k != me).ToList();
        var effective = new List<double>();
        for (var i = 0; i < siblings.Count; i++)
            effective.Add(byId.TryGetValue(siblings[i], out var row) && ChildOrder(row) is { } o ? o : (i == 0 ? 1 : effective[i - 1] + 1));
        int slot = pos.Kind switch
        {
            TreePositionKind.First => 0,
            TreePositionKind.Last => siblings.Count,
            TreePositionKind.After => (IndexOrNull(siblings, Key(pos.Anchor ?? "")) ?? (siblings.Count - 1)) + 1,
            _ => IndexOrNull(siblings, Key(pos.Anchor ?? "")) ?? siblings.Count,
        };
        double? lower = slot > 0 ? effective[slot - 1] : null;
        double? upper = slot < siblings.Count ? effective[slot] : null;
        var value = pos.Kind == TreePositionKind.Last ? (effective.Count == 0 ? 0 : effective.Max()) + 1 : Midpoint(lower, upper);
        var crowded = lower is not null && upper is not null && (upper.Value - lower.Value) < RenumberGap;
        if (crowded || !double.IsFinite(value))
        {
            var ordered = new List<string>(siblings);
            ordered.Insert(slot, me);
            var edits = new List<TreeEdit>();
            for (var i = 0; i < ordered.Count; i++)
            {
                double number = i + 1;
                var k = ordered[i];
                if (k == me) edits.Add(new TreeEdit(id, Fields(("parent_id", parent), ("child_order", Row.Num(number)))));
                else if (byId.TryGetValue(k, out var row) && ChildOrder(row) != number) edits.Add(new TreeEdit(row.Id(), Fields(("child_order", Row.Num(number)))));
            }
            return edits;
        }
        return new() { new TreeEdit(id, Fields(("parent_id", parent), ("child_order", Row.Num(value)))) };
    }

    static int? IndexOrNull(List<string> list, string key) { var i = list.IndexOf(key); return i < 0 ? null : i; }

    List<TreeEdit> Checked(List<TreeEdit> edits)
    {
        var rows = Rows;
        Validate(Edits(edits, rows), rows);
        return edits;
    }

    /// <summary>Re-parents or reorders one task (and with it, its whole subtree).</summary>
    /// <exception cref="TaskTreeException">Unknown task or a violated server rule.</exception>
    public List<TreeEdit> Move(string id, string? parent, TreePosition? position = null)
    {
        if (Task(id) is null) throw new TaskTreeException(TaskTreeFailureCode.UnknownTask, id, "This task no longer exists.");
        return Checked(Placement(id, parent, position ?? TreePosition.Last));
    }

    /// <summary>
    /// Indent: the task becomes the last child of its previous sibling. A root has no stored sibling order, so the caller
    /// passes the previous root as it is displayed.
    /// </summary>
    public List<TreeEdit> Indent(string id, string? previousSibling = null)
    {
        if (Task(id) is not { } row) throw new TaskTreeException(TaskTreeFailureCode.UnknownTask, id, "This task no longer exists.");
        string? target;
        if (ParentId(id) is { } p)
        {
            var siblings = ChildIds(p);
            var index = siblings.FindIndex(s => Key(s) == Key(id));
            target = index > 0 ? siblings[index - 1] : null;
        }
        else target = previousSibling;
        if (target is null || Key(target) == Key(row.Id()))
            throw new TaskTreeException(TaskTreeFailureCode.NoPreviousSibling, id, "There is no task above to nest this under.");
        return Checked(Placement(id, target, TreePosition.Last));
    }

    /// <summary>Outdent: the task becomes the next sibling of its old parent.</summary>
    public List<TreeEdit> Outdent(string id)
    {
        if (Task(id) is null) throw new TaskTreeException(TaskTreeFailureCode.UnknownTask, id, "This task no longer exists.");
        if (ParentId(id) is not { } p) throw new TaskTreeException(TaskTreeFailureCode.NotNested, id, "This task is not a subtask.");
        return Checked(Placement(id, ParentId(p), TreePosition.After(p)));
    }

    /// <summary>"Make it a task": detach from the parent and keep the subtree.</summary>
    public List<TreeEdit> MakeTask(string id)
    {
        if (Task(id) is null) throw new TaskTreeException(TaskTreeFailureCode.UnknownTask, id, "This task no longer exists.");
        if (ParentId(id) is null) throw new TaskTreeException(TaskTreeFailureCode.NotNested, id, "This task is not a subtask.");
        return new() { new TreeEdit(id, Fields(("parent_id", null), ("child_order", null))) };
    }

    // ---- Project and section moves ----

    /// <summary>
    /// What the server cascade does to descendants when a parent's project or section changes, applied to the screen right
    /// away. A project change clears assignees, as the server's task guard does.
    /// </summary>
    public static List<TreeEdit> CascadeLocal(IEnumerable<RowEdit> changes, IReadOnlyList<JsonObject> tasks)
    {
        var moves = changes.Where(c => c.Table == "tasks" && c.Method == Mutation.Patch && (c.Fields.ContainsKey("project_id") || c.Fields.ContainsKey("section_id"))).ToList();
        if (moves.Count == 0 || !tasks.Any(t => t.StrOr("parent_id").Length > 0)) return new();
        var tree = new TaskTree(tasks);
        var edits = new List<TreeEdit>();
        foreach (var move in moves)
        {
            foreach (var child in tree.Descendants(move.RecordId))
            {
                var fields = new JsonObject();
                foreach (var name in new[] { "project_id", "section_id" })
                    if (move.Fields.TryGetPropertyValue(name, out var value) && !Row.Eq(child.TryGetPropertyValue(name, out var cur) ? cur : null, value))
                        fields[name] = value?.DeepClone();
                if (move.Fields.TryGetPropertyValue("project_id", out var project))
                {
                    var own = tree.Task(move.RecordId);
                    var differs = own is null || !Row.Eq(project, own.TryGetPropertyValue("project_id", out var op) ? op : null);
                    if (differs && !child.IsNull("assigned_to")) fields["assigned_to"] = null;
                }
                if (fields.Count > 0) edits.Add(new TreeEdit(child.Id(), fields));
            }
        }
        return edits;
    }

    /// <summary>
    /// Moves a task to another project/section. A subtask is detached first (a child never leaves its parent's project);
    /// descendants follow their moved ancestor.
    /// </summary>
    public List<TreeEdit> MoveToProject(string id, string? project, string? section)
    {
        if (Task(id) is not { } row) throw new TaskTreeException(TaskTreeFailureCode.UnknownTask, id, "This task no longer exists.");
        var fields = Fields(("project_id", project is null ? null : Row.Str(project)), ("section_id", section is null ? null : Row.Str(section)));
        if (row.StrOr("parent_id").Length > 0 && ParentId(id) is not null &&
            (row.StrOr("project_id") != (project ?? "") || row.StrOr("section_id") != (section ?? "")))
        {
            fields["parent_id"] = null; fields["child_order"] = null;
        }
        if (row.StrOr("project_id") != (project ?? "") && !row.IsNull("assigned_to")) fields["assigned_to"] = null;
        var own = new RowEdit { RecordId = id, Method = Mutation.Patch, Fields = fields.Clone() };
        var result = new List<TreeEdit> { new(id, fields) };
        result.AddRange(CascadeLocal(new[] { own }, Rows));
        return result;
    }

    // ---- Completion ----

    /// <summary>
    /// Completing a parent completes its open descendants in one commit. Reopening a task also reopens its completed
    /// ancestors. A recurring parent's successor gets successor rows for its subtree. Null when nothing can be done
    /// (a heading or an unknown kind, or no id).
    /// </summary>
    public static CompletionPlan? Completion(JsonObject task, IReadOnlyList<JsonObject> tasks, DateTimeOffset now, TimeZoneInfo zone, string? account = null)
        => PlanCompletion(task, tasks, now, zone, account)?.ToPlan();

    /// <summary>
    /// <see cref="Completion"/> with the inverse: it restores every touched field and deletes created rows deepest first,
    /// so one Undo reverses the whole commit.
    /// </summary>
    public static TreeCompletionPlan? PlanCompletion(JsonObject task, IReadOnlyList<JsonObject> tasks, DateTimeOffset now, TimeZoneInfo zone, string? account = null)
    {
        var baseEdits = TaskCompletion.Toggle(task, tasks, now, zone, account);
        if (baseEdits.Count == 0) return null;
        var head = baseEdits[0];
        var tree = new TaskTree(tasks);
        var edits = new List<RowEdit>(baseEdits);
        var cascaded = new List<string>();
        var stamp = Civil.Stamp(now);
        if (Row.Completed(task))
        {
            foreach (var ancestor in tree.Ancestors(task.Id()).Where(a => Row.Completed(a) && Row.MayComplete(a)))
            {
                var fields = new JsonObject { ["completed"] = false, ["completed_at"] = null };
                edits.Add(RowEdit.Patch(ancestor, fields));
                cascaded.Add(ancestor.Id());
            }
        }
        else
        {
            var completedAt = head.Fields.TryGetPropertyValue("completed_at", out var ca) && ca is not null ? ca : Row.Str(stamp);
            foreach (var child in tree.Descendants(task.Id()).Where(c => !Row.Completed(c) && Row.MayComplete(c)))
            {
                var fields = new JsonObject { ["completed"] = true, ["completed_at"] = completedAt.DeepClone() };
                edits.Add(RowEdit.Patch(child, fields));
                cascaded.Add(child.Id());
            }
            var successor = baseEdits.FirstOrDefault(m => m.Method == Mutation.Post && m.Table == "tasks" && Key(m.RecordId) != Key(task.Id()));
            if (successor is not null) edits.AddRange(SuccessorRows(task, successor, tasks, tree, now, zone));
        }
        return new TreeCompletionPlan { Edits = edits, Inverse = Inverse(edits, tasks), Cascaded = cascaded };
    }

    /// <summary>
    /// The id of a successor child: derived from the successor parent and the source child, so every device computes the
    /// same row for the same occurrence (SYNC_PROTOCOL section 7).
    /// </summary>
    public static string SuccessorChildId(string successorParent, string source)
        => TaskCompletion.SuccessorId(Key(successorParent) + "/child/" + Key(source), "child");

    /// <summary>
    /// POSTs (parents first) copying the subtree under a recurring parent's successor: open, dates shifted by the parent's
    /// own shift. Children that already exist are skipped, so a retry is idempotent.
    /// </summary>
    public static List<RowEdit> SuccessorRows(JsonObject task, RowEdit successor, IReadOnlyList<JsonObject> tasks, TaskTree? tree, DateTimeOffset now, TimeZoneInfo input)
    {
        tree ??= new TaskTree(tasks);
        var existing = new HashSet<string>(tasks.Select(t => Key(t.Id())));
        var calendar = TaskCompletion.CalendarZone(task, input);
        var old = Civil.Parse(task.StrOr("due_date"));
        var next = Civil.Parse(Row.TextOf(successor.Fields.TryGetPropertyValue("due_date", out var sd) ? sd : null));
        var delta = old is { } o && next is { } n ? Civil.DaysBetween(o, n) : 0;
        var stamp = Civil.Stamp(now);
        var mapped = new Dictionary<string, string> { [Key(task.Id())] = successor.RecordId };
        var result = new List<RowEdit>();
        foreach (var child in tree.Descendants(task.Id()))
        {
            if (ParentKey(child) is not { } parent || !mapped.TryGetValue(parent, out var newParent)) continue;
            var id = SuccessorChildId(successor.RecordId, child.Id());
            mapped[Key(child.Id())] = id;
            if (existing.Contains(Key(id))) continue;
            var copy = child.Clone();
            copy["id"] = id; copy["parent_id"] = newParent;
            copy["completed"] = false; copy["completed_at"] = null; copy["completion_version"] = 0;
            copy["task_generation"] = Rec.NewId();
            copy["notification_sent_at"] = null; copy["created_at"] = stamp; copy.Remove("updated_at");
            copy["comments"] = new JsonArray(); copy["deadline_date"] = null;
            copy["reminder_specs"] = ReminderSpec.SuccessorRows(ReminderSpec.Rows(child));
            var childCalendar = TaskCompletion.CalendarZone(child, input);
            if (Civil.Parse(child.StrOr("due_date")) is { } due && Civil.AddDays(due, delta) is { } shifted)
            {
                copy["due_date"] = Civil.Key(shifted); copy["scheduled_at"] = null;
                copy = TaskPlanning.Fields(copy, null, childCalendar);
            }
            var insert = RowEdit.Insert(copy); insert.ApplyReminderDefaults = false;
            result.Add(insert);
        }
        return result;
    }

    // ---- Undo ----

    /// <summary>
    /// The exact inverse of <paramref name="changes"/> applied to <paramref name="tasks"/>, in the order Undo must send it:
    /// a PATCH restores the previous values of the fields it set, a created row is deleted, a deleted row is recreated.
    /// Reversed, so children are deleted before their parent is and recreated after it.
    /// </summary>
    public static List<RowEdit> Inverse(IEnumerable<RowEdit> changes, IReadOnlyList<JsonObject> tasks)
    {
        var current = tasks.ToList();
        var back = new List<RowEdit>();
        foreach (var change in changes)
        {
            if (change.Table != "tasks") continue;
            var old = current.FirstOrDefault(r => Key(r.Id()) == Key(change.RecordId));
            var one = new[] { change };
            if (change.Method == Mutation.Patch && old is not null)
            {
                var fields = new JsonObject();
                foreach (var k in change.Fields.Select(f => f.Key)) fields[k] = old.TryGetPropertyValue(k, out var v) ? v?.DeepClone() : null;
                var after = Apply(one, current).FirstOrDefault(r => Key(r.Id()) == Key(change.RecordId)) ?? old;
                back.Add(new RowEdit
                {
                    RecordId = change.RecordId, Method = Mutation.Patch, Fields = fields,
                    Baseline = CompletionRevision.EditBaseline(fields, after), Before = after, After = Merge(after, fields),
                });
            }
            else if (change.Method == Mutation.Post && old is null)
                back.Add(new RowEdit { RecordId = change.RecordId, Method = Mutation.Delete, Baseline = change.Fields.Clone(), Before = change.Fields.Clone() });
            else if (change.Method == Mutation.Delete && old is not null)
                back.Add(new RowEdit { RecordId = change.RecordId, Method = Mutation.Post, Fields = old.Clone(), After = old.Clone(), InsertOnly = true });
            current = Apply(one, current);
        }
        back.Reverse();
        return back;
    }

    // ---- Deletion ----

    /// <summary>
    /// Deletes for the task and all its descendants, deepest first, each with the full row as its baseline (the server
    /// compares every column). <see cref="Inverse"/> of this list recreates the parent first.
    /// </summary>
    public static List<RowEdit> DeletionExpansion(string id, IReadOnlyList<JsonObject> tasks)
    {
        var tree = new TaskTree(tasks);
        if (tree.Task(id) is not { } root) return new();
        var doomed = tree.Descendants(id);
        doomed.Add(root);
        var depths = new Dictionary<string, int>();
        foreach (var r in doomed) depths[Key(r.Id())] = tree.Depth(r.Id());
        return doomed.Select((row, offset) => (row, offset))
            .OrderByDescending(x => depths.GetValueOrDefault(Key(x.row.Id())))
            .ThenByDescending(x => x.offset)
            .Select(x => RowEdit.Delete(x.row))
            .ToList();
    }

    /// <summary>Undo for <see cref="DeletionExpansion"/>: parent first, so each recreated child finds its parent.</summary>
    public static List<RowEdit> DeletionUndo(string id, IReadOnlyList<JsonObject> tasks)
        => Inverse(DeletionExpansion(id, tasks), tasks);
}

/// <summary>
/// Presentation rules for lists: nested in a project, flat (with a breadcrumb) everywhere a task is found by something
/// other than its place in a project.
/// </summary>
public static class TaskTreeDisplay
{
    /// <summary>One line of a project outline.</summary>
    public sealed record OutlineRow(JsonObject Record, int Depth, bool HasChildren, bool IsCollapsed);

    /// <summary>One line of a flat list with the path of its ancestors (root first, excluding the task).</summary>
    public sealed record FlatRow(JsonObject Record, IReadOnlyList<JsonObject> Breadcrumb)
    {
        /// <summary>Title of the direct parent.</summary>
        public string? ParentTitle => Breadcrumb.Count == 0 ? null : Row.Title(Breadcrumb[^1]);
        /// <summary>"↳ Parent" for dated lists.</summary>
        public string? ParentLine => ParentTitle is { } t ? "↳ " + t : null;
        /// <summary>Ancestor titles joined with " › ".</summary>
        public string BreadcrumbText => string.Join(" › ", Breadcrumb.Select(Row.Title));
    }

    /// <summary>Open, completed and heading counts.</summary>
    public sealed record Counts(int Open = 0, int Completed = 0, int Headings = 0)
    {
        /// <summary>Open plus completed tasks.</summary>
        public int Total => Open + Completed;
    }

    /// <summary>Rows with an id, first occurrence of each (case-insensitive) id only.</summary>
    public static List<JsonObject> Deduplicated(IEnumerable<JsonObject> rows)
    {
        var seen = new HashSet<string>();
        return rows.Where(r => r.Id().Length > 0 && seen.Add(TaskTree.Key(r.Id()))).ToList();
    }

    /// <summary>
    /// Project and Inbox: roots in the given order, each followed by its children, depth first. A collapsed parent hides its
    /// subtree. <paramref name="rows"/> must hold the whole container so children are found.
    /// </summary>
    public static List<OutlineRow> Outline(IEnumerable<JsonObject> rows, ISet<string>? collapsed = null, bool includeCompleted = true)
    {
        var unique = Deduplicated(rows);
        var tree = new TaskTree(unique);
        var folded = new HashSet<string>((collapsed ?? new HashSet<string>()).Select(TaskTree.Key));
        var rootKeys = new HashSet<string>(tree.Roots.Select(r => TaskTree.Key(r.Id())));
        var result = new List<OutlineRow>();
        void Visit(JsonObject row, int depth)
        {
            var k = TaskTree.Key(row.Id());
            var kids = tree.Children(row.Id());
            var isFolded = folded.Contains(k) && kids.Count > 0;
            if (includeCompleted || !Row.Completed(row)) result.Add(new OutlineRow(row, depth, kids.Count > 0, isFolded));
            if (isFolded) return;
            foreach (var kid in kids) Visit(kid, depth + 1);
        }
        foreach (var row in unique) if (rootKeys.Contains(TaskTree.Key(row.Id()))) Visit(row, 0);
        return result;
    }

    /// <summary>
    /// Today, Upcoming, Calendar, labels, filters and search: every row once, at its own place in the list, with its
    /// breadcrumb. <paramref name="datedOnly"/> keeps only tasks with their own due date.
    /// </summary>
    public static List<FlatRow> Flat(IEnumerable<JsonObject> rows, TaskTree tree, bool datedOnly = false)
        => Deduplicated(rows).Where(r => !datedOnly || r.StrOr("due_date").Length > 0)
            .Select(r => new FlatRow(r, tree.Breadcrumb(r.Id()))).ToList();

    /// <summary>Counts include subtasks (each is a row). Headings (and unknown kinds) are context and are counted apart.</summary>
    public static Counts Count(IEnumerable<JsonObject> rows)
    {
        int open = 0, completed = 0, headings = 0;
        foreach (var row in Deduplicated(rows))
        {
            if (Row.Kind(row) == TaskKind.Task) { if (Row.Completed(row)) completed++; else open++; }
            else headings++;
        }
        return new Counts(open, completed, headings);
    }

    /// <summary>Open work beneath and including one task.</summary>
    public static int OpenCount(string id, TaskTree tree)
    {
        var count = tree.Task(id) is { } t && Row.MayComplete(t) && !Row.Completed(t) ? 1 : 0;
        return count + tree.Descendants(id).Count(d => Row.MayComplete(d) && !Row.Completed(d));
    }
}
