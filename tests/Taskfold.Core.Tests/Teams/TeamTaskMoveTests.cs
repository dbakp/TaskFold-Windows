using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Ported from the Mac's TeamTaskMoveTests: the real SQL-output fixtures, the command and receipt rules, the vault and model, admission and the request shape.</summary>
public class TeamTaskMoveTests
{
    sealed class FakeMove(JsonObject reply, string account, string origin) : ITeamTaskMoveService
    {
        public string Account { get; } = account;
        public string Origin { get; } = origin;
        public readonly List<TeamTaskMoveCommand> Calls = [];
        public bool LoseReply, Foreign;
        public Task<TeamTaskMoveReview> ReviewAsync(TeamTaskMoveScope scope, CancellationToken ct = default) => throw TeamTaskMoveCommand.Invalid;
        public Task<TeamTaskMoveReceipt> MoveAsync(TeamTaskMoveCommand command, CancellationToken ct = default)
        {
            Calls.Add(command);
            if (LoseReply) { LoseReply = false; throw new BackendException(BackendErrorKind.Offline, "offline"); }
            var raw = reply.Clone();
            if (Foreign) raw["account"] = Rec.NewId();
            return Task.FromResult(command.Confirmed(raw));
        }
    }

    static JsonObject Root() => TeamFixtures.Load("team-task-moves-v1");
    static JsonObject Sample(int i = 0) => Root().Arr("samples")![i]!.AsObject();

    static (TeamTaskMoveCommand Command, TeamTaskMoveReview Review, JsonObject Reply) Fixture(int index = 0)
    {
        var root = Root(); var sample = root.Arr("samples")![index]!.AsObject();
        var command = new TeamTaskMoveCommand(root.Str("account")!, root.Str("origin")!, sample.Obj("body")!);
        return (command, new TeamTaskMoveReview(sample.Obj("review")!, command.Scope), sample.Obj("reply")!);
    }

    static TeamTaskMoveReview ReviewWith(Action<JsonObject> change)
    {
        var (command, _, _) = Fixture();
        var raw = Sample().Obj("review")!.Clone(); change(raw);
        return new TeamTaskMoveReview(raw, command.Scope);
    }


    [Fact]
    public void ActualSqlMoveUndoRedoReviewsAndReceipts()
    {
        for (var index = 0; index < 3; index++)
        {
            var (command, review, raw) = Fixture(index);
            var receipt = command.Confirmed(raw);
            Assert.Equal(command.Scope.Task, receipt.Task!.Id());
            Assert.Equal(command.Scope.Destination, receipt.Task.Str("project_id"));
            Assert.Equal(command.Scope.Source, review.Task.Str("project_id"));
            Assert.Equal(1, review.DiscussionCount);
            Assert.Equal(index == 1 ? 0 : 2, review.ClearedAssignments);
            Assert.Equal(index == 1 ? 2 : 0, review.RestoredAssignments);
            var inverse = receipt.InverseScope();
            Assert.Equal(command.Scope.Destination, inverse.Source); Assert.Equal(command.Scope.Source, inverse.Destination);
            Assert.Equal(command.Id, inverse.Undoes); Assert.Equal("undo", inverse.Operation);
            Assert.Equal(command, TeamTaskMoveCommand.FromJson(command.ToJson()));
        }
    }

    [Fact]
    public void ActualSqlRecordTransferMoveAndUndoKeepSubtaskUndoPrivate()
    {
        var f = TeamFixtures.Load("team-child-record-transfer-review-v1");
        var reviews = f.Arr("reviews")!; var replies = f.Arr("replies")!;
        for (var i = 0; i < reviews.Count; i++)
        {
            var raw = reviews[i]!.AsObject(); var reply = replies[i]!.AsObject();
            var scope = new TeamTaskMoveScope(raw.Str("account")!, f.Str("origin")!, raw.Str("team_id")!, raw.Str("task_id")!, raw.Str("task_generation")!,
                raw.Str("source_project_id")!, raw.Str("destination_project_id")!, raw.Str("related_request"));
            var review = new TeamTaskMoveReview(raw, scope);
            Assert.True(review.KeepsSubtaskUndoPrivate); Assert.Equal(1, review.PrivateSubtaskUndoCount);
            var command = TeamTaskMoveCommand.FromReview(review, reply.Str("request_id"), review.Expires.AddSeconds(-1));
            var receipt = command.Confirmed(reply);
            Assert.True(Rec.Same(reply.Obj("task")!["subtasks"], receipt.Task!["subtasks"]));
            Assert.False(command.Body.ContainsKey("task")); Assert.False(command.Body.ContainsKey("subtask_undo_count"));
            Assert.Equal("Private task move review", review.ToString());
        }
    }

