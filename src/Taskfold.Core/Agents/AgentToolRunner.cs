using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>What a tool call came to: text for the agent, or a refusal with a reason.</summary>
public readonly record struct AgentToolOutcome(bool Ok, string Text, string Reason = "")
{
    /// <summary>A success with its JSON text.</summary>
    public static AgentToolOutcome Success(string text) => new(true, text);
    /// <summary>A refusal.</summary>
    public static AgentToolOutcome Refused(string reason, string message) => new(false, message, reason);
}

/// <summary>
/// The tools an AI agent can call: list_tasks, get_task, list_projects, add_tasks, get_day, propose_schedule, update_task, complete_task and
/// reopen_task. Port of the Mac's Agents/AgentTools.swift.
///
/// Every call goes through the same steps: <see cref="AgentAccess.Check(AgentConnection, AgentTool, AgentSettings)"/> (switch, pause, scope,
/// project limit), redaction of what comes back, the rate limiter and the bulk gate for writes, then the normal mutation path
/// (<see cref="IAgentWorkspace.RunAsync"/>) so undo, sync and reminders behave as they do for a person's edit. Each call leaves an
/// activity-log entry.
/// </summary>
public sealed class AgentToolRunner(AgentRuntime runtime, AgentConnection connection)
{
    IAgentWorkspace Workspace => runtime.Workspace!;
    AgentSettings Settings => runtime.Settings;

    /// <summary>Runs one tool call.</summary>
    public async Task<AgentToolOutcome> RunAsync(AgentTool tool, JsonObject arguments)
    {
        if (runtime.Workspace is not { Ready: true }) return Fail(AgentWire.Reason.Failed, "Taskfold isn’t ready yet. Try again in a moment.");
        return tool switch
        {
            AgentTool.ListTasks => ListTasks(arguments),
            AgentTool.GetTask => GetTask(arguments),
            AgentTool.ListProjects => ListProjects(),
            AgentTool.AddTasks => await AddTasks(arguments),
            AgentTool.GetDay => GetDay(arguments),
            AgentTool.ProposeSchedule => ProposeSchedule(),
            AgentTool.UpdateTask => await UpdateTask(arguments),
            AgentTool.CompleteTask => await SetCompletion(arguments, true),
            _ => await SetCompletion(arguments, false),
        };
    }

    // ---- Outcomes ----

    static AgentToolOutcome Fail(string reason, string message) => AgentToolOutcome.Refused(reason, message);
    static AgentToolOutcome Invalid(string message) => Fail(AgentWire.Reason.Invalid, message);
    static AgentToolOutcome Ok(JsonObject value) => AgentToolOutcome.Success(McpJson.Line(value));

    static AgentToolOutcome Denied(AgentDenial denial) => denial.Kind switch
    {
        AgentDenialKind.MainSwitchOff => Fail(AgentWire.Reason.SwitchOff, denial.Message),
        AgentDenialKind.Paused => Fail(AgentWire.Reason.Paused, denial.Message),
        _ => Fail(AgentWire.Reason.Denied, denial.Message),
    };

    // ---- Reading the workspace as an agent may ----

    /// <summary>"Inbox", a project id, or a project name (exactly one, ignoring case and accents). Found is false when nothing matches.</summary>
    (string? Id, bool Found) ResolveProject(string text)
    {
        var wanted = text.Trim();
        if (wanted.Length == 0 || wanted.Equals("inbox", StringComparison.OrdinalIgnoreCase)) return (null, true);
        var projects = Projects();
        if (projects.FirstOrDefault(p => p.Id() == wanted) is { } byId) return (byId.Id(), true);
        var named = projects.Where(p => Equivalent(p.StrOr("name"), wanted)).ToList();
        return named.Count == 1 ? (named[0].Id(), true) : (null, false);
    }

    static bool Equivalent(string a, string b) => string.Compare(a, b, CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) == 0;

    List<JsonObject> Projects() => OrganizationOrder.Sorted(Workspace.Rows("projects").Where(p => !p.Bool("is_archived"))).ToList();

    List<(JsonObject Record, AgentTaskSnapshot View)> Visible(IEnumerable<JsonObject> records)
    {
        var result = new List<(JsonObject, AgentTaskSnapshot)>();
        foreach (var record in records.Where(Row.MayComplete))
            if (AgentAccess.Redact(Workspace.Snapshot(record), connection) is { } view) result.Add((record, view));
        return result;
    }

