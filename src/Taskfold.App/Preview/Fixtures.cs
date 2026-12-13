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
        Row("saved_views", new JsonObject { ["name"] = "High priority", ["query_ast"] = FilterParser.ParseExpression("p1 | p2", new FilterContext()).Document(), ["order_index"] = 0 });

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
        Task("Tighten the hero headline", 0, work, section: design, parent: review);
        Task("Check alt text", 0, work, section: design, parent: review, done: true);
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

    // ---- Daily: habits, history, hours and goals (added for the Daily screens) ----

    /// <summary>The standard fixture plus working hours, goals, completion history and three habits.</summary>
    public static AppHost DailyHost(string directory)
    {
        var host = Host(directory);
        AddDaily(host);
        return host;
    }

    public static void AddDaily(AppHost host)
    {
        var user = AppHost.LocalUserId;
        var today = host.Today;
        var mutations = new System.Collections.Generic.List<Mutation>();
        var tasks = new System.Collections.Generic.List<JsonObject>();
        void Insert(string table, JsonObject row) { row["user_id"] = user; mutations.Add(new Mutation { Table = table, RecordId = row.Id(), Method = Mutation.Post, Fields = row }); }

        // Working hours (every day, so the ring has capacity whatever day the previews run) and goals.
        var hours = new WorkingHours(540, 1050, new[] { 1, 2, 3, 4, 5, 6, 7 });
        var goals = new MomentumGoals(host.ZoneId) { DailyTarget = 3, WeeklyTarget = 15, ActiveWeekdays = new System.Collections.Generic.HashSet<int> { 1, 2, 3, 4, 5, 6, 7 } };
        Insert("view_preferences", new JsonObject { ["id"] = "planner", ["working_hours"] = hours.Document() });
        Insert("view_preferences", new JsonObject { ["id"] = "insights", ["productivity_goals"] = goals.Document() });

        // Completion history: a streak ending yesterday, a gap, and one earlier run.
        var projects = host.Rows("projects").Select(p => p.Id()).ToList();
        int[] perDay = { 4, 3, 3, 5, 3, 4, 0, 2, 3, 0, 4, 3, 3, 1, 5, 3, 0, 2 };
        for (var back = 1; back <= perDay.Length; back++)
            for (var k = 0; k < perDay[back - 1]; k++)
            {
                var row = MutationCapture.NewTask(user, projects[(back + k) % projects.Count], today.AddDays(-back));
                row["title"] = "Finished " + back + "." + k; row["priority"] = 4; row["completed"] = true;
                var when = new DateTimeOffset(today.AddDays(-back).ToDateTime(new TimeOnly(9 + k * 2, 15)), host.Zone.GetUtcOffset(today.AddDays(-back).ToDateTime(new TimeOnly(9, 0))));
                row["completed_at"] = Wire.Instant(when); row["duration_minutes"] = 30;
                Insert("tasks", row);
            }
        // Today: a few estimated tasks already done so the ring shows done and open segments.
        foreach (var (title, minutes, project) in new[] { ("Outline the newsletter", 45, projects[0]), ("Reply to the printer", 30, projects[0]), ("Sort the receipts", 20, projects[1]) })
        {
            var row = MutationCapture.NewTask(user, project, today);
            row["title"] = title; row["priority"] = 4; row["completed"] = true; row["completed_at"] = Wire.Instant(DateTimeOffset.UtcNow.AddMinutes(-20)); row["duration_minutes"] = minutes;
            Insert("tasks", row);
        }

        // Habits: a repeating task whose earlier occurrences are completed rows of the same series.
        var habitRows = new System.Collections.Generic.List<JsonObject>();
        string Habit(string title, JsonObject pattern, int[] doneBack, bool doneToday)
        {
            var root = MutationCapture.NewTask(user, null, doneToday ? today.AddDays(1) : today);
            root["title"] = title; root["priority"] = 4; root["is_recurring"] = true; root["recurrence_pattern"] = pattern;
            Insert("tasks", root); habitRows.Add(root);
            foreach (var back in doneBack)
            {
                var occ = MutationCapture.NewTask(user, null, today.AddDays(-back));
                occ["title"] = title; occ["priority"] = 4; occ["is_recurring"] = true; occ["recurrence_pattern"] = pattern.DeepClone(); occ["recurrence_parent_id"] = root.Id();
                occ["completed"] = true; occ["completed_at"] = Wire.Instant(DateTimeOffset.UtcNow.AddDays(-back).AddHours(-2));
                Insert("tasks", occ);
            }
            return root.Id();
        }
        Habit("Read 20 pages", new JsonObject { ["type"] = "daily", ["interval"] = 1 }, new[] { 1, 2, 3, 4, 5, 6, 8, 9, 10, 11, 12, 13, 15, 16, 20, 21, 22, 23, 24 }, false);
        Habit("Stretch for ten minutes", new JsonObject { ["type"] = "weekly", ["interval"] = 1, ["daysOfWeek"] = new JsonArray(1, 2, 3, 4, 5) }, new[] { 1, 2, 4, 5, 7, 8, 9, 14, 15, 16, 21, 22, 23 }, false);
        Habit("Write in the journal", new JsonObject { ["type"] = "daily", ["interval"] = 1 }, new[] { 0, 1, 2, 3, 6, 7, 10, 14, 17 }, true);
        host.CommitAsync(mutations).GetAwaiter().GetResult();

        var all = host.Rows("tasks").ToList();
        var tracked = new System.Collections.Generic.List<Mutation>();
        var ids = new System.Collections.Generic.List<string>();
        foreach (var root in habitRows)
        {
            var current = host.Rows("view_orders");
            var m = Habits.SetTracked(host.Find("tasks", root.Id())!, true, all, current, user, Views.Daily.DailyServices.HabitRules);
            host.CommitAsync(m).GetAwaiter().GetResult();
        }
        ActivityFixtures.SeedFromCompletions(host);
    }

    /// <summary>Completes every task due today (for the "day done" screen).</summary>
    public static void CompleteToday(AppHost host)
    {
        var today = Wire.Day(host.Today);
        var edits = new System.Collections.Generic.List<Mutation>();
        foreach (var t in host.Rows("tasks").Where(t => !Row.Completed(t) && Row.MayComplete(t) && string.Compare(t.StrOr("due_date"), today, StringComparison.Ordinal) <= 0 && t.StrOr("due_date").Length > 0))
            edits.Add(MutationCapture.ForPatch("tasks", t, new JsonObject { ["completed"] = true, ["completed_at"] = Wire.Instant(DateTimeOffset.UtcNow) }));
        host.CommitAsync(edits).GetAwaiter().GetResult();
    }
    /// <summary>Completes every open task that has no project, so the Inbox is empty (for the empty-state screens).</summary>
    public static void CompleteInbox(AppHost host)
    {
        var edits = new System.Collections.Generic.List<Mutation>();
        foreach (var t in host.Rows("tasks").Where(t => !Row.Completed(t) && Row.MayComplete(t) && t.StrOr("project_id").Length == 0))
            edits.Add(MutationCapture.ForPatch("tasks", t, new JsonObject { ["completed"] = true, ["completed_at"] = Wire.Instant(DateTimeOffset.UtcNow) }));
        host.CommitAsync(edits).GetAwaiter().GetResult();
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
    /// <summary>One very full day: <paramref name="count"/> multi-line tasks due today (fictional), for a column taller than the window.</summary>
    public static void AddCrowdedDay(AppHost host, int count = 14)
    {
        var mutations = new System.Collections.Generic.List<Mutation>();
        for (var i = 0; i < count; i++)
        {
            var row = MutationCapture.NewTask(AppHost.LocalUserId, null, host.Today);
            row["title"] = $"Crowded day task {i + 1}: confirm the venue booking, the catering order and the guest list with the whole planning group";
            row["priority"] = 3; row["child_order"] = 900 + i;
            row["created_at"] = Wire.Instant(DateTimeOffset.UtcNow.AddMinutes(900 + i));
            mutations.Add(new Mutation { Table = "tasks", RecordId = row.Id(), Method = Mutation.Post, Fields = row });
        }
        host.CommitAsync(mutations).GetAwaiter().GetResult();
    }

    public static void SetLayout(AppHost host, TaskScope scope, string layout)
    {
        var m = ViewPreferences.Set(scope, "layout", layout, host.UserId, host.Rows("saved_views").ToList(), host.Rows("view_preferences").ToList());
        if (m is not null) host.CommitAsync([m]).GetAwaiter().GetResult();
    }
}
