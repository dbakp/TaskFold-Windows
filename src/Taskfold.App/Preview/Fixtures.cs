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

    /// <summary>Calendar and board data on top of <see cref="Host"/>: overlapping blocks today, a busy month, a project board.</summary>
    public static void AddPlanning(AppHost host)
    {
        var user = AppHost.LocalUserId;
        var today = host.Today;
        var projects = host.Rows("projects");
        string? Project(string name) => projects.FirstOrDefault(p => p.StrOr("name") == name)?.Id();
        var work = Project("Website relaunch"); var home = Project("Home"); var trip = Project("Lisbon trip");
        var design = host.Rows("sections").FirstOrDefault(r => r.StrOr("name") == "Design")?.Id();
        var launch = host.Rows("sections").FirstOrDefault(r => r.StrOr("name") == "Launch")?.Id();
        var mutations = new System.Collections.Generic.List<Mutation>();
        var n = 100;
        void Task(string title, int offset, string? project = null, int priority = 4, string? time = null, int minutes = 0, string? section = null)
        {
            var row = MutationCapture.NewTask(user, project, today.AddDays(offset));
            row["title"] = title; row["priority"] = priority; row["child_order"] = n++;
            row["created_at"] = Wire.Instant(DateTimeOffset.UtcNow.AddMinutes(n));
            if (time is not null) row["due_time"] = time;
            if (minutes > 0) row["duration_minutes"] = minutes;
            if (section is not null) row["section_id"] = section;
            mutations.Add(new Mutation { Table = "tasks", RecordId = row.Id(), Method = Mutation.Post, Fields = row });
        }
        Task("Stand-up notes", 0, work, 3, "08:30", 30);
        Task("Sync with design", 0, work, 2, "09:45", 60, design);
        Task("Write release notes", 0, work, 3, "11:00", 90, launch);
        Task("Deep work: analytics", 0, work, 2, "14:00", 120, launch);
        Task("Call the bank", 0, home, 3, "16:45");
        Task("Prepare quarterly slides", 1, work, 2, "14:00", 60, design);
        Task("Lunch with Mira", 1, home, 4, "12:30", 60);
        Task("Pack the carry-on", 2, trip, 3, "18:00", 45);
        Task("Review pull requests", 2, work, 2, "09:00", 60, launch);
        Task("Gym", -1, home, 4, "07:30", 60);
        Task("Plan the week", -2, home, 3, "17:00", 30);
        Task("Order flowers", 4, home, 4);
        Task("Book the cleaner", 4, home, 4);
        Task("Pay invoice", 4, work, 1);
        Task("Send the press kit", 4, work, 2);
        Task("Update the changelog", 4, work, 3);
        Task("Archive old drafts", 7, work, 4);
        Task("Museum tickets", 9, trip, 3);
        Task("Check passport", 12, trip, 2);
        Task("Dinner reservation", 12, trip, 3, "20:00", 120);
        Task("Quarterly taxes", 18, home, 1);
        Task("Holiday card list", 21, home, 4);
        Task("Year-end review", 25, work, 2, "10:00", 90);
        Task("Renew insurance", 40, home, 2);
        Task("Draft keynote outline", 3, work, 2, section: launch);
        Task("Collect testimonials", 6, work, 3, section: design);
        host.CommitAsync(mutations).GetAwaiter().GetResult();
    }

    /// <summary>Stores a layout for a list the way the View menu does (one view_preferences write).</summary>
    public static void SetLayout(AppHost host, TaskScope scope, string layout)
    {
        var m = ViewPreferences.Set(scope, "layout", layout, host.UserId, host.Rows("saved_views").ToList(), host.Rows("view_preferences").ToList());
        if (m is not null) host.CommitAsync([m]).GetAwaiter().GetResult();
    }
}
