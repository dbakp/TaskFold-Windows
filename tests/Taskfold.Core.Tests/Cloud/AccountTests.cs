using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class OnboardingTests
{
    const string Account = "11111111-2222-4333-8444-555555555555";
    static readonly DateOnly Today = new(2027, 1, 15);
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2027-01-15T10:00:00Z");
    static readonly HashSet<Onboarding.Key> All = Onboarding.Keys.ToHashSet();

    static List<Onboarding.Key> Done(Onboarding.Event ev, ISet<Onboarding.Key>? open = null) => Onboarding.Completions(ev, Account, open ?? All, Today);

    [Fact]
    public void UuidV5MatchesTheRfcVector()
        => Assert.Equal("2ed6657d-e927-568b-95e1-2665a8aea6a2", Onboarding.UuidV5("6ba7b810-9dad-11d1-80b4-00c04fd430c8", "www.example.com"));

    [Fact]
    public void IdsAreDeterministicPerAccountAndDistinct()
    {
        var ids = Onboarding.StarterTaskIds(Account);
        Assert.Equal(ids, Onboarding.StarterTaskIds(Account.ToUpperInvariant()));
        Assert.Equal(6, ids.Distinct().Count());
        Assert.DoesNotContain(Onboarding.ProjectId(Account), ids);
        Assert.NotEqual(Onboarding.ProjectId(Account), Onboarding.ProjectId("local"));
        Assert.Equal('5', Onboarding.ProjectId(Account)[14]);
        Assert.Equal(Onboarding.Key.Subtask, Onboarding.KeyForTask(Onboarding.TaskId(Account, Onboarding.Key.Subtask).ToUpperInvariant(), Account));
    }

    [Fact]
    public void SeedingTwiceWritesTheSameRowsCreateOnly()
    {
        foreach (var platform in new[] { Onboarding.Platform.Mac, Onboarding.Platform.Ios })
        {
            var first = Onboarding.SeedMutations(Account, platform, false, Today, Now);
            var second = Onboarding.SeedMutations(Account, platform, false, Today, Now);
            Assert.Equal(first.Select(c => c.RecordId), second.Select(c => c.RecordId));
            Assert.Equal(7, first.Count);
            Assert.All(first, c => { Assert.Equal("POST", c.Method); Assert.True(c.InsertOnly); });
        }
        Assert.Equal(Onboarding.SeedMutations(Account, Onboarding.Platform.Mac, false, Today, Now).Select(c => c.RecordId),
                     Onboarding.SeedMutations(Account, Onboarding.Platform.Ios, false, Today, Now).Select(c => c.RecordId));
    }

    [Fact]
    public void SeedShapeAndBlueProject()
    {
        var plan = Onboarding.SeedMutations(Account, Onboarding.Platform.Mac, false, Today, Now, new HashSet<Onboarding.Key> { Onboarding.Key.WorkingHours });
        var project = plan[0];
        Assert.Equal("projects", project.Table);
        Assert.Equal("Get to know Taskfold", project.Fields.Str("name"));
        Assert.Equal("#3b82f6", project.Fields.Str("color"));
        var tasks = plan.Skip(1).ToList();
        Assert.All(tasks, t => { Assert.Equal(project.RecordId, t.Fields.Str("project_id")); Assert.Equal(Account, t.Fields.Str("user_id")); });
        Assert.Equal(new[] { "Add your first task", "Drag this task to tomorrow", "Open this task and add a subtask", "Set your working hours", "Connect your calendar", "Get Taskfold on iPhone" }, tasks.Select(t => t.Fields.Str("title")));
        var dated = tasks.Where(t => !t.Fields.IsNull("due_date")).ToList();
        Assert.Single(dated);
        Assert.Equal(Onboarding.TaskId(Account, Onboarding.Key.Reschedule), dated[0].RecordId);
        Assert.Equal("2027-01-15", dated[0].Fields.Str("due_date"));
        Assert.Equal(new[] { Onboarding.TaskId(Account, Onboarding.Key.WorkingHours) }, tasks.Where(t => t.Fields.Bool("completed")).Select(t => t.RecordId));
        var stamps = tasks.Select(t => t.Fields.Str("created_at")!).ToList();
        Assert.Equal(stamps.OrderByDescending(x => x, StringComparer.Ordinal), stamps);
    }

    [Fact]
    public void PlatformWordingAndLocalVariant()
    {
        Assert.Contains("⌘N", Onboarding.CopyFor(Onboarding.Key.AddTask, Onboarding.Platform.Mac, false).Note);
        Assert.Contains("Tap +", Onboarding.CopyFor(Onboarding.Key.AddTask, Onboarding.Platform.Ios, false).Note);
        Assert.Equal("Get Taskfold on iPhone", Onboarding.CopyFor(Onboarding.Key.OtherDevice, Onboarding.Platform.Mac, false).Title);
        Assert.Equal("Sign in to sync with iPhone", Onboarding.CopyFor(Onboarding.Key.OtherDevice, Onboarding.Platform.Mac, true).Title);
        Assert.Equal("Get Taskfold on Mac", Onboarding.CopyFor(Onboarding.Key.OtherDevice, Onboarding.Platform.Ios, false).Title);
        Assert.Equal(Onboarding.CopyFor(Onboarding.Key.AddTask, Onboarding.Platform.Mac, false).Title, Onboarding.CopyFor(Onboarding.Key.AddTask, Onboarding.Platform.Ios, false).Title);
    }

    [Fact]
    public void FlagRoundTripKeepsOtherPreferences()
    {
        var prefs = new JsonObject { ["theme"] = "dark", ["onboarding"] = new JsonObject { ["tips"] = true } };
        Assert.Null(Onboarding.FlagIn(prefs)); Assert.Null(Onboarding.FlagIn(null)); Assert.Null(Onboarding.FlagIn(new JsonObject()));
        var flag = new Onboarding.Flag(SeededAt: "2026-11-20T10:00:00Z", Platforms: ["macos"]);
        var written = Onboarding.Writing(flag, prefs);
        Assert.Equal("dark", written.Str("theme"));
        Assert.True(written.Obj("onboarding")!.Bool("tips"));
        Assert.Equal(flag.Document().ToJsonString(), Onboarding.FlagIn(written)!.Document().ToJsonString());
        flag = flag with { Dismissed = true };
        flag = Onboarding.Adding(Onboarding.Platform.Ios, flag);
        flag = Onboarding.Adding(Onboarding.Platform.Ios, flag);
        Assert.Equal(new[] { "ios", "macos" }, flag.PlatformList);
        Assert.NotNull(Onboarding.FlagIn(Onboarding.Writing(flag, null)));
        var skipped = new Onboarding.Flag(Dismissed: true, Skipped: true);
        Assert.True(Onboarding.FlagIn(Onboarding.Writing(skipped, null))!.Skipped);
        Assert.Equal("""{"version":1,"dismissed":false,"platforms":[]}""", new Onboarding.Flag().Document().ToJsonString());
    }

    [Fact]
    public void FlagWritesInsertOrPatchTheProfileRow()
    {
        var flag = new Onboarding.Flag(SeededAt: "2027-01-15T10:00:00Z");
        var insert = Onboarding.FlagWrite(Account, null, flag);
        Assert.Equal("POST", insert.Method);
        Assert.True(insert.InsertOnly);
        Assert.Equal(new[] { "id", "preferences", "user_id" }, insert.Fields.Select(p => p.Key).OrderBy(x => x, StringComparer.Ordinal));
        var profile = new JsonObject { ["id"] = "profile-1", ["user_id"] = Account, ["preferences"] = new JsonObject { ["theme"] = "dark" } };
        var patch = Onboarding.FlagWrite(Account, profile, flag);
        Assert.Equal("PATCH", patch.Method);
        Assert.Equal("profile-1", patch.RecordId);
        Assert.Equal("""{"theme":"dark"}""", patch.Baseline!.Obj("preferences")!.ToJsonString());
        Assert.Equal("dark", patch.Fields.Obj("preferences")!.Str("theme"));
    }

    [Fact]
    public void ProgressReadsManualAndAutomaticCompletionAlike()
    {
        var rows = Onboarding.SeedMutations(Account, Onboarding.Platform.Mac, false, Today, Now).Skip(1).Select(c => c.Fields.Clone()).ToList();
        Assert.Equal(0, Onboarding.ProgressOf(rows, Account).Count);
        rows[0]["completed"] = true; rows[3]["completed"] = true;
        var other = new JsonObject { ["id"] = "someone-else", ["completed"] = true };
        var p = Onboarding.ProgressOf(rows.Append(other), Account);
        Assert.Equal(new HashSet<Onboarding.Key> { Onboarding.Key.AddTask, Onboarding.Key.WorkingHours }, p.Done);
        Assert.False(p.Finished);
        foreach (var r in rows) r["completed"] = true;
        Assert.True(Onboarding.ProgressOf(rows, Account).Finished);
    }

    [Fact]
    public void QuickAddNeedsADatePriorityOrTime()
    {
        Assert.Equal([Onboarding.Key.AddTask], Done(new Onboarding.Event.QuickAdd("x", ["due_date"])));
        Assert.Equal([Onboarding.Key.AddTask], Done(new Onboarding.Event.QuickAdd("x", ["priority", "labels"])));
        Assert.Equal([Onboarding.Key.AddTask], Done(new Onboarding.Event.QuickAdd("x", ["due_time"])));
        Assert.Empty(Done(new Onboarding.Event.QuickAdd("x", [])));
        Assert.Empty(Done(new Onboarding.Event.QuickAdd("x", ["labels", "project_id"])));
        Assert.Empty(Done(new Onboarding.Event.QuickAdd(Onboarding.TaskId(Account, Onboarding.Key.Calendar), ["priority"])));
        Assert.Empty(Done(new Onboarding.Event.QuickAdd("x", ["priority"]), new HashSet<Onboarding.Key> { Onboarding.Key.Subtask }));
    }

    [Fact]
    public void RescheduleNeedsTheStarterTaskMovedToTomorrow()
    {
        var id = Onboarding.TaskId(Account, Onboarding.Key.Reschedule);
        static Onboarding.Event Patch(string id, string day) => new Onboarding.Event.Mutations([new Mutation { Table = "tasks", RecordId = id, Method = "PATCH", Fields = new JsonObject { ["due_date"] = day } }]);
        Assert.Equal([Onboarding.Key.Reschedule], Done(Patch(id, "2027-01-16")));
        Assert.Equal([Onboarding.Key.Reschedule], Done(Patch(id.ToUpperInvariant(), "2027-01-16")));
        Assert.Empty(Done(Patch(id, "2000-01-01")));
        Assert.Empty(Done(Patch("other", "2027-01-16")));
        Assert.Empty(Done(new Onboarding.Event.Mutations([new Mutation { Table = "tasks", RecordId = id, Method = "PATCH", Fields = new JsonObject { ["title"] = "x" } }])));
    }

    [Fact]
    public void SubtaskNeedsANewChildRow()
    {
        static Onboarding.Event Post(string id, string? parent)
        {
            var f = new JsonObject { ["title"] = "Step" };
            if (parent is not null) f["parent_id"] = parent;
            return new Onboarding.Event.Mutations([new Mutation { Table = "tasks", RecordId = id, Method = "POST", Fields = f }]);
        }
        Assert.Equal([Onboarding.Key.Subtask], Done(Post("new", "p")));
        Assert.Empty(Done(Post("new", null)));
        Assert.Empty(Done(Post("new", "")));
        Assert.Empty(Done(new Onboarding.Event.Mutations([new Mutation { Table = "tasks", RecordId = "c", Method = "PATCH", Fields = new JsonObject { ["parent_id"] = "p" } }])));
    }

    [Fact]
    public void WorkingHoursCalendarAndOtherDevice()
    {
        static Mutation Prefs(string id, string method, string field) => new() { Table = "view_preferences", RecordId = id, Method = method, Fields = new JsonObject { [field] = new JsonObject() } };
        Assert.Equal([Onboarding.Key.WorkingHours], Done(new Onboarding.Event.Mutations([Prefs("planner", "POST", "working_hours")])));
        Assert.Equal([Onboarding.Key.WorkingHours], Done(new Onboarding.Event.Mutations([Prefs("planner", "PATCH", "working_hours")])));
        Assert.Empty(Done(new Onboarding.Event.Mutations([Prefs("today", "PATCH", "working_hours")])));
        Assert.Empty(Done(new Onboarding.Event.Mutations([Prefs("planner", "PATCH", "date_preferences")])));
        Assert.Equal([Onboarding.Key.WorkingHours], Done(new Onboarding.Event.SetupSaved()));
        Assert.Empty(Done(new Onboarding.Event.SetupSaved(), new HashSet<Onboarding.Key> { Onboarding.Key.Calendar }));
        Assert.Equal([Onboarding.Key.Calendar], Done(new Onboarding.Event.CalendarConnected()));
        Assert.Empty(Done(new Onboarding.Event.CalendarConnected(), new HashSet<Onboarding.Key>()));
        Assert.Empty(Done(new Onboarding.Event.Platforms(["macos"])));
        Assert.Empty(Done(new Onboarding.Event.Platforms(["ios"])));
        Assert.Equal([Onboarding.Key.OtherDevice], Done(new Onboarding.Event.Platforms(["ios", "macos"])));
    }

    [Fact]
    public void ProfileNameChangeAndDraft()
    {
        var profile = new JsonObject { ["id"] = "p", ["user_id"] = Account, ["display_name"] = "Ada" };
        var patch = AccountProfile.NameChange(Account, profile, "Ada L", Now);
        Assert.Equal("PATCH", patch.Method);
        Assert.Equal("""{"display_name":"Ada L","updated_at":"2027-01-15T10:00:00Z"}""", patch.Fields.ToJsonString());
        Assert.Equal("""{"display_name":"Ada","updated_at":null}""", patch.Baseline!.ToJsonString());
        var insert = AccountProfile.NameChange(Account, null, "Ada", Now);
        Assert.Equal("POST", insert.Method);
        Assert.False(insert.InsertOnly);
        Assert.Equal(Account, insert.Fields.Str("user_id"));
        Assert.Equal("https://example.test/a.png", AccountProfile.AvatarUrl(" https://example.test/a.png ")!.ToString());
        Assert.Null(AccountProfile.AvatarUrl("http://example.test/a.png"));
        Assert.Equal("https://g.test/p", AccountProfile.ResolvedAvatar("nope", new Uri("https://g.test/p"))!.ToString());

        var draft = new ProfileNameDraft();
        draft.Refresh("a", "g1", "");
        draft.Refresh("a", "g1", "Loaded");
        Assert.Equal("Loaded", draft.Text);
        draft.Text = "Typing";
        draft.Refresh("a", "g1", "Remote edit");
        Assert.Equal("Typing", draft.Text);
        draft.Refresh("a", "g1", "Typing");
        draft.Refresh("a", "g1", "Later remote edit");
        Assert.Equal("Later remote edit", draft.Text);
        Assert.True(draft.Matches("a", "g1"));
        Assert.False(draft.Matches("a", "g2"));
        draft.Text = "Unsubmitted";
        draft.Refresh("b", "g1", "Cloud");
        Assert.Equal("Cloud", draft.Text);
    }
}