    [Fact]
    public void OlderReviewDoesNotClaimPrivateUndoRetention()
    {
        var review = ReviewWith(r => { r.Remove("subtask_undo_policy"); r.Remove("subtask_undo_count"); });
        Assert.False(review.KeepsSubtaskUndoPrivate); Assert.Equal(0, review.PrivateSubtaskUndoCount);
    }

    [Fact]
    public void PrivateUndoReviewAcceptsBoundedCountsWithoutChangingTheCommand()
    {
        foreach (var count in new[] { 0, 1, 64 })
        {
            var review = ReviewWith(r => { r["subtask_undo_policy"] = "kept_private"; r["subtask_undo_count"] = count; });
            Assert.True(review.KeepsSubtaskUndoPrivate); Assert.Equal(count, review.PrivateSubtaskUndoCount);
            var command = TeamTaskMoveCommand.FromReview(review, now: review.Expires.AddSeconds(-1));
            Assert.False(command.Body.ContainsKey("subtask_undo_policy")); Assert.False(command.Body.ContainsKey("subtask_undo_count"));
        }
    }

    [Fact]
    public void PrivateUndoReviewRefusesUnknownUnpairedOrUnboundedPolicy()
    {
        Assert.ThrowsAny<BackendException>(() => ReviewWith(r => { r.Remove("subtask_undo_policy"); r["subtask_undo_count"] = 1; }));
        Assert.ThrowsAny<BackendException>(() => ReviewWith(r => { r["subtask_undo_policy"] = "kept_private"; r.Remove("subtask_undo_count"); }));
        Assert.ThrowsAny<BackendException>(() => ReviewWith(r => { r["subtask_undo_policy"] = "share"; r["subtask_undo_count"] = 1; }));
        Assert.ThrowsAny<BackendException>(() => ReviewWith(r => { r["subtask_undo_policy"] = null; r["subtask_undo_count"] = 0; }));
        foreach (JsonNode? count in new JsonNode?[] { -1, 65, 1.5, "1", null })
            Assert.ThrowsAny<BackendException>(() => ReviewWith(r => { r["subtask_undo_policy"] = "kept_private"; r["subtask_undo_count"] = count?.DeepClone(); }));
    }

    [Fact]
    public void CommandsContainNoTaskOrDiscussionText()
    {
        var (command, review, _) = Fixture();
        var text = command.ToJson().ToJsonString();
        Assert.DoesNotContain("Move proof", text); Assert.DoesNotContain("Keep all authored notes", text);
        Assert.Equal("Private task move request", command.ToString()); Assert.Equal("Private task move review", review.ToString());
        Assert.Equal(new[] { "team_id", "task_id", "task_generation", "source_project_id", "destination_project_id", "request_id", "review_token", "expires_at" }.OrderBy(x => x),
            command.Body.Select(p => p.Key).OrderBy(x => x));
    }

    [Fact]
    public void NewCommandsNeedAFreshReviewAndAUniqueNonce()
    {
        var (_, review, _) = Fixture();
        var now = review.Expires.AddSeconds(-60);
        var a = TeamTaskMoveCommand.FromReview(review, now: now); var b = TeamTaskMoveCommand.FromReview(review, now: now);
        Assert.NotEqual(a.Id, b.Id); Assert.Equal(a.Scope, b.Scope);
        Assert.ThrowsAny<BackendException>(() => TeamTaskMoveCommand.FromReview(review, now: review.Expires));
        Assert.ThrowsAny<BackendException>(() => TeamTaskMoveCommand.FromReview(review, now: review.Expires.AddMinutes(-32)));
    }

