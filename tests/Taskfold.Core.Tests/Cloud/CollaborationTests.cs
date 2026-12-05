using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class CollaborationTests
{
    static JsonObject J(string json) => Rec.ParseObject(json);

    // ---- ported pure tests (CollaborationTests.swift)

    [Fact]
    public void AssignmentRosterUsesPersonIdsAndAcceptedMembers()
    {
        var project = J("""{"user_id":"owner"}""");
        var members = ProjectCollaboration.Members(project, [
            J("""{"id":"membership","user_id":"member","status":"accepted","display_name":"Alex"}"""),
            J("""{"user_id":"pending","status":"pending"}"""),
            J("""{"status":"accepted"}"""),
        ], "owner", new JsonObject());
        Assert.Equal(new[] { "member", "owner" }, members.Select(m => m.Id()).OrderBy(x => x));
        Assert.Equal("You", members.First(m => m.Id() == "owner").Str("display_name"));
    }

    [Fact]
    public void OwnerNameAndPhotoSurviveRosterAndEmptyLocalProfile()
    {
        var project = J("""{"user_id":"owner"}""");
        var owner = J("""{"user_id":"owner","status":"accepted","display_name":"Morgan Lee","avatar_url":"https://example.com/photo.jpg"}""");
        foreach (var viewer in new[] { "owner", "collaborator" })
        {
            var first = ProjectCollaboration.Members(project, [owner], viewer, new JsonObject()).First();
            Assert.Equal("Morgan Lee", first.Str("display_name"));
            Assert.Equal("https://example.com/photo.jpg", first.Str("avatar_url"));
        }
        var custom = J("""{"display_name":"Morgan","avatar_url":"https://example.com/custom.jpg"}""");
        var member = ProjectCollaboration.Members(project, [owner], "owner", custom).First();
        Assert.Equal("Morgan", member.Str("display_name"));
        Assert.Equal("https://example.com/custom.jpg", member.Str("avatar_url"));
    }

    [Fact]
    public void MembersFallBackToInvitedEmailAndGenericNames()
    {
        var members = ProjectCollaboration.Members(J("""{"user_id":"o"}"""), [
            J("""{"user_id":"a","status":"accepted","invited_email":"a@x.test"}"""),
            J("""{"user_id":"b","status":"accepted"}"""),
        ], "zzz", new JsonObject());
        Assert.Equal("a@x.test", members.Single(m => m.Id() == "a").Str("display_name"));
        Assert.Equal("Project collaborator", members.Single(m => m.Id() == "b").Str("display_name"));
        Assert.True(members.Single(m => m.Id() == "b").Bool("display_name_is_fallback"));
        Assert.Equal("Project owner", members.Single(m => m.Id() == "o").Str("display_name"));
    }

    [Fact]
    public void ProjectMoveClearsOldAssignmentsAndQueuesNewMemberAfterMove()
    {
        var old = J("""{"id":"task","project_id":"a","assigned_to":"old-person"}""");
        var change = new Mutation { Table = "tasks", RecordId = "task", Method = Mutation.Patch, Fields = J("""{"project_id":"b","assigned_to":"new-person"}""") };
        var mutations = ProjectCollaboration.AssignmentMutations(change, old);
        Assert.Equal(2, mutations.Count);
        Assert.True(mutations[0].Fields.IsNull("assigned_to"));
        Assert.True(mutations[0].Fields.ContainsKey("assigned_to"));
        Assert.False(mutations[0].Fields.ContainsKey("subtasks"));
        Assert.True(Rec.Same(J("""{"assigned_to":"new-person","project_id":"b"}"""), mutations[1].Fields));
        Assert.True(Rec.Same(J("""{"assigned_to":null,"project_id":"b","task_generation":null}"""), mutations[1].Baseline));
        change.Fields = J("""{"project_id":null}""");
        var cleared = ProjectCollaboration.AssignmentMutations(change, old);
        Assert.Single(cleared);
        Assert.True(cleared[0].Fields.ContainsKey("assigned_to") && cleared[0].Fields.IsNull("assigned_to"));
    }

    [Fact]
    public void AnInboxTaskCanOnlyBeAssignedToItsOwner()
    {
        var existing = J("""{"id":"t","project_id":"a","user_id":"me","task_generation":"g"}""");
        var change = new Mutation { Table = "tasks", RecordId = "t", Method = Mutation.Patch, Fields = J("""{"project_id":null,"assigned_to":"someone"}""") };
        Assert.Throws<InvalidOperationException>(() => ProjectCollaboration.AssignmentMutations(change, existing));
        change.Fields = J("""{"project_id":null,"assigned_to":"me"}""");
        Assert.Equal(2, ProjectCollaboration.AssignmentMutations(change, existing).Count);
    }

    [Fact]
    public void AnAssignmentAloneIsFencedWithTheTasksProjectAndGeneration()
    {
        var existing = J("""{"id":"t","project_id":"p","task_generation":"g1","assigned_to":null}""");
        var change = new Mutation { Table = "tasks", RecordId = "t", Method = Mutation.Patch, Fields = J("""{"assigned_to":"u"}"""), Baseline = J("""{"assigned_to":null}""") };
        var only = Assert.Single(ProjectCollaboration.AssignmentMutations(change, existing));
        Assert.Equal("p", only.Fields.Str("project_id"));
        Assert.Equal("p", only.Baseline!.Str("project_id"));
        Assert.Equal("g1", only.Baseline!.Str("task_generation"));
        Assert.True(ProjectCollaboration.IsScoped(only));
        // a stale generation refuses
        Assert.Throws<InvalidOperationException>(() => ProjectCollaboration.AssignmentMutations(only, J("""{"id":"t","project_id":"p","task_generation":"g2"}""")));
    }

    [Fact]
    public void ScopeDetectionNeedsAProjectFenceAndAGeneration()
    {
        Mutation M(string fields, string? baseline) => new() { Table = "tasks", RecordId = "t", Method = Mutation.Patch, Fields = J(fields), Baseline = baseline is null ? null : J(baseline) };
        Assert.True(ProjectCollaboration.IsScoped(M("""{"assigned_to":"u","project_id":"p"}""", """{"project_id":"p","task_generation":"g"}""")));
        Assert.False(ProjectCollaboration.IsScoped(M("""{"assigned_to":"u"}""", """{"project_id":"p","task_generation":"g"}""")));
        Assert.False(ProjectCollaboration.IsScoped(M("""{"assigned_to":"u","project_id":"p"}""", """{"project_id":"p"}""")));
        Assert.False(ProjectCollaboration.IsScoped(M("""{"assigned_to":"u","project_id":"q"}""", """{"project_id":"p","task_generation":"g"}""")));
        Assert.False(ProjectCollaboration.IsScoped(M("""{"assigned_to":"u","project_id":"p"}""", null)));
        Assert.True(ProjectCollaboration.IsScoped(M("""{"assigned_to":"u","project_id":null}""", """{"project_id":null,"task_generation":"g"}""")));
    }

    [Fact]
    public void UuidSpellingsAreOneIdentity()
    {
        Assert.True(ProjectCollaboration.SameIdentity(JsonValue.Create("AAAAAAAA-0000-4000-8000-000000000001"), JsonValue.Create("aaaaaaaa-0000-4000-8000-000000000001")));
        Assert.False(ProjectCollaboration.SameIdentity(JsonValue.Create("a"), JsonValue.Create("A")));
    }

    [Fact]
    public void PendingInvitationsMatchTheAccountIdOrEmail()
    {
        var rows = new[]
        {
            J("""{"id":"1","status":"pending","user_id":"me"}"""),
            J("""{"id":"2","status":"pending","invited_email":"Ada@Example.test"}"""),
            J("""{"id":"3","status":"accepted","user_id":"me"}"""),
            J("""{"id":"4","status":"pending","user_id":"other","invited_email":"other@x.test"}"""),
        };
        Assert.Equal(new[] { "1", "2" }, ProjectCollaboration.PendingInvitations(rows, "me", "ada@example.test").Select(r => r.Id()));
    }

    [Fact]
    public void AssignedToMeIgnoresIdCase()
    {
        var tasks = new[] { J("""{"id":"a","assigned_to":"ABC"}"""), J("""{"id":"b","assigned_to":"xyz"}"""), J("""{"id":"c"}""") };
        Assert.Equal(new[] { "a" }, ProjectCollaboration.AssignedToMe(tasks, "abc").Select(t => t.Id()));
    }

    [Fact]
    public void RosterFillsNamesAndAddsASyntheticOwnerRow()
    {
        var project = J("""{"id":"p","user_id":"owner"}""");
        var collaborators = new[] { J("""{"id":"c1","user_id":"m","status":"accepted","role":"collaborator"}"""), J("""{"id":"c2","status":"pending","role":"collaborator","invited_email":"x@y.test"}""") };
        var directory = new[] { J("""{"user_id":"m","display_name":"Mia","avatar_url":"https://e.test/m.png"}"""), J("""{"user_id":"owner","display_name":"Olga"}""") };
        var roster = ProjectCollaboration.Roster(project, collaborators, directory, J("""{"user_id":"me","display_name":"Me"}"""), "me");
        Assert.Equal(new[] { "owner:p", "c1", "c2" }, roster.Select(r => r.Id()));
        Assert.Equal("Mia", roster[1].Str("display_name"));
        Assert.Equal("owner", roster[0].Str("role"));
        Assert.Equal("Pending · collaborator", ProjectCollaboration.StatusLine(roster[2]));
        Assert.Equal("x@y.test", ProjectCollaboration.DisplayName(roster[2]));
    }

    // ---- wire

    [Fact]
    public async Task InvitingInsertsTheRowThenSendsOnlyTheInvitationId()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/rest/v1/project_collaborators", 201, """[{"id":"inv-1","project_id":"p1"}]""");
        fx.Http.Reply("POST", "/functions/v1/send-invitation-email", 200, "{}");
        var result = await new CollaborationClient(fx.Backend).InviteAsync("p1", "  Bob@Example.test ");

        Assert.Equal("inv-1", result.InvitationId);
        Assert.True(result.EmailSent);
        var insert = fx.Http.Requests[0];
        Assert.Equal("POST", insert.Method.Method);
        Assert.Equal("https://example.test/rest/v1/project_collaborators", insert.Url);
        Assert.Equal("return=representation", insert.Header("Prefer"));
        Assert.Equal("Bearer access-1", insert.Header("Authorization"));
        Assert.Equal("anon-key", insert.Header("apikey"));
        Assert.True(Rec.Same(J($$"""{"project_id":"p1","invited_email":"Bob@Example.test","invited_by":"{{Fx.Account}}"}"""), insert.Json));
        var mail = fx.Http.Requests[1];
        Assert.Equal("https://example.test/functions/v1/send-invitation-email", mail.Url);
        Assert.Equal("""{"invitationId":"inv-1"}""", mail.Body);
    }

    [Fact]
    public async Task AFailedEmailKeepsTheInvitationAndSaysSo()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/rest/v1/project_collaborators", 201, "[]");
        fx.Http.Reply("POST", "/functions/v1/send-invitation-email", 503, "{}");
        var result = await new CollaborationClient(fx.Backend).InviteAsync("p1", "bob@example.test");
        Assert.Null(result.InvitationId);
        Assert.False(result.EmailSent);
        Assert.Equal("""{"inviteeEmail":"bob@example.test"}""", fx.Http.Requests[1].Body);
        Assert.StartsWith("Invitation created, but", result.Message);
    }

    [Fact]
    public async Task ReadingCollaboratorsAndMembersUsesTheRpcs()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/rest/v1/rpc/get_project_collaborators_safe", 200, """[{"id":"c","display_name":"A"}]""");
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_project_members", 200, """[{"user_id":"u","display_name":"B"}]""");
        var client = new CollaborationClient(fx.Backend);
        Assert.Single(await client.ListCollaboratorsAsync("p1"));
        var members = await client.ListMembersAsync("p1");
        Assert.Equal("accepted", members.Single().Str("status"));
        Assert.Equal("""{"_project_id":"p1"}""", fx.Http.Requests[0].Body);
        Assert.Equal("""{"_project_id":"p1"}""", fx.Http.Requests[1].Body);
        Assert.Equal("https://example.test/rest/v1/rpc/taskfold_project_members", fx.Http.Requests[1].Url);
    }

    [Fact]
    public async Task AcceptStampsTheTimeAndDeclineDoesNot()
    {
        await using var fx = new Fx();
        fx.Http.Reply("PATCH", "/rest/v1/project_collaborators", 204, "");
        var client = new CollaborationClient(fx.Backend, fx.Time);
        await client.RespondAsync("5c1c4a2e-0000-4000-8000-000000000009", true);
        await client.RespondAsync("5c1c4a2e-0000-4000-8000-000000000009", false);
        Assert.Equal("https://example.test/rest/v1/project_collaborators?id=eq.5c1c4a2e-0000-4000-8000-000000000009", fx.Http.Requests[0].Url);
        Assert.Equal("""{"status":"accepted","accepted_at":"2026-06-01T12:00:00Z"}""", fx.Http.Requests[0].Body);
        Assert.Equal("""{"status":"declined"}""", fx.Http.Requests[1].Body);
    }

    [Fact]
    public async Task RemoveAndLeaveAreDeletesWithTheMacsQueryStrings()
    {
        await using var fx = new Fx();
        fx.Http.Reply("DELETE", "/rest/v1/project_collaborators", 204, "");
        var client = new CollaborationClient(fx.Backend);
        await client.RemoveAsync("m-1");
        await client.LeaveAsync("p-1");
        Assert.Equal("https://example.test/rest/v1/project_collaborators?id=eq.m-1", fx.Http.Requests[0].Url);
        Assert.Equal($"https://example.test/rest/v1/project_collaborators?project_id=eq.p-1&user_id=eq.{Fx.Account}", fx.Http.Requests[1].Url);
        Assert.Equal("", fx.Http.Requests[1].Body);
    }

    [Fact]
    public async Task AFencedAssignmentGoesToTheScopedRpcAndIsVerified()
    {
        await using var fx = new Fx();
        var change = new Mutation { Table = "tasks", RecordId = "t1", Method = Mutation.Patch, Fields = J("""{"assigned_to":"u","project_id":"p"}"""), Baseline = J("""{"assigned_to":null,"project_id":"p","task_generation":"g"}""") };
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_assign_task_scoped", 200, """{"id":"t1","project_id":"p","task_generation":"g","assigned_to":"u"}""");
        var saved = await new CollaborationClient(fx.Backend).SendAssignmentAsync(change);
        Assert.Equal("t1", saved.Id());
        var r = fx.Http.Requests.Single();
        Assert.Equal("https://example.test/rest/v1/rpc/taskfold_assign_task_scoped", r.Url);
        Assert.True(Rec.Same(J("""{"_id":"t1","_base":{"assigned_to":null,"project_id":"p","task_generation":"g"},"_changes":{"assigned_to":"u","project_id":"p"}}"""), r.Json));
    }

    [Fact]
    public async Task AFencedAssignmentTheServerMovedIsNotConfirmed()
    {
        await using var fx = new Fx();
        var change = new Mutation { Table = "tasks", RecordId = "t1", Method = Mutation.Patch, Fields = J("""{"assigned_to":"u","project_id":"p"}"""), Baseline = J("""{"assigned_to":null,"project_id":"p","task_generation":"g"}""") };
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_assign_task_scoped", 200, """{"id":"t1","project_id":"other","task_generation":"g","assigned_to":"u"}""");
        var e = await Assert.ThrowsAsync<BackendException>(() => new CollaborationClient(fx.Backend).SendAssignmentAsync(change));
        Assert.Equal(BackendErrorKind.Unconfirmed, e.Kind);
    }

    [Fact]
    public async Task AnUnfencedAssignmentUsesThePlainPatchRpc()
    {
        await using var fx = new Fx();
        var change = new Mutation { Table = "tasks", RecordId = "t1", Method = Mutation.Patch, Fields = J("""{"assigned_to":null}"""), Baseline = J("""{"assigned_to":"u"}""") };
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_patch_task", 200, """{"id":"t1"}""");
        await new CollaborationClient(fx.Backend).SendAssignmentAsync(change);
        Assert.Equal("https://example.test/rest/v1/rpc/taskfold_patch_task", fx.Http.Requests.Single().Url);
    }

    [Fact]
    public async Task AnAssignmentWithoutABaselineIsRefusedBeforeAnyRequest()
    {
        await using var fx = new Fx();
        var change = new Mutation { Table = "tasks", RecordId = "t1", Method = Mutation.Patch, Fields = J("""{"assigned_to":"u"}""") };
        var e = await Assert.ThrowsAsync<BackendException>(() => new CollaborationClient(fx.Backend).SendAssignmentAsync(change));
        Assert.True(e.IsConflict);
        Assert.Empty(fx.Http.Requests);
    }
}
