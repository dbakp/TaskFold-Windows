using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Ported from the Mac's TeamTemplateLibraryTests and TeamTemplateCommandTests: scope, paging, detail, transfer, commands and recovery.</summary>
public class TeamTemplateLibraryTests
{
    const string Account = Fx.Account;
    const string Origin = Fx.Host;
    const string Team = "aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa";
    const string T1 = "bbbbbbbb-1111-4111-8111-bbbbbbbbbbbb";
    const string T2 = "bbbbbbbb-2222-4222-8222-bbbbbbbbbbbb";
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    static JsonObject J(string s) => Rec.ParseObject(s);

    /// <summary>A real, supported single-task template definition.</summary>
    static JsonObject Doc(string title = "Design review")
    {
        var task = MultiLineCapture.NewTask(Account, "root", Now);
        task["id"] = "source"; task["title"] = title;
        var root = new JsonObject { ["id"] = "root", ["user_id"] = Account, ["name"] = "Root" };
        var snapshot = new Snapshot { Tables = new() { ["projects"] = [root], ["tasks"] = [task] } };
        return ProjectTemplate.Capture(ProjectTemplateKind.Task, "source", snapshot, Now).Document;
    }

    static JsonObject Scope(string role = "admin", bool? manage = null, string state = "active")
    {
        var can = manage ?? (state == "active" && role is "owner" or "admin");
        return new JsonObject { ["library_protocol"] = 1, ["account"] = Account, ["team_id"] = Team, ["team_state"] = state, ["role"] = role, ["can_manage"] = can };
    }

    static JsonObject Meta(string id, string name = "Template", int revision = 1)
        => new() { ["id"] = id, ["name"] = name, ["revision"] = revision, ["created_at"] = "2026-10-01T10:00:00Z", ["updated_at"] = "2026-10-01T11:00:00Z" };

    static JsonObject Page(IEnumerable<JsonObject> items, double revision = 3, string? next = null, string role = "admin")
    {
        var raw = Scope(role);
        raw["library_revision"] = revision; raw["items"] = new JsonArray(items.Select(i => i.Clone()).ToArray<JsonNode?>()); raw["next_cursor"] = next;
        return J(raw.ToJsonString());
    }

    static JsonObject DetailRaw(string id, JsonObject? document = null, string role = "member")
    {
        var raw = Scope(role);
        var item = Meta(id); item["document"] = document ?? Doc();
        raw["item"] = item;
        return raw;
    }

    static string Fresh(int n) => $"cccccccc-{n:D4}-4{n:D3}-8{n:D3}-cccccccccccc";

    static void Rejects(Action act) { var e = Assert.Throws<BackendException>(act); Assert.Equal(TeamTemplateValue.InvalidMessage, e.Message); }

    // ---- scope and page

    [Fact]
    public void ScopeRequiresTheExactCapabilityRule()
    {
        _ = TeamTemplateLibraryScope.Parse(Scope("owner"), Account, Origin, Team);
        Assert.False(TeamTemplateLibraryScope.Parse(Scope("member"), Account, Origin, Team).CanManage);
        Assert.False(TeamTemplateLibraryScope.Parse(Scope("owner", state: "archived"), Account, Origin, Team).CanManage);
        Rejects(() => TeamTemplateLibraryScope.Parse(Scope("member", manage: true), Account, Origin, Team));
        Rejects(() => TeamTemplateLibraryScope.Parse(Scope("admin", manage: false), Account, Origin, Team));
        Rejects(() => TeamTemplateLibraryScope.Parse(Scope("guest"), Account, Origin, Team));
        Rejects(() => TeamTemplateLibraryScope.Parse(Scope(), "other", Origin, Team));
        var wrongProtocol = Scope(); wrongProtocol["library_protocol"] = 2;
        Rejects(() => TeamTemplateLibraryScope.Parse(wrongProtocol, Account, Origin, Team));
    }