    [Fact]
    public void MalformedBodiesCannotBeBuiltOrRestored()
    {
        var (command, _, _) = Fixture();
        var bad = new Dictionary<string, JsonNode?>
        {
            ["review_token"] = "bad", ["expires_at"] = "2026-10-25T10:00:00+02:00", ["task_id"] = null, ["source_project_id"] = command.Scope.Destination, ["undoes"] = null, ["force"] = true,
        };
        foreach (var (key, value) in bad)
        {
            var body = command.Body.Clone(); body[key] = value;
            Assert.ThrowsAny<BackendException>(() => new TeamTaskMoveCommand(command.Account, command.Origin, body));
            var envelope = new JsonObject { ["account"] = command.Account, ["origin"] = command.Origin, ["body"] = body };
            Assert.ThrowsAny<BackendException>(() => TeamTaskMoveCommand.FromJson(envelope));
        }
        foreach (var key in command.Body.Select(p => p.Key).ToList())
        {
            var body = command.Body.Clone(); body.Remove(key);
            Assert.ThrowsAny<BackendException>(() => new TeamTaskMoveCommand(command.Account, command.Origin, body));
        }
        Assert.ThrowsAny<BackendException>(() => new TeamTaskMoveCommand(command.Account, "http://backend.example", command.Body));
    }

    [Fact]
    public void ReviewsRejectForeignContentsAndInvalidCounts()
    {
        var (command, _, _) = Fixture();
        var raw = Sample().Obj("review")!;
        var changes = new Dictionary<string, JsonNode?>
        {
            ["account"] = Rec.NewId(), ["move_review_protocol"] = 2, ["destination_visibility"] = "public", ["discussion_count"] = 501, ["cleared_assignments"] = -1,
            ["restored_assignments"] = 0.5, ["task"] = null, ["review_token"] = new string('A', 64), ["related_request"] = command.Id,
        };
        foreach (var (key, value) in changes)
        {
            var bad = raw.Clone(); bad[key] = value;
            Assert.ThrowsAny<BackendException>(() => new TeamTaskMoveReview(bad, command.Scope));
        }
        var other = raw.Clone(); other.Obj("task")!["project_id"] = command.Scope.Destination;
        Assert.ThrowsAny<BackendException>(() => new TeamTaskMoveReview(other, command.Scope));
    }

    [Fact]
    public void ReceiptRejectsForeignAccountIdentityProjectAndGeneration()
    {
        var (command, _, raw) = Fixture();
        foreach (var key in new[] { "account", "team_id", "task_id", "task_generation", "source_project_id", "destination_project_id", "request_id", "related_request" })
        {
            var bad = raw.Clone(); bad[key] = Rec.NewId();
            Assert.ThrowsAny<BackendException>(() => command.Confirmed(bad));
        }
        foreach (var key in new[] { "id", "task_generation", "project_id", "user_id" })
        {
            var bad = raw.Clone(); bad.Obj("task")![key] = null;
            Assert.ThrowsAny<BackendException>(() => command.Confirmed(bad));
        }
        var op = raw.Clone(); op["operation"] = "undo";
        Assert.ThrowsAny<BackendException>(() => command.Confirmed(op));
    }

    [Fact]
    public void OnlyAReplayCanAcknowledgeATaskThatHasMovedAgain()
    {
        var (command, _, raw) = Fixture();
        var absent = raw.Clone(); absent["task"] = null;
        Assert.ThrowsAny<BackendException>(() => command.Confirmed(absent));
        absent["replayed"] = true;
        Assert.Null(command.Confirmed(absent).Task);
    }

