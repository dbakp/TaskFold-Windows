using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Controls;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>
/// Every write the UI makes goes through here: edits become prepared mutations, are applied and queued by the
/// host, and leave an inverse behind so one Undo reverses the whole action.
/// </summary>
public sealed class TaskActions
{
    readonly AppHost _host;
    readonly Stack<(string Label, List<RowEdit> Inverse, IReadOnlyList<Mutation>? Team)> _undo = new();

    public TaskActions(AppHost host) => _host = host;

    public static TaskActions Current { get; set; } = null!;

    /// <summary>Raised with a short description after an undoable action ("Completed 1 task").</summary>
    public event Action<string>? Performed;
    /// <summary>Raised when a write was refused, with the reason.</summary>
    public event Action<string>? Failed;
    /// <summary>Raised when a task was completed (sound, celebration).</summary>
    public event Action? Completed;

    /// <summary>Raised after any batch of changes was saved (onboarding and other observers).</summary>
    public static event Action<IReadOnlyList<Mutation>>? Sent;

    /// <summary>Raised after a task was added from typed text, with its id and the groups the entry recognised (priority, due_date, due_time…).</summary>
    public static event Action<string, IReadOnlyList<string>>? QuickAdded;

    public bool CanUndo => _undo.Count > 0;
    public string? UndoLabel => _undo.Count > 0 ? _undo.Peek().Label : null;

    IReadOnlyList<JsonObject> Tasks => _host.Rows("tasks");

    // ---- Core ----

    /// <summary>Queues planned edits. <paramref name="inverse"/> makes the action undoable.</summary>
    public async Task<bool> RunAsync(IEnumerable<RowEdit> edits, string? label = null, IEnumerable<RowEdit>? inverse = null)
    {
        var team = (IReadOnlyList<Mutation>)[];
        var mutations = new List<Mutation>();
        try
        {
            foreach (var edit in edits)
            {
                var mutation = edit.ToMutation();
                mutations.Add(mutation.Table == "tasks" && mutation.Method != Mutation.Order
                    ? MutationCapture.Prepare(mutation, _host.Find("tasks", mutation.RecordId))
                    : mutation);
            }
            if (mutations.Count == 0) return true;
            if (!await _host.CommitAsync(mutations)) { Failed?.Invoke(_host.CommitRefusal ?? "That change could not be saved."); return false; }
            team = _host.LastTeamActions;
            Sent?.Invoke(mutations);
        }
        catch (Exception e) { Failed?.Invoke(e.Message); return false; }
        if (label is not null)
        {
            if (team.Count > 0) _undo.Push((label, [], team));
            else if (inverse is not null) _undo.Push((label, inverse.ToList(), null));
            Performed?.Invoke(label);
        }
        return true;
    }

    /// <summary>Runs planned edits as one undoable action (<paramref name="label"/> shows in the strip with Undo).</summary>
    public Task<bool> RunUndoableAsync(IEnumerable<RowEdit> edits, string label)
    {
        var list = edits.ToList();
        return RunAsync(list, label, InverseOf(list));
    }

    public async Task<bool> SendAsync(IEnumerable<Mutation> mutations)
    {
        try
        {
            var list = mutations.ToList();
            if (!await _host.CommitAsync(list)) return false;
            Sent?.Invoke(list);
            return true;
        }
        catch (Exception e) { Failed?.Invoke(e.Message); return false; }
    }

    public async Task UndoAsync()
    {
        if (_undo.Count == 0) return;
        var (label, inverse, team) = _undo.Pop();
        if (team is { Count: > 0 })
        {
            if (await _host.UndoTeamActionsAsync(team)) Performed?.Invoke("Undid: " + label); else Failed?.Invoke("That shared change can no longer be undone.");
            return;
        }
        // Inverses were planned against the rows as they were; rebuild patches against the rows as they are now.
        var edits = inverse.Select(e => e.Method == Mutation.Patch && _host.Find(e.Table, e.RecordId) is { } now ? Fresh(e, now) : e).ToList();
        if (await RunAsync(edits)) Performed?.Invoke("Undid: " + label);
    }

    static RowEdit Fresh(RowEdit edit, JsonObject now)
    {
        var copy = RowEdit.Patch(now, edit.Fields.Clone());
        copy.Table = edit.Table;
        return copy;
    }

    static List<RowEdit> InverseOf(IEnumerable<RowEdit> edits)
    {
        var inverse = new List<RowEdit>();
        foreach (var edit in edits.Reverse())
        {
            if (edit.Method == Mutation.Patch && edit.Before is { } before)
            {
                var fields = new JsonObject();
                foreach (var (key, _) in edit.Fields) fields[key] = before[key]?.DeepClone();
                var back = RowEdit.Patch(edit.After ?? before, fields);
                back.Table = edit.Table;
                inverse.Add(back);
            }
            else if (edit.Method == Mutation.Post && (edit.After ?? edit.Fields) is { } created)
            {
                var back = RowEdit.Delete(created); back.Table = edit.Table; inverse.Add(back);
            }
            else if (edit.Method == Mutation.Delete && edit.Before is { } gone)
            {
                var back = RowEdit.Insert(gone.Clone()); back.Table = edit.Table; inverse.Add(back);
            }
        }
        return inverse;
    }

