using System.Diagnostics;
using System.Text.Json.Nodes;
using Taskfold.Core;
using Xunit.Abstractions;

namespace Taskfold.Core.Tests;

/// <summary>
/// A workspace of 5,000 tasks (some nested, across many projects and labels) must stay responsive: the model reads the app does on every
/// change (counts, lists, outline, save and load) finish in well under a second each. The limits are generous so a slow CI machine
/// does not fail them; a quadratic loop on a hot path would.
/// </summary>
public class LargeWorkspaceTests(ITestOutputHelper output)
{
    const string Me = "11111111-1111-4111-8111-111111111111";
    const string Today = "2026-12-15";

    static (List<JsonObject> Tasks, List<JsonObject> Projects, List<JsonObject> Labels) Build(int count)
    {
        var projects = Enumerable.Range(0, 40).Select(i => new JsonObject { ["id"] = $"p{i}", ["user_id"] = Me, ["name"] = $"Project {i}", ["order_index"] = i, ["is_archived"] = false }).ToList();
        var labels = Enumerable.Range(0, 25).Select(i => new JsonObject { ["id"] = $"l{i}", ["user_id"] = Me, ["name"] = $"label{i}" }).ToList();
        var rng = new Random(7);
        var tasks = new List<JsonObject>(count);
        var start = new DateOnly(2026, 11, 1);
        for (var i = 0; i < count; i++)
        {
            var t = TT.NewTask(Me, rng.Next(4) == 0 ? "" : $"p{rng.Next(40)}");
            t["id"] = $"t{i:D5}";
            t["title"] = $"Task number {i} about {(i % 7 == 0 ? "budget" : "planning")}";
            t["priority"] = 1 + rng.Next(4);
            t["due_date"] = rng.Next(3) == 0 ? null : Civil.Key(start.AddDays(rng.Next(90)));
            t["completed"] = rng.Next(5) == 0;
            t["labels"] = new JsonArray($"l{rng.Next(25)}");
            t["child_order"] = (double)i;
            if (i % 10 >= 7 && i > 10) { t["parent_id"] = $"t{i - i % 10:D5}"; t["project_id"] = tasks[i - i % 10]["project_id"]?.DeepClone(); } // three children under every tenth task, in its project
            tasks.Add(t);
        }
        return (tasks, projects, labels);
    }

    static double Time(string name, ITestOutputHelper output, Action action)
    {
        action(); // warm up the JIT, then measure
        var watch = Stopwatch.StartNew();
        action();
        watch.Stop();
        output.WriteLine($"{name}: {watch.Elapsed.TotalMilliseconds:F0} ms");
        return watch.Elapsed.TotalMilliseconds;
    }

    [Fact]
    public void ListsCountsAndOutlineStayFastWithFiveThousandTasks()
    {
        var (tasks, projects, labels) = Build(5000);
        var source = new ListSource { Tasks = tasks, Projects = projects, Labels = labels, UserId = Me, Context = null };
        var query = new ListQuery { Scope = TaskScope.Today, Today = Today, TimeZone = "UTC", Now = DateTimeOffset.Parse("2026-12-15T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture) };
        Assert.True(Time("today", output, () => TaskLists.Today(source, query)) < 1500);
        Assert.True(Time("upcoming", output, () => TaskLists.Upcoming(source, query, new DateOnly(2026, 12, 15))) < 1500);
        Assert.True(Time("all", output, () => TaskLists.AllTasks(source, query)) < 1500);
        Assert.True(Time("sidebar counts", output, () => TaskLists.Sidebar(source, query)) < 1500);
        Assert.True(Time("project list", output, () => TaskLists.Project(source, query, "p3")) < 1500);
        Assert.True(Time("outline", output, () => TaskTreeDisplay.Outline(tasks)) < 1500);
        Assert.True(Time("tree", output, () => new TaskTree(tasks)) < 1500);
        Assert.True(Time("validate nesting", output, () => BackupTaskTree.Validate(tasks)) < 3000);
    }

    [Fact]
    public void SnapshotSaveAndLoadStayFastWithFiveThousandTasks()
    {
        var (tasks, projects, labels) = Build(5000);
        var snapshot = new Snapshot { Tables = { ["tasks"] = tasks, ["projects"] = projects, ["labels"] = labels } };
        string text = "";
        Assert.True(Time("serialise", output, () => text = snapshot.ToJson().ToJsonString()) < 1500);
        output.WriteLine($"snapshot size: {text.Length / 1024} KB");
        Assert.True(Time("parse", output, () => Snapshot.FromJson(Rec.ParseObject(text))) < 1500);
        Assert.True(Time("find 500 rows", output, () => { for (var i = 0; i < 500; i++) snapshot.Find("tasks", $"t{i * 9:D5}"); }) < 1500);
    }

    [Fact]
    public void ApplyingAFiveHundredRowBulkEditStaysFast()
    {
        var (tasks, _, _) = Build(5000);
        var snapshot = new Snapshot { Tables = { ["tasks"] = tasks } };
        Assert.True(Time("apply 500 patches", output, () =>
        {
            for (var i = 0; i < 500; i++)
                snapshot.Apply(new Mutation { Table = "tasks", RecordId = $"t{i * 9:D5}", Method = Mutation.Patch, Fields = new JsonObject { ["priority"] = 2 } });
        }) < 4000); // a guard against quadratic regressions, not a benchmark: loaded CI machines vary
    }
}