    [Fact]
    public void FileCustodyIsReadOnlyAndAddsNoClientAssertion()
    {
        Assert.Null(ReviewWith(r => { r.Remove("file_custody_policy"); r.Remove("file_custody_count"); }).TaskBoundFileCount);
        foreach (var count in new[] { 0, 1, 256 })
        {
            var review = ReviewWith(r => { r["file_custody_policy"] = "task_bound_v1"; r["file_custody_count"] = count; });
            Assert.Equal(count, review.TaskBoundFileCount);
            var command = TeamTaskMoveCommand.FromReview(review, now: review.Expires.AddSeconds(-1));
            Assert.False(command.Body.ContainsKey("file_custody_policy")); Assert.False(command.Body.ContainsKey("file_custody_count"));
        }
        Assert.ThrowsAny<BackendException>(() => ReviewWith(r => { r.Remove("file_custody_policy"); r["file_custody_count"] = 1; }));
        Assert.ThrowsAny<BackendException>(() => ReviewWith(r => { r["file_custody_policy"] = "task_bound_v1"; r.Remove("file_custody_count"); }));
        Assert.ThrowsAny<BackendException>(() => ReviewWith(r => { r["file_custody_policy"] = "share_all"; r["file_custody_count"] = 1; }));
        foreach (JsonNode? count in new JsonNode?[] { -1, 100_001, 1.5, "1", null })
            Assert.ThrowsAny<BackendException>(() => ReviewWith(r => { r["file_custody_policy"] = "task_bound_v1"; r["file_custody_count"] = count?.DeepClone(); }));
    }

    [Fact]
    public void ActualSqlFileCustodyReviewAndReceiptStayMetadataOnly()
    {
        var f = TeamFixtures.Load("team-task-file-custody-v1");
        var raw = f.Obj("review")!; var reply = f.Obj("reply")!;
        var scope = new TeamTaskMoveScope(raw.Str("account")!, f.Str("origin")!, raw.Str("team_id")!, raw.Str("task_id")!, raw.Str("task_generation")!, raw.Str("source_project_id")!, raw.Str("destination_project_id")!);
        var review = new TeamTaskMoveReview(raw, scope);
        Assert.Equal(3, review.TaskBoundFileCount);
        var command = TeamTaskMoveCommand.FromReview(review, reply.Str("request_id"), review.Expires.AddSeconds(-1));
        var receipt = command.Confirmed(reply);
        Assert.Equal(scope.Destination, receipt.Task!.Str("project_id"));
        Assert.True(Rec.Same(review.Task["attachments"], receipt.Task["attachments"]));
        Assert.False(command.Body.ContainsKey("task"));
    }

    [Fact]
    public void AudioCustodyCreatesADurableBoundedAcknowledgement()
    {
        foreach (var review in new[] { ReviewWith(r => { r.Remove("audio_custody_policy"); r.Remove("audio_custody_count"); }), ReviewWith(r => { r["audio_custody_policy"] = "published_same_generation_v1"; r["audio_custody_count"] = 0; }) })
            Assert.False(TeamTaskMoveCommand.FromReview(review, now: review.Expires.AddSeconds(-1)).Body.ContainsKey("audio_custody_ack"));
        foreach (var count in new[] { 1, 20 })
        {
            var review = ReviewWith(r => { r["audio_custody_policy"] = "published_same_generation_v1"; r["audio_custody_count"] = count; });
            Assert.Equal(count, review.TaskBoundAudioCount);
            var command = TeamTaskMoveCommand.FromReview(review, now: review.Expires.AddSeconds(-1));
            Assert.True(Rec.Same(new JsonObject { ["policy"] = "published_same_generation_v1", ["count"] = count }, command.Body["audio_custody_ack"]));
            var restored = TeamTaskMoveCommand.FromJson(command.ToJson());
            Assert.True(Rec.Same(command.Body, restored.Body));
        }
        Assert.ThrowsAny<BackendException>(() => ReviewWith(r => { r.Remove("audio_custody_policy"); r["audio_custody_count"] = 1; }));
        Assert.ThrowsAny<BackendException>(() => ReviewWith(r => { r["audio_custody_policy"] = "move_all"; r["audio_custody_count"] = 1; }));
        foreach (JsonNode? count in new JsonNode?[] { -1, 100_001, 1.5, "1", null })
            Assert.ThrowsAny<BackendException>(() => ReviewWith(r => { r["audio_custody_policy"] = "published_same_generation_v1"; r["audio_custody_count"] = count?.DeepClone(); }));
    }

