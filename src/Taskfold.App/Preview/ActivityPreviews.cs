using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views.Daily;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>Builds recorded history for fixtures: the same ledger rows the server (or the local commit path) writes, never real data.</summary>
public static class ActivityFixtures
{
    /// <summary>A collaborator who completed some work in the preview project (an invented name).</summary>
    public const string Collaborator = "5a3b1c2d-4e5f-4a6b-8c7d-9e0f1a2b3c4d";

    /// <summary>Appends one ledger row for a change from <paramref name="before"/> to <paramref name="after"/>, as recorded at <paramref name="at"/>.</summary>
    public static JsonObject? Append(AppHost host, JsonObject? before, JsonObject? after, DateTimeOffset at, string? actor = null, string? operation = null, DateTimeOffset? effective = null)
    {
        var rows = host.Snapshot.Rows(TaskActivity.Table);
        // Tasks made by the app carry the creating write's id as their generation; give fixture rows one so a timeline row can link to its task.
        foreach (var side in new[] { before, after })
            if (side is not null && side.IsNull("task_generation")) side["task_generation"] = Digest.StableUuid(side.Id());
        if ((after ?? before) is { } live && host.Snapshot.Find("tasks", live.Id()) is { } held && held.IsNull("task_generation")) held["task_generation"] = Digest.StableUuid(live.Id());
        var b = TaskActivity.State(before); var a = TaskActivity.State(after);
        var kinds = TaskActivity.Changes(b, a);
        if (kinds.Count == 0 || (after ?? before) is not { } task) return null;
        var row = new JsonObject
        {
            ["id"] = Rec.NewId(), ["sequence"] = rows.Select(r => TaskActivity.Integer(r["sequence"]) ?? 0).DefaultIfEmpty(0).Max() + 1,
            ["user_id"] = task.StrOr("user_id"), ["task_id"] = task.Id(), ["actor_id"] = actor ?? host.UserId,
            ["recorded_at"] = TaskActivity.Stamp(at), ["effective_at"] = TaskActivity.Stamp(effective ?? at),
            ["completion_version"] = kinds.Contains(ActivityKind.Completed) ? 1 : 0,
            ["kinds"] = new JsonArray(kinds.Select(k => (JsonNode)k.Wire()).ToArray()),
            ["before_state"] = b, ["after_state"] = a, ["root_context"] = TaskRootActivityContext.Document(before, after),
        };
        if (operation is not null) row["operation_context"] = new ActivityOperation(operation, ActivityOperation.ServerTransaction).Document();
        rows.Add(row);
        return row;
    }

    /// <summary>The epoch row: history is recorded from this instant.</summary>
    public static void SetEpoch(AppHost host, DateTimeOffset from)
    {
        var epoch = host.Snapshot.Rows(TaskActivity.EpochTable);
        epoch.Clear();
        epoch.Add(new JsonObject { ["id"] = "current", ["recorded_from"] = TaskActivity.Stamp(from) });
    }

    /// <summary>Forgets all recorded history (the "no recorded history yet" state).</summary>
    public static void Clear(AppHost host) { host.Snapshot.Rows(TaskActivity.Table).Clear(); host.Snapshot.Rows(TaskActivity.EpochTable).Clear(); }

    /// <summary>Gives every finished task in the fixture a recorded completion at its completion time, with the history starting the day before the first.</summary>
    public static void SeedFromCompletions(AppHost host)
    {
        Clear(host);
        var done = host.Rows("tasks").Where(t => Row.MayComplete(t) && Row.Completed(t) && Wire.ParseInstant(t.Str("completed_at")) is not null)
            .OrderBy(t => Wire.ParseInstant(t.Str("completed_at"))).ToList();
        foreach (var task in done)
        {
            var before = task.Clone(); before["completed"] = false; before["completed_at"] = null;
            Append(host, before, task, Wire.ParseInstant(task.Str("completed_at"))!.Value);
        }
        if (done.Count > 0) SetEpoch(host, Wire.ParseInstant(done[0].Str("completed_at"))!.Value.AddDays(-1));
    }