    string Iso(DateTimeOffset date) => TimeZoneInfo.ConvertTime(date, Workspace.Zone).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    JsonObject TaskJson(JsonObject record, AgentTaskSnapshot view)
    {
        var value = new JsonObject
        {
            ["id"] = record.Id(), ["title"] = view.Title, ["project"] = Workspace.ProjectName(view.ProjectId),
            ["priority"] = record.Int("priority", 4), ["completed"] = Row.Completed(record),
        };
        if (view.ProjectId is { } projectId) value["project_id"] = projectId;
        var due = record.StrOr("due_date");
        if (due.Length > 0) value["due_date"] = due;
        if (TaskPlanning.Start(record, Workspace.Zone) is { } start) value["start"] = Iso(start);
        if (Row.DurationMinutes(record) is { } minutes) value["estimate_minutes"] = minutes;
        var labels = record.Strings("labels").Where(l => l.Length > 0).ToList();
        if (labels.Count > 0) value["labels"] = Rec.ArrayOf(labels);
        if (!string.IsNullOrEmpty(view.Notes)) value["notes"] = view.Notes;
        return value;
    }

    void LogRead(int count, IEnumerable<string> places) => runtime.Append(AgentActivityEntry.Read(connection, runtime.Now(), count, places));

    ListSource Source() => new()
    {
        Tasks = Workspace.Rows("tasks").ToList(), Projects = Workspace.Rows("projects").ToList(), Sections = Workspace.Rows("sections").ToList(),
        Labels = Workspace.Rows("labels").ToList(), SavedViews = Workspace.Rows("saved_views").ToList(), ViewOrders = Workspace.Rows("view_orders").ToList(),
        UserId = Workspace.UserId,
    };

    // ---- list_tasks ----

    AgentToolOutcome ListTasks(JsonObject arguments)
    {
        var view = McpJson.Text(arguments["view"])?.ToLowerInvariant();
        var projectArgument = McpJson.Text(arguments["project"]);
        var query = McpJson.Text(arguments["query"])?.Trim() ?? "";
        var includeCompleted = McpJson.Flag(arguments["include_completed"]) ?? false;
        var limit = (int)Math.Min(Math.Max(McpJson.Integer(arguments["limit"]) ?? 50, 1), 200);

        var scope = TaskScope.Today; AgentTarget? target = null; var place = "Today";
        if (projectArgument is not null)
        {
            var resolved = ResolveProject(projectArgument);
            if (!resolved.Found) return Invalid($"No project matches “{Prefix(projectArgument, 60)}”. Use list_projects.");
            scope = resolved.Id is { } id ? TaskScope.Project(id) : TaskScope.Inbox;
            target = new AgentTarget(resolved.Id, Workspace.IsShared(resolved.Id));
            place = Workspace.ProjectName(resolved.Id);
        }
        else
        {
            switch (view ?? "today")
            {
                case "today": scope = TaskScope.Today; place = "Today"; break;
                case "inbox": scope = TaskScope.Inbox; place = "Inbox"; target = new AgentTarget(null); break;
                case "upcoming": scope = TaskScope.Upcoming; place = "Upcoming"; break;
                case "all": scope = TaskScope.All; place = "All tasks"; break;
                case "completed": scope = TaskScope.Completed; place = "Completed"; break;
                default: return Invalid("view must be one of today, inbox, upcoming, all, completed.");
            }
        }
        if (AgentAccess.Check(connection, AgentTool.ListTasks, target is null ? [] : [target], null, Settings).Denial is { } denial) return Denied(denial);

        var today = Workspace.Today();
        var rows = TaskLists.Matching(Source(), new ListQuery
        {
            Scope = scope, IncludeCompleted = includeCompleted || scope.Kind == TaskScopeKind.Completed, Today = Wire.Day(today), TimeZone = ZoneId(),
            Now = Workspace.Now, ShowBlocked = true,
        });
        var seen = Visible(rows);
        if (query.Length > 0)
            seen = seen.Where(s => Contains(s.View.Title, query) || (s.View.Notes is { } n && Contains(n, query))).ToList();
        var shown = seen.Take(limit).ToList();
        LogRead(shown.Count, [place]);
        var tasks = new JsonArray();
        foreach (var s in shown) tasks.Add(TaskJson(s.Record, s.View));
        return Ok(new JsonObject { ["view"] = place, ["count"] = shown.Count, ["total"] = seen.Count, ["truncated"] = seen.Count > shown.Count, ["tasks"] = tasks });
    }

