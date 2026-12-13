using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Port of the Mac's TeamOrganizationTests: validation, command bodies and confirmation, administration rules, the gate, request shapes and recovery.</summary>
public class TeamOrganizationTests
{
    const string Account = Fx.Account, Origin = Fx.Host;
    const string Team = "ea300000-0000-4000-8000-000000000002", Other = "ea300000-0000-4000-8000-000000000009", Folder = "ea300000-0000-4000-8000-000000000003";
    static JsonObject J(string json) => Rec.ParseObject(json);

    static TeamOrganizationDetail Detail(string role = "owner", string extra = "")
    {
        var members = role is "owner" or "admin"
            ? $$""","members":[{"user_id":"{{Account}}","role":"{{role}}"},{"user_id":"{{Other}}","role":"{{(role == "owner" ? "member" : "owner")}}","display_name":"Priya Nair","verified_email":"priya@example.test"}],"invitations":[{"id":"ea300000-0000-4000-8000-0000000000c1","email":"sam@example.test","role":"member","expires_at":"2099-01-01T00:00:00Z"}]""" : "";
        var folders = role == "guest" ? "" : $$""","folders":[{"id":"{{Folder}}","name":"Product design","position":0}]""";
        return new TeamOrganizationDetail(J($$"""{"id":"{{Team}}","name":"Design studio","role":"{{role}}","state":"active","revision":3{{folders}}{{members}}{{extra}}}"""), Team, Account, Origin);
    }

    [Fact]
    public void OverviewParsesTeamsAndInvitationsAndAgreesOnTheGate()
    {
        var o = new TeamOrganizationOverview(J($$"""{"enabled":true,"teams":[{"id":"{{Team}}","name":"Design studio","role":"admin","state":"active","revision":4}]}"""),
            J($$"""{"enabled":true,"invitations":[{"id":"{{Other}}","team_id":"ea300000-0000-4000-8000-0000000000b1","team_name":"Field research","role":"member","expires_at":"2099-01-01T00:00:00Z","team_revision":2}]}"""), Account, Origin);
        Assert.True(o.Enabled);
        Assert.Equal("Admin", o.Teams.Single().Role.Title());
        Assert.True(o.CanAccept(o.Invitations.Single(), DateTimeOffset.UtcNow));
        Assert.Throws<BackendException>(() => new TeamOrganizationOverview(J("""{"enabled":true,"teams":[]}"""), J("""{"enabled":false,"invitations":[]}"""), Account, Origin));
        var paused = new TeamOrganizationOverview(J("""{"enabled":false,"teams":[]}"""), J("""{"enabled":false,"invitations":[]}"""), Account, Origin);
        Assert.False(paused.Enabled);
    }

    [Fact]
    public void OverviewRejectsDuplicatesAndOwnerInvitations()
    {
        var row = $$"""{"id":"{{Team}}","name":"A","role":"member","state":"active","revision":1}""";
        Assert.Throws<BackendException>(() => new TeamOrganizationOverview(J($$"""{"enabled":true,"teams":[{{row}},{{row}}]}"""), J("""{"enabled":true,"invitations":[]}"""), Account, Origin));
        var owner = $$"""{"id":"{{Other}}","team_id":"{{Team}}","team_name":"A","role":"owner","expires_at":"2099-01-01T00:00:00Z","team_revision":1}""";
        Assert.Throws<BackendException>(() => new TeamOrganizationOverview(J("""{"enabled":true,"teams":[]}"""), J($$"""{"enabled":true,"invitations":[{{owner}}]}"""), Account, Origin));
    }

    [Fact]
    public void NamesAreBoundedAndWithoutControlCharacters()
    {
        Assert.True(TeamOrganizationValue.ValidName("Design studio"));
        Assert.False(TeamOrganizationValue.ValidName("  "));
        Assert.False(TeamOrganizationValue.ValidName(new string('a', 101)));
        Assert.False(TeamOrganizationValue.ValidName("two\nlines"));
    }