    [Fact]
    public void PageAcceptsSortedItemsAndTheContinuationRule()
    {
        var page = new TeamTemplatePage(Page([Meta(T1), Meta(T2)]), Account, Origin, Team);
        Assert.Equal(2, page.Items.Count); Assert.Null(page.Next); Assert.Equal(3, page.Revision);

        var full = Enumerable.Range(1, 50).Select(i => Meta(Fresh(i))).ToList();
        var first = new TeamTemplatePage(Page(full, next: Fresh(50)), Account, Origin, Team);
        Assert.Equal(Fresh(50), first.Next);
        Rejects(() => new TeamTemplatePage(Page(full, next: Fresh(49)), Account, Origin, Team));
        Rejects(() => new TeamTemplatePage(Page([Meta(T1)], next: T1), Account, Origin, Team));
        Rejects(() => new TeamTemplatePage(Page([Meta(T2), Meta(T1)]), Account, Origin, Team));
        Rejects(() => new TeamTemplatePage(Page([Meta(T1), Meta(T1)]), Account, Origin, Team));
        Rejects(() => new TeamTemplatePage(Page([Meta(T1)], revision: 0), Account, Origin, Team));
        Rejects(() => new TeamTemplatePage(Page([Meta(T1)]), Account, Origin, Team, after: T1, revision: 3));
        Rejects(() => new TeamTemplatePage(Page([Meta(T2)]), Account, Origin, Team, after: T1, revision: 4));
        Rejects(() => new TeamTemplatePage(Page([Meta(T2)]), Account, Origin, Team, after: T1));
        _ = new TeamTemplatePage(Page([Meta(T2)]), Account, Origin, Team, after: T1, revision: 3);
        _ = new TeamTemplatePage(Page([]), Account, Origin, Team);
        Assert.Throws<BackendException>(() => new TeamTemplatePage(Page([], revision: 0), Account, Origin, Team, after: T1));
    }

    [Fact]
    public void MetadataRejectsExtraKeysBadNamesAndRevisions()
    {
        var extra = Meta(T1); extra["document"] = Doc();
        Rejects(() => TeamTemplateMetadata.Parse(extra));
        foreach (var name in new[] { " ", "", "Bad\u0007name", "Bidi‮name", new string('x', 161) })
        {
            var row = Meta(T1, name);
            Rejects(() => TeamTemplateMetadata.Parse(row));
        }
        foreach (var revision in new[] { 0.0, -1, 1.5, 9_007_199_254_740_992 })
        {
            var row = Meta(T1); row["revision"] = revision;
            Rejects(() => TeamTemplateMetadata.Parse(row));
        }
        Assert.Equal(160, TeamTemplateMetadata.Parse(Meta(T1, new string('x', 160))).Name.Length);
        Rejects(() => TeamTemplateMetadata.Parse(Meta(T1, new string('é', 330))));
    }

    // ---- detail and transfer

    [Fact]
    public void DetailKeepsFutureDocumentsReadOnlyAndRejectsMalformedOnes()
    {
        var detail = new TeamTemplateDetail(DetailRaw(T1), Account, Origin, Team, T1);
        Assert.NotNull(detail.Supported); Assert.Equal(T1, detail.Metadata.Id);
        Assert.DoesNotContain("Design review", detail.ToString());

        var future = Doc(); future["version"] = 99;
        var opaque = new TeamTemplateDetail(DetailRaw(T1, future), Account, Origin, Team, T1);
        Assert.Null(opaque.Supported);

        Rejects(() => new TeamTemplateDetail(DetailRaw(T1), Account, Origin, Team, T2));
        var noVersion = Doc(); noVersion.Remove("version");
        Rejects(() => new TeamTemplateDetail(DetailRaw(T1, noVersion), Account, Origin, Team, T1));
        var big = Doc(); big["padding"] = new string('x', 2_000_100);
        Rejects(() => new TeamTemplateDetail(DetailRaw(T1, big), Account, Origin, Team, T1));
        var extra = DetailRaw(T1); extra["x"] = 1;
        Rejects(() => new TeamTemplateDetail(extra, Account, Origin, Team, T1));
    }