    static bool Contains(string text, string part) => CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, part, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;
    static string Prefix(string text, int count) => text.Length <= count ? text : text[..count];

    string ZoneId() => Workspace.Zone.HasIanaId ? Workspace.Zone.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(Workspace.Zone.Id, out var iana) ? iana : "UTC";

    // ---- get_task ----

    AgentToolOutcome GetTask(JsonObject arguments)
    {
        if (McpJson.Text(arguments["id"]) is not { Length: > 0 } id) return Invalid("id is required.");
        var record = Workspace.Find("tasks", id);
        var target = record is null ? new AgentTarget() : Workspace.Snapshot(record).Target;
        if (AgentAccess.Check(connection, AgentTool.GetTask, record is null ? [] : [target], null, Settings).Denial is { } denial)
        {
            // A task outside the limit looks exactly like one that does not exist.
            if (denial.Kind is AgentDenialKind.ProjectOutsideLimit or AgentDenialKind.SharedProjectExcluded) return Invalid("No task with that id.");
            return Denied(denial);
        }
        if (record is null || !Row.MayComplete(record) || AgentAccess.Redact(Workspace.Snapshot(record), connection) is not { } view) return Invalid("No task with that id.");
        LogRead(1, [Workspace.ProjectName(view.ProjectId)]);
        return Ok(new JsonObject { ["task"] = TaskJson(record, view) });
    }

    // ---- list_projects ----

    AgentToolOutcome ListProjects()
    {
        if (AgentAccess.Check(connection, AgentTool.ListProjects, Settings).Denial is { } denial) return Denied(denial);
        var infos = new List<AgentProjectInfo> { new(AgentProjectLimit.InboxId, "Inbox") };
        infos.AddRange(Projects().Select(p => new AgentProjectInfo(p.Id(), p.StrOr("name"), Workspace.IsShared(p.Id()))));
        var allowed = AgentAccess.VisibleProjects(infos, connection);
        runtime.Append(AgentActivityEntry.ReadSummaryOnly(connection, runtime.Now(), $"Listed {allowed.Count} {(allowed.Count == 1 ? "project" : "projects")}"));
        var list = new JsonArray();
        foreach (var p in allowed) list.Add(new JsonObject { ["id"] = p.Id, ["name"] = p.Name, ["shared"] = p.IsShared });
        return Ok(new JsonObject { ["projects"] = list });
    }

    // ---- add_tasks ----

    async Task<AgentToolOutcome> AddTasks(JsonObject arguments)
    {
        if (arguments["tasks"] is not JsonArray raw) return Invalid("tasks must be a list of text lines.");
        if (!raw.All(x => McpJson.Text(x) is not null)) return Invalid("Every item in tasks must be text.");
        var lines = raw.Select(x => McpJson.Text(x)!.Trim()).Where(l => l.Length > 0).ToList();
        string? projectId = null;
        if (McpJson.Text(arguments["project"]) is { } project)
        {
            var resolved = ResolveProject(project);
            if (!resolved.Found) return Invalid($"No project matches “{Prefix(project, 60)}”. Use list_projects.");
            projectId = resolved.Id;
        }
        var target = new AgentTarget(projectId, Workspace.IsShared(projectId));
        if (AgentAccess.Check(connection, AgentTool.AddTasks, [target], lines.Count, Settings).Denial is { } denial) return Denied(denial);

        if (runtime.Limits.Consume(lines.Count, connection.Id, runtime.Now()) is { Allowed: false } limited)
        {
            var wait = double.IsFinite(limited.RetryAfter) ? $"Try again in {Math.Max(1, (int)limited.RetryAfter)} seconds." : "Add fewer tasks at a time.";
            return Fail(AgentWire.Reason.Limited, $"Too many changes in a minute (the limit is 60). {wait}");
        }
        if (AgentGuards.BulkGate(lines.Count, Settings.BulkThreshold) is { NeedsConfirmation: true } gate)
        {
            if (!await runtime.ConfirmBulkAsync(connection, $"add {gate.Count} tasks", gate.Count))
                return Fail(AgentWire.Reason.Declined, "The user declined this change in Taskfold. Nothing was added.");
            // The question can sit for a while: the switch or the connection may have changed meanwhile.
            if (AgentAccess.Check(runtime.Connection(connection.Id) ?? connection, AgentTool.AddTasks, [target], lines.Count, Settings).Denial is { } later) return Denied(later);
        }

        var added = new JsonArray(); var failed = new JsonArray();
        foreach (var line in lines)
        {
            // The project comes from the `project` argument, never from "#Project" typed in the text, so the limit above holds.
            var row = AgentTaskWriter.NewTask(Workspace, line, projectId);
            var edit = RowEdit.Insert(row);
            if (!await Workspace.RunAsync([edit], "Add Task (Agent)") || Workspace.Find("tasks", row.Id()) is not { } record)
            {
                failed.Add(new JsonObject { ["line"] = Prefix(line, 120), ["reason"] = Workspace.LastError ?? "Taskfold couldn’t add this line." });
                continue;
            }
            var view = Workspace.Snapshot(record);
            runtime.Append(AgentActivityEntry.Added(connection, runtime.Now(), view));
            added.Add(TaskJson(record, view));
        }
        return Ok(new JsonObject { ["added"] = added, ["failed"] = failed });
    }