public class PrivacyFactsTests
{
    const string Noun = "this PC";
    static string AllText => string.Join("\n", new[] { PrivacyFacts.Intro(Noun), PrivacyFacts.Footer }
        .Concat(PrivacyFacts.Items(Noun).SelectMany(i => new[] { i.Title, i.Summary }.Concat(i.Points))).Concat(PrivacyFacts.Controls.SelectMany(c => new[] { c.Title, c.Detail })));

    [Fact]
    public void ItemsAreUniqueAndComplete()
    {
        var items = PrivacyFacts.Items(Noun);
        Assert.Equal(new[] { "ai", "sync", "local", "calendar", "location", "voice", "analytics", "links", "holidays" }, items.Select(i => i.Id));
        Assert.All(items, i =>
        {
            Assert.NotEmpty(i.Title); Assert.NotEmpty(i.Points);
            Assert.EndsWith(".", i.Summary);
            Assert.All(i.Points, p => { Assert.EndsWith(".", p); Assert.True(p.Length < 400); });
        });
    }

    [Fact]
    public void PlacementMatchesTheClaim()
    {
        Assert.Equal(PrivacyFacts.Location.OnDevice, PrivacyFacts.Find("ai", Noun)!.Where);
        Assert.Equal(PrivacyFacts.Location.Syncs, PrivacyFacts.Find("sync", Noun)!.Where);
        Assert.Equal(PrivacyFacts.Location.None, PrivacyFacts.Find("analytics", Noun)!.Where);
        Assert.Equal(PrivacyFacts.Location.OtherServices, PrivacyFacts.Find("links", Noun)!.Where);
        var all = Enum.GetValues<PrivacyFacts.Location>();
        Assert.Equal(all.Length, all.Select(PrivacyFacts.Label).Distinct().Count());
        Assert.Equal(all.Length, all.Select(PrivacyFacts.Symbol).Distinct().Count());
    }

