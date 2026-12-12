using System;
using System.Linq;
using System.Text.Json.Nodes;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Self tests of the UI wiring for shared completions and batches: the personal paths stay as they were, and the shared ones route through the engine.</summary>
public static class TeamQueueSelfTests
{
    public static void Run(Action<bool, string> check)
    {
        var host = Qa.Empty();
        var actions = TaskActions.Current;
        var a = new JsonObject { ["id"] = Rec.NewId(), ["title"] = "A" };
        var b = new JsonObject { ["id"] = Rec.NewId(), ["title"] = "B" };

        check(!actions.ReviewSharedDelete([a, b]), "Deleting personal tasks does not open the shared review");
        check(host.LastTeamActions.Count == 0, "A personal workspace makes no shared commands");
        check(host.DeletionSelection([a, b]) is null, "A personal selection has no shared deletion selection");

        var done = actions.AddAsync("Water plants").GetAwaiter().GetResult();
        check(done is not null && actions.CanUndo, "A personal write still leaves an ordinary undo entry");
        if (done is not null)
        {
            actions.ToggleAsync(host.Find("tasks", done.Id())!).GetAwaiter().GetResult();
            check(host.Find("tasks", done.Id())!.Bool("completed") && host.LastTeamActions.Count == 0, "Completing a personal task is a plain write, not a team command");
            actions.UndoAsync().GetAwaiter().GetResult();
            check(!host.Find("tasks", done.Id())!.Bool("completed"), "Undo reopens a personal task");
        }
    }
}
