using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Chrome;

public class CommandPaletteTests
{
    static GlobalSearch.Catalog Catalog()
    {
        var home = new JsonObject { ["id"] = "p1", ["name"] = "Home" };
        var tasks = new List<JsonObject>
        {
            new() { ["id"] = "t1", ["title"] = "Plan the garden", ["project_id"] = "p1", ["completed"] = false },
            new() { ["id"] = "t2", ["title"] = "Planned old thing", ["completed"] = true },
            new() { ["id"] = "t3", ["title"] = "Heading", ["is_heading"] = true },
        };
        return new GlobalSearch.Catalog { Tasks = tasks, Projects = [home], Labels = [new() { ["id"] = "l1", ["name"] = "errand" }], SavedViews = [new() { ["id"] = "v1", ["name"] = "High priority" }] };
    }

    static readonly PaletteCommand[] Commands = [new("task.new", "New task", "File", "Ctrl+N"), new("app.settings", "Settings", "File", "Ctrl+,")];

    [Fact]
    public void EmptyQueryListsDestinationsThenCommands()
    {
        var rows = CommandPalette.Rows(Catalog(), Commands, "");
        Assert.Equal("Today", rows[0].Title);
        Assert.Equal(["command-task.new", "command-app.settings"], rows.Where(r => r.Kind == SearchTargetKind.Command).Select(r => r.Id));
        Assert.DoesNotContain(rows, r => r.Kind == SearchTargetKind.Task);
    }

    [Fact]
    public void RecentSearchesComeFirst()
    {
        var catalog = Catalog(); catalog.RecentSearches = ["garden"];
        Assert.Equal(SearchTargetKind.Search, CommandPalette.Rows(catalog, Commands, "")[0].Kind);
    }

    [Fact]
    public void CommandsAreRankedWithTasksAndDestinations()
    {
        var rows = CommandPalette.Rows(Catalog(), Commands, "new");
        Assert.Equal("command-task.new", rows[0].Id);
        Assert.Equal("File · Ctrl+N", rows[0].Detail);
    }

    [Fact]
    public void TasksProjectsAndHeadings()
    {
        var rows = CommandPalette.Rows(Catalog(), Commands, "plan");
        Assert.Equal("task-t1", rows[0].Id);                       // active before completed
        Assert.Equal("Task · Home", rows[0].Detail);
        Assert.Contains(rows, r => r.Id == "task-t2" && r.Detail.StartsWith("Completed"));
        Assert.DoesNotContain(rows, r => r.Id == "task-t3");
        var home = CommandPalette.Rows(Catalog(), Commands, "home").First(r => r.Kind == SearchTargetKind.Destination);
        Assert.Equal("project:p1", home.Target); Assert.Equal("project", home.Symbol);
        Assert.Equal("filter", CommandPalette.Rows(Catalog(), Commands, "high").First(r => r.Kind == SearchTargetKind.Destination).Symbol);
    }

    [Fact]
    public void NothingMatches() => Assert.Empty(CommandPalette.Rows(Catalog(), Commands, "zzzzqq"));
}

public class ShortcutCatalogTests
{
    [Fact]
    public void GroupsByMenuAndAppendsListShortcuts()
    {
        var groups = ShortcutCatalog.Build([("Go", "Today", "Ctrl+2"), ("File", "New task", "Ctrl+N"), ("Edit", "Nothing", ""), ("Custom", "X", "Ctrl+9")]);
        Assert.Equal(["File", "Go", "Custom", "Task list"], groups.Select(g => g.Title));
        Assert.Contains(groups[^1].Entries, e => e.Keys == "Space");
    }
}

public class OnboardingTests
{
    const string Account = "11111111-2222-4333-8444-555555555555";

    [Fact]
    public void UuidV5MatchesKnownVector() =>
        // RFC 4122 appendix: namespace DNS, name "www.example.com".
        Assert.Equal("2ed6657d-e927-568b-95e1-2665a8aea6a2", Onboarding.UuidV5(Guid.Parse("6ba7b810-9dad-11d1-80b4-00c04fd430c8"), "www.example.com").ToString());

    [Fact]
    public void IdsAreStableAndDistinct()
    {
        var ids = Onboarding.StarterTaskIds(Account);
        Assert.Equal(6, ids.Distinct().Count());
        Assert.Equal(ids, Onboarding.StarterTaskIds(Account.ToUpperInvariant()));
        Assert.NotEqual(Onboarding.ProjectId(Account), Onboarding.ProjectId("other"));
        Assert.Equal(Onboarding.Key.Subtask, Onboarding.KeyForTask(ids[2].ToUpperInvariant(), Account));
    }