    [Fact]
    public void StatementsMatchTheMacText()
    {
        var ai = PrivacyFacts.Find("ai", "this Mac")!;
        Assert.StartsWith("Suggestions use Apple Intelligence on this Mac.", ai.Summary);
        Assert.Contains("without sending your words anywhere", ai.Summary);
        Assert.Equal(2, ai.Points.Count);
        Assert.Equal("No third-party analytics.", PrivacyFacts.Find("analytics", Noun)!.Summary);
        Assert.Contains("Supabase", PrivacyFacts.Find("sync", Noun)!.Summary);
        Assert.Contains("only while you are signed in", string.Join("", PrivacyFacts.Find("sync", Noun)!.Points));
        Assert.Contains("not upload your local tasks automatically", string.Join("", PrivacyFacts.Find("local", Noun)!.Points));
        Assert.Equal(new[] { "export", "local", "delete" }, PrivacyFacts.Controls.Select(c => c.Id));
        Assert.Equal("Suggestions run on this Mac. Your tasks leave it only if you sign in to sync.", PrivacyFacts.Intro("this Mac"));
        Assert.StartsWith(PrivacyFacts.BadgeLabel, PrivacyFacts.BadgeAccessibilityLabel);
        Assert.StartsWith("AI suggestions. On device.", PrivacyFacts.Find("ai", Noun)!.AccessibilityLabel);
    }