    // ---- update_task ----

    const string SharedWriteMessage = "Changing tasks in shared projects isn’t available to agents yet.";

    /// <summary>A task id the connection may touch, or null (which reads as "no such task"): out of limit, shared or not a task.</summary>
    (JsonObject Record, AgentTaskSnapshot View)? Writable(string id)
    {
        if (Workspace.Find("tasks", id) is not { } record || !Row.MayComplete(record)) return null;
        var view = Workspace.Snapshot(record);
        if (view.IsShared && !connection.IncludeShared) return null;
        if (!connection.ProjectLimit.Allows(view.ProjectId)) return null;
        return (record, view);
    }

    async Task<AgentToolOutcome> UpdateTask(JsonObject arguments)
    {
        if (McpJson.Text(arguments["id"]) is not { Length: > 0 } id) return Invalid("id is required.");
        // Scope, switch and pause first, so a connection without Change learns that before anything about the task.
        if (AgentAccess.Check(connection, AgentTool.UpdateTask, Settings).Denial is { } denial) return Denied(denial);
        if (Writable(id) is not { } found) return Invalid("No task with that id.");
        var before = found.View;
        if (before.IsShared) return Fail(AgentWire.Reason.Denied, SharedWriteMessage);

        var fields = new JsonObject();
        if (arguments.ContainsKey("title"))
        {
            if (McpJson.Text(arguments["title"])?.Trim() is not { Length: > 0 } text) return Invalid("title must be text that isn’t empty.");
            fields["title"] = Prefix(text, 500);
        }
        if (arguments.ContainsKey("notes"))
        {
            if (McpJson.Text(arguments["notes"]) is not { } text) return Invalid("notes must be text.");
            if (!connection.IncludeNotes) return Fail(AgentWire.Reason.Denied, "This connection can’t change notes because Include notes is off. Change it in Taskfold Settings ▸ Agents.");
            fields["description"] = Prefix(text, 20_000);
        }
        if (arguments.ContainsKey("due_date"))
        {
            var value = arguments["due_date"];
            if (value is null || McpJson.Text(value) == "")
            {
                foreach (var key in new[] { "due_date", "due_time", "time_zone", "scheduled_at" }) fields[key] = null;
            }
            else if (McpJson.Text(value) is { } day && Civil.Parse(day) is not null && day.Length == 10)
            {
                var planned = TaskPlanner.DayFields(found.Record, day, Workspace.Zone);
                foreach (var (k, v) in planned) fields[k] = v?.DeepClone();
                if (!fields.ContainsKey("due_date") && found.Record.StrOr("due_date") != day) fields["due_date"] = day;
            }
            else return Invalid("due_date must be YYYY-MM-DD, or an empty string to remove the date.");
        }
        if (arguments.ContainsKey("priority"))
        {
            if (McpJson.Integer(arguments["priority"]) is not { } number || number is < 1 or > 4) return Invalid("priority must be a whole number from 1 (highest) to 4.");
            fields["priority"] = (int)number;
        }
        if (arguments.ContainsKey("project"))
        {
            if (McpJson.Text(arguments["project"]) is not { } text) return Invalid("project must be text.");
            var resolved = ResolveProject(text);
            if (!resolved.Found) return Invalid($"No project matches “{Prefix(text, 60)}”. Use list_projects.");
            var destination = new AgentTarget(resolved.Id, Workspace.IsShared(resolved.Id), id);
            if (destination.IsShared) return Fail(AgentWire.Reason.Denied, SharedWriteMessage);
            if (AgentAccess.Check(connection, AgentTool.UpdateTask, [destination], null, Settings).Denial is { } outside) return Denied(outside);
            fields["project_id"] = resolved.Id;
            fields["section_id"] = null;
        }
        if (fields.Count == 0) return Invalid("Give at least one of title, notes, due_date, priority or project to change.");

        if (runtime.Limits.Consume(1, connection.Id, runtime.Now()) is { Allowed: false } limited)
            return Fail(AgentWire.Reason.Limited, $"Too many changes in a minute (the limit is 60). Try again in {Math.Max(1, (int)(double.IsFinite(limited.RetryAfter) ? limited.RetryAfter : 60))} seconds.");
        var edit = AgentTaskWriter.Patch(Workspace, found.Record, fields);
        if (!await Workspace.RunAsync([edit], "Change Task (Agent)") || Workspace.Find("tasks", id) is not { } updated)
            return Fail(AgentWire.Reason.Failed, Workspace.LastError ?? "Taskfold couldn’t change this task.");
        var after = Workspace.Snapshot(updated);
        var changed = !before.FieldValues.SequenceEqual(after.FieldValues);
        if (changed) runtime.Append(AgentActivityEntry.Changed(connection, runtime.Now(), before, after));
        return Ok(new JsonObject { ["task"] = TaskJson(updated, AgentAccess.Redact(after, connection) ?? after), ["changed"] = changed });
    }