    [Fact]
    public void DetailShowsDirectoryOnlyToOwnersAndAdminsAndNeverToGuests()
    {
        var owner = Detail("owner");
        Assert.Equal(2, owner.Members.Count);
        Assert.Equal("You", owner.Members[0].Title(Account));
        Assert.Equal("Priya Nair", owner.Members[1].Title(Account));
        Assert.Equal("priya@example.test", owner.Members[1].Subtitle(Account));
        var member = Detail("member");
        Assert.Empty(member.Members);
        Assert.Single(member.Folders);
        Assert.Empty(Detail("guest").Folders);
        Assert.Throws<BackendException>(() => Detail("member", ""","members":[]"""));
        Assert.Throws<BackendException>(() => Detail("guest", ""","folders":[]"""));
    }

    [Fact]
    public void DetailRefusesAnUnsortedFolderListOrAMissingOwner()
    {
        var folders = """,{"id":"ea300000-0000-4000-8000-000000000004","name":"B","position":0}""";
        var raw = J($$"""{"id":"{{Team}}","name":"A","role":"member","state":"active","revision":1,"folders":[{"id":"{{Folder}}","name":"Z","position":5}{{folders}}]}""");
        Assert.Throws<BackendException>(() => new TeamOrganizationDetail(raw, Team, Account, Origin));
    }

    [Fact]
    public void IdentityRejectsBidirectionalOverridesAndUntrimmedText()
    {
        Assert.Equal("Ada", TeamOrganizationDetail.Member.Identity(JsonValue.Create("Ada")));
        Assert.Null(TeamOrganizationDetail.Member.Identity(JsonValue.Create(" Ada")));
        Assert.Null(TeamOrganizationDetail.Member.Identity(JsonValue.Create("Ada\u202Ex")));
        Assert.Null(TeamOrganizationDetail.Member.Identity(JsonValue.Create("not an email"), email: true));
        Assert.Equal("a@example.test", TeamOrganizationDetail.Member.Identity(JsonValue.Create("a@example.test"), email: true));
    }

    [Fact]
    public void CommandBodiesCarryExactlyTheMacFields()
    {
        var now = DateTimeOffset.Parse("2026-10-01T12:00:00.123Z", System.Globalization.CultureInfo.InvariantCulture);
        var create = TeamOrganizationCommand.Create(Account, Origin, TeamOrganizationAction.Create, Team, name: "  Design studio ", id: Other, now: now);
        Assert.Equal($$"""{"team_id":"{{Team}}","request_id":"{{Other}}","issued_at":"2026-10-01T12:00:00.123Z","name":"Design studio"}""", create.Body.ToJsonString(Rec.Compact));
        var invite = TeamOrganizationCommand.Create(Account, Origin, TeamOrganizationAction.Invite, Team, 3, email: " Sam@Example.test ", role: TeamOrganizationRole.Member, id: Other, now: now);
        Assert.Equal($$"""{"team_id":"{{Team}}","request_id":"{{Other}}","issued_at":"2026-10-01T12:00:00.123Z","revision":3,"email":"sam@example.test","role":"member"}""", invite.Body.ToJsonString(Rec.Compact));
        Assert.Throws<BackendException>(() => TeamOrganizationCommand.Create(Account, Origin, TeamOrganizationAction.Rename, Team, name: "No revision"));
        Assert.Throws<BackendException>(() => TeamOrganizationCommand.Create(Account, Origin, TeamOrganizationAction.Invite, Team, 3, email: "bad", role: TeamOrganizationRole.Member));
        Assert.Throws<BackendException>(() => TeamOrganizationCommand.Create(Account, Origin, TeamOrganizationAction.Invite, Team, 3, email: "a@b.test", role: TeamOrganizationRole.Owner));
        Assert.Throws<BackendException>(() => TeamOrganizationCommand.Create(Account, "http://insecure.test", TeamOrganizationAction.Create, name: "A"));
        Assert.Equal("folder_create", TeamOrganizationAction.FolderCreate.Wire());
        Assert.Equal("transfer_accept", TeamOrganizationAction.TransferAccept.Wire());
    }