    [Fact]
    public void StoredAudioAcknowledgementRejectsAmbiguousOrForgedFields()
    {
        var (original, _, _) = Fixture();
        JsonNode?[] bad =
        [
            null, "reviewed", new JsonObject { ["policy"] = "move_all", ["count"] = 1 }, new JsonObject { ["policy"] = "published_same_generation_v1", ["count"] = 0 },
            new JsonObject { ["policy"] = "published_same_generation_v1", ["count"] = 21 },
            new JsonObject { ["policy"] = "published_same_generation_v1", ["count"] = 1, ["asset"] = "hidden" },
        ];
        foreach (var value in bad)
        {
            var body = original.Body.Clone(); body["audio_custody_ack"] = value;
            Assert.ThrowsAny<BackendException>(() => new TeamTaskMoveCommand(original.Account, original.Origin, body));
        }
    }

    [Fact]
    public void ActualSqlAudioCustodyCommandIsReproducedExactly()
    {
        var f = TeamFixtures.Load("team-task-audio-custody-v1");
        var raw = f.Obj("review")!; var body = f.Obj("command")!;
        var scope = new TeamTaskMoveScope(raw.Str("account")!, f.Str("origin")!, raw.Str("team_id")!, raw.Str("task_id")!, raw.Str("task_generation")!, raw.Str("source_project_id")!, raw.Str("destination_project_id")!);
        var review = new TeamTaskMoveReview(raw, scope);
        var command = TeamTaskMoveCommand.FromReview(review, body.Str("request_id"), review.Expires.AddSeconds(-1));
        Assert.True(Rec.Same(body, command.Body));
        Assert.Equal(scope.Destination, command.Confirmed(f.Obj("reply")!).Task!.Str("project_id"));
    }

    // ---- model and vault

    [Fact]
    public async Task LostReplySurvivesAModelRestartAndUsesTheSameNonce()
    {
        var (command, review, raw) = Fixture();
        var vault = new TeamTaskMoveVault(new MemorySecretVault()); var peer = new FakeMove(raw, command.Account, command.Origin);
        var model = new TeamTaskMoveModel(command.Account, command.Origin, vault, peer);
        peer.LoseReply = true; await model.SendAsync(command, review.Expires.AddSeconds(-60));
        Assert.Equal(command, model.Pending); Assert.Null(model.Receipt); Assert.Equal(TeamTaskMoveModel.NotConfirmed, model.Message);
        model.Close();
        var reopened = new TeamTaskMoveModel(command.Account, command.Origin, vault, peer);
        await reopened.LoadAsync(); Assert.Equal(command, reopened.Pending);
        await reopened.RetryAsync();
        Assert.Equal(2, peer.Calls.Count); Assert.All(peer.Calls, c => Assert.Equal(command, c));
        Assert.Null(reopened.Pending); Assert.NotNull(reopened.Receipt);
        Assert.Null(vault.Pending(command.Account, command.Origin));
        Assert.Single(vault.State(command.Account, command.Origin).History);
    }

    [Fact]
    public async Task AnExpiredSavedRequestStillReachesTheServerForAcknowledgement()
    {
        var (original, _, raw) = Fixture();
        var body = original.Body.Clone(); body["expires_at"] = "2000-01-01T00:00:00Z";
        var command = new TeamTaskMoveCommand(original.Account, original.Origin, body);
        var vault = new TeamTaskMoveVault(new MemorySecretVault()); var peer = new FakeMove(raw, command.Account, command.Origin);
        vault.Begin(command);
        var model = new TeamTaskMoveModel(command.Account, command.Origin, vault, peer);
        await model.LoadAsync(); await model.RetryAsync();
        Assert.Single(peer.Calls); Assert.NotNull(model.Receipt);
    }

