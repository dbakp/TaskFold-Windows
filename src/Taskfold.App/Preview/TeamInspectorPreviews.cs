using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;
using Taskfold.App.Views.Teams;
using Taskfold.App.Views.Templates;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>
/// A shared task in the inspector over a local fixture workspace: the boundary (role, can-send) is a fake behind <see cref="TeamInspectorServices"/>,
/// the task is invented. No network, no account. Used by the previews and the self tests.
/// </summary>
public sealed class TeamInspectorRig
{
    public const string Ada = "e1a10000-0000-4000-8000-0000000000a1";
    public const string Strange = "e1a10000-0000-4000-8000-0000000000b1";

    public AppHost Host = null!;
    public string TaskId = "";
    public string PersonalTaskId = "";
    public TaskDetailView View = null!;
    public Window Window = null!;

    public JsonObject Live => Host.Find("tasks", TaskId)!;

    static string Dir() => Path.Combine(Path.GetTempPath(), "taskfold-preview-team-" + Environment.ProcessId);

    public static WorkspaceBoundary Boundary(string role, bool canSend, bool paused = false)
    {
        var raw = new JsonObject
        {
            ["workspace_boundary_protocol"] = 1, ["account"] = TeamTaskMoveRig.Account, ["native_team_reads_enabled"] = true, ["setup_paused"] = paused, ["token"] = new string('b', 64),
            ["teams"] = new JsonArray(new JsonObject { ["id"] = TeamTaskMoveRig.Team, ["state"] = "active", ["revision"] = 1, ["access_revision"] = 1 }),
            ["projects"] = new JsonArray(new JsonObject { ["id"] = TeamTaskMoveRig.Source, ["team_id"] = TeamTaskMoveRig.Team, ["role"] = role, ["archived"] = false, ["can_send_tasks"] = canSend }),
        };
        return WorkspaceBoundary.Parse(raw, TeamTaskMoveRig.Account);
    }

    /// <summary>The reminder rows of the invented task: one this app edits, one of a newer app and a private place.</summary>
    public static JsonArray Reminders() => new(
        ReminderSpec.Relative(-30, "e1a10000-0000-4000-8000-0000000000c1").Raw,
        Rec.ParseObject("""{"id":"e1a10000-0000-4000-8000-0000000000c2","version":99,"future":["keep"]}"""),
        Rec.ParseObject("""{"id":"e1a10000-0000-4000-8000-0000000000c3","version":77,"kind":"location","place_label":"Private studio","latitude_e6":1}"""));

    /// <param name="role">manager, editor or viewer.</param>
    /// <param name="canSend">The boundary's can_send_tasks.</param>
    /// <param name="shape">Changes the invented task before it is saved.</param>
    public static TeamInspectorRig Make(string role = "editor", bool canSend = true, Action<JsonObject>? shape = null, bool paused = false)
    {
        var rig = new TeamInspectorRig();
        var host = rig.Host = Fixtures.Host(Dir());
        FeatureRegistry.Register();
        void Add(string table, JsonObject row)
        {
            row["id"] ??= Rec.NewId(); row["user_id"] = AppHost.LocalUserId;
            host.CommitAsync([new Mutation { Table = table, RecordId = row.Id(), Method = Mutation.Post, Fields = row }]).GetAwaiter().GetResult();
        }
        Add("projects", new JsonObject { ["id"] = TeamTaskMoveRig.Source, ["name"] = "Website relaunch", ["color"] = "purple", ["order_index"] = 9 });
        var row = MutationCapture.NewTask(AppHost.LocalUserId, TeamTaskMoveRig.Source, host.Today.AddDays(2));
        row["title"] = "Plan the launch workshop"; row["description"] = "Agenda and invitations. Brief: https://example.com/workshop";
        row["id"] = rig.TaskId = TeamTaskMoveRig.TaskId; row["task_generation"] = TeamTaskMoveRig.Generation;
        row["labels"] = new JsonArray("design", "launch"); row["priority"] = 2; row["due_time"] = "10:00";
        row["reminder_specs"] = Reminders();
        row["is_recurring"] = true; row["recurrence_pattern"] = new JsonObject { ["type"] = "weekly", ["interval"] = 1, ["daysOfWeek"] = new JsonArray(2) };
        row["assigned_to"] = Ada; row["completion_version"] = 0; row["completed"] = false;
        shape?.Invoke(row);
        Add("tasks", row);
        var personal = MutationCapture.NewTask(AppHost.LocalUserId, host.Rows("projects").First(p => p.StrOr("name") == "Home").Id(), host.Today.AddDays(1));
        personal["title"] = "Renew passport"; personal["labels"] = new JsonArray(host.Rows("labels").First().Id());
        Add("tasks", personal);
        rig.PersonalTaskId = personal.Id();
        var access = new TeamWorkspaceAccess(Boundary(role, canSend, paused), TeamTaskMoveRig.Origin);
        TeamInspectorServices.AccessOverride = () => access;
        return rig;
    }