    [Fact]
    public void ConfirmationRequiresTheSameTeamStateAndNextRevision()
    {
        var rename = TeamOrganizationCommand.Create(Account, Origin, TeamOrganizationAction.Rename, Team, 3, name: "New");
        Assert.Equal(4, rename.Confirmed(J($$"""{"id":"{{Team}}","state":"active","revision":4}""")).Revision);
        Assert.Throws<BackendException>(() => rename.Confirmed(J($$"""{"id":"{{Team}}","state":"active","revision":5}""")));
        Assert.Throws<BackendException>(() => rename.Confirmed(J($$"""{"id":"{{Other}}","state":"active","revision":4}""")));
        var archive = TeamOrganizationCommand.Create(Account, Origin, TeamOrganizationAction.Archive, Team, 3);
        Assert.Equal("archived", archive.ResultState);
        var folder = TeamOrganizationCommand.Create(Account, Origin, TeamOrganizationAction.FolderCreate, Team, 3, name: "F");
        Assert.Throws<BackendException>(() => folder.Confirmed(J($$"""{"id":"{{Team}}","state":"active","revision":4}""")));
        Assert.Equal(Folder, folder.Confirmed(J($$"""{"id":"{{Team}}","state":"active","revision":4,"folder_id":"{{Folder}}"}""")).Folder);
    }