    [Fact]
    public void FlagRoundTripsAndKeepsOtherPreferences()
    {
        var prefs = new JsonObject { ["web"] = new JsonObject { ["theme"] = "x" }, ["onboarding"] = new JsonObject { ["tour"] = true } };
        var flag = Onboarding.Adding("windows", new Onboarding.Flag(SeededAt: "2026-01-01T00:00:00Z"));
        var written = Onboarding.Writing(flag, prefs);
        Assert.Equal("x", written.Obj("web")!.Str("theme"));
        Assert.True(written.Obj("onboarding")!.Bool("tour"));
        var read = Onboarding.FlagIn(written)!;
        Assert.Equal(["windows"], read.PlatformList); Assert.Equal("2026-01-01T00:00:00Z", read.SeededAt); Assert.False(read.Dismissed);
        Assert.Null(Onboarding.FlagIn(new JsonObject()));
    }

    [Fact]
    public void SeedCreatesProjectAndSixInsertOnlyTasks()
    {
        var plan = Onboarding.SeedMutations(Account, localMode: true, new DateOnly(2026, 12, 5), DateTimeOffset.Parse("2026-12-05T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture), new HashSet<Onboarding.Key> { Onboarding.Key.WorkingHours });
        Assert.Equal(7, plan.Count); Assert.All(plan, m => Assert.True(m.InsertOnly));
        Assert.Equal(Onboarding.ProjectId(Account), plan[0].RecordId);
        var hours = plan.Single(m => m.RecordId == Onboarding.TaskId(Account, Onboarding.Key.WorkingHours));
        Assert.True(hours.Fields.Bool("completed"));
        var reschedule = plan.Single(m => m.RecordId == Onboarding.TaskId(Account, Onboarding.Key.Reschedule));
        Assert.Equal("2026-12-05", reschedule.Fields.Str("due_date"));
        Assert.StartsWith("Sign in to sync", plan.Single(m => m.RecordId == Onboarding.TaskId(Account, Onboarding.Key.OtherDevice)).Fields.StrOr("title"));
        Assert.All(plan.Skip(1), m => Assert.Equal(Onboarding.ProjectId(Account), m.Fields.Str("project_id")));
    }

    [Fact]
    public void RulesTickTasks()
    {
        var all = Onboarding.Keys.ToHashSet();
        var today = new DateOnly(2026, 12, 5);
        var resched = new Mutation { Table = "tasks", Method = Mutation.Patch, RecordId = Onboarding.TaskId(Account, Onboarding.Key.Reschedule), Fields = new JsonObject { ["due_date"] = "2026-12-06" } };
        Assert.Equal([Onboarding.Key.Reschedule], Onboarding.Completions([resched], Account, all, today));
        resched.Fields["due_date"] = "2026-12-07";
        Assert.Empty(Onboarding.Completions([resched], Account, all, today));
        var sub = new Mutation { Table = "tasks", Method = Mutation.Post, RecordId = "new", Fields = new JsonObject { ["parent_id"] = "x" } };
        Assert.Equal([Onboarding.Key.Subtask], Onboarding.Completions([sub], Account, all, today));
        var hours = new Mutation { Table = "view_preferences", Method = Mutation.Post, RecordId = "planner", Fields = new JsonObject { ["working_hours"] = new JsonObject() } };
        Assert.Equal([Onboarding.Key.WorkingHours], Onboarding.Completions([hours], Account, all, today));
        Assert.Equal([Onboarding.Key.OtherDevice], Onboarding.Completions([], Account, all, today, ["windows", "ios"]));
        Assert.Empty(Onboarding.Completions([hours], Account, all.Where(k => k != Onboarding.Key.WorkingHours).ToHashSet(), today));
        Assert.True(Onboarding.QuickAddCounts("x", Account, ["due_date"])); Assert.False(Onboarding.QuickAddCounts("x", Account, ["project"]));
    }

    [Fact]
    public void QuickAddCalendarAndPhoneRules()
    {
        var all = Onboarding.Keys.ToHashSet();
        foreach (var group in new[] { "priority", "due_date", "due_time" })
            Assert.Equal([Onboarding.Key.AddTask], Onboarding.QuickAddCompletions("new", Account, [group], all));
        Assert.Empty(Onboarding.QuickAddCompletions("new", Account, ["labels", "project_id"], all));
        Assert.Empty(Onboarding.QuickAddCompletions(Onboarding.TaskId(Account, Onboarding.Key.Subtask), Account, ["priority"], all));
        Assert.Empty(Onboarding.QuickAddCompletions("new", Account, ["priority"], all.Where(k => k != Onboarding.Key.AddTask).ToHashSet()));
        Assert.Equal([Onboarding.Key.Calendar], Onboarding.CalendarCompletions(true, all));
        Assert.Empty(Onboarding.CalendarCompletions(false, all));
        Assert.True(Onboarding.OnPhoneToo(["ios", "windows"])); Assert.True(Onboarding.OnPhoneToo(["macos", "ios"]));
        Assert.False(Onboarding.OnPhoneToo(["windows", "macos"])); Assert.False(Onboarding.OnPhoneToo(["windows"]));
        Assert.DoesNotContain("not available", Onboarding.CopyFor(Onboarding.Key.Calendar, false).Note);
        Assert.Contains("Settings ▸ Calendars", Onboarding.CopyFor(Onboarding.Key.Calendar, false).Note);
        Assert.Contains("Planning", Onboarding.CopyFor(Onboarding.Key.WorkingHours, false).Note);
    }

    [Fact]
    public void OnlyAnEmptyAccountIsSeeded()
    {
        var starterProject = new JsonObject { ["id"] = Onboarding.ProjectId(Account).ToUpperInvariant() };
        var starterTask = new JsonObject { ["id"] = Onboarding.TaskId(Account, Onboarding.Key.AddTask) };
        Assert.False(Onboarding.HoldsEstablishedWork([], [], Account));
        Assert.False(Onboarding.HoldsEstablishedWork([starterProject], [starterTask], Account));
        Assert.True(Onboarding.HoldsEstablishedWork([new JsonObject { ["id"] = "mine" }], [], Account));
        Assert.True(Onboarding.HoldsEstablishedWork([], [new JsonObject { ["id"] = "mine" }], Account));
        Assert.Equal(Onboarding.Gate.Seed, Onboarding.GateFor(null, false));
        Assert.Equal(Onboarding.Gate.Skip, Onboarding.GateFor(null, true));
        Assert.Equal(Onboarding.Gate.Leave, Onboarding.GateFor(new Onboarding.Flag(), false));
        Assert.Equal(Onboarding.Gate.Leave, Onboarding.GateFor(Onboarding.SkippedFlag(), true));
        var skipped = Onboarding.SkippedFlag("windows");
        Assert.True(skipped.Skipped && skipped.Dismissed);
        Assert.True(Onboarding.FlagIn(Onboarding.Writing(skipped, null))!.Skipped);
        Assert.False(Onboarding.WorkingHoursSet(null));
        Assert.False(Onboarding.WorkingHoursSet(new JsonObject { ["working_hours"] = null }));
        Assert.True(Onboarding.WorkingHoursSet(new JsonObject { ["working_hours"] = new JsonObject() }));
    }

    [Fact]
    public void ToastsSayHowFarAlong()
    {
        Assert.Equal("Nice, that's how you add tasks. 1 of 6 done.", Onboarding.ToastLine(Onboarding.Key.AddTask, 1));
        Assert.Equal("Your working hours are set. 5 of 6 done.", Onboarding.ToastLine(Onboarding.Key.WorkingHours, 5));
        Assert.Equal("You're all set. 6 of 6 done.", Onboarding.ToastLine(Onboarding.Key.Calendar, 6));
    }

    [Fact]
    public void ProgressReadsCompletedStarterTasks()
    {
        var done = new JsonObject { ["id"] = Onboarding.TaskId(Account, Onboarding.Key.AddTask), ["completed"] = true };
        var other = new JsonObject { ["id"] = "zzz", ["completed"] = true };
        var p = Onboarding.ProgressOf([done, other], Account);
        Assert.Equal(1, p.Count); Assert.False(p.Finished); Assert.Equal(6, p.Total);
    }
}

public class LocalTransferTests
{
    const string Local = "00000000-0000-4000-8000-000000000000", Account = "aaaaaaaa-0000-4000-8000-000000000001";

    [Fact]
    public void CopiesWithFreshIdsAndSkipsStarter()
    {
        var snap = new Snapshot();
        var starter = Onboarding.ProjectId(Local);
        snap.Tables["projects"] = [new() { ["id"] = "p1", ["name"] = "Home" }, new() { ["id"] = starter, ["name"] = "Get to know Taskfold" }];
        snap.Tables["sections"] = [new() { ["id"] = "s1", ["project_id"] = "p1", ["name"] = "A" }];
        snap.Tables["labels"] = [new() { ["id"] = "l1", ["name"] = "errand" }, new() { ["id"] = "l2", ["name"] = "dup" }];
        snap.Tables["tasks"] =
        [
            new() { ["id"] = "child", ["parent_id"] = "parent", ["project_id"] = "p1", ["title"] = "c", ["labels"] = new JsonArray("l1", "l2") },
            new() { ["id"] = "parent", ["project_id"] = "p1", ["section_id"] = "s1", ["title"] = "p" },
            new() { ["id"] = Onboarding.TaskId(Local, Onboarding.Key.AddTask), ["project_id"] = starter, ["title"] = "starter" },
        ];
        var n = 0;
        var plan = LocalWorkspaceTransfer.Plan(snap, Local, Account, new Dictionary<string, string> { ["dup"] = "existing-dup" }, () => "id" + ++n);
        Assert.Equal(2, plan.TaskCount); Assert.Equal(1, plan.ProjectCount); Assert.Equal("2 tasks and 1 project", plan.Summary);
        Assert.All(plan.Mutations, m => { Assert.Equal(Mutation.Post, m.Method); Assert.Equal(Account, m.Fields.Str("user_id")); Assert.StartsWith("id", m.RecordId); });
        var tasks = plan.Mutations.Where(m => m.Table == "tasks").ToList();
        Assert.Equal("p", tasks[0].Fields.Str("title"));       // parents first
        var parentId = tasks[0].RecordId;
        Assert.Equal(parentId, tasks[1].Fields.Str("parent_id"));
        var projectId = plan.Mutations.Single(m => m.Table == "projects").RecordId;
        Assert.Equal(projectId, tasks[0].Fields.Str("project_id"));
        Assert.Equal(plan.Mutations.Single(m => m.Table == "sections").RecordId, tasks[0].Fields.Str("section_id"));
        var labelId = plan.Mutations.Single(m => m.Table == "labels").RecordId;
        Assert.Equal([labelId, "existing-dup"], tasks[1].Fields.Strings("labels"));
        Assert.Single(plan.Mutations, m => m.Table == "labels");
    }

    [Fact]
    public void EmptyWhenOnlyStarterRows()
    {
        var snap = new Snapshot();
        snap.Tables["projects"] = [new() { ["id"] = Onboarding.ProjectId(Local) }];
        Assert.True(LocalWorkspaceTransfer.Plan(snap, Local, Account).IsEmpty);
        Assert.Equal("1 task", new LocalWorkspaceTransfer { TaskCount = 1 }.Summary);
    }
}

public class PreferenceEditsTests
{
    [Fact]
    public void WorkingHoursCreateAndKeepExtensions()
    {
        var created = PreferenceEdits.WorkingHoursRow(null, "acc", new WorkingHours(480, 960, [2, 3]))!;
        Assert.Equal("planner", created.Str("id")); Assert.Equal(480, created.Obj("working_hours")!.Int("start"));
        created["working_hours"]!["ext"] = "keep";
        var changed = PreferenceEdits.WorkingHoursRow(created, "acc", new WorkingHours(500, 960, [2]))!;
        Assert.Equal("keep", changed.Obj("working_hours")!.Str("ext")); Assert.Equal(500, PreferenceEdits.ReadWorkingHours(changed)!.Start);
        var unsupported = new JsonObject { ["working_hours"] = new JsonObject { ["version"] = 9 } };
        Assert.Null(PreferenceEdits.WorkingHoursRow(unsupported, "acc", new WorkingHours())); Assert.Null(PreferenceEdits.ReadWorkingHours(unsupported));
        Assert.Equal(540, PreferenceEdits.ReadWorkingHours(null)!.Start);
    }

    [Fact]
    public void DateWords()
    {
        var row = PreferenceEdits.DateWordsRow(null, "acc", "weekend", 6)!;
        Assert.Equal("dates", row.Str("id")); Assert.Equal(6, PreferenceEdits.ReadDateWords(row)!.Weekend); Assert.Equal(2, PreferenceEdits.ReadDateWords(row)!.NextWeek);
        Assert.Null(PreferenceEdits.DateWordsRow(null, "acc", "weekend", 9));
        Assert.Null(PreferenceEdits.DateWordsRow(null, "acc", "nope", 3));
        Assert.Equal("Sunday", PreferenceEdits.WeekdayName(1));
    }

    [Fact]
    public void DateWordDaysFollowTheSavedPreferences()
    {
        var sunday = new DateOnly(2026, 12, 13); // a Sunday
        Assert.Equal(new DateOnly(2026, 12, 19), PreferenceEdits.DateWordDay(null, "this weekend", sunday));   // defaults: Saturday
        Assert.Equal(new DateOnly(2026, 12, 14), PreferenceEdits.DateWordDay(null, "next week", sunday));      // defaults: Monday
        var row = PreferenceEdits.DateWordsRow(PreferenceEdits.DateWordsRow(null, "acc", "weekend", 6), "acc", "next_week", 4)!; // Friday, Wednesday
        Assert.Equal(new DateOnly(2026, 12, 18), PreferenceEdits.DateWordDay(row, "this weekend", sunday));
        Assert.Equal(new DateOnly(2026, 12, 16), PreferenceEdits.DateWordDay(row, "next week", sunday));
        var friday = new DateOnly(2026, 12, 18);
        Assert.Equal(friday, PreferenceEdits.DateWordDay(row, "this weekend", friday));                         // the weekend may be today
        Assert.Equal(new DateOnly(2026, 12, 23), PreferenceEdits.DateWordDay(row, "next week", new DateOnly(2026, 12, 16))); // next week is never today
        Assert.Null(PreferenceEdits.DateWordDay(row, "someday", sunday));
        var unsupported = new JsonObject { ["id"] = "dates", ["date_preferences"] = new JsonObject { ["version"] = 9 } };
        Assert.Null(PreferenceEdits.DateWordDay(unsupported, "next week", sunday));
    }

    [Fact]
    public void ProfileRows()
    {
        var created = PreferenceEdits.ProfileRow(null, "acc", " Sam ");
        Assert.Equal("acc", created.Str("id")); Assert.Equal("Sam", created.Str("display_name"));
        var cleared = PreferenceEdits.ProfileRow(new JsonObject { ["id"] = "acc", ["avatar_url"] = "x" }, "acc", clearAvatar: true);
        Assert.Null(cleared.Str("avatar_url"));
        var flagged = PreferenceEdits.ProfileWithFlag(new JsonObject { ["id"] = "acc", ["preferences"] = new JsonObject { ["a"] = 1 } }, "acc", new Onboarding.Flag(Dismissed: true));
        Assert.Equal(1, flagged.Obj("preferences")!.Int("a")); Assert.True(Onboarding.FlagIn(flagged["preferences"])!.Dismissed);
    }
}

public class SavedAccentsTests
{
    [Fact]
    public void NormalizeAddRemove()
    {
        Assert.Equal("#AABBCC", SavedAccents.Normalize("abc")); Assert.Equal("#112233", SavedAccents.Normalize("#112233")); Assert.Null(SavedAccents.Normalize("12345g")); Assert.Null(SavedAccents.Normalize(null));
        var s = SavedAccents.Adding(null, "#111111"); s = SavedAccents.Adding(s, "222222"); s = SavedAccents.Adding(s, "#111111");
        Assert.Equal("#111111,#222222", s);
        Assert.Equal("#111111", SavedAccents.Removing(s, "#222222"));
        Assert.Equal("custom:111111", SavedAccents.AccentFor("#111111"));
        var many = ""; for (var i = 0; i < 30; i++) many = SavedAccents.Adding(many, i.ToString("X6"));
        Assert.Equal(24, SavedAccents.Parse(many).Count);
    }
}

public class RecoveryVaultTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "tf-recovery-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    sealed class Memory : ISecretVault
    {
        public Dictionary<string, string> Values = new();
        public string? Get(string key) => Values.GetValueOrDefault(key);
        public void Set(string key, string value) => Values[key] = value;
        public bool Remove(string key) => Values.Remove(key);
    }

    sealed class Clock(DateTimeOffset start) : TimeProvider { public DateTimeOffset Now = start; public override DateTimeOffset GetUtcNow() => Now; }

    static Snapshot Snap(int tasks)
    {
        var s = new Snapshot();
        s.Tables["tasks"] = Enumerable.Range(0, tasks).Select(i => new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["user_id"] = "acc", ["title"] = "t" + i, ["completed"] = false, ["priority"] = 4 }).ToList();
        return s;
    }