    [Fact]
    public async Task AForeignReplyKeepsTheIntentAndAnAccountSwitchSuppressesTheResult()
    {
        var (command, review, raw) = Fixture();
        var vault = new TeamTaskMoveVault(new MemorySecretVault()); var peer = new FakeMove(raw, command.Account, command.Origin);
        var current = true;
        var model = new TeamTaskMoveModel(command.Account, command.Origin, vault, peer, () => current);
        peer.Foreign = true; await model.SendAsync(command, review.Expires.AddSeconds(-60));
        Assert.Equal(command, model.Pending); Assert.Null(model.Receipt);
        peer.Foreign = false; current = false; model.Close();
        await model.RetryAsync();
        Assert.Null(model.Receipt); Assert.Null(model.Pending);
        Assert.Equal(command, vault.Pending(command.Account, command.Origin));
    }

    [Fact]
    public async Task AReviewThatExpiredCannotStartANewMove()
    {
        var (command, review, raw) = Fixture();
        var vault = new TeamTaskMoveVault(new MemorySecretVault()); var peer = new FakeMove(raw, command.Account, command.Origin);
        var model = new TeamTaskMoveModel(command.Account, command.Origin, vault, peer);
        await model.SendAsync(command, review.Expires.AddSeconds(5));
        Assert.Empty(peer.Calls); Assert.Null(vault.Pending(command.Account, command.Origin)); Assert.Equal(TeamTaskMoveModel.NotPrepared, model.Message);
    }

    [Fact]
    public void VaultIsolatesAccountServerAndClearsOnlyTheReviewedIntent()
    {
        var (command, _, _) = Fixture();
        var vault = new TeamTaskMoveVault(new MemorySecretVault());
        vault.Begin(command);
        var other = new TeamTaskMoveCommand(command.Account, "https://other.example", command.Body);
        vault.Begin(other);
        var body = command.Body.Clone(); body["request_id"] = Rec.NewId();
        var replacement = new TeamTaskMoveCommand(command.Account, command.Origin, body);
        Assert.ThrowsAny<BackendException>(() => vault.Begin(replacement));
        Assert.ThrowsAny<OperationCanceledException>(() => vault.Clear(replacement));
        vault.RemoveAccount(command.Account, command.Origin);
        Assert.Null(vault.Pending(command.Account, command.Origin));
        Assert.Equal(other, vault.Pending(command.Account, other.Origin));
    }

    [Fact]
    public void ConfirmedMoveUndoRedoStayOneHistoryChainAcrossVaults()
    {
        var io = new MemorySecretVault(); var vault = new TeamTaskMoveVault(io);
        var (move, _, _) = Fixture();
        for (var index = 0; index < 3; index++)
        {
            var (command, _, _) = Fixture(index);
            vault.Begin(command); vault.Confirm(command);
            var state = new TeamTaskMoveVault(io).State(command.Account, command.Origin);
            Assert.Null(state.Pending); Assert.Single(state.History); Assert.Equal(move.Id, state.History[0].Id);
            Assert.Equal(command, state.History[0].Latest); Assert.Equal(index == 1, state.History[0].IsUndone);
            Assert.Equal(index + 1, state.History[0].Acknowledged.Count);
            Assert.Equal(command.Id, state.History[0].InverseScope().Undoes);
        }
        // A delayed first-window acknowledgement cannot rewind a later Redo.
        vault.Confirm(move);
        Assert.Equal(Fixture(2).Command.Id, vault.State(move.Account, move.Origin).History[0].Latest.Id);
    }

    [Fact]
    public void ClearingARetryNeverErasesAnEarlierAcceptedMove()
    {
        var (move, _, _) = Fixture(); var (undo, _, _) = Fixture(1);
        var vault = new TeamTaskMoveVault(new MemorySecretVault());
        vault.Begin(move); vault.Confirm(move);
        vault.Begin(undo); vault.Clear(undo);
        var state = vault.State(move.Account, move.Origin);
        Assert.Null(state.Pending); Assert.Equal(move, state.History[0].Latest);
    }