    // ---- Tasks ----

    public async Task ToggleAsync(JsonObject task)
    {
        var plan = TaskTree.PlanCompletion(task, Tasks, DateTimeOffset.Now, _host.Zone, _host.UserId);
        if (plan is null) return;
        var completing = !task.Bool("completed");
        var count = 1 + plan.Cascaded.Count;
        var label = completing ? (count == 1 ? "Completed 1 task" : $"Completed {count} tasks") : "Reopened task";
        if (await RunAsync(plan.Edits, label, plan.Inverse) && completing) Completed?.Invoke();
    }

    /// <summary>Lookup data for quick entry (#project, @label, +person).</summary>
    public QuickEntryContext EntryContext(string? currentProject = null) => new()
    {
        Projects = _host.Rows("projects").ToList(), Sections = _host.Rows("sections").ToList(), Labels = _host.Rows("labels").ToList(),
        CurrentProject = currentProject ?? "", CurrentUser = _host.UserId, Members = MemberDirectory.ForEntry(_host),
    };

    public QuickEntry Parse(string text, string? currentProject = null, ISet<string>? disabled = null)
        => new(text, DateTimeOffset.Now, _host.Zone, disabled, EntryContext(currentProject));

    /// <summary>Creates a task from quick-entry text. <paramref name="defaults"/> are fields the surface implies (project, day, parent).</summary>
    public async Task<JsonObject?> AddAsync(string text, JsonObject? defaults = null, ISet<string>? disabled = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var row = MutationCapture.NewTask(_host.UserId);
        if (defaults is not null) foreach (var (key, value) in defaults) row[key] = value?.DeepClone();
        row["title"] = text.Trim();
        var entry = Parse(text, row.Str("project_id"), disabled);
        row = entry.Applying(row);
        if (row.StrOr("title").Trim().Length == 0) row["title"] = text.Trim();
        row = TaskPlanning.Fields(row, null, _host.Zone) is { } planned ? Merge(row, planned) : row;
        if (row.Str("parent_id") is { Length: > 0 } parent && !row.ContainsKey("child_order"))
            row["child_order"] = new TaskTree(Tasks).NextOrder(parent);
        var edit = RowEdit.Insert(row);
        if (!await RunAsync([edit], "Added task", InverseOf([edit]))) return null;
        QuickAdded?.Invoke(row.Id(), entry.Tokens.Select(t => t.Group).ToList());
        return row;
    }

    static JsonObject Merge(JsonObject row, JsonObject fields)
    {
        var copy = row.Clone();
        foreach (var (key, value) in fields) copy[key] = value?.DeepClone();
        return copy;
    }

    /// <summary>Patches the same fields on every task (reschedule, priority, move…).</summary>
    public Task<bool> PatchAsync(IEnumerable<JsonObject> tasks, JsonObject fields, string label)
    {
        var edits = new List<RowEdit>();
        foreach (var task in tasks)
        {
            var planned = fields.ContainsKey("due_date") || fields.ContainsKey("due_time") || fields.ContainsKey("duration_minutes")
                ? Merge(fields, TaskPlanning.Fields(fields.Clone(), task, _host.Zone)) : fields.Clone();
            edits.Add(RowEdit.Patch(task, planned));
        }
        return RunAsync(edits, label, InverseOf(edits));
    }

    public Task<bool> PatchAsync(JsonObject task, JsonObject fields, string label = "Updated task") => PatchAsync([task], fields, label);

    public Task<bool> ScheduleAsync(IEnumerable<JsonObject> tasks, DateOnly? day)
        => PatchAsync(tasks, new JsonObject { ["due_date"] = day is { } d ? Wire.Day(d) : null, ["due_time"] = day is null ? null : null }.Only(day is null ? ["due_date", "due_time"] : ["due_date"]),
            day is { } when ? "Scheduled for " + Models.ShellModel.ShortDay(when, _host.Today) : "Removed date");

    public Task<bool> PriorityAsync(IEnumerable<JsonObject> tasks, int priority)
        => PatchAsync(tasks, new JsonObject { ["priority"] = priority }, "Priority " + priority);

    public Task<bool> MoveAsync(IEnumerable<JsonObject> tasks, string? projectId, string? sectionId = null)
    {
        var all = Tasks;
        var tree = new TaskTree(all);
        var edits = new List<RowEdit>();
        foreach (var task in tasks)
            edits.AddRange(TaskTree.Edits(tree.MoveToProject(task.Id(), projectId, sectionId), all));
        return RunAsync(edits, "Moved", InverseOf(edits));
    }