    // ---- complete_task and reopen_task ----

    async Task<AgentToolOutcome> SetCompletion(JsonObject arguments, bool complete)
    {
        var tool = complete ? AgentTool.CompleteTask : AgentTool.ReopenTask;
        var requested = new List<string>();
        if (McpJson.Text(arguments["id"]) is { Length: > 0 } single) requested.Add(single);
        if (arguments.ContainsKey("ids"))
        {
            if (arguments["ids"] is not JsonArray list || !list.All(x => McpJson.Text(x) is not null)) return Invalid("ids must be a list of task ids.");
            requested.AddRange(list.Select(x => McpJson.Text(x)!));
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ids = requested.Where(x => x.Length > 0 && seen.Add(x)).ToList();
        if (ids.Count == 0) return Invalid("Give a task id in id, or a list in ids.");
        if (ids.Count > AgentTools.MaxAddPerCall) return Invalid($"{(complete ? "Complete" : "Reopen")} at most {AgentTools.MaxAddPerCall} tasks per call.");
        if (AgentAccess.Check(connection, tool, Settings).Denial is { } denial) return Denied(denial);

        var failed = new JsonArray(); var unchanged = new List<string>(); var todo = new List<(JsonObject Record, AgentTaskSnapshot View)>();
        foreach (var id in ids)
        {
            if (Writable(id) is not { } found) { failed.Add(new JsonObject { ["id"] = id, ["reason"] = "No task with that id." }); continue; }
            if (found.View.IsShared) { failed.Add(new JsonObject { ["id"] = id, ["reason"] = SharedWriteMessage }); continue; }
            if (Row.Completed(found.Record) == complete) unchanged.Add(id); else todo.Add(found);
        }
        if (todo.Count > 0)
        {
            if (runtime.Limits.Consume(todo.Count, connection.Id, runtime.Now()) is { Allowed: false } limited)
                return Fail(AgentWire.Reason.Limited, $"Too many changes in a minute (the limit is 60). Try again in {Math.Max(1, (int)(double.IsFinite(limited.RetryAfter) ? limited.RetryAfter : 60))} seconds.");
            if (AgentGuards.BulkGate(todo.Count, Settings.BulkThreshold) is { NeedsConfirmation: true } gate)
            {
                if (!await runtime.ConfirmBulkAsync(connection, $"{(complete ? "complete" : "reopen")} {gate.Count} tasks", gate.Count))
                    return Fail(AgentWire.Reason.Declined, "The user declined this change in Taskfold. Nothing was changed.");
                if (AgentAccess.Check(runtime.Connection(connection.Id) ?? connection, tool, Settings).Denial is { } later) return Denied(later);
            }
        }
        // One commit, so a single Undo takes the whole request back.
        var edits = new List<RowEdit>();
        foreach (var old in todo)
        {
            if (Workspace.Find("tasks", old.Record.Id()) is not { } now || Row.Completed(now) == complete) continue;
            if (TaskTree.PlanCompletion(now, Workspace.Rows("tasks"), Workspace.Now, Workspace.Zone, Workspace.UserId) is { } plan) edits.AddRange(plan.Edits);
        }
        var saved = edits.Count == 0 || await Workspace.RunAsync(edits, complete ? "Complete Tasks (Agent)" : "Reopen Tasks (Agent)");
        if (!saved) return Fail(AgentWire.Reason.Failed, Workspace.LastError ?? "Taskfold couldn’t save this change.");

        var done = new JsonArray();
        foreach (var old in todo)
        {
            if (Workspace.Find("tasks", old.Record.Id()) is not { } after) continue;
            var view = Workspace.Snapshot(after);
            runtime.Append(complete ? AgentActivityEntry.Completed(connection, runtime.Now(), view) : AgentActivityEntry.Reopened(connection, runtime.Now(), view));
            done.Add(TaskJson(after, AgentAccess.Redact(view, connection) ?? view));
        }
        return Ok(new JsonObject { [complete ? "completed" : "reopened"] = done, ["already"] = Rec.ArrayOf(unchanged), ["failed"] = failed });
    }

    // ---- Days ----

    DateOnly? DayArgument(JsonObject arguments)
    {
        if (McpJson.Text(arguments["date"]) is not { Length: > 0 } text) return Workspace.Today();
        return text.Length == 10 ? Civil.Parse(text) : null;
    }

    WorkingHours? Hours() => PreferenceEdits.ReadWorkingHours(Workspace.Find("view_preferences", PreferenceEdits.PlannerRecord));

    static string Clock(int minutes) => $"{minutes / 60:00}:{minutes % 60:00}";

    AgentToolOutcome GetDay(JsonObject arguments)
    {
        if (DayArgument(arguments) is not { } day) return Invalid("date must be YYYY-MM-DD.");
        if (AgentAccess.Check(connection, AgentTool.GetDay, Settings).Denial is { } denial) return Denied(denial);
        var seen = Visible(Workspace.Rows("tasks"));
        var hours = Hours();
        var records = seen.Select(s => s.Record).ToList();
        var events = Workspace.Events(day);
        var dayStart = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), Workspace.Zone.GetUtcOffset(day.ToDateTime(TimeOnly.MinValue)));
        var nextMidnight = day.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var dayEnd = new DateTimeOffset(nextMidnight, Workspace.Zone.GetUtcOffset(nextMidnight));
        var busy = new JsonArray();
        foreach (var e in events.Where(e => !e.AllDay && e.End > dayStart && e.Start < dayEnd).OrderBy(e => e.Start))
            busy.Add(new JsonObject { ["start"] = Iso(e.Start > dayStart ? e.Start : dayStart), ["end"] = Iso(e.End < dayEnd ? e.End : dayEnd) });
        var totals = DayPlan.Totals(records, events, day, hours, Workspace.Zone);
        var planned = DayPlan.TodayTasks(records, TaskPlanner.DayKey(day), Workspace.Zone);
        var byId = seen.GroupBy(s => s.Record.Id()).ToDictionary(g => g.Key, g => g.First().View);