    /// <summary>Other people's completions in a project, so the Workspace scope differs from Mine.</summary>
    public static void AddCollaboratorWork(AppHost host, string project)
    {
        var user = AppHost.LocalUserId;
        for (var back = 0; back < 6; back++)
            for (var k = 0; k < 2 + back % 2; k++)
            {
                var row = MutationCapture.NewTask(user, project, host.Today);
                row["title"] = "Shared task " + back + "." + k; row["completed"] = false; row["priority"] = 4;
                var after = row.Clone(); after["completed"] = true; after["completed_at"] = Wire.Instant(DateTimeOffset.UtcNow.AddDays(-back).AddHours(-1 - k));
                Append(host, row, after, Wire.ParseInstant(after.Str("completed_at"))!.Value, Collaborator);
            }
    }
}

/// <summary>Insights with and without recorded history, the Workspace scope, and a Project pulse with a real timeline.</summary>
public static class ActivityPreviews
{
    static AppHost Host(string name) => Fixtures.DailyHost(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + name + Environment.ProcessId));

    static Window Frame(Control view, double width, double height)
    {
        var frame = new Border { Child = view };
        frame.Bind(Border.BackgroundProperty, frame.GetResourceObservable("Ground"));
        return new Window { Width = width, Height = height, Content = frame };
    }

    /// <summary>The Pulse fixture: a week of recorded work in the first project, including a group completed together by a collaborator.</summary>
    public static string PreparePulse(AppHost host)
    {
        var project = host.Rows("projects").First().Id();
        var now = DateTimeOffset.Now;
        MemberDirectory.Seed(project, [new JsonObject { ["user_id"] = ActivityFixtures.Collaborator, ["display_name"] = "Mira Holt", ["status"] = "accepted" }]);
        var tasks = host.Rows("tasks").Where(t => t.StrOr("project_id") == project && Row.MayComplete(t) && !Row.Completed(t)).Take(5).ToList();
        var operation = Rec.NewId();
        foreach (var task in tasks.Take(3))
        {
            var done = task.Clone(); done["completed"] = true; done["completed_at"] = Wire.Instant(now.AddHours(-3));
            ActivityFixtures.Append(host, task, done, now.AddHours(-3), ActivityFixtures.Collaborator, operation);
        }
        if (tasks.Count > 3)
        {
            var added = tasks[3].Clone(); added["due_date"] = Wire.Day(host.Today.AddDays(2));
            ActivityFixtures.Append(host, tasks[3], added, now.AddHours(-30));
        }
        if (host.Rows("projects").Skip(1).FirstOrDefault() is { } other && tasks.Count > 4)
        {
            var moved = tasks[4].Clone(); moved["project_id"] = other.Id();
            ActivityFixtures.Append(host, moved, tasks[4], now.AddHours(-50));
        }
        return project;
    }

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("insights-nohistory", () =>
        {
            var host = Host("insights-empty");
            ActivityFixtures.Clear(host);
            FeatureRegistry.Register();
            return Frame(new InsightsView(), 700, 520);
        });
        yield return ("insights-workspace", () =>
        {
            var host = Host("insights-ws");
            ActivityFixtures.AddCollaboratorWork(host, host.Rows("projects").First().Id());
            FeatureRegistry.Register();
            return Frame(new InsightsView(7, InsightsScope.Workspace), 700, 900);
        });
        yield return ("insights-vacation", () =>
        {
            var host = Host("insights-vacation");
            var goals = DailyServices.Goals(host);
            goals.StartVacation(Wire.Day(host.Today.AddDays(6)), DateTimeOffset.Now);
            TaskActions.Current.SendAsync([MutationCapture.ProductivityGoals(host.UserId, goals.Validated().Document(), host.Find("view_preferences", "insights"))]).GetAwaiter().GetResult();
            FeatureRegistry.Register();
            return Frame(new InsightsView(), 700, 1750);
        });
        yield return ("pulse-activity", () =>
        {
            var host = Host("pulse-activity");
            var project = PreparePulse(host);
            FeatureRegistry.Register();
            return Frame(new PulseView(project), 700, 1500);
        });
        yield return ("pulse-nohistory", () =>
        {
            var host = Host("pulse-empty");
            ActivityFixtures.Clear(host);
            FeatureRegistry.Register();
            return Frame(new PulseView(host.Rows("projects").First().Id()), 700, 760);
        });
    }
}