    public Task<bool> DeleteAsync(IEnumerable<JsonObject> tasks)
    {
        var tree = new TaskTree(Tasks);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var doomed = new List<JsonObject>();
        foreach (var task in tasks)
            foreach (var row in tree.Descendants(task.Id()).AsEnumerable().Reverse().Append(task))
                if (seen.Add(row.Id())) doomed.Add(row);
        var edits = doomed.Select(t => RowEdit.Delete(t)).ToList();
        return RunAsync(edits, doomed.Count == 1 ? "Deleted task" : $"Deleted {doomed.Count} tasks", InverseOf(edits));
    }

    /// <summary>
    /// Deleting several shared tasks asks first ("Delete shared tasks?", one request for the whole selection). True when the review opened (the caller then does nothing else);
    /// false for personal or mixed selections, which delete as usual.
    /// </summary>
    public bool ReviewSharedDelete(IEnumerable<JsonObject> tasks)
    {
        if (_host.Mode != AccountMode.Cloud || _host.DeletionSelection(tasks) is not { } selection) return false;
        var ids = selection.Members.Select(m => m.Source.Id()).ToList();
        Control? view = null;
        var context = new Views.Teams.TeamTaskDeletionContext
        {
            Selection = selection,
            Current = () => ids.Select(i => _host.Find("tasks", i)).Where(r => r is not null).ToDictionary(r => r!.Id(), r => r!),
            Permits = _host.PermitsDeletion,
            Deleted = async batch =>
            {
                if (!await _host.ApplyConfirmedBatchAsync(batch)) return;
                _undo.Push(("Deleted " + ids.Count + " shared tasks", [], [TeamQueue.Header(batch)]));
                Performed?.Invoke("Deleted " + ids.Count + " shared tasks");
            },
        };
        view = Views.Teams.TeamTaskDeletionReviewView.Build(context, () => { if (view is not null) Shell.CloseDialog(view); });
        _ = Shell.ShowDialogAsync(view, "Delete shared tasks", 520, 520);
        return true;
    }

    public async Task<JsonObject?> DuplicateAsync(JsonObject task)
    {
        var copy = task.Clone();
        copy["id"] = Rec.NewId();
        foreach (var key in new[] { "completed", "completed_at", "completion_version", "task_generation", "created_at", "updated_at", "revision" }) copy.Remove(key);
        MutationCapture.FillTaskDefaults(copy);
        var edit = RowEdit.Insert(copy);
        return await RunAsync([edit], "Duplicated task", InverseOf([edit])) ? copy : null;
    }

    /// <summary>Adds or removes tasks from the Someday list.</summary>
    public Task<bool> SomedayAsync(IEnumerable<JsonObject> tasks, bool park)
    {
        var orders = _host.Rows("view_orders");
        var ids = ViewOrderKeys.ReadIds(orders.FirstOrDefault(r => r.Id() == ViewOrderKeys.Someday || r.Str("view_key") == ViewOrderKeys.Someday));
        var chosen = tasks.Select(t => t.Id()).ToList();
        var next = park ? ids.Concat(chosen.Where(id => !ids.Contains(id, StringComparer.OrdinalIgnoreCase))).ToList()
            : ids.Where(id => !chosen.Contains(id, StringComparer.OrdinalIgnoreCase)).ToList();
        var edits = new List<RowEdit> { ViewOrderKeys.Upsert(ViewOrderKeys.Someday, next, orders, _host.UserId) };
        if (park) edits.AddRange(tasks.Where(t => t.Str("due_date") is not null).Select(t => RowEdit.Patch(t, new JsonObject { ["due_date"] = null, ["due_time"] = null })));
        return RunAsync(edits, park ? "Moved to Someday" : "Brought back from Someday");
    }

    // ---- Other tables ----

    /// <summary>Insert or update a project, section, label, saved view… (anything but tasks).</summary>
    public Task<bool> SaveRowAsync(string table, JsonObject row, string? label = null)
    {
        var existing = _host.Find(table, row.Id());
        var mutation = MutationCapture.ForSave(table, row, existing);
        return mutation is null ? Task.FromResult(true) : SendAndTell([mutation], label);
    }

    public Task<bool> DeleteRowAsync(string table, JsonObject row, string? label = null) => SendAndTell([MutationCapture.ForDelete(table, row)], label);

    async Task<bool> SendAndTell(IEnumerable<Mutation> mutations, string? label)
    {
        var ok = await SendAsync(mutations);
        if (ok && label is not null) Performed?.Invoke(label);
        else if (!ok) Failed?.Invoke(_host.CommitRefusal ?? "That change could not be saved.");
        return ok;
    }
}

static class JsonObjectExtensions
{
    public static JsonObject Only(this JsonObject source, IEnumerable<string> keys)
    {
        var result = new JsonObject();
        foreach (var key in keys) result[key] = source[key]?.DeepClone();
        return result;
    }
}