    /// <summary>The editor for the shared task (or the personal one) in an inspector-sized window.</summary>
    public TeamInspectorRig Open(bool personal = false, double height = 1500)
    {
        View = new TaskDetailView(personal ? PersonalTaskId : TaskId);
        Window = new Window { Width = 400, Height = height, Content = new Border { Background = K.Brush("Surface"), Child = View } };
        Window.Show();
        Pump();
        return this;
    }

    public static void Pump() { for (var i = 0; i < 4; i++) { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); } }

    public static void Reset() => TeamInspectorServices.AccessOverride = null;
}

/// <summary>Preview screens of the shared-task inspector, the shared reminders and repeat editors, the recent moves list and the shared workflow button.</summary>
public static class TeamInspectorPreviews
{
    static Func<Window> Inspector(string role, bool canSend, double height = 1500) => () => { var rig = TeamInspectorRig.Make(role, canSend).Open(false, height); TeamInspectorRig.Reset(); return rig.Window; };

    public static JsonObject RepeatTask(string? rule = """{"type":"weekly","interval":1,"daysOfWeek":[2]}""", string? due = "2026-12-15") => new()
    {
        ["id"] = TeamTaskMoveRig.TaskId, ["user_id"] = TeamTaskMoveRig.Account, ["title"] = "Plan the launch workshop", ["project_id"] = TeamTaskMoveRig.Source,
        ["task_generation"] = TeamTaskMoveRig.Generation, ["due_date"] = due, ["due_time"] = "10:00", ["time_zone"] = "Europe/Copenhagen",
        ["is_recurring"] = rule is not null, ["recurrence_pattern"] = rule is null ? null : JsonNode.Parse(rule), ["recurrence_end_date"] = null,
        ["completed"] = false, ["completed_at"] = null, ["completion_version"] = 0,
    };

    public static JsonObject ReminderTask(JsonNode? rows) => new() { ["id"] = TeamTaskMoveRig.TaskId, ["project_id"] = TeamTaskMoveRig.Source, ["title"] = "Plan the launch workshop", ["reminder_specs"] = rows };

    public static Control Reminders(JsonNode? rows, bool available = true, Func<JsonNode?, string?>? apply = null, Action? close = null, Action<ReminderSheet, string>? openSheet = null)
        => TeamTaskRemindersEditor.Build(ReminderTask(rows), () => available, apply ?? (_ => null), close ?? (() => { }), TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"), openSheet ?? ((_, _) => { }));

    public static Control Repeat(JsonObject task, bool available = true, Func<JsonObject, string?>? apply = null, Action? close = null)
        => TeamTaskRecurrenceEditor.Build(task, () => available, apply ?? (_ => null), close ?? (() => { }), new DateOnly(2026, 12, 12), "Europe/Copenhagen");

    /// <summary>One saved template of the fixture workspace (the template library is empty until one is captured).</summary>
    public static JsonObject SeedTemplate()
    {
        var host = Fixtures.Host(Path.Combine(Path.GetTempPath(), "taskfold-preview-tus-" + Environment.ProcessId));
        var project = host.Rows("projects").First(p => p.StrOr("name") == "Website relaunch");
        TemplateService.SaveAsync("Website relaunch", TemplateService.Capture(ProjectTemplateKind.Project, project.Id())).GetAwaiter().GetResult();
        return TemplateService.Library[0];
    }

    static Func<Window> Dialog(Func<Control> make, double width, double height) => () => TeamTaskMovePreviews.Frame(make(), width, height);

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("team-inspector", Inspector("editor", true));
        yield return ("team-inspector-viewer", Inspector("viewer", false));
        yield return ("team-reminders", Dialog(() => Reminders(TeamInspectorRig.Reminders()), 540, 680));
        yield return ("team-reminders-locked", Dialog(() => Reminders(JsonValue.Create(true)), 540, 300));
        yield return ("team-reminders-paused", Dialog(() => Reminders(TeamInspectorRig.Reminders(), available: false), 540, 280));
        yield return ("team-repeat", Dialog(() => Repeat(RepeatTask()), 540, 900));
        yield return ("team-repeat-locked", Dialog(() => Repeat(RepeatTask("""{"type":"hourly"}""")), 540, 320));
        yield return ("team-moves-recent", () => { var rig = TeamTaskMoveRig.Make(recent: true); TeamTaskMoveRig.Reset(); return TeamTaskMovePreviews.Frame(rig.View, 540, 420); });
        yield return ("template-use-shared", () =>
        {
            var row = SeedTemplate();
            Views.Templates.TemplateViews.SharedWorkflowOffered = () => true;
            var view = Views.Templates.TemplateViews.BuildUse(row, () => { });
            Views.Templates.TemplateViews.SharedWorkflowOffered = null;
            return TeamTaskMovePreviews.Frame(view, 460, 420);
        });
    }
}