    [Fact]
    public void TransferMakesAPrivateCopyWithANewIdentityAndChecksTheReview()
    {
        var detail = new TeamTemplateDetail(DetailRaw(T1), Account, Origin, Team, T1);
        var review = new TeamTemplateTransferReview(detail, Account, Fresh(7));
        var copy = review.PrivateCopy("  My copy  ");
        Assert.Equal(Fresh(7), copy.Str("id")); Assert.Equal(Account, copy.Str("user_id")); Assert.Equal("My copy", copy.Str("name"));
        Assert.True(Rec.Same(detail.Document, copy["document"]));
        Rejects(() => review.PrivateCopy("  "));
        Assert.Throws<BackendException>(() => new TeamTemplateTransferReview(detail, Account, T1));
        Assert.Throws<BackendException>(() => new TeamTemplateTransferReview(detail, "other", Fresh(7)));

        review.Verify(new TeamTemplateDetail(DetailRaw(T1), Account, Origin, Team, T1), Account);
        Assert.Throws<BackendException>(() => review.Verify(new TeamTemplateDetail(DetailRaw(T1, Doc("Changed")), Account, Origin, Team, T1), Account));
        Assert.Throws<BackendException>(() => review.Verify(detail, "other"));

        var future = Doc(); future["version"] = 99;
        var opaque = new TeamTemplateDetail(DetailRaw(T1, future), Account, Origin, Team, T1);
        Assert.Throws<BackendException>(() => new TeamTemplateTransferReview(opaque, Account, Fresh(8)));
        var file = review.Export(" Shared ");
        Assert.Contains("Shared", System.Text.Encoding.UTF8.GetString(file.Encoded()));
    }

    // ---- commands

    static TeamTemplateCommand Publish(string request = "dddddddd-0000-4000-8000-dddddddddddd", string? name = " New template ")
        => TeamTemplateCommand.Create(Account, Origin, TeamTemplateAction.Publish, Team, T1, name: name, document: Doc(), requestId: request);

    static JsonObject Receipt(TeamTemplateCommand c, double revision, bool deleted = false, bool replayed = false)
        => new() { ["library_protocol"] = 1, ["account"] = Account, ["team_id"] = c.Team, ["request_id"] = c.Id, ["operation"] = c.Action.Wire(), ["template_id"] = c.Template, ["revision"] = revision, ["deleted"] = deleted, ["replayed"] = replayed };

    [Fact]
    public void CommandBodiesCarryExactlyTheReviewedFields()
    {
        var publish = Publish();
        Assert.Equal(new[] { "document", "name", "request_id", "team_id", "template_id" }, publish.Body.Select(p => p.Key).Order().ToArray());
        Assert.Equal("New template", publish.Body.Str("name"));

        var replace = TeamTemplateCommand.Create(Account, Origin, TeamTemplateAction.Replace, Team, T1, revision: 4, name: "Renamed", document: Doc());
        Assert.Contains("revision", replace.Body.Select(p => p.Key));
        var delete = TeamTemplateCommand.Create(Account, Origin, TeamTemplateAction.Delete, Team, T1, revision: 4);
        Assert.Equal(new[] { "request_id", "revision", "team_id", "template_id" }, delete.Body.Select(p => p.Key).Order().ToArray());

        Rejects2(() => TeamTemplateCommand.Create(Account, Origin, TeamTemplateAction.Replace, Team, T1, name: "x", document: Doc()));
        Rejects2(() => TeamTemplateCommand.Create(Account, Origin, TeamTemplateAction.Replace, Team, T1, revision: 9_007_199_254_740_991, name: "x", document: Doc()));
        Rejects2(() => TeamTemplateCommand.Create(Account, Origin, TeamTemplateAction.Publish, Team, T1, name: " ", document: Doc()));
        _ = TeamTemplateCommand.Create(Account, Origin, TeamTemplateAction.Delete, Team, T1, revision: 9_007_199_254_740_991);
        var extra = publish.Body.Clone(); extra["surprise"] = 1;
        Rejects2(() => new TeamTemplateCommand(Account, Origin, TeamTemplateAction.Publish, extra));
    }