        var tasks = new JsonArray();
        foreach (var record in planned) if (byId.TryGetValue(record.Id(), out var view)) tasks.Add(TaskJson(record, view));
        var result = new JsonObject
        {
            ["date"] = Wire.Day(day),
            ["capacity"] = new JsonObject
            {
                ["planned_minutes"] = totals.EstimatedMinutes, ["free_minutes"] = totals.FreeMinutes, ["working_minutes"] = totals.WorkingMinutes,
                ["busy_minutes"] = totals.BusyMinutes, ["over_minutes"] = totals.OverMinutes, ["unestimated_tasks"] = totals.UnestimatedCount, ["task_count"] = totals.TaskCount,
            },
            // Busy time only: meeting titles, people and places never leave Taskfold.
            ["busy"] = busy, ["all_day_events"] = events.Count(e => e.AllDay), ["tasks"] = tasks,
            ["working_hours"] = hours?.Interval(day, Workspace.Zone) is { } window ? new JsonObject { ["start"] = Iso(window.Start), ["end"] = Iso(window.End) } : null,
        };
        if (!Workspace.CalendarConnected) result["note"] = "No calendar is connected in Taskfold, so meetings are not counted.";
        LogRead(planned.Count, [day == Workspace.Today() ? "Today" : Wire.Day(day)]);
        return Ok(result);
    }

    // ---- propose_schedule ----

    AgentToolOutcome ProposeSchedule()
    {
        if (AgentAccess.Check(connection, AgentTool.ProposeSchedule, Settings).Denial is { } denial) return Denied(denial);
        var day = Workspace.Today();
        var seen = Visible(Workspace.Rows("tasks"));
        var plan = SchedulePlan.Make(seen.Select(s => s.Record), [], day, Hours(), Workspace.Zone, null, false, Workspace.Now);
        var titles = seen.GroupBy(s => s.Record.Id()).ToDictionary(g => g.Key, g => g.First().View.Title);
        var state = plan.State switch
        {
            SchedulePlan.PlanState.Proposal => "proposal", SchedulePlan.PlanState.NothingFits => "nothing_fits",
            SchedulePlan.PlanState.NeedsEstimates => "needs_estimates", _ => "nothing_to_plan",
        };
        LogRead(plan.Blocks.Count, ["Today"]);
        var blocks = new JsonArray();
        foreach (var b in plan.Blocks)
            blocks.Add(new JsonObject { ["task_id"] = b.TaskId, ["title"] = titles.GetValueOrDefault(b.TaskId, ""), ["start"] = Iso(b.Start), ["end"] = Iso(b.End), ["minutes"] = b.Minutes });
        var didntFit = new JsonArray();
        foreach (var d in plan.DidntFit)
            didntFit.Add(new JsonObject { ["task_id"] = d.TaskId, ["title"] = titles.GetValueOrDefault(d.TaskId, ""), ["reason"] = d.Reason.Message() });
        return Ok(new JsonObject
        {
            ["applied"] = false, ["state"] = state, ["headline"] = plan.Headline,
            ["note"] = "This is only a proposal. Nothing was changed. The user applies a schedule inside Taskfold.", ["blocks"] = blocks, ["didnt_fit"] = didntFit,
        });
    }
}

