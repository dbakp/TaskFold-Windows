using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Ported from the Mac's TeamTaskRecipientTests (single picker, catalog, request shape) and TeamTaskLabelsTests (draft, bulk labels).</summary>
public class TeamTaskRecipientTests
{
    static JsonObject Fix() => TeamFixtures.Load("team-task-recipients-v1");

    static (TeamTaskRecipientContext Context, JsonObject Reply) Context(string? project = null, string? origin = null)
    {
        var f = Fix(); var reply = f.Obj("reply")!.Clone();
        var p = project ?? f.Str("project")!; reply["project_id"] = p;
        return (new TeamTaskRecipientContext(f.Str("account")!, origin ?? f.Str("origin")!, f.Str("team")!, p, reply.Str("access_token")!, TeamProjectRole.Editor), reply);
    }

    sealed class FakeRecipients(Func<int, Task<TeamTaskRecipientCatalog>> read) : ITeamTaskRecipientsService
    {
        public int Reads;
        public Task<TeamTaskRecipientCatalog> ReadAsync(TeamTaskRecipientContext context, CancellationToken ct = default) => read(++Reads);
    }

    [Fact]
    public void ActualSqlReplyIsProjectBoundAndKeepsAnUnnamedSelf()
    {
        var (context, reply) = Context();
        var catalog = new TeamTaskRecipientCatalog(reply, context);
        Assert.Equal(3, catalog.People.Count); Assert.True(catalog.Belongs(context));
        Assert.Contains(catalog.People, p => p.Id == context.Account && p.DisplayName is null);
        Assert.Equal("Élodie", catalog.People.Single(p => p.Id == "b425c71a-92cf-4f22-bddb-3bf4200aa8bc").Title);
        Assert.Equal("Project manager", catalog.People.Single(p => p.DisplayName == "owner").Detail);
        Assert.Equal("Team member", catalog.People.First(p => p.DisplayName is null).Title);
    }

    [Fact]
    public void CatalogRejectsWrongContextProtocolExtraDataAndUnsafeRows()
    {
        var (context, raw) = Context();
        foreach (var key in new[] { "account", "team_id", "project_id", "access_token" })
        { var bad = raw.Clone(); bad[key] = Rec.NewId(); Assert.ThrowsAny<BackendException>(() => new TeamTaskRecipientCatalog(bad, context)); }
        var p2 = raw.Clone(); p2["recipient_protocol"] = 2; Assert.ThrowsAny<BackendException>(() => new TeamTaskRecipientCatalog(p2, context));
        var extra = raw.Clone(); extra["email"] = "hidden@example.invalid"; Assert.ThrowsAny<BackendException>(() => new TeamTaskRecipientCatalog(extra, context));
        foreach (var field in new[] { "role", "user_id", "display_name", "verified_email" })
        {
            var bad = raw.Clone();
            bad.Arr("recipients")![0]!.AsObject()[field] = field switch { "role" => "viewer", "user_id" => "invalid", "display_name" => "Spoof‮name", _ => "hidden@example.invalid" };
            Assert.ThrowsAny<BackendException>(() => new TeamTaskRecipientCatalog(bad, context));
        }
        var reversed = raw.Clone(); reversed["recipients"] = new JsonArray(raw.Arr("recipients")!.Reverse().Select(n => n!.DeepClone()).ToArray());
        Assert.ThrowsAny<BackendException>(() => new TeamTaskRecipientCatalog(reversed, context));
        var dup = raw.Clone(); var rows = raw.Arr("recipients")!.Select(n => n!.DeepClone()).ToList(); rows.Add(rows[0]!.DeepClone()); dup["recipients"] = new JsonArray(rows.ToArray());
        Assert.ThrowsAny<BackendException>(() => new TeamTaskRecipientCatalog(dup, context));
        var many = raw.Clone(); many["recipients"] = new JsonArray(Enumerable.Range(0, 501).Select(_ => raw.Arr("recipients")![0]!.DeepClone()).ToArray());
        Assert.ThrowsAny<BackendException>(() => new TeamTaskRecipientCatalog(many, context));
        var noSelf = raw.Clone(); noSelf["recipients"] = new JsonArray(raw.Arr("recipients")!.Skip(1).Select(n => n!.DeepClone()).ToArray());
        Assert.ThrowsAny<BackendException>(() => new TeamTaskRecipientCatalog(noSelf, context));
    }