    [Fact]
    public void NoOverclaimingWords()
    {
        var lowered = AllText.ToLowerInvariant();
        foreach (var word in new[] { "end-to-end", "guarantee", "anonymous", "100%", "unhackable", "military", "completely private", "zero data" }) Assert.DoesNotContain(word, lowered);
        Assert.DoesNotContain("Ask Cody", AllText);
        Assert.DoesNotContain("TaskFold", AllText);
    }
}

public class AccountRemovalTests
{
    const string Owner = Fx.Account;
    const string Origin = Fx.Host;
    static readonly string Proof = "fixture." + new string('a', 43);

    static async Task<(Fx fx, CloudTransport transport, AccountRemovalClient client)> Make()
    {
        var fx = new Fx();
        var transport = new CloudTransport(fx.Backend, fx.Http);
        await Task.CompletedTask;
        return (fx, transport, new AccountRemovalClient(fx.Backend, transport));
    }

    [Fact]
    public async Task CommandCapturesTheSessionAndRedactsTheCredential()
    {
        var (fx, transport, client) = await Make();
        await using var _ = fx; using var __ = transport;
        var command = await client.CommandAsync();
        Assert.Equal(Owner, command.Account);
        Assert.Equal(Origin, command.Origin);
        Assert.Equal("access-1", command.Authorization);
        Assert.DoesNotContain("access-1", command.ToString());
        Assert.True(command.Valid);
    }

