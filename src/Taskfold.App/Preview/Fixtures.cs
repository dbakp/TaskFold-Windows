using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>A local workspace filled with invented data, for off-screen previews. Never touches the network or real data.</summary>
public static class Fixtures
{
    public static AppHost Host(string directory)
    {
        Environment.SetEnvironmentVariable("TASKFOLD_DATA_DIR", directory);
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
        var host = AppHost.Create(new AppPaths(directory));
        host.OpenLocal();
        TaskActions.Current = new TaskActions(host);
        Fill(host);
        return host;
    }

    static void Fill(AppHost host)
    {
        var user = AppHost.LocalUserId;
        var today = host.Today;
        var mutations = new System.Collections.Generic.List<Mutation>();
        string Row(string table, JsonObject row)
        {
            row["id"] ??= Rec.NewId();
            row["user_id"] = user;
            mutations.Add(new Mutation { Table = table, RecordId = row.Id(), Method = Mutation.Post, Fields = row });
            return row.Id();
        }
        var work = Row("projects", new JsonObject { ["name"] = "Website relaunch", ["color"] = "blue", ["order_index"] = 0 });
        var home = Row("projects", new JsonObject { ["name"] = "Home", ["color"] = "green", ["order_index"] = 1 });
        var trip = Row("projects", new JsonObject { ["name"] = "Lisbon trip", ["color"] = "orange", ["order_index"] = 2 });
        var design = Row("sections", new JsonObject { ["name"] = "Design", ["project_id"] = work, ["order_index"] = 0 });
        var launch = Row("sections", new JsonObject { ["name"] = "Launch", ["project_id"] = work, ["order_index"] = 1 });
        var deep = Row("labels", new JsonObject { ["name"] = "deep-work" });
        var errand = Row("labels", new JsonObject { ["name"] = "errand" });
        Row("saved_views", new JsonObject { ["name"] = "High priority", ["query"] = "p1 | p2", ["order_index"] = 0 });

        var n = 0;
        string Task(string title, int offset, string? project = null, int priority = 4, string? time = null, int minutes = 0, string? section = null, string? label = null, string note = "", string? parent = null, bool done = false, bool noDate = false)
        {
            var row = MutationCapture.NewTask(user, project, noDate ? null : today.AddDays(offset));
            row["title"] = title; row["priority"] = priority; row["description"] = note; row["child_order"] = n++;
            row["created_at"] = Wire.Instant(DateTimeOffset.UtcNow.AddMinutes(n));
            if (time is not null) row["due_time"] = time;
            if (minutes > 0) row["duration_minutes"] = minutes;
            if (section is not null) row["section_id"] = section;
            if (label is not null) row["labels"] = new JsonArray(label);
            if (parent is not null) row["parent_id"] = parent;
            if (done) { row["completed"] = true; row["completed_at"] = Wire.Instant(DateTimeOffset.UtcNow); }
            return Row("tasks", row);
        }
        Task("Send revised quote to the printer", -2, work, 1, note: "They need the paper weight confirmed.");
        Task("Renew library card", -1, home, 3, label: errand);
        var review = Task("Review homepage copy", 0, work, 2, "09:30", 45, design, deep);
        Task("Tighten the hero headline", 0, work, parent: review);
        Task("Check alt text", 0, work, parent: review, done: true);
        Task("Book train to the coast", 0, trip, 3, "13:00", 15);
        Task("Water the plants", 0, home, 4);
        Task("Draft launch announcement", 0, work, 2, "15:00", 90, launch, deep);
        Task("Call the dentist", 1, home, 3, "10:00", 10, label: errand);
        Task("Pick up dry cleaning", 1, home, label: errand);
        Task("Prepare analytics dashboard", 2, work, 2, minutes: 120, section: launch);
        Task("Compare hotels near Alfama", 3, trip, 3);
        Task("Plan week menu", 5, home);
        Task("Read the typography book", 0, null, 4, noDate: true);
        Task("Idea: a reading nook by the window", 0, null, 4, noDate: true);
        host.CommitAsync(mutations).GetAwaiter().GetResult();
    }

    /// <summary>Extra invented rows for the Rituals previews: more overdue work, unestimated tasks, inbox leftovers and stale Someday ideas.</summary>
    public static void AddRitualData(AppHost host)
    {
        var user = AppHost.LocalUserId;
        var today = host.Today;
        var mutations = new System.Collections.Generic.List<Mutation>();
        var projects = host.Rows("projects");
        string? Project(string name) => projects.FirstOrDefault(p => p.StrOr("name") == name)?.Id();
        var ids = new System.Collections.Generic.Dictionary<string, string>();
        void Add(string title, int? offset, string? project = null, int priority = 4, int minutes = 0, int ageDays = 0, string? time = null)
        {
            var row = MutationCapture.NewTask(user, project, offset is { } o ? today.AddDays(o) : null);
            row["title"] = title; row["priority"] = priority; row["description"] = "";
            row["child_order"] = 100 + mutations.Count;
            row["created_at"] = Wire.Instant(DateTimeOffset.UtcNow.AddDays(-ageDays));
            if (minutes > 0) row["duration_minutes"] = minutes;
            if (time is not null) row["due_time"] = time;
            row["id"] ??= Rec.NewId(); row["user_id"] = user;
            ids[title] = row.Id();
            mutations.Add(new Mutation { Table = "tasks", RecordId = row.Id(), Method = Mutation.Post, Fields = row });
        }
        Add("Reply to the venue about catering", -3, Project("Website relaunch"), 2, 20);
        Add("Order new yoga mat", -4, Project("Home"), 3);
        Add("Update the passport photos", -5, null, 3, 15);
        Add("Write thank-you notes", 0, Project("Home"), 3, 30);
        Add("Sort the receipts folder", 0, null, 4);
        Add("Email Maria about the schedule", 0, Project("Website relaunch"), 2);
        Add("Clean out the garage", null, null, 4);
        Add("Look into a standing desk", null, null, 4);
        Add("Plan a surprise for Dad's birthday", null, null, 3);
        Add("Learn to bake sourdough", null, null, 4, ageDays: 70);
        Add("Build a small herb garden", null, null, 4, ageDays: 52);
        Add("Take a pottery class", null, null, 4, ageDays: 41);
        // Working hours on every day, so the previews look the same whichever weekday they are rendered on.
        mutations.Add(new Mutation { Table = "view_preferences", RecordId = "planner", Method = Mutation.Post, Fields = new JsonObject
        {
            ["id"] = "planner", ["user_id"] = user,
            ["working_hours"] = new Taskfold.Core.WorkingHours(540, 1020, new[] { 1, 2, 3, 4, 5, 6, 7 }).Document(),
        } });
        host.CommitAsync(mutations).GetAwaiter().GetResult();
        Views.Rituals.RitualData.ToSomeday(ids.Where(kv => kv.Key is "Learn to bake sourdough" or "Build a small herb garden" or "Take a pottery class")
            .Select(kv => Views.Rituals.RitualData.Live(kv.Value)!).ToList()).GetAwaiter().GetResult();
    }
}