    [Fact]
    public async Task AChoiceRechecksTheRosterAndRejectsADepartedRecipient()
    {
        var (context, raw) = Context(); var catalog = new TeamTaskRecipientCatalog(raw, context);
        var other = catalog.People.First(p => p.Id != context.Account);
        var changed = raw.Clone(); changed["recipients"] = new JsonArray(raw.Arr("recipients")!.Where(r => r!["user_id"]!.GetValue<string>() != other.Id).Select(n => n!.DeepClone()).ToArray());
        var fresh = new TeamTaskRecipientCatalog(changed, context);
        var applies = 0;
        var service = new FakeRecipients(n => Task.FromResult(n == 1 ? catalog : fresh));
        var picker = new TeamTaskRecipientPicker(context, service, () => true, _ => { applies++; return null; });
        await picker.RefreshAsync();
        Assert.False(await picker.ChooseAsync(other.Id));
        Assert.Equal(2, service.Reads); Assert.Equal(0, applies);
        Assert.Same(fresh, picker.Catalog); Assert.Equal(TeamTaskRecipientPicker.NoLongerEditing, picker.Message);
    }

    [Fact]
    public async Task ClearAndSelfNeedNoDirectoryOrNetwork()
    {
        var (context, _) = Context(); var choices = new List<string?>();
        var service = new FakeRecipients(_ => throw new BackendException(BackendErrorKind.Offline, "offline"));
        var picker = new TeamTaskRecipientPicker(context, service, () => true, p => { choices.Add(p?.Id); return null; });
        Assert.True(await picker.ChooseAsync(null)); Assert.True(await picker.ChooseAsync(context.Account));
        Assert.Equal(new string?[] { null, context.Account }, choices); Assert.Equal(0, service.Reads);
    }

    [Fact]
    public async Task ConnectivityLossKeepsAReviewedChoiceButOtherErrorsDoNot()
    {
        var (context, raw) = Context(); var catalog = new TeamTaskRecipientCatalog(raw, context);
        var other = catalog.People.First(p => p.Id != context.Account);
        foreach (var offline in new[] { true, false })
        {
            var applies = new List<string>();
            var service = new FakeRecipients(n => n == 1 ? Task.FromResult(catalog) : throw (offline ? new BackendException(BackendErrorKind.Offline, "offline") : TeamTaskRecipientCatalog.Invalid));
            var picker = new TeamTaskRecipientPicker(context, service, () => true, p => { applies.Add(p!.Id); return null; });
            await picker.RefreshAsync();
            Assert.Equal(offline, await picker.ChooseAsync(other.Id));
            Assert.Equal(offline ? [other.Id] : [], applies);
            if (!offline) { Assert.Null(picker.Catalog); Assert.Equal(TeamTaskRecipientPicker.CheckFailed, picker.Message); }
        }
    }

    [Fact]
    public async Task ALateReplyAfterClosingOrRoleLossCannotApplyOrKeepNames()
    {
        var (context, raw) = Context(); var catalog = new TeamTaskRecipientCatalog(raw, context);
        var other = catalog.People.First(p => p.Id != context.Account);
        foreach (var close in new[] { true, false })
        {
            var applies = 0; var current = true;
            var gate = new TaskCompletionSource<TeamTaskRecipientCatalog>();
            var service = new FakeRecipients(n => n == 1 ? Task.FromResult(catalog) : gate.Task);
            var picker = new TeamTaskRecipientPicker(context, service, () => current, _ => { applies++; return null; });
            await picker.RefreshAsync();
            var choosing = picker.ChooseAsync(other.Id);
            if (close) picker.Invalidate(); else current = false;
            gate.SetResult(catalog);
            Assert.False(await choosing); Assert.Equal(0, applies); Assert.Null(picker.Catalog);
        }
    }