    static void Rejects2(Action act) { var e = Assert.Throws<BackendException>(act); Assert.True(e.Message.Length > 0); }

    [Fact]
    public void HeadingTemplatesNeedTheHeadingProtocol()
    {
        var doc = Doc(); doc["version"] = 2; doc["capabilities"] = new JsonArray("task_headings");
        ((JsonObject)((JsonArray)doc["tasks"]!)[0]!)["is_heading"] = false;
        Assert.True(new ProjectTemplate(doc).RequiresHeadingSupport);
        Assert.Throws<BackendException>(() => TeamTemplateCommand.Create(Account, Origin, TeamTemplateAction.Publish, Team, T1, name: "H", document: doc));
        var ok = TeamTemplateCommand.Create(Account, Origin, TeamTemplateAction.Publish, Team, T1, name: "H", document: doc, supportsHeadings: true);
        Assert.Equal(1, (int)ok.Body["workflow_types_protocol"]!);
        var receipt = Receipt(ok, 1);
        Rejects2(() => ok.Confirmed(receipt));
        receipt["workflow_types_protocol"] = 1;
        _ = ok.Confirmed(receipt);
        var withoutProtocol = ok.Body.Clone(); withoutProtocol.Remove("workflow_types_protocol");
        Rejects2(() => new TeamTemplateCommand(Account, Origin, TeamTemplateAction.Publish, withoutProtocol));
    }

    [Fact]
    public void ReceiptsMustMatchTheCommandExactly()
    {
        var publish = Publish();
        Assert.Equal(1, publish.Confirmed(Receipt(publish, 1)).Revision);
        var replace = TeamTemplateCommand.Create(Account, Origin, TeamTemplateAction.Replace, Team, T1, revision: 4, name: "Renamed", document: Doc());
        _ = replace.Confirmed(Receipt(replace, 5));
        var delete = TeamTemplateCommand.Create(Account, Origin, TeamTemplateAction.Delete, Team, T1, revision: 4);
        _ = delete.Confirmed(Receipt(delete, 4, deleted: true));

        Rejects2(() => publish.Confirmed(Receipt(publish, 2)));
        Rejects2(() => replace.Confirmed(Receipt(replace, 4)));
        Rejects2(() => delete.Confirmed(Receipt(delete, 4)));
        var other = Receipt(publish, 1); other["request_id"] = "eeeeeeee-0000-4000-8000-eeeeeeeeeeee";
        Rejects2(() => publish.Confirmed(other));
        var wrongOp = Receipt(publish, 1); wrongOp["operation"] = "replace";
        Rejects2(() => publish.Confirmed(wrongOp));
        var extra = Receipt(publish, 1); extra["extra"] = true;
        Rejects2(() => publish.Confirmed(extra));
        var missing = Receipt(publish, 1); missing.Remove("replayed");
        Rejects2(() => publish.Confirmed(missing));
    }

    [Fact]
    public void StoredCommandsRoundTripAndNeverPrintTheDefinition()
    {
        var command = Publish();
        var again = TeamTemplateCommand.FromJson(command.ToJson());
        Assert.Equal(command, again);
        Assert.DoesNotContain("Design review", command.ToString());
        Assert.StartsWith("team-template-command-v1.", TeamTemplateCommand.StoragePrefix);
        Rejects2(() => TeamTemplateCommand.FromJson("{}"));
        Rejects2(() => TeamTemplateCommand.FromJson("not json"));
    }

    // ---- the command model

