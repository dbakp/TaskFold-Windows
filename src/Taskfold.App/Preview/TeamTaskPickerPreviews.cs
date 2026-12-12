using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Taskfold.App.Views.Teams;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>An assignee list that never leaves the process. Replies are scripted per read.</summary>
public sealed class FakeRecipientsService : ITeamTaskRecipientsService
{
    public int Reads;
    public Func<int, Task<TeamTaskRecipientCatalog>>? Script;
    public List<(string Id, string? Name, string Role)> People = [];

    public Task<TeamTaskRecipientCatalog> ReadAsync(TeamTaskRecipientContext context, CancellationToken ct = default)
    {
        Reads++;
        return Script is { } s ? s(Reads) : Task.FromResult(Catalog(context));
    }

    public TeamTaskRecipientCatalog Catalog(TeamTaskRecipientContext context)
    {
        var rows = People.OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => (JsonNode?)new JsonObject { ["user_id"] = p.Id, ["role"] = p.Role, ["display_name"] = p.Name }).ToArray();
        return new TeamTaskRecipientCatalog(new JsonObject
        {
            ["recipient_protocol"] = 1, ["account"] = context.Account, ["team_id"] = context.Team, ["project_id"] = context.Project, ["access_token"] = context.AccessToken, ["recipients"] = new JsonArray(rows),
        }, context);
    }
}

/// <summary>One assignee picker over fake ports with invented teammates.</summary>
public sealed class TeamTaskAssigneeRig
{
    public static readonly TeamTaskRecipientContext Context = new(TeamTaskMoveRig.Account, TeamTaskMoveRig.Origin, TeamTaskMoveRig.Team, TeamTaskMoveRig.Source, new string('c', 64), TeamProjectRole.Editor);
    public const string Ada = "e1a10000-0000-4000-8000-0000000000a1", Bo = "e1a10000-0000-4000-8000-0000000000a2", Cleo = "e1a10000-0000-4000-8000-0000000000a3", Unnamed = "e1a10000-0000-4000-8000-0000000000a4";

    public TeamTaskAssigneePicker View = null!;
    public FakeRecipientsService Service = new();
    public readonly List<string?> Chosen = [];
    public int Closed;
    public bool Available = true;
    public string? Refuse;

    public static TeamTaskAssigneeRig Make(string selected = "", bool available = true, string? footer = null, Action<TeamTaskAssigneeRig>? arrange = null)
    {
        var rig = new TeamTaskAssigneeRig { Available = available };
        rig.Service.People = [(TeamTaskMoveRig.Account, null, "editor"), (Ada, "Ada Lindqvist", "manager"), (Bo, "Bo Nakamura", "editor"), (Cleo, "Cleo Martin", "editor"), (Unnamed, null, "editor")];
        arrange?.Invoke(rig);
        TeamTaskAssigneeServices.Override = rig.Service;
        rig.View = (TeamTaskAssigneePicker)TeamTaskAssigneePicker.Build(Context, selected, () => rig.Available, p => { if (rig.Refuse is null) rig.Chosen.Add(p?.Id); return rig.Refuse; }, () => rig.Closed++, footer);
        TeamTaskMoveRig.Until(() => !rig.View.Working);
        TeamTaskAssigneeServices.Override = null;
        return rig;
    }
}

/// <summary>Preview screens of the assignee picker and the shared labels editor.</summary>
public static class TeamTaskPickerPreviews
{
    public static JsonObject LabelTask(params string[] labels) => new()
    {
        ["id"] = TeamTaskMoveRig.TaskId, ["project_id"] = TeamTaskMoveRig.Source, ["title"] = "Plan the launch workshop",
        ["labels"] = new JsonArray(labels.Select(l => (JsonNode?)l).ToArray()),
    };

    public static List<JsonObject> ProjectTasks() =>
    [
        new JsonObject { ["id"] = "t1", ["project_id"] = TeamTaskMoveRig.Source, ["labels"] = new JsonArray("Design", "Needs review") },
        new JsonObject { ["id"] = "t2", ["project_id"] = TeamTaskMoveRig.Source, ["labels"] = new JsonArray("Launch", "Design") },
        new JsonObject { ["id"] = "t3", ["project_id"] = "other", ["labels"] = new JsonArray("Private") },
    ];

    public sealed class LabelsRig
    {
        public Control View = null!;
        public bool Available = true;
        public int Closed;
        public readonly List<JsonNode?> Applied = [];
        public string? Refuse;

        public static LabelsRig Make(JsonNode? labels, bool available = true)
        {
            var rig = new LabelsRig { Available = available };
            var task = new JsonObject { ["id"] = TeamTaskMoveRig.TaskId, ["project_id"] = TeamTaskMoveRig.Source, ["title"] = "Plan the launch workshop", ["labels"] = labels?.DeepClone() };
            rig.View = TeamTaskLabelsEditor.Build(task, ProjectTasks(), () => rig.Available, v => { if (rig.Refuse is null) rig.Applied.Add(v?.DeepClone()); return rig.Refuse; }, () => rig.Closed++);
            return rig;
        }
    }

    static Func<Window> Assignee(string selected = "", bool available = true, Action<TeamTaskAssigneeRig>? arrange = null, double height = 560)
        => () => TeamTaskMovePreviews.Frame(TeamTaskAssigneeRig.Make(selected, available, null, arrange).View, 480, height);

    static Func<Window> Labels(JsonNode? labels, bool available = true, double height = 560, Action<LabelsRig>? settle = null)
        => () => { var rig = LabelsRig.Make(labels, available); settle?.Invoke(rig); return TeamTaskMovePreviews.Frame(rig.View, 500, height); };

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("team-assignee-list", Assignee(TeamTaskAssigneeRig.Bo));
        yield return ("team-assignee-error", Assignee(arrange: r => r.Service.Script = _ => throw new BackendException(BackendErrorKind.Rejected, "no"), height: 360));
        yield return ("team-assignee-paused", Assignee(available: false, height: 260));
        yield return ("team-labels-editor", Labels(new JsonArray("Design", "Workshop"), height: 640));
        yield return ("team-labels-empty", Labels(null, height: 520));
        yield return ("team-labels-unsupported", Labels(new JsonObject { ["future"] = true }, height: 300));
        yield return ("team-labels-paused", Labels(new JsonArray("Design"), available: false, height: 280));
    }
}
