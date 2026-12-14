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
    readonly EditHistory<HistoryStep> _history = new();
    bool _replaying;
    /// <summary>The step that completed a lingering task: re-clicking the task undoes it only while it is still the newest.</summary>
    readonly Dictionary<string, HistoryStep> _lingerSteps = new(StringComparer.OrdinalIgnoreCase);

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

    public bool CanUndo => _history.CanUndo && !_replaying;
    public string? UndoLabel => _history.UndoLabel;
    public bool CanRedo => _history.CanRedo && !_replaying;
    public string? RedoLabel => _history.RedoLabel;

    /// <summary>Forgets undo and redo (the account or workspace changed).</summary>
    public void ClearHistory() { _history.Clear(); _lingerSteps.Clear(); }

    IReadOnlyList<JsonObject> Tasks => _host.Rows("tasks");

    // ---- Core ----

    /// <summary>Queues planned edits. <paramref name="inverse"/> makes the action undoable.</summary>
    public async Task<bool> RunAsync(IEnumerable<RowEdit> edits, string? label = null, IEnumerable<RowEdit>? inverse = null)
        => (await RunRecordedAsync(edits, label, inverse)).Saved;

    /// <summary><see cref="RunAsync"/> that also returns the history step it recorded (null when it recorded none), so a caller never reads a step another run recorded in the meantime.</summary>
    async Task<(bool Saved, HistoryStep? Step)> RunRecordedAsync(IEnumerable<RowEdit> edits, string? label, IEnumerable<RowEdit>? inverse)
    {
        var planned = edits.ToList();
        ApplyReminderDefaults(planned, inverse);
        edits = planned;
        HistoryStep? recorded = null;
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
            if (mutations.Count == 0) return (true, null);
            if (!await _host.CommitAsync(mutations)) { Failed?.Invoke(_host.CommitRefusal ?? "That change could not be saved."); return (false, null); }
            team = _host.LastTeamActions;
            Sent?.Invoke(mutations);
        }
        catch (Exception e) { Failed?.Invoke(e.Message); return (false, null); }
        if (_replaying) return (true, null);
        if (label is not null && team.Count > 0) _history.Record(label, recorded = new HistoryStep([], [], team));
        else if (label is not null && inverse is not null) _history.Record(label, recorded = new HistoryStep(inverse.ToList(), planned));
        else _history.ClearRedo();   // an edit that cannot be undone still makes older redo entries stale
        if (label is not null) Performed?.Invoke(label);
        return (true, recorded);
    }

    static readonly string[] TimingKeys = ["due_date", "due_time", "scheduled_at", "time_zone"];

    /// <summary>
    /// Settings ▸ Reminders ▸ Automatic reminder (the Mac's applyingReminderDefault, Store.swift): a task that gains a valid date and time
    /// gets the default "N minutes before" reminder, unless it already has reminders of its own or the choice was recorded before. Every task
    /// write funnels through here, so the composer, the When picker, the row date popover, drags on the calendar and batch edits all share it.
    /// The inverse of an undoable edit puts the previous reminders back with the previous time.
    /// </summary>
    void ApplyReminderDefaults(List<RowEdit> edits, IEnumerable<RowEdit>? inverse)
    {
        if (!edits.Any(e => e.Table == "tasks" && e.Method != Mutation.Delete)) return;
        var document = ReminderSnooze.RowFor(_host.Rows(ReminderSnooze.Table), _host.UserId)?.Obj("settings");
        // An unsupported preference is not permission to invent a default.
        if (document is not null && !(ReminderSnooze.ValidDocument(document) && ReminderSnooze.Version(document) == 1)) return;
        var minutes = ReminderAutomatic.Minutes(document) ?? 0;
        var inverses = inverse?.ToList();
        foreach (var edit in edits)
        {
            if (edit.Table != "tasks" || !edit.ApplyReminderDefaults) continue;
            JsonObject proposed;
            JsonObject? before = null;
            if (edit.Method == Mutation.Patch)
            {
                if (edit.Before is not { } old || edit.Fields.ContainsKey("reminder_specs") || !TimingKeys.Any(edit.Fields.ContainsKey)) continue;
                before = old;
                proposed = old.Clone();
                foreach (var (key, value) in edit.Fields) proposed[key] = value?.DeepClone();
            }
            else if (edit.Method == Mutation.Post && edit.InsertOnly && edit.Fields.Count > 0)
            {
                // A repeating task's next occurrence inherits its reminders; it is never a time the user just gave.
                if (edit.Fields.Obj("source_metadata")?.Obj("taskfold_recurrence_v1") is not null) continue;
                proposed = edit.Fields.Clone();
            }
            else continue;
            var resolved = ReminderAutomatic.Applying(proposed, before, minutes, _host.Zone);
            var specs = resolved["reminder_specs"];
            if (JsonNode.DeepEquals(specs, proposed["reminder_specs"])) continue;
            edit.Fields["reminder_specs"] = specs?.DeepClone();
            if (edit.After is not null) edit.After["reminder_specs"] = specs?.DeepClone();
            if (edit.Method == Mutation.Patch && edit.Baseline is not null) edit.Baseline["reminder_specs"] = before!["reminder_specs"]?.DeepClone();
            if (inverses is not null && before is not null)
                foreach (var back in inverses.Where(b => b.Table == "tasks" && b.Method == Mutation.Patch && string.Equals(b.RecordId, edit.RecordId, StringComparison.OrdinalIgnoreCase)))
                {
                    back.Fields["reminder_specs"] = before["reminder_specs"]?.DeepClone();
                    if (back.After is not null) back.After["reminder_specs"] = before["reminder_specs"]?.DeepClone();
                }
        }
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

    /// <summary>Tells the user why a change was refused (the same strip as any failed write).</summary>
    public void Fail(string reason) => Failed?.Invoke(reason);

    public Task UndoAsync() => StepAsync(true);

    /// <summary>Re-applies the action Undo took back (the Mac's Redo). Any new edit since then has already cleared it.</summary>
    public Task RedoAsync() => StepAsync(false);

    async Task StepAsync(bool undo)
    {
        if (_replaying) return;
        if (!(undo ? _history.TryBeginUndo(out var label, out var step) : _history.TryBeginRedo(out label, out step))) return;
        // Undo and redo put the rows this step touched back to their true state at once; other pending rows keep lingering.
        if (step.IsTeam) CompletionLinger.Clear();
        else CompletionLinger.Clear(step.Undo.Concat(step.Redo).Where(e => e.Table == "tasks").Select(e => e.RecordId));
        _replaying = true;
        var verb = undo ? "Undid: " : "Redid: ";
        try
        {
            if (step.IsTeam)
            {
                // Reversing a shared action's headers again reverses the reversal, so the same call serves Undo and Redo.
                if (await _host.UndoTeamActionsAsync(step.Team!))
                {
                    var next = new HistoryStep([], [], _host.LastTeamActions);
                    if (undo) _history.CompleteUndo(label, next); else _history.CompleteRedo(label, next);
                    Performed?.Invoke(verb + label);
                }
                else Failed?.Invoke(undo ? "That shared change can no longer be undone." : "That shared change can no longer be redone.");
                return;
            }
            // Edits were planned against the rows as they were; rebuild them against the rows as they are now.
            var edits = HistoryStep.Rebuild(undo ? step.Undo : step.Redo, _host.Find);
            // A replay puts back what was recorded; it never invents the automatic default reminder.
            foreach (var replay in edits) replay.ApplyReminderDefaults = false;
            if (await RunAsync(edits))
            {
                if (undo) _history.CompleteUndo(label, step); else _history.CompleteRedo(label, step);
                Performed?.Invoke(verb + label);
            }
            else if (undo) _history.RestoreUndo(label, step); else _history.RestoreRedo(label, step);
        }
        finally { _replaying = false; }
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
                var back = RowEdit.Insert(gone.Clone()); back.Table = edit.Table; back.ApplyReminderDefaults = false; inverse.Add(back);
            }
        }
        return inverse;
    }

    // ---- Tasks ----

    public async Task ToggleAsync(JsonObject task)
    {
        var id = task.Id();
        // Checking a row that is still lingering takes the completion back instead of completing it again (the Mac's cancelLingerByUndo).
        if (CompletionLinger.IsLingering(id))
        {
            CompletionLinger.Cancel(id);
            // Only this task's own completion step is undone, and only while it is still the newest one; otherwise reopen it with its own step.
            if (!_replaying && _lingerSteps.Remove(id, out var mine) && _history.TryPeekUndo(out var top) && ReferenceEquals(top, mine)) { await UndoAsync(); return; }
            task = _host.Find("tasks", id) ?? task;
        }
        _lingerSteps.Remove(id);
        var plan = TaskTree.PlanCompletion(task, Tasks, DateTimeOffset.Now, _host.Zone, _host.UserId);
        if (plan is null) return;
        var completing = !task.Bool("completed");
        var title = new[] { task.StrOr("title") };
        var label = completing ? ConfirmationText.Completed(title) : ConfirmationText.Reopened(title);
        // The row keeps its place, checked, until the linger ends; it must be marked before the commit rebuilds the list.
        var lingers = completing && !task.Bool("is_recurring");
        if (lingers) CompletionLinger.Begin(id);
        var (saved, recorded) = await RunRecordedAsync(plan.Edits, label, plan.Inverse);
        if (lingers && (!saved || _host.Find("tasks", id)?.Bool("completed") != true)) CompletionLinger.Cancel(id);
        else if (lingers && recorded is { } step) _lingerSteps[id] = step;
        if (saved && completing) Completed?.Invoke();
    }

    /// <summary>
    /// Complete or Space on a selection: the target is decided once (reopen only when every task is already done, else complete), only the tasks
    /// that differ change, and it is ONE undo step. A single task toggles as usual (with its linger and re-click undo).
    /// </summary>
    public async Task<bool> CompleteSelectionAsync(IEnumerable<JsonObject> selection)
    {
        var tasks = selection.Select(t => _host.Find("tasks", t.Id()) ?? t).ToList();
        if (tasks.Count == 0) return true;
        if (tasks.Count == 1) { await ToggleAsync(tasks[0]); return true; }
        var reopen = tasks.All(t => t.Bool("completed"));
        var all = Tasks;
        var edits = new List<RowEdit>();
        var inverses = new List<List<RowEdit>>();
        var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var titles = new List<string>();
        var lingering = new List<string>();
        // Completing a parent completes its open subtasks in the same plan, so a subtask selected together with an open ancestor is left to that
        // ancestor (planning it too, from the same snapshot, would complete it twice, and a repeating one would also spawn its own next occurrence).
        var tree = new TaskTree(all);
        var pending = new HashSet<string>(tasks.Where(t => !t.Bool("completed")).Select(t => t.Id()), StringComparer.OrdinalIgnoreCase);
        foreach (var task in tasks)
        {
            if (task.Bool("completed") != reopen || covered.Contains(task.Id())) continue;   // already as wanted, or changed by an earlier task's cascade
            if (!reopen && tree.Ancestors(task.Id()).Any(a => pending.Contains(a.Id()) && Row.MayComplete(a))) continue;   // the selected ancestor's cascade covers it
            var plan = TaskTree.PlanCompletion(task, all, DateTimeOffset.Now, _host.Zone, _host.UserId);
            if (plan is null) continue;
            edits.AddRange(plan.Edits);
            inverses.Add(plan.Inverse);
            foreach (var c in plan.Cascaded) covered.Add(c);
            titles.Add(task.StrOr("title"));
            if (!reopen && !task.Bool("is_recurring")) lingering.Add(task.Id());
        }
        if (edits.Count == 0) return true;
        inverses.Reverse();
        var inverse = inverses.SelectMany(i => i).ToList();
        foreach (var id in tasks.Select(t => t.Id())) CompletionLinger.Cancel(id);
        foreach (var id in lingering) CompletionLinger.Begin(id);
        var label = reopen ? ConfirmationText.Reopened(titles) : ConfirmationText.Completed(titles);
        var saved = await RunAsync(edits, label, inverse);
        foreach (var id in lingering) if (!saved || _host.Find("tasks", id)?.Bool("completed") != true) CompletionLinger.Cancel(id);
        if (saved && !reopen) Completed?.Invoke();
        return saved;
    }

    /// <summary>The date words saved in Settings (Next week means, Weekend starts); null when the stored row is unsupported.</summary>
    public static DatePhrasePreferences? DateWords(AppHost host) => PreferenceEdits.ReadDateWords(host.Find("view_preferences", DatePhrasePreferences.RecordId));

    /// <summary>What "this weekend" / "next week" means today by the saved date words; null when they are unsupported.</summary>
    public DateOnly? DateWordDay(string phrase) => PreferenceEdits.DateWordDay(_host.Find("view_preferences", DatePhrasePreferences.RecordId), phrase, _host.Today);

    /// <summary>Lookup data for quick entry (#project, @label, +person).</summary>
    public QuickEntryContext EntryContext(string? currentProject = null) => new()
    {
        DatePreferences = DateWords(_host),
        Projects = _host.Rows("projects").ToList(), Sections = _host.Rows("sections").ToList(), Labels = _host.Rows("labels").ToList(),
        CurrentProject = currentProject ?? "", CurrentUser = _host.UserId, Members = MemberDirectory.ForEntry(_host),
    };

    /// <param name="task">The task being captured (its day and the like): a time typed alone keeps that task's day, as on the Mac.</param>
    public QuickEntry Parse(string text, string? currentProject = null, ISet<string>? disabled = null, JsonObject? task = null)
        => new(text, DateTimeOffset.Now, _host.Zone, disabled, EntryContext(currentProject), task);

    /// <summary>Test seam: awaited (and may throw) at the start of every <see cref="AddAsync"/>, to reproduce a slow or failing add.</summary>
    internal static Func<string, Task>? AddHook { get; set; }

    /// <summary>Creates a task from quick-entry text. <paramref name="defaults"/> are fields the surface implies (project, day, parent).</summary>
    public async Task<JsonObject?> AddAsync(string text, JsonObject? defaults = null, ISet<string>? disabled = null, bool someday = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        JsonObject row;
        QuickEntry entry;
        try
        {
            if (AddHook is { } hook) await hook(text);
            row = MutationCapture.NewTask(_host.UserId);
            if (defaults is not null) foreach (var (key, value) in defaults) row[key] = value?.DeepClone();
            row["title"] = text.Trim();
            entry = Parse(text, row.Str("project_id"), disabled, row);
            row = entry.Applying(row);
            if (row.StrOr("title").Trim().Length == 0) row["title"] = text.Trim();
            row = TaskPlanning.Fields(row, null, _host.Zone) is { } planned ? Merge(row, planned) : row;
            // Born in Someday: no date of any kind (a date typed or picked is dropped, as on the Mac) and listed in Someday in the same step.
            if (someday) foreach (var (key, value) in Planning.ClearedSchedule()) row[key] = value;
            if (row.Str("parent_id") is { Length: > 0 } parent && !row.ContainsKey("child_order"))
                row["child_order"] = new TaskTree(Tasks).NextOrder(parent);
        }
        catch (Exception e)
        {
            // A line that cannot be read is a failed add (the caller keeps its text), never a crash.
            try { Platform.CrashHandler.Record(e, "AddTask", fatal: false); } catch (Exception) { /* logging is best effort */ }
            Failed?.Invoke("That task could not be added. Your text was kept.");
            return null;
        }
        var edit = RowEdit.Insert(row);
        var edits = new List<RowEdit> { edit };
        if (someday) edits.AddRange(Planning.FilingNewTask(row, PlanningSlot.Someday, Tasks, _host.Rows("view_orders").ToList(), _host.UserId, Wire.Day(_host.Today), _host.Zone));
        if (!await RunAsync(edits, someday ? "Added to Someday" : ConfirmationText.Added(row.StrOr("title")), InverseOf(edits))) return null;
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
        => ScheduleCore(tasks.ToList(), day);

    Task<bool> ScheduleCore(List<JsonObject> tasks, DateOnly? day)
        => PatchAsync(tasks, new JsonObject { ["due_date"] = day is { } d ? Wire.Day(d) : null, ["due_time"] = day is null ? null : null }.Only(day is null ? ["due_date", "due_time"] : ["due_date"]),
            day is { } when ? ConfirmationText.MovedTo(tasks.Count, Models.ShellModel.ShortDay(when, _host.Today)) : ConfirmationText.RemovedDates(tasks.Count));

    public Task<bool> PriorityAsync(IEnumerable<JsonObject> tasks, int priority)
        => PatchAsync(tasks, new JsonObject { ["priority"] = priority }, PriorityLabel.Long(priority));

    public Task<bool> MoveAsync(IEnumerable<JsonObject> tasks, string? projectId, string? sectionId = null)
    {
        var all = Tasks;
        var tree = new TaskTree(all);
        var edits = new List<RowEdit>();
        var moved = tasks.ToList();
        foreach (var task in moved)
            edits.AddRange(TaskTree.Edits(tree.MoveToProject(task.Id(), projectId, sectionId), all));
        var destination = string.IsNullOrEmpty(projectId) ? "Inbox" : _host.Find("projects", projectId)?.StrOr("name") is { Length: > 0 } name ? name : "project";
        return RunAsync(edits, ConfirmationText.MovedTo(moved.Count, destination), InverseOf(edits));
    }

    public Task<bool> DeleteAsync(IEnumerable<JsonObject> tasks)
    {
        var tree = new TaskTree(Tasks);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var doomed = new List<JsonObject>();
        var named = new List<string>();
        foreach (var task in tasks)
            foreach (var row in tree.Descendants(task.Id()).AsEnumerable().Reverse().Append(task))
                if (seen.Add(row.Id())) { doomed.Add(row); if (ReferenceEquals(row, task)) named.Add(row.StrOr("title")); }
        var edits = doomed.Select(t => RowEdit.Delete(t)).ToList();
        return RunAsync(edits, ConfirmationText.Deleted(named), InverseOf(edits));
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
                _history.Record("Deleted " + ids.Count + " shared tasks", new HistoryStep([], [], [TeamQueue.Header(batch)]));
                Performed?.Invoke("Deleted " + ids.Count + " shared tasks");
            },
        };
        view = Views.Teams.TeamTaskDeletionReviewView.Build(context, () => { if (view is not null) Shell.CloseDialog(view); });
        _ = Shell.ShowDialogAsync(view, "Delete shared tasks", 520, 520);
        return true;
    }

    /// <summary>Deletes after the shared review when the selection is shared and has several tasks, else the usual delete (the inspector and the list share this path).</summary>
    public Task<bool> DeleteOrReviewAsync(IEnumerable<JsonObject> tasks)
    {
        var list = tasks.ToList();
        return ReviewSharedDelete(list) ? Task.FromResult(true) : DeleteAsync(list);
    }

    // ---- Reviewed shared selections (the Mac's saveTeamTaskPlanningSelection / captureTeamTaskCompletionSelection) ----

    /// <summary>True when any of these tasks is shared, so the reviewed selection commands apply instead of the personal ones.</summary>
    public bool HasShared(IEnumerable<JsonObject> tasks) => _host.Mode == AccountMode.Cloud && _host.HasSharedTasks(tasks);

    Views.Teams.TeamTaskReviewContext ReviewContext(IReadOnlyList<TeamBatchMember> members, Func<Task<bool>> save, string label, string? assignee = null)
        => new()
        {
            Refusal = () => _host.SelectionRefusal(members),
            Save = () =>
            {
                var done = Task.Run(save).GetAwaiter().GetResult();
                if (done && _host.LastTeamActions is { Count: > 0 } team) { _history.Record(label, new HistoryStep([], [], team)); Performed?.Invoke(label); }
                return done;
            },
            SaveFailure = () => _host.CommitRefusal,
            ProjectName = id => _host.Find("projects", id)?.Str("name"),
            AssignmentName = assignee,
        };

    /// <summary>Opens "Review changes" for the same column changes on a shared selection (deadlines, estimates, assignment). False when the tasks are not shared.</summary>
    public bool ReviewSharedPlanning(IReadOnlyList<JsonObject> tasks, IReadOnlyDictionary<string, JsonObject>? changes, JsonObject? same, string title, string label, string? assignee = null, Action? done = null)
    {
        if (!HasShared(tasks)) return false;
        if (_host.CaptureSharedSelection(tasks, out var why) is not { } members) { Failed?.Invoke(why ?? "That selection cannot be changed."); return true; }
        var selection = changes is not null ? _host.PlanningSelection(members, changes) : _host.PlanningSelection(members, same ?? new JsonObject());
        if (selection is null) { Failed?.Invoke(TeamTaskBatch.InvalidMessage); return true; }
        Control? view = null;
        var context = ReviewContext(members, () => _host.SavePlanningSelectionAsync(selection), label, assignee);
        view = Views.Teams.TeamTaskPlanningReviewView.Build(selection, title, context, () => { if (view is not null) Shell.CloseDialog(view); done?.Invoke(); });
        _ = Shell.ShowDialogAsync(view, title, 620, 640);
        return true;
    }

    /// <summary>Like <see cref="PatchAsync(IEnumerable{JsonObject}, JsonObject, string)"/> for a shared selection: the planned changes of every task go to the review sheet and save as one batch.</summary>
    public bool ReviewSharedPatch(IReadOnlyList<JsonObject> tasks, JsonObject fields, string title, string label, Action? done = null)
    {
        if (!HasShared(tasks)) return false;
        var changes = new Dictionary<string, JsonObject>();
        foreach (var task in tasks)
            changes[task.Id()] = fields.ContainsKey("due_date") || fields.ContainsKey("due_time") || fields.ContainsKey("duration_minutes")
                ? Merge(fields, TaskPlanning.Fields(fields.Clone(), task, _host.Zone)) : fields.Clone();
        return ReviewSharedPlanning(tasks, changes, null, title, label, null, done);
    }

    /// <summary>"Assign shared tasks…": picks a person who can edit every selected project, then reviews the assignment as one batch. False when nothing is shared.</summary>
    public bool AssignShared(IReadOnlyList<JsonObject> tasks)
    {
        if (!HasShared(tasks)) return false;
        if (_host.CaptureSharedSelection(tasks, out var why) is not { } members) { Failed?.Invoke(why ?? "That selection cannot be changed."); return true; }
        var contexts = _host.RecipientContexts(members);
        if (contexts.Count == 0) { Failed?.Invoke(TeamQueue.UnavailableMessage); return true; }
        var first = contexts[0];
        Control? picker = null;
        var service = new IntersectingRecipientsService(Views.Teams.TeamTaskAssigneeServices.Current, contexts);
        string? Choose(TeamTaskRecipientCatalog.Person? person)
        {
            if (_host.SelectionRefusal(members) is { } refusal) return refusal;
            var open = ReviewSharedPlanning(tasks, null, new JsonObject { ["assigned_to"] = person?.Id }, "Review assignment", person is null ? "Unassigned shared tasks" : "Assigned shared tasks", person?.Title ?? "Nobody");
            if (picker is not null) Shell.CloseDialog(picker);
            return open ? null : TeamTaskBatch.InvalidMessage;
        }
        picker = Views.Teams.TeamTaskAssigneePicker.Create(first, "", () => _host.SelectionRefusal(members) is null, Choose, () => { if (picker is not null) Shell.CloseDialog(picker); },
            members.Count == 1 ? null : $"The assignment for all {members.Count} tasks is reviewed together before it saves.", service);
        _ = Shell.ShowDialogAsync(picker, "Assign shared tasks", 480, 600);
        return true;
    }

    /// <summary>Opens the completion review for a shared selection (with its open shared subtasks). False when the tasks are not shared.</summary>
    public bool ReviewSharedCompletion(IReadOnlyList<JsonObject> tasks)
    {
        if (!HasShared(tasks)) return false;
        if (_host.CompletionSelection(tasks, out var why) is not { } selection) { Failed?.Invoke(why ?? "That selection cannot be completed."); return true; }
        var label = selection.CompletingCount == 1 ? "Completed shared task" : $"Completed {selection.CompletingCount} shared tasks";
        Control? view = null;
        view = Views.Teams.TeamTaskCompletionReviewView.Build(selection, ReviewContext(selection.Members, () => _host.SaveCompletionSelectionAsync(selection), label), () => { if (view is not null) Shell.CloseDialog(view); });
        _ = Shell.ShowDialogAsync(view, "Review completion", 620, 640);
        return true;
    }

    public async Task<JsonObject?> DuplicateAsync(JsonObject task) => (await DuplicateAsync([task])).FirstOrDefault();

    /// <summary>Duplicates every task as one undoable step; returns the copies (empty when nothing was saved).</summary>
    public async Task<IReadOnlyList<JsonObject>> DuplicateAsync(IEnumerable<JsonObject> tasks)
    {
        var copies = new List<JsonObject>();
        foreach (var task in tasks)
        {
            var copy = task.Clone();
            copy["id"] = Rec.NewId();
            foreach (var key in new[] { "completed", "completed_at", "completion_version", "task_generation", "created_at", "updated_at", "revision" }) copy.Remove(key);
            MutationCapture.FillTaskDefaults(copy);
            copies.Add(copy);
        }
        if (copies.Count == 0) return copies;
        var edits = copies.Select(c => { var insert = RowEdit.Insert(c); insert.ApplyReminderDefaults = false; return insert; }).ToList();
        return await RunAsync(edits, ConfirmationText.Duplicated(copies.Select(c => c.StrOr("title")).ToList()), InverseOf(edits)) ? copies : [];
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
