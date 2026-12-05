using System;
using System.IO;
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
    /// <summary>The fixture workspace plus what the organize screens need: subprojects, an archived project, favorites, more labels, sections and a saved filter.</summary>
    public static AppHost OrganizeHost(string directory)
    {
        var host = Host(directory);
        var user = AppHost.LocalUserId;
        var projects = host.Rows("projects");
        string Id(string name) => System.Linq.Enumerable.First(projects, p => p.StrOr("name") == name).Id();
        var work = Id("Website relaunch");
        var trip = Id("Lisbon trip");
        var mutations = new System.Collections.Generic.List<Mutation>();
        Mutation Post(string table, JsonObject row) { row["id"] ??= Rec.NewId(); row["user_id"] = user; return new Mutation { Table = table, RecordId = row.Id(), Method = Mutation.Post, Fields = row }; }
        mutations.Add(new Mutation { Table = "projects", RecordId = work, Method = Mutation.Patch, Fields = new JsonObject { ["description"] = "Everything for the spring relaunch: copy, design and launch." } });
        var copy = Post("projects", new JsonObject { ["name"] = "Copywriting", ["color"] = "blue", ["parent_id"] = work, ["order_index"] = 3 });
        var photos = Post("projects", new JsonObject { ["name"] = "Photography", ["color"] = "blue", ["parent_id"] = work, ["order_index"] = 4 });
        var garden = Post("projects", new JsonObject { ["name"] = "Garden", ["color"] = "green", ["order_index"] = 5, ["is_archived"] = true });
        var oldSite = Post("projects", new JsonObject { ["name"] = "Old site cleanup", ["color"] = "orange", ["order_index"] = 6, ["is_archived"] = true });
        mutations.AddRange([copy, photos, garden, oldSite]);
        mutations.Add(Post("sections", new JsonObject { ["name"] = "Review", ["project_id"] = work, ["order_index"] = 2 }));
        mutations.Add(Post("sections", new JsonObject { ["name"] = "Bookings", ["project_id"] = trip, ["order_index"] = 0 }));
        mutations.Add(Post("labels", new JsonObject { ["name"] = "waiting" }));
        mutations.Add(Post("labels", new JsonObject { ["name"] = "quick" }));
        foreach (var (title, offset) in new[] { ("Pull out the old beds", -3), ("Order compost", -2) })
        {
            var task = MutationCapture.NewTask(user, garden.RecordId, host.Today.AddDays(offset));
            task["title"] = title; task["child_order"] = 0;
            mutations.Add(Post("tasks", task));
        }
        var context = new FilterContext { Projects = System.Linq.Enumerable.ToList(host.Rows("projects")), Sections = System.Linq.Enumerable.ToList(host.Rows("sections")), Labels = System.Linq.Enumerable.ToList(host.Rows("labels")), UserId = user, Collaborators = [] };
        var errands = Post("saved_views", new JsonObject
        {
            ["name"] = "Errands this week", ["order_index"] = 1, ["layout"] = "list", ["grouping"] = "date", ["sort_by"] = "manual", ["include_completed"] = false,
            ["query_ast"] = FilterParser.ParseExpression("label:\"errand\" AND (today OR overdue OR next 7 days)", context).Document(),
        });
        mutations.Add(errands);
        mutations.Add(new Mutation { Table = "favorites", RecordId = "project:" + work, Method = Mutation.Post, Fields = new JsonObject { ["id"] = "project:" + work, ["user_id"] = user, ["order_index"] = 0 } });
        mutations.Add(new Mutation { Table = "favorites", RecordId = "view:" + errands.RecordId, Method = Mutation.Post, Fields = new JsonObject { ["id"] = "view:" + errands.RecordId, ["user_id"] = user, ["order_index"] = 1 } });
        host.CommitAsync(mutations).GetAwaiter().GetResult();
        return host;
    }
}