    [Fact]
    public async Task PrepareSendsTheMarkerHeadersAndReturnsTheProof()
    {
        var (fx, transport, client) = await Make();
        await using var _ = fx; using var __ = transport;
        fx.Http.Reply("POST", "/functions/v1/delete-account", 200, $$"""{"prepared":true,"account":"{{Owner}}","proof":"{{Proof}}" }""");
        var command = await client.CommandAsync();
        Assert.Equal(Proof, await client.PrepareAsync(command));
        var req = fx.Http.Requests[0];
        Assert.Equal("https://example.test/functions/v1/delete-account", req.Url);
        Assert.Equal("POST", req.Method.Method);
        Assert.Equal("""{"action":"prepare"}""", req.Body);
        Assert.Equal("Bearer access-1", req.Header("Authorization"));
        Assert.Equal("anon-key", req.Header("apikey"));
        Assert.Equal("2", req.Header("X-Taskfold-Account-Removal"));
        Assert.Equal("no-store", req.Header("Cache-Control"));
        Assert.Null(req.Header("X-Taskfold-Account-Removal-Proof"));
    }

    [Fact]
    public async Task PerformSendsTheProofAndCommandIdAndNeedsAnExplicitBoolean()
    {
        var (fx, transport, client) = await Make();
        await using var _ = fx; using var __ = transport;
        var command = (await client.CommandAsync()).Prepared(Proof);
        foreach (var body in new[] { "", "{}", "null", "[]", """{"deleted":false}""", """{"deleted":"true"}""", "not JSON" })
        {
            fx.Http.Clear();
            fx.Http.Reply("POST", "/functions/v1/delete-account", 200, body);
            var e = await Assert.ThrowsAsync<FeatureFailure>(() => client.PerformAsync(command));
            Assert.Contains("did not confirm", e.Message);
        }
        fx.Http.Clear();
        fx.Http.Reply("POST", "/functions/v1/delete-account", 200, """{"deleted":true}""");
        await client.PerformAsync(command);
        var req = fx.Http.Requests[^1];
        Assert.Equal("{}", req.Body);
        Assert.Equal(Proof, req.Header("X-Taskfold-Account-Removal-Proof"));
        Assert.Equal(command.Id, req.Header("X-Taskfold-Account-Removal-Command"));
        Assert.Equal("2", req.Header("X-Taskfold-Account-Removal"));
    }