/// <summary>Builds the rows an agent write changes, the way the app's own quick entry and edits do.</summary>
public static class AgentTaskWriter
{
    static readonly HashSet<string> Declined = ["project_id", "section_id", "assigned_to"];

    /// <summary>A new task from a Quick Add line. Project, section and assignee typed in the text are ignored.</summary>
    public static JsonObject NewTask(IAgentWorkspace workspace, string line, string? projectId)
    {
        var row = MutationCapture.NewTask(workspace.UserId, projectId);
        row["title"] = line.Trim();
        var context = new QuickEntryContext
        {
            Projects = workspace.Rows("projects").ToList(), Sections = workspace.Rows("sections").ToList(), Labels = workspace.Rows("labels").ToList(),
            CurrentProject = projectId ?? "", CurrentUser = workspace.UserId,
        };
        var entry = new QuickEntry(line, workspace.Now, workspace.Zone, Declined, context);
        row = entry.Applying(row);
        if (row.StrOr("title").Trim().Length == 0) row["title"] = line.Trim();
        var planned = TaskPlanning.Fields(row, null, workspace.Zone);
        return Merge(row, planned);
    }

    /// <summary>A patch of <paramref name="fields"/> on a task, with the planning fields recomputed like the app does.</summary>
    public static RowEdit Patch(IAgentWorkspace workspace, JsonObject task, JsonObject fields)
    {
        var all = fields.Clone();
        if (fields.ContainsKey("due_date") || fields.ContainsKey("due_time") || fields.ContainsKey("duration_minutes")) all = Merge(all, TaskPlanning.Fields(fields.Clone(), task, workspace.Zone));
        return RowEdit.Patch(task, all);
    }

    static JsonObject Merge(JsonObject row, JsonObject fields)
    {
        var copy = row.Clone();
        foreach (var (key, value) in fields) copy[key] = value?.DeepClone();
        return copy;
    }
}