    sealed class FakeService : ITeamTemplateService
    {
        public string Account => Fx.Account;
        public string Origin => Fx.Host;
        public Func<TeamTemplateCommand, TeamTemplateReceipt> OnCommand = c => throw new BackendException(BackendErrorKind.Offline, "offline");
        public int Sent;
        public Queue<string> Fences = new();
        public Func<string?, double?, TeamTemplatePage>? OnPage;
        public Func<string, TeamTemplateDetail>? OnDetail;
        public Func<TeamOrganizationDetail>? OnTeam;
        public Task<string> FenceAsync(CancellationToken ct = default) => Task.FromResult(Fences.Count > 0 ? Fences.Dequeue() : Fx.Token);
        public Task<TeamOrganizationDetail> TeamAsync(string team, CancellationToken ct = default) => Task.FromResult(OnTeam?.Invoke() ?? Organization());
        public Task<TeamTemplatePage> PageAsync(string team, string? after = null, double? revision = null, CancellationToken ct = default) => Task.FromResult(OnPage!(after, revision));
        public Task<TeamTemplateDetail> DetailAsync(string team, string template, CancellationToken ct = default) => Task.FromResult(OnDetail!(template));
        public Task<TeamTemplateReceipt> CommandAsync(TeamTemplateCommand command, CancellationToken ct = default) { Sent++; return Task.FromResult(OnCommand(command)); }
    }

    static TeamOrganizationDetail Organization(string role = "admin", string state = "active")
    {
        var raw = new JsonObject { ["id"] = Team, ["name"] = "Studio", ["role"] = role, ["state"] = state, ["revision"] = 1, ["folders"] = new JsonArray() };
        if (role is "owner" or "admin")
        {
            raw["members"] = new JsonArray(new JsonObject { ["user_id"] = Account, ["role"] = role }, new JsonObject { ["user_id"] = role == "owner" ? "ffffffff-0000-4000-8000-ffffffffffff" : "ffffffff-0000-4000-8000-ffffffffffff", ["role"] = role == "owner" ? "member" : "owner" });
            raw["invitations"] = new JsonArray();
        }
        return new TeamOrganizationDetail(J(raw.ToJsonString()), Team, Account, Origin);
    }

    static (TeamTemplateCommandModel Model, FakeService Service, MemorySecretVault Vault) Model()
    {
        var service = new FakeService(); var vault = new MemorySecretVault();
        return (new TeamTemplateCommandModel(service, new TeamCommandVault(vault, TeamTemplateCommand.StoragePrefix, TeamTemplateCommand.MaximumStoredBytes)), service, vault);
    }

    [Fact]
    public async Task SendSavesBeforeSendingAndClearsOnlyAfterConfirmation()
    {
        var (model, service, vault) = Model();
        var command = Publish();
        service.OnCommand = c => { Assert.Single(vault.Values); return c.Confirmed(Receipt(c, 1)); };
        await model.SendAsync(command, () => true);
        Assert.Null(model.Message); Assert.Equal("Template published", model.Success);
        Assert.Null(model.Pending); Assert.Empty(vault.Values); Assert.Equal(1, service.Sent);
    }

    [Fact]
    public async Task ALostReplyKeepsTheOriginalRequestAndRetryReusesItUnchanged()
    {
        var (model, service, vault) = Model();
        var command = TeamTemplateCommand.Create(Account, Origin, TeamTemplateAction.Replace, Team, T1, revision: 4, name: "Renamed", document: Doc());
        await model.SendAsync(command, () => true);
        Assert.Equal(command, model.Pending); Assert.Single(vault.Values);
        Assert.Contains("Your original request is saved", model.Message);

        var seen = new List<TeamTemplateCommand>();
        service.OnCommand = c => { seen.Add(c); return c.Confirmed(Receipt(c, 5, replayed: true)); };
        var recovered = new TeamTemplateCommandModel(service, new TeamCommandVault(vault, TeamTemplateCommand.StoragePrefix, TeamTemplateCommand.MaximumStoredBytes));
        await recovered.LoadAsync();
        Assert.Equal(command, recovered.Pending);
        await recovered.RetryAsync(recovered.Pending!);
        Assert.Equal("Original change confirmed. The library may have changed since then.", recovered.Success);
        Assert.Equal(command, Assert.Single(seen)); Assert.Empty(vault.Values);
    }