    [Fact]
    public async Task ADifferentProjectReplyAndAnUnlistedIdentityNeverReachTheEditor()
    {
        var (context, raw) = Context(); var catalog = new TeamTaskRecipientCatalog(raw, context);
        var (otherContext, otherRaw) = Context(Rec.NewId());
        var wrongProject = new TeamTaskRecipientCatalog(otherRaw, otherContext);
        var applies = 0;
        var service = new FakeRecipients(n => Task.FromResult(n == 1 ? catalog : wrongProject));
        var picker = new TeamTaskRecipientPicker(context, service, () => true, _ => { applies++; return null; });
        await picker.RefreshAsync();
        Assert.False(await picker.ChooseAsync(Rec.NewId())); Assert.Equal(1, service.Reads);
        var selected = catalog.People.First(p => p.Id != context.Account);
        Assert.False(await picker.ChooseAsync(selected.Id)); Assert.Equal(0, applies); Assert.Null(picker.Catalog);
    }

    [Fact]
    public async Task ARefreshFailureRemovesNamesAndSaysSo()
    {
        var (context, _) = Context();
        var picker = new TeamTaskRecipientPicker(context, new FakeRecipients(_ => throw new BackendException(BackendErrorKind.Rejected, "no")), () => true, _ => null);
        await picker.RefreshAsync();
        Assert.Null(picker.Catalog); Assert.Equal(TeamTaskRecipientPicker.RefreshFailed, picker.Message); Assert.False(picker.Loading);
    }

    [Fact]
    public async Task TheEditorCanRefuseAChoiceAndTheReasonIsShown()
    {
        var (context, raw) = Context(); var catalog = new TeamTaskRecipientCatalog(raw, context);
        var picker = new TeamTaskRecipientPicker(context, new FakeRecipients(_ => Task.FromResult(catalog)), () => true, _ => "The task changed.");
        await picker.RefreshAsync();
        Assert.False(await picker.ChooseAsync(context.Account)); Assert.Equal("The task changed.", picker.Message);
    }

    // ---- request shape