    [Fact]
    public void JournalMigratesAnOldPendingCommandAndRefusesCorruptOrForeignHistory()
    {
        var (command, _, _) = Fixture();
        var io = new MemorySecretVault();
        var key = TeamTaskMoveVault.Prefix + command.Account + "." + CloudText.Sha256Hex(command.Origin);
        io.Set(key, new JsonObject { ["version"] = 1, ["command"] = command.ToJson() }.ToJsonString());
        var vault = new TeamTaskMoveVault(io);
        var initial = vault.State(command.Account, command.Origin);
        Assert.Equal(command, initial.Pending); Assert.Empty(initial.History);
        vault.Confirm(command);
        Assert.Equal(command.Id, vault.State(command.Account, command.Origin).History.Single().Latest.Id);
        var stored = Rec.ParseObject(io.Get(key)!);
        stored.Arr("history")![0]!.AsObject().Obj("latest")!["account"] = Rec.NewId();
        io.Set(key, stored.ToJsonString());
        Assert.ThrowsAny<BackendException>(() => vault.State(command.Account, command.Origin));
        Assert.Equal(stored.ToJsonString(), io.Get(key));
        vault.RemoveAccount(command.Account, command.Origin);
        Assert.Empty(vault.State(command.Account, command.Origin).History);
    }

    // ---- admission

    static (TeamTaskMoveAdmission Admission, TeamWorkspaceAccess Access, JsonObject Task, TeamTaskMoveScope Scope) AdmissionFixture(string role = "editor")
    {
        var (command, review, _) = Fixture(); var s = command.Scope;
        string Id(int n) => "ec440000-0000-4000-8000-00000000000" + n;
        var rows = new (string Id, string Role, bool Archived, bool Send, string? Team)[]
        {
            (s.Source, role, false, role != "viewer", s.Team), (s.Destination, "editor", false, true, s.Team), (Id(1), "viewer", false, false, s.Team),
            (Id(2), "editor", true, false, s.Team), (Id(3), "owner", false, true, null), (Id(4), "manager", false, true, "ec440000-0000-4000-8000-0000000000ff"),
        }.OrderBy(r => r.Id, StringComparer.Ordinal).ToArray();
        var boundary = new JsonObject
        {
            ["workspace_boundary_protocol"] = 1, ["account"] = s.Account, ["native_team_reads_enabled"] = true, ["setup_paused"] = false, ["token"] = new string('a', 64),
            ["teams"] = new JsonArray(new[] { s.Team, "ec440000-0000-4000-8000-0000000000ff" }.OrderBy(x => x, StringComparer.Ordinal).Select(t => (JsonNode?)new JsonObject { ["id"] = t, ["state"] = "active", ["revision"] = 1, ["access_revision"] = 1 }).ToArray()),
            ["projects"] = new JsonArray(rows.Select(r => (JsonNode?)new JsonObject { ["id"] = r.Id, ["role"] = r.Role, ["archived"] = r.Archived, ["can_send_tasks"] = r.Send, ["team_id"] = r.Team }).ToArray()),
        };
        var access = new TeamWorkspaceAccess(WorkspaceBoundary.Parse(boundary, s.Account), s.Origin);
        var task = review.Task.Clone();
        return (new TeamTaskMoveAdmission(task, access), access, task, s);
    }

    [Fact]
    public void AdmissionFiltersDestinationsAndFreezesTheWholeSource()
    {
        var (admission, access, task, scope) = AdmissionFixture();
        Assert.Equal([scope.Destination], admission.Destinations(task, access, 0));
        Assert.Equal(scope, admission.Scope(scope.Destination, task, access, 0, scope.Account, scope.Origin));
        var changed = task.Clone(); changed["description"] = "New shared notes";
        Assert.ThrowsAny<BackendException>(() => admission.Destinations(changed, access, 0));
        Assert.ThrowsAny<BackendException>(() => admission.Destinations(task, access, 1));
        Assert.ThrowsAny<BackendException>(() => admission.Destinations(null, access, 0));
        Assert.ThrowsAny<BackendException>(() => admission.Scope(Rec.NewId(), task, access, 0, scope.Account, scope.Origin));
        Assert.ThrowsAny<BackendException>(() => admission.Destinations(task, access, 0, new string('b', 64)));
        var flags = TeamFeatureFlags.Current;
        try
        {
            TeamFeatureFlags.Current = flags with { TeamsEnabled = false };
            Assert.ThrowsAny<BackendException>(() => admission.Destinations(task, access, 0));
        }
        finally { TeamFeatureFlags.Current = flags; }
    }