    [Fact]
    public async Task StopRetryingClearsTheSavedRequestAndAnotherCannotReplaceIt()
    {
        var (model, service, vault) = Model();
        var first = Publish();
        await model.SendAsync(first, () => true);
        var second = Publish("dddddddd-1111-4111-8111-dddddddddddd");
        await model.SendAsync(second, () => true);
        Assert.Equal(first, model.Pending); Assert.Equal(1, service.Sent);
        await model.StopRetryingAsync(first);
        Assert.Null(model.Pending); Assert.Empty(vault.Values);
    }

    [Fact]
    public async Task NothingIsSavedWhenAuthorityIsLostAndAuthFailuresAskForSignIn()
    {
        var (model, service, vault) = Model();
        await model.SendAsync(Publish(), () => false);
        Assert.Empty(vault.Values); Assert.Equal(0, service.Sent);
        Assert.Contains("couldn’t be opened or prepared", model.Message);

        service.OnCommand = _ => throw new BackendException(BackendErrorKind.AuthRequired, "auth");
        await model.SendAsync(Publish(), () => true);
        Assert.Equal("Sign in again before retrying your saved template request.", model.Message);
        Assert.NotNull(model.Pending);
    }

    [Fact]
    public async Task AMismatchedReceiptIsNotAccepted()
    {
        var (model, service, vault) = Model();
        service.OnCommand = c => new TeamTemplateReceipt(Receipt(c, 9));
        await model.SendAsync(Publish(), () => true);
        Assert.NotNull(model.Message); Assert.Single(vault.Values);
    }

    [Fact]
    public async Task ClosingTheModelAbandonsALateAnswer()
    {
        var (model, service, vault) = Model();
        service.OnCommand = c => { model.Close(); return c.Confirmed(Receipt(c, 1)); };
        await model.SendAsync(Publish(), () => true);
        Assert.Null(model.Success); Assert.Null(model.Pending);
    }

    // ---- the browser

    [Fact]
    public async Task BrowserPublishesTheCompleteCatalogAfterPaginationAndAFence()
    {
        var service = new FakeService();
        var all = Enumerable.Range(1, 60).Select(i => Meta(Fresh(i))).ToList();
        var calls = new List<(string?, double?)>();
        service.OnPage = (after, revision) =>
        {
            calls.Add((after, revision));
            return after is null ? new TeamTemplatePage(Page(all.Take(50), next: Fresh(50)), Account, Origin, Team)
                : new TeamTemplatePage(Page(all.Skip(50)), Account, Origin, Team, after, revision);
        };
        var browser = new TeamTemplateBrowser(service, Team);
        await browser.RefreshAsync();
        Assert.Null(browser.Message); Assert.Equal(60, browser.Items.Count); Assert.True(browser.Scope!.CanManage);
        Assert.Equal((Fresh(50), 3d), calls[1]);
        Assert.Equal(Team, browser.Organization!.Team.Id);
    }

    [Fact]
    public async Task BrowserDropsEverythingWhenTheBoundaryMovedOrTeamsAreOff()
    {
        var service = new FakeService();
        service.OnPage = (_, _) => new TeamTemplatePage(Page([Meta(T1)]), Account, Origin, Team);
        service.Fences = new Queue<string>([Fx.Token, new string('a', 64)]);
        var browser = new TeamTemplateBrowser(service, Team);
        await browser.RefreshAsync();
        Assert.Empty(browser.Items); Assert.Null(browser.Scope);
        Assert.Equal(TeamTemplateValue.RefreshFailedMessage, browser.Message);

        service.OnPage = (_, _) => throw new TeamWorkspaceUnavailable();
        await browser.RefreshAsync();
        Assert.True(browser.Unavailable); Assert.Equal(TeamMessages.Unavailable, browser.Message);

        service.OnPage = (_, _) => throw new BackendException(BackendErrorKind.AuthRequired, "auth");
        await browser.RefreshAsync();
        Assert.Equal(TeamTemplateValue.SignInMessage, browser.Message);
    }