    [Fact]
    public async Task ClientUsesOnlyTheScopedRecipientRpcAndMapsFailures()
    {
        var f = Fix(); var account = f.Str("account")!;
        await using var fx = new Fx(false);
        var backend = new Backend(Fx.Config, fx.Http, fx.Vault, fx.Time, fx.MakeSession(account: account));
        var (context0, reply) = Context(origin: TeamRpc.Origin(backend));
        fx.Http.ReplyWith("POST", "/rest/v1/rpc/taskfold_team_task_recipients", _ => (200, reply.ToJsonString()));
        var client = new TeamTaskRecipientsClient(backend);
        var catalog = await client.ReadAsync(context0);
        Assert.Equal(3, catalog.People.Count);
        var call = Assert.Single(fx.Http.Requests);
        Assert.Equal("no-store", call.Header("Cache-Control"));
        Assert.True(Rec.Same(new JsonObject { ["_team_id"] = context0.Team, ["_project_id"] = context0.Project }, call.Json));

        fx.Http.Clear();
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_task_recipients", 403, """{"code":"42501","message":"private diagnostic"}""");
        var denied = await Assert.ThrowsAsync<BackendException>(() => client.ReadAsync(context0));
        Assert.Equal(TeamTaskRecipientCatalog.InvalidMessage, denied.Message);
        fx.Http.Clear();
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_task_recipients", 400, """{"code":"28000","message":"x"}""");
        var auth = await Assert.ThrowsAsync<BackendException>(() => client.ReadAsync(context0));
        Assert.Equal(BackendErrorKind.AuthRequired, auth.Kind);
        fx.Http.Clear();
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_task_recipients", 200, new string(' ', 350_001) + "{}");
        var big = await Assert.ThrowsAsync<BackendException>(() => client.ReadAsync(context0));
        Assert.Contains("too large", big.Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReadAsync(context0 with { Origin = "https://other.example" }));
    }
}

public class TeamTaskLabelsTests
{
    static JsonNode Arr(params string[] names) => new JsonArray(names.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());
    static JsonObject Task(string project, string id, params string[] labels) => new() { ["id"] = id, ["project_id"] = project, ["labels"] = Arr(labels) };
    const string Legacy = "ec250000-0000-4000-8000-000000000009";

    [Fact]
    public void AddRemovePreservesExactLegacyValuesDuplicatesAndOrder()
    {
        var draft = new TeamTaskLabelsDraft(Arr("Design", Legacy, "Design", "  old name  "));
        Assert.True(draft.Supported); Assert.Null(draft.Entries[1].Name);
        draft.Remove(2); draft.Add("  Ready to ship  ");
        Assert.True(Rec.Same(Arr("Design", Legacy, "  old name  ", "Ready to ship"), draft.Value));
        Assert.Equal(4, ((JsonArray)draft.Original!).Count); Assert.True(draft.Changed);
        Assert.Throws<BackendException>(() => draft.Add("Design"));
    }

    [Fact]
    public void NewNamesRejectControlsBidiIdsAndOversizeWhileUnicodeWorks()
    {
        foreach (var input in new[] { "", " \n ", "Line\nbreak", "Hidden‮name", "Hidden⁦name", new string('a', 101), Legacy })
            Assert.Throws<BackendException>(() => TeamTaskLabelsDraft.Name(input));
        Assert.Equal("Diseño – 日本語 🧭", TeamTaskLabelsDraft.Name("  Diseño – 日本語 🧭  "));
        TeamTaskLabelsDraft.Name(string.Concat(Enumerable.Repeat("🧭", 100)));
        Assert.Equal(TeamTaskLabelsDraft.InvalidName, Assert.Throws<BackendException>(() => TeamTaskLabelsDraft.Name("")).Message);
    }

    [Fact]
    public void UnknownFormatsStayUntouchedAndLimitsNeverTruncate()
    {
        JsonNode[] unknown = [new JsonObject { ["future"] = true }, new JsonArray(42), new JsonArray(""), new JsonArray(Enumerable.Range(0, 257).Select(_ => (JsonNode?)"Design").ToArray()), new JsonArray(new string('é', 513))];
        foreach (var value in unknown)
        {
            var draft = new TeamTaskLabelsDraft(value); Assert.False(draft.Supported);
            Assert.Throws<BackendException>(() => draft.Add("New")); draft.Remove(0);
            Assert.True(Rec.Same(value, draft.Value)); Assert.False(draft.Changed);
        }
        var full = new TeamTaskLabelsDraft(new JsonArray(Enumerable.Range(0, 256).Select(i => (JsonNode?)("Label " + i)).ToArray()));
        Assert.Equal(TeamTaskLabelsDraft.TooMany, Assert.Throws<BackendException>(() => full.Add("Extra")).Message); Assert.Equal(256, full.Entries.Count);
        var empty = new TeamTaskLabelsDraft(null); Assert.False(empty.Changed);
        empty.Add("Design"); Assert.True(empty.Changed); empty.Remove(0); Assert.False(empty.Changed);
    }

    [Fact]
    public void ADraftReturnedToItsSourceIsNotAnEdit()
    {
        var value = Arr("Design", "Review"); var draft = new TeamTaskLabelsDraft(value);
        draft.Add("Temporary"); draft.Remove(2);
        Assert.True(Rec.Same(value, draft.Value)); Assert.False(draft.Changed);
    }

    [Fact]
    public void SuggestionsUseOnlyBoundedVisibleProjectTaskText()
    {
        const string project = "ec250000-0000-4000-8000-000000000003";
        var task = Task(project, "t1", "Design", "Design", Legacy, "Hidden‮name");
        var child = Task(project, "t2", "Review"); child["parent_id"] = "t1";
        var other = Task("other-project", "t3", "Private label");
        Assert.Equal(["Design", "Review"], TeamTaskLabelsDraft.Suggestions(project, [task, child, other]));
        task["labels"] = new JsonArray(Enumerable.Range(0, 256).Select(i => (JsonNode?)("Name " + i)).ToArray());
        Assert.Equal(200, TeamTaskLabelsDraft.Suggestions(project, [task]).Count);
        Assert.Equal("Name 2", TeamTaskLabelsDraft.Suggestions(project, [task])[2]);
    }

    [Fact]
    public void BulkLabelsAddRemoveAndClearKeepExactBaselines()
    {
        var a = Task("p", "a", "Design"); var b = Task("p", "b"); var c = Task("p", "c", "Design", "Review");
        var add = TeamTaskBulkLabels.Changes([a, b, c], TeamTaskLabelAction.Add, "  Design ");
        Assert.True(Rec.Same(new JsonObject { ["labels"] = Arr("Design") }, add["a"]));
        Assert.True(Rec.Same(new JsonObject { ["labels"] = Arr("Design") }, add["b"]));
        Assert.True(Rec.Same(new JsonObject { ["labels"] = Arr("Design", "Review") }, add["c"]));
        var remove = TeamTaskBulkLabels.Changes([a, c], TeamTaskLabelAction.Remove, "Design");
        Assert.True(Rec.Same(new JsonObject { ["labels"] = Arr() }, remove["a"])); Assert.True(Rec.Same(new JsonObject { ["labels"] = Arr("Review") }, remove["c"]));
        var clear = TeamTaskBulkLabels.Changes([a, c], TeamTaskLabelAction.Clear, "ignored");
        Assert.All(clear.Values, v => Assert.True(Rec.Same(new JsonObject { ["labels"] = Arr() }, v)));
    }

    [Fact]
    public void BulkLabelsRefuseUnsafeSelectionsAndShapes()
    {
        var a = Task("p", "a", "Design");
        Assert.Equal(TeamTaskBulkLabels.SelectionInvalid, Assert.Throws<BackendException>(() => TeamTaskBulkLabels.Changes([], TeamTaskLabelAction.Add, "x")).Message);
        Assert.Throws<BackendException>(() => TeamTaskBulkLabels.Changes([a, a.Clone()], TeamTaskLabelAction.Add, "x"));
        Assert.Throws<BackendException>(() => TeamTaskBulkLabels.Changes(Enumerable.Range(0, 101).Select(i => Task("p", "t" + i)).ToList(), TeamTaskLabelAction.Add, "x"));
        var missing = new JsonObject { ["id"] = "m" };
        Assert.Equal(TeamTaskBulkLabels.NeedsRefresh, Assert.Throws<BackendException>(() => TeamTaskBulkLabels.Changes([missing], TeamTaskLabelAction.Add, "x")).Message);
        var full = Task("p", "f", Enumerable.Range(0, 256).Select(i => "L" + i).ToArray());
        Assert.Equal(TeamTaskBulkLabels.AlreadyFull, Assert.Throws<BackendException>(() => TeamTaskBulkLabels.Changes([full], TeamTaskLabelAction.Add, "Extra")).Message);
        Assert.Equal(TeamTaskBulkLabels.ExactName, Assert.Throws<BackendException>(() => TeamTaskBulkLabels.Changes([a], TeamTaskLabelAction.Remove, "Hidden‮name")).Message);
        Assert.Equal("  old  ", TeamTaskBulkLabels.Name(TeamTaskLabelAction.Remove, "  old  "));
        Assert.Equal("", TeamTaskBulkLabels.Name(TeamTaskLabelAction.Clear, "anything"));
        Assert.Equal(["Add", "Remove", "Clear all"], Enum.GetValues<TeamTaskLabelAction>().Select(x => x.Title()));
    }
}