    [Fact]
    public void CommandsExpireAfterFifteenMinutesAndSurviveStorage()
    {
        var now = DateTimeOffset.Parse("2026-10-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var c = TeamOrganizationCommand.Create(Account, Origin, TeamOrganizationAction.Archive, Team, 3, now: now);
        Assert.True(c.Retryable(now.AddMinutes(14)));
        Assert.False(c.Retryable(now.AddMinutes(16)));
        Assert.False(c.Retryable(now.AddMinutes(-5)));
        Assert.True(c.Equals(TeamOrganizationCommand.FromJson(c.ToJson())));
        Assert.Throws<BackendException>(() => TeamOrganizationCommand.FromJson("""{"account":"x"}"""));
    }

    [Fact]
    public void AdministrationFollowsRoleStateAndTheGate()
    {
        var owner = new TeamOrganizationAdministration(Detail("owner"), true);
        Assert.True(owner.Allows(TeamOrganizationAction.Rename) && owner.Allows(TeamOrganizationAction.Archive) && owner.Allows(TeamOrganizationAction.Delete));
        Assert.False(owner.Allows(TeamOrganizationAction.Leave));
        Assert.True(owner.Allows(TeamOrganizationAction.TransferOffer, member: owner.Detail.Members[1]));
        Assert.False(owner.Allows(TeamOrganizationAction.RemoveMember, member: owner.Detail.Members[0]));
        Assert.Equal(3, owner.AssignableRoles.Count);
        var paused = new TeamOrganizationAdministration(Detail("owner"), false);
        Assert.False(paused.Allows(TeamOrganizationAction.Rename));
        Assert.True(paused.Allows(TeamOrganizationAction.Delete));
        var member = new TeamOrganizationAdministration(Detail("member"), true);
        Assert.True(member.Allows(TeamOrganizationAction.Leave));
        Assert.False(member.Allows(TeamOrganizationAction.Rename));
        var admin = new TeamOrganizationAdministration(Detail("admin"), true);
        Assert.False(admin.Allows(TeamOrganizationAction.Archive));
        Assert.Equal(2, admin.AssignableRoles.Count);
    }

    [Fact]
    public async Task TheClientSendsTheListInvitationsAndGetEnvelopesUncached()
    {
        await using var fx = new Fx();
        var client = new TeamOrganizationClient(fx.Backend);
        fx.Http.ReplyWith("POST", "/rest/v1/rpc/taskfold_teams", r => (200, r.Body.Contains("\"invitations\"") ? """{"enabled":true,"invitations":[]}""" : """{"enabled":true,"teams":[]}"""));
        var overview = await client.OverviewAsync();
        Assert.True(overview.Enabled);
        var requests = fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_teams");
        Assert.Equal("""{"_action":"list","_body":{}}""", requests[0].Body);
        Assert.Equal("""{"_action":"invitations","_body":{}}""", requests[1].Body);
        Assert.Equal("no-store", requests[0].Header("Cache-Control"));
    }

    [Fact]
    public async Task TheGateOffIsAMessageNotAnError()
    {
        await using var fx = new Fx();
        var client = new TeamOrganizationClient(fx.Backend);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_teams", 404, """{"code":"PGRST202"}""");
        await Assert.ThrowsAsync<TeamWorkspaceUnavailable>(() => client.OverviewAsync());
        var browser = new TeamOrganizationBrowser(client);
        await browser.RefreshAsync();
        Assert.True(browser.Unavailable);
        Assert.Equal("Teams aren’t available for this account yet.", browser.Message);
        Assert.Null(browser.Overview);
    }

    [Fact]
    public async Task ACommandPostsItsActionAndBodyAndChecksTheAnswer()
    {
        await using var fx = new Fx();
        var client = new TeamOrganizationClient(fx.Backend);
        var command = TeamOrganizationCommand.Create(Account, Origin, TeamOrganizationAction.Rename, Team, 3, name: "New name");
        fx.Http.ReplyWith("POST", "/rest/v1/rpc/taskfold_teams", _ => (200, $$"""{"id":"{{Team}}","state":"active","revision":4}"""), once: true);
        var receipt = await client.CommandAsync(command);
        Assert.Equal(4, receipt.Revision);
        Assert.Equal(JsonNode.Parse($$"""{"_action":"rename","_body":{{command.Body.ToJsonString()}}}""")!.ToJsonString(), JsonNode.Parse(fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_teams").Single().Body)!.ToJsonString());
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_teams", 409, """{"code":"PT409"}""");
        var failure = await Assert.ThrowsAsync<TeamOrganizationCommandFailure>(() => client.CommandAsync(TeamOrganizationCommand.Create(Account, Origin, TeamOrganizationAction.Archive, Team, 3)));
        Assert.Contains("changed", failure.Message);
    }

    sealed class Memory : ISecretVault
    {
        readonly Dictionary<string, string> _d = [];
        public string? Get(string key) => _d.GetValueOrDefault(key);
        public void Set(string key, string value) => _d[key] = value;
        public bool Remove(string key) => _d.Remove(key);
    }

    sealed class Lossy(Fx fx) : ITeamOrganizationService
    {
        public bool Lose = true; public int Sent;
        public string Account => Fx.Account;
        public string Origin => Fx.Host;
        public Task<TeamOrganizationOverview> OverviewAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TeamOrganizationDetail> DetailAsync(string team, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TeamOrganizationCommandReceipt> CommandAsync(TeamOrganizationCommand command, CancellationToken ct = default)
        {
            Sent++;
            if (Lose) { Lose = false; throw new BackendException(BackendErrorKind.Offline, "lost"); }
            return Task.FromResult(command.Confirmed(J($$"""{"id":"{{command.Team}}","state":"{{command.ResultState}}","revision":{{TeamValue.Revision(command.Body["revision"]) + 1}}}""")));
        }
    }

    [Fact]
    public async Task ALostReplyKeepsTheSavedRequestAndRetryResendsTheSameBody()
    {
        await using var fx = new Fx();
        var service = new Lossy(fx);
        var vault = new TeamCommandVault(new Memory(), "team-command-v1.");
        var model = new TeamOrganizationCommandModel(service, vault);
        var command = TeamOrganizationCommand.Create(Account, Origin, TeamOrganizationAction.Archive, Team, 3);
        await model.SendAsync(command);
        Assert.NotNull(model.Pending);
        Assert.Contains("couldn’t be confirmed", model.Message);
        var other = TeamOrganizationCommand.Create(Account, Origin, TeamOrganizationAction.Rename, Team, 3, name: "Other");
        await model.SendAsync(other);
        Assert.Equal(1, service.Sent);
        await model.RetryAsync();
        Assert.Null(model.Pending);
        Assert.Equal("Team archived", model.Success);
        Assert.Equal(2, service.Sent);
        Assert.Null(vault.Pending(Account, Origin));
    }
}