    [Fact]
    public async Task BrowserRejectsAScopeThatDisagreesWithTheOrganization()
    {
        var service = new FakeService { OnTeam = () => Organization("member") };
        service.OnPage = (_, _) => new TeamTemplatePage(Page([Meta(T1)]), Account, Origin, Team);
        var browser = new TeamTemplateBrowser(service, Team);
        await browser.RefreshAsync();
        Assert.Empty(browser.Items); Assert.NotNull(browser.Message);
    }

    [Fact]
    public async Task BrowserReadsOneTemplateAndAnInvalidatedRefreshPublishesNothing()
    {
        var service = new FakeService { OnTeam = () => Organization("member") };
        service.OnDetail = id => new TeamTemplateDetail(DetailRaw(id), Account, Origin, Team, id);
        var browser = new TeamTemplateBrowser(service, Team);
        await browser.RefreshAsync(T1);
        Assert.Equal(T1, browser.Detail!.Metadata.Id);

        var late = new TeamTemplateBrowser(service, Team, () => false);
        await late.RefreshAsync(T1);
        Assert.Null(late.Detail); Assert.Empty(late.Items);
    }

    // ---- the hosted client (scripted transport, never the network)

    static string Envelope(JsonObject raw) => raw.ToJsonString();

    [Fact]
    public async Task ClientSendsTheOperationEnvelopeAndMapsFailures()
    {
        await using var fx = new Fx();
        var client = new TeamTemplateClient(fx.Backend);
        fx.Http.ReplyWith("POST", "/rest/v1/rpc/taskfold_team_templates", r =>
        {
            var json = r.Json;
            return json.Str("_operation") == "list" ? (200, Envelope(Page([Meta(T1)]))) : (200, Envelope(DetailRaw(T1)));
        });
        var page = await client.PageAsync(Team);
        Assert.Single(page.Items);
        var detail = await client.DetailAsync(Team, T1);
        Assert.Equal(T1, detail.Metadata.Id);
        var requests = fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_team_templates");
        Assert.Equal("list", requests[0].Json.Str("_operation")); Assert.Equal(Team, requests[0].Json.Obj("_body")!.Str("team_id"));
        Assert.Equal("get", requests[1].Json.Str("_operation")); Assert.Equal(T1, requests[1].Json.Obj("_body")!.Str("template_id"));
        Assert.Equal("no-store", requests[0].Header("Cache-Control"));
        Assert.Equal(new[] { "cursor", "library_revision", "team_id" }, TeamTemplateClient.PageBody(Team, T1, 3).Select(p => p.Key).Order().ToArray());
        Assert.Throws<BackendException>(() => TeamTemplateClient.PageBody(Team, T1, null));
    }

    [Fact]
    public async Task ClientTreatsAMissingFunctionAsUnavailableAndOtherRefusalsAsUnverifiable()
    {
        await using var fx = new Fx();
        var client = new TeamTemplateClient(fx.Backend);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_templates", 404, """{"code":"PGRST202","message":"missing"}""", once: true);
        await Assert.ThrowsAsync<TeamWorkspaceUnavailable>(() => client.PageAsync(Team));
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_templates", 400, """{"code":"P0001","message":"secret server text"}""", once: true);
        var invalid = await Assert.ThrowsAsync<BackendException>(() => client.PageAsync(Team));
        Assert.Equal(TeamTemplateValue.InvalidMessage, invalid.Message);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_templates", 200, "[]");
        await Assert.ThrowsAsync<BackendException>(() => client.PageAsync(Team));
    }

    [Fact]
    public async Task ClientCommandsGoThroughTheSameEnvelopeAndConfirmTheReceipt()
    {
        await using var fx = new Fx();
        var client = new TeamTemplateClient(fx.Backend);
        var command = Publish();
        fx.Http.ReplyWith("POST", "/rest/v1/rpc/taskfold_team_templates", _ => (200, Envelope(Receipt(command, 1))));
        var receipt = await client.CommandAsync(command);
        Assert.Equal(1, receipt.Revision);
        var sent = fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_team_templates").Single().Json;
        Assert.Equal("publish", sent.Str("_operation")); Assert.True(Rec.Same(command.Body, sent["_body"]));
    }
}