    [Fact]
    public async Task APreparationMustNameThisAccountAndAValidProof()
    {
        var (fx, transport, client) = await Make();
        await using var _ = fx; using var __ = transport;
        var command = await client.CommandAsync();
        foreach (var body in new[] { $$"""{"prepared":false,"account":"{{Owner}}","proof":"{{Proof}}" }""", $$"""{"prepared":true,"account":"someone-else","proof":"{{Proof}}" }""", $$"""{"prepared":true,"account":"{{Owner}}","proof":"short" }""" })
        {
            fx.Http.Clear();
            fx.Http.Reply("POST", "/functions/v1/delete-account", 200, body);
            await Assert.ThrowsAsync<FeatureFailure>(() => client.PrepareAsync(command));
        }
    }

    [Fact]
    public async Task ExecutionWithoutAProofNeverSendsARequest()
    {
        var (fx, transport, client) = await Make();
        await using var _ = fx; using var __ = transport;
        await Assert.ThrowsAsync<FeatureFailure>(async () => await client.PerformAsync(await client.CommandAsync()));
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task ACommandForAnotherServerOrAConfirmedOneSendsNothing()
    {
        var (fx, transport, client) = await Make();
        await using var _ = fx; using var __ = transport;
        var foreign = new AccountRemovalCommand(Owner, "https://another.test", "private-fixture");
        await Assert.ThrowsAsync<FeatureFailure>(() => client.PerformAsync(foreign));
        var confirmed = (await client.CommandAsync()).Prepared(Proof).AsConfirmed();
        await client.PerformAsync(confirmed);
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task ALostReplyRetriesWithTheExactAuthorizationAndA401NeverRefreshes()
    {
        var (fx, transport, client) = await Make();
        await using var _ = fx; using var __ = transport;
        var command = (await client.CommandAsync()).Prepared(Proof);
        fx.Http.Reply("POST", "/functions/v1/delete-account", 503, """{"error":"Reply lost; retry"}""");
        var e = await Assert.ThrowsAsync<FeatureFailure>(() => client.PerformAsync(command));
        Assert.Equal("Reply lost; retry", e.Message);
        fx.Http.Clear();
        fx.Http.Reply("POST", "/functions/v1/delete-account", 401, "{}");
        await Assert.ThrowsAsync<AccountRemovalAuthorizationRequired>(() => client.PerformAsync(command));
        Assert.Equal(2, fx.Http.Requests.Count);
        Assert.All(fx.Http.Requests, r => Assert.Equal("Bearer access-1", r.Header("Authorization")));
        Assert.DoesNotContain(fx.Http.Requests, r => r.Url.Contains("/auth/v1/token"));
    }

    [Fact]
    public async Task OversizedAnswersAreNotConfirmation()
    {
        var (fx, transport, client) = await Make();
        await using var _ = fx; using var __ = transport;
        var command = (await client.CommandAsync()).Prepared(Proof);
        fx.Http.Reply("POST", "/functions/v1/delete-account", 200, new string(' ', 5000) + """{"deleted":true}""");
        var e = await Assert.ThrowsAsync<FeatureFailure>(() => client.PerformAsync(command));
        Assert.Contains("did not confirm", e.Message);
    }

    [Fact]
    public void CommandValidation()
    {
        Assert.Throws<FeatureFailure>(() => new AccountRemovalCommand("not-a-uuid", Origin, "x"));
        Assert.Throws<FeatureFailure>(() => new AccountRemovalCommand(Owner, "http://example.test", "x"));
        Assert.Throws<FeatureFailure>(() => new AccountRemovalCommand(Owner, "https://example.test/path", "x"));
        Assert.Throws<FeatureFailure>(() => new AccountRemovalCommand(Owner, Origin, "has space"));
        Assert.Throws<FeatureFailure>(() => new AccountRemovalCommand(Owner, Origin, new string('a', 8193)));
        var ok = new AccountRemovalCommand(Owner, Origin, "token");
        Assert.Throws<OperationCanceledException>(() => ok.Prepared("bad"));
        Assert.True(AccountRemovalCommand.ValidProof(Proof));
        Assert.False(AccountRemovalCommand.ValidProof("noDot" + new string('a', 43)));
    }
}