    [Fact]
    public void AViewerCannotStartAMove()
        => Assert.ThrowsAny<BackendException>(() => AdmissionFixture("viewer"));

    // ---- request shape

    [Fact]
    public async Task ClientSendsOneExactMoveRequestWithoutAPersonalFallback()
    {
        var (command0, _, raw) = Fixture();
        await using var fx = new Fx(false);
        fx.Http.ReplyWith("POST", "/rest/v1/rpc/taskfold_team_task_move", _ => (200, raw.ToJsonString()));
        var backend = new Backend(Fx.Config, fx.Http, fx.Vault, fx.Time, fx.MakeSession(account: command0.Account));
        var command = new TeamTaskMoveCommand(command0.Account, TeamRpc.Origin(backend), command0.Body);
        var raw2 = raw.Clone();
        var client = new TeamTaskMoveClient(backend);
        var receipt = await client.MoveAsync(command);
        Assert.Equal(command.Confirmed(raw2), receipt);
        var call = Assert.Single(fx.Http.Requests);
        Assert.Equal("/rest/v1/rpc/taskfold_team_task_move", new Uri(call.Path, UriKind.RelativeOrAbsolute).IsAbsoluteUri ? new Uri(call.Path).AbsolutePath : call.Path);
        Assert.Equal("POST", call.Method.Method);
        Assert.Equal("no-store", call.Header("Cache-Control"));
        Assert.True(Rec.Same(new JsonObject { ["_operation"] = "move", ["_body"] = command.Body.Clone() }, call.Json));
    }

    [Fact]
    public async Task ClientSendsReviewAndReviewUndoOperationsAndChecksTheAnswer()
    {
        var (command0, review0, _) = Fixture();
        await using var fx = new Fx(false);
        var backend = new Backend(Fx.Config, fx.Http, fx.Vault, fx.Time, fx.MakeSession(account: command0.Account));
        var origin = TeamRpc.Origin(backend);
        var scope = new TeamTaskMoveScope(command0.Account, origin, command0.Scope.Team, command0.Scope.Task, command0.Scope.Generation, command0.Scope.Source, command0.Scope.Destination);
        fx.Http.ReplyWith("POST", "/rest/v1/rpc/taskfold_team_task_move", _ => (200, Sample().Obj("review")!.ToJsonString()));
        var review = await new TeamTaskMoveClient(backend).ReviewAsync(scope);
        Assert.Equal(review0.Token, review.Token);
        Assert.Equal("review", fx.Http.Requests[0].Json.Str("_operation"));
        Assert.True(Rec.Same(scope.Body, fx.Http.Requests[0].Json.Obj("_body")));
        Assert.Equal("review_undo", new TeamTaskMoveScope(command0.Account, origin, scope.Team, scope.Task, scope.Generation, scope.Destination, scope.Source, command0.Id).ReviewOperation);
    }

    [Fact]
    public async Task ClientRefusesAWrongAccountBeforeAnyRequest()
    {
        var (command, _, _) = Fixture();
        await using var fx = new Fx(true);
        var client = new TeamTaskMoveClient(fx.Backend);
        var foreign = new TeamTaskMoveCommand(command.Account, TeamRpc.Origin(fx.Backend), command.Body);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.MoveAsync(foreign));
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task AMissingFunctionIsReportedAsUnavailable()
    {
        var (command0, _, _) = Fixture();
        await using var fx = new Fx(false);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_task_move", 404, """{"code":"PGRST202","message":"missing"}""");
        var backend = new Backend(Fx.Config, fx.Http, fx.Vault, fx.Time, fx.MakeSession(account: command0.Account));
        var command = new TeamTaskMoveCommand(command0.Account, TeamRpc.Origin(backend), command0.Body);
        await Assert.ThrowsAsync<TeamWorkspaceUnavailable>(() => new TeamTaskMoveClient(backend).MoveAsync(command));
    }
}