    [Fact]
    public void SavesEncryptedAndReadsBack()
    {
        var keys = new Memory(); var clock = new Clock(DateTimeOffset.Parse("2026-12-05T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var vault = new RecoveryVault(_dir, keys, "acc", clock);
        var snap = Snap(3);
        // A long, distinctive title: random cipher bytes hold a two-letter string like "t1" by chance every few hundred runs.
        const string secret = "Plaintext title that must never be readable on disk";
        snap.Tables["tasks"][1]["title"] = secret;
        var entry = vault.Save(snap);
        Assert.Equal(3, entry.Records); Assert.Equal("Manual", entry.Kind);
        var stored = File.ReadAllBytes(entry.Path);
        Assert.DoesNotContain(secret, System.Text.Encoding.UTF8.GetString(stored));
        Assert.DoesNotContain("\"title\"", System.Text.Encoding.UTF8.GetString(stored));
        Assert.Equal(3, vault.Open(entry).Tables["tasks"].Count);
        keys.Values.Clear(); keys.Set("recovery.key.acc", Convert.ToBase64String(RecoveryCrypto.NewKey()));
        Assert.Throws<BackupFailure>(() => vault.Open(entry));
    }

    [Fact]
    public void KeepsTwentyNewestAndKnowsWhenDailyIsDue()
    {
        var clock = new Clock(DateTimeOffset.Parse("2026-12-05T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var vault = new RecoveryVault(_dir, new Memory(), "acc", clock);
        Assert.True(vault.DailyDue());
        for (var i = 0; i < 23; i++) { vault.Save(Snap(1), "Daily"); clock.Now = clock.Now.AddMinutes(30); }
        var entries = vault.Entries();
        Assert.Equal(20, entries.Count);
        Assert.True(entries[0].CreatedAt > entries[^1].CreatedAt);
        Assert.False(vault.DailyDue());
        clock.Now = clock.Now.AddHours(25);
        Assert.True(vault.DailyDue());
        vault.Erase();
        Assert.Empty(vault.Entries());
    }

    [Fact]
    public void DailyCopiesNeverPushOutManualOrBeforeRestoreCopies()
    {
        var clock = new Clock(DateTimeOffset.Parse("2026-12-05T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var vault = new RecoveryVault(_dir, new Memory(), "acc", clock);
        vault.Save(Snap(5), "Manual"); clock.Now = clock.Now.AddHours(1);
        vault.Save(Snap(5), "Before restore"); clock.Now = clock.Now.AddHours(1);
        for (var i = 0; i < 30; i++) { vault.Save(Snap(5), "Daily"); clock.Now = clock.Now.AddDays(1); }
        var entries = vault.Entries();
        Assert.Equal(20, entries.Count(e => e.Kind == "Daily"));
        Assert.Single(entries, e => e.Kind == "Manual");
        Assert.Single(entries, e => e.Kind == "Before restore");
    }

    [Fact]
    public void ACollapsedWorkspaceDoesNotRotateOutTheGoodHistory()
    {
        var clock = new Clock(DateTimeOffset.Parse("2026-12-05T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var vault = new RecoveryVault(_dir, new Memory(), "acc", clock);
        for (var i = 0; i < 20; i++) { vault.Save(Snap(40), "Daily"); clock.Now = clock.Now.AddDays(1); }
        for (var i = 0; i < 20; i++) { vault.Save(Snap(1), "Daily"); clock.Now = clock.Now.AddDays(1); }
        var entries = vault.Entries();
        Assert.Equal(20 + RecoveryVault.CollapseGuard, entries.Count);
        Assert.Equal(RecoveryVault.CollapseGuard, entries.Count(e => e.Records == 40));
    }
}

public class PrivacyFactsTests
{
    [Fact]
    public void ItemsAreComplete()
    {
        Assert.Equal(PrivacyFacts.Items.Count, PrivacyFacts.Items.Select(i => i.Id).Distinct().Count());
        Assert.All(PrivacyFacts.Items, i => { Assert.NotEmpty(i.Title); Assert.NotEmpty(i.Summary); Assert.NotEmpty(i.Points); });
        Assert.All(PrivacyFacts.Controls, c => Assert.NotEmpty(c.Detail));
        Assert.Equal("Not collected", PrivacyFacts.Label(PrivacyFacts.Location.None));
    }
}
