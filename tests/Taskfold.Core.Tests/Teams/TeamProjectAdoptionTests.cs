using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Ported from the Mac's TeamProjectAdoptionTests: the real SQL-output fixtures, the review and command rules, the recovery model and the request shape.</summary>
public class TeamProjectAdoptionTests
{
    sealed class FlakyVault : ISecretVault
    {
        readonly MemorySecretVault _inner = new();
        public bool FailSet, FailRemove;
        public string? Get(string key) => _inner.Get(key);
        public void Set(string key, string value) { if (FailSet) throw new IOException("write"); _inner.Set(key, value); }
        public bool Remove(string key) { if (FailRemove) throw new IOException("remove"); return _inner.Remove(key); }
    }

    sealed class Peer(JsonObject reply, string account, string origin) : ITeamProjectAdoptionService
    {
        public string Account { get; } = account;
        public string Origin { get; } = origin;
        public readonly List<TeamProjectAdoptionCommand> Calls = [];
        readonly HashSet<string> _applied = [];
        public bool Lose, Foreign;
        public Action? OnReply;
        public Task<TeamOrganizationOverview> TeamsAsync(CancellationToken ct = default) => throw TeamProjectAdoptionValue.Invalid;
        public Task<TeamOrganizationDetail> TeamAsync(string team, CancellationToken ct = default) => throw TeamProjectAdoptionValue.Invalid;
        public Task<TeamProjectAdoptionInspection> InspectAsync(TeamProjectAdoptionScope scope, CancellationToken ct = default) => throw TeamProjectAdoptionValue.Invalid;
        public Task<TeamProjectAdoptionReview> ReviewAsync(TeamProjectAdoptionInspection inspection, IReadOnlyList<TeamProjectAdoptionDecision> decisions, TeamProjectConnectionPolicy? connection = null, TeamProjectRecordingPolicy? recording = null, ProjectFileConsent? files = null, CancellationToken ct = default) => throw TeamProjectAdoptionValue.Invalid;
        public Task<TeamProjectAdoptionReceipt> AdoptAsync(TeamProjectAdoptionCommand command, CancellationToken ct = default)
        {
            Calls.Add(command);
            if (Lose) { Lose = false; _applied.Add(command.Id); throw new BackendException(BackendErrorKind.Offline, "offline"); }
            var raw = reply.Clone(); raw["request_id"] = command.Id; raw["replayed"] = !_applied.Add(command.Id);
            if (Foreign) raw["account"] = Rec.NewId();
            var result = command.Confirmed(raw); OnReply?.Invoke();
            return Task.FromResult(result);
        }
    }

    sealed record Fix(JsonObject Raw, TeamProjectAdoptionInspection Inspection, TeamProjectAdoptionReview Review, TeamProjectAdoptionCommand Command);

    static JsonObject Load(string name) => TeamFixtures.Load(name);
    static DateTimeOffset BeforeExpiry(TeamProjectAdoptionReview r) => r.Expires.AddSeconds(-60);

    static TeamProjectAdoptionScope ScopeOf(JsonObject raw, TeamProjectAdoptionVisibility? visibility = null)
    {
        var b = raw.Obj("body")!;
        return new TeamProjectAdoptionScope(raw.Str("account")!, raw.Str("origin")!, b.Str("team_id")!, b.Arr("roots")!.Select(n => n!.GetValue<string>()), visibility ?? TeamProjectAdoptionVisibilities.Parse(b.Str("visibility"))!.Value);
    }

    static List<TeamProjectAdoptionDecision> DecisionsOf(JsonObject raw) => raw.Arr("decisions")!.Select(n => new TeamProjectAdoptionDecision(n!.AsObject())).ToList();

    static Fix Fixture(string name = "team-project-adoption-v1", TeamProjectConnectionPolicy? pause = null, TeamProjectRecordingPolicy? recording = null)
    {
        var raw = Load(name);
        Assert.True(raw.Bool("syntheticOnly")); Assert.True(raw.Bool("containerRemoved"));
        var scope = ScopeOf(raw);
        var inspection = new TeamProjectAdoptionInspection(raw.Obj("inspect")!, scope);
        var review = new TeamProjectAdoptionReview(raw.Obj("review")!, inspection, DecisionsOf(raw), pause, recording);
        var command = TeamProjectAdoptionCommand.FromReview(review, raw.Obj("command")!.Str("request_id"), BeforeExpiry(review));
        return new Fix(raw, inspection, review, command);
    }

    static JsonObject With(JsonObject o, Action<JsonObject> change) { var c = o.Clone(); change(c); return c; }

    // ---- real SQL fixtures

    [Fact]
    public void ActualSqlInspectionReviewCommandAndReceipt()
    {
        var f = Fixture();
        Assert.Equal(2, f.Inspection.Projects.Count); Assert.Contains(f.Inspection.Projects, p => p.Archived); Assert.Equal(2, f.Inspection.People.Count);
        Assert.Equal(1, f.Review.AssignmentsCleared); Assert.Equal(2, f.Review.InvitationsClosed); Assert.True(f.Review.CanCommit);
        Assert.True(Rec.Same(f.Raw.Obj("command"), f.Command.Body));
        Assert.False(f.Command.Confirmed(f.Raw.Obj("receipt")!).Replayed);
        Assert.Equal(f.Command, TeamProjectAdoptionCommand.FromJson(f.Command.ToJson()));
    }

    [Fact]
    public void ActualChildRecordFixtureReviewsAndConfirms()
    {
        var f = Fixture("team-child-project-adoption-v1");
        Assert.True(f.Inspection.SupportsChildRecordCustody); Assert.Equal(1, f.Inspection.PrivateSubtaskUndoCount);
        Assert.Equal(2, f.Inspection.Projects.Count); Assert.Equal(1, f.Review.AssignmentsCleared);
        Assert.Null(f.Command.Body["subtask_undo_policy"]); Assert.Null(f.Command.Body["private_subtask_undo_count"]);
        Assert.False(f.Command.Confirmed(f.Raw.Obj("receipt")!).Replayed);
        Assert.Equal(f.Command, TeamProjectAdoptionCommand.FromJson(f.Command.ToJson()));
        Assert.DoesNotContain(f.Inspection.Scope.Team, f.Command.ToString());
    }

    [Fact]
    public void ALegacyInspectionDoesNotClaimPrivateSubtaskRetention()
    {
        var f = Fixture();
        Assert.False(f.Inspection.SupportsChildRecordCustody); Assert.Equal(0, f.Inspection.PrivateSubtaskUndoCount);
    }

    static JsonObject Custody(JsonObject inspect, JsonNode? count)
        => With(inspect, v =>
        {
            v["child_record_custody_protocol"] = 1;
            var c = v.Obj("contents")!;
            c["child_record_custody_protocol"] = 1; c["subtask_undo_policy"] = "kept_private_no_restore"; c["private_subtask_undo_count"] = count?.DeepClone();
        });

    [Fact]
    public void ChildCustodyNeedsPairedVersionPolicyAndABoundedCount()
    {
        var f = Fixture(); var inspect = f.Raw.Obj("inspect")!;
        foreach (var n in new[] { 0, 1, 64 })
        {
            var i = new TeamProjectAdoptionInspection(Custody(inspect, n), f.Inspection.Scope);
            Assert.True(i.SupportsChildRecordCustody); Assert.Equal(n, i.PrivateSubtaskUndoCount);
        }
        foreach (JsonNode? bad in new JsonNode?[] { -1, 65, 0.5, "1", null, true })
            Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(Custody(inspect, bad), f.Inspection.Scope));
        foreach (var key in new[] { "child_record_custody_protocol", "subtask_undo_policy", "private_subtask_undo_count" })
            Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(With(Custody(inspect, 1), v => v.Obj("contents")!.Remove(key)), f.Inspection.Scope));
        foreach (JsonNode? version in new JsonNode?[] { 2, "1", null, true })
            Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(With(Custody(inspect, 1), v => v["child_record_custody_protocol"] = version?.DeepClone()), f.Inspection.Scope));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(With(Custody(inspect, 1), v => v.Obj("contents")!["subtask_undo_policy"] = "publish"), f.Inspection.Scope));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(With(Custody(inspect, 1), v => v.Remove("child_record_custody_protocol")), f.Inspection.Scope));
    }

    [Fact]
    public void CustodyPolicyCannotChangeBetweenInspectionAndReview()
    {
        var f = Fixture();
        var review = With(f.Raw.Obj("review")!, v => { v["child_record_custody_protocol"] = 1; var c = v.Obj("contents")!; c["child_record_custody_protocol"] = 1; c["subtask_undo_policy"] = "kept_private_no_restore"; c["private_subtask_undo_count"] = 0; });
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionReview(review, f.Inspection, DecisionsOf(f.Raw)));
    }

    [Fact]
    public void ChildHistoryHasAnExplicitBoundedVersion()
    {
        var f = Fixture(); var scope = f.Inspection.Scope;
        Assert.False(f.Inspection.SupportsChildHistory);
        var counted = With(f.Raw.Obj("inspect")!, v => v.Obj("contents")!.Obj("counts")!["task_node_activity"] = 12);
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(counted, scope));
        var value = With(counted, v => v["child_history_protocol"] = 1);
        var reading = new TeamProjectAdoptionInspection(value, scope);
        Assert.True(reading.SupportsChildHistory); Assert.Equal(12, reading.Count("task_node_activity"));
        foreach (JsonNode? version in new JsonNode?[] { 2, "1", null, true })
            Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(With(value, v => v["child_history_protocol"] = version?.DeepClone()), scope));
        foreach (JsonNode? count in new JsonNode?[] { -1, 1.5, 100_000, 100_001, "12", null })
            Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(With(value, v => v.Obj("contents")!.Obj("counts")!["task_node_activity"] = count?.DeepClone()), scope));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(With(f.Raw.Obj("inspect")!, v => v["child_history_protocol"] = 1), scope));
    }

    [Fact]
    public void ActualSqlChildHistoryFixtureReviewsWithAPauseAndRefusesAStaleCount()
    {
        var f = Fixture("team-project-adoption-child-history-v1", TeamProjectConnectionPolicy.Pause);
        Assert.True(f.Inspection.SupportsChildHistory); Assert.True(f.Inspection.Count("task_node_activity") > 0);
        Assert.True(Rec.Same(f.Raw.Obj("command"), f.Command.Body));
        Assert.NotNull(f.Command.Confirmed(f.Raw.Obj("receipt")!).Command.ConnectionEffects);
        var stale = With(f.Raw.Obj("review")!, v => { var counts = v.Obj("contents")!.Obj("counts")!; counts["task_node_activity"] = counts.Int("task_node_activity") + 1; });
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionReview(stale, f.Inspection, DecisionsOf(f.Raw), TeamProjectConnectionPolicy.Pause));
    }

    // ---- recordings

    static JsonObject WithRecordings(JsonObject inspect, JsonNode? inventory) => With(inspect, v => v.Obj("contents")!["recording_custody"] = inventory?.DeepClone());
    static JsonObject Inventory(int published, int pending, int retained, int unavailable) => new() { ["protocol"] = 1, ["published"] = published, ["pending"] = pending, ["retained"] = retained, ["unavailable"] = unavailable };

    [Fact]
    public void ARecordingInventoryCannotEnableTransferBeforeCustodyIsCommitted()
    {
        var f = Fixture();
        var contents = (JsonObject)f.Raw.Obj("inspect")!.Obj("contents")!.Clone(); contents["recording_custody"] = Inventory(2, 1, 1, 1);
        var inspect = With(f.Raw.Obj("inspect")!, v => v["contents"] = contents.Clone()); var review = With(f.Raw.Obj("review")!, v => v["contents"] = contents.Clone());
        var inspection = new TeamProjectAdoptionInspection(inspect, f.Inspection.Scope);
        var parsed = new TeamProjectAdoptionReview(review, inspection, DecisionsOf(f.Raw));
        Assert.False(parsed.CanCommit);
        Assert.ThrowsAny<BackendException>(() => TeamProjectAdoptionCommand.FromReview(parsed, now: BeforeExpiry(parsed)));
    }

    [Fact]
    public void AMalformedRecordingInventoryNeverBecomesConsent()
    {
        var f = Fixture(); var summary = Inventory(1, 0, 0, 0);
        var invalid = new List<JsonNode?> { null, "1", new JsonObject() };
        foreach (var (key, value) in new (string, JsonNode)[] { ("protocol", 2), ("published", -1), ("pending", 0.5), ("retained", true), ("unavailable", 2), ("published", 10_001), ("inventory_hash", new string('a', 64)) })
        { var bad = (JsonObject)summary.DeepClone(); bad[key] = value; invalid.Add(bad); }
        var missing = (JsonObject)summary.DeepClone(); missing.Remove("pending"); invalid.Add(missing);
        invalid.Add(Inventory(10_000, 1, 0, 0));
        foreach (var bad in invalid) Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(WithRecordings(f.Raw.Obj("inspect")!, bad), f.Inspection.Scope));
    }

    [Fact]
    public void ARecordingInventoryCannotChangeBetweenInspectionAndReview()
    {
        var f = Fixture();
        var inspection = new TeamProjectAdoptionInspection(WithRecordings(f.Raw.Obj("inspect")!, Inventory(1, 0, 0, 0)), f.Inspection.Scope);
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionReview(f.Raw.Obj("review")!, inspection, DecisionsOf(f.Raw)));
    }

    [Fact]
    public void ActualSqlRecordingInventoryKeepsPrivateDetailsOnTheServer()
    {
        var raw = Load("team-project-recordings-v1");
        var inspection = new TeamProjectAdoptionInspection(raw.Obj("inspect")!, ScopeOf(raw));
        Assert.Equal(2, inspection.RecordingInventory!.Published);
        var review = new TeamProjectAdoptionReview(raw.Obj("review")!, inspection, []);
        Assert.False(review.CanCommit);
        Assert.ThrowsAny<BackendException>(() => TeamProjectAdoptionCommand.FromReview(review, now: BeforeExpiry(review)));
    }

    [Fact]
    public void ActualSqlRecordingConsentCommandAndReceipt()
    {
        var f = Fixture("team-project-recording-transfer-v1", recording: TeamProjectRecordingPolicy.Published);
        Assert.True(f.Inspection.RecordingTransferSupported); Assert.True(f.Review.CanCommit);
        Assert.Equal(TeamProjectRecordingPolicy.Published, f.Review.RecordingPolicy); Assert.Equal(2, f.Command.RecordingCount);
        Assert.True(Rec.Same(f.Raw.Obj("command"), f.Command.Body));
        Assert.False(f.Command.Confirmed(f.Raw.Obj("receipt")!).Replayed);
        Assert.True(f.Command.Confirmed(f.Raw.Obj("replayed")!).Replayed);
        Assert.Equal(f.Command, TeamProjectAdoptionCommand.FromJson(f.Command.ToJson()));
    }

    [Fact]
    public void RecordingSupportNeverSubstitutesForExplicitConsent()
    {
        var f = Fixture("team-project-recording-transfer-v1", recording: TeamProjectRecordingPolicy.Published);
        var decisions = f.Review.Decisions;
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionReview(f.Raw.Obj("review")!, f.Inspection, decisions));
        var none = With(f.Raw.Obj("review")!, v => { v.Remove("recording_policy"); v.Remove("recording_count"); });
        var review = new TeamProjectAdoptionReview(none, f.Inspection, decisions);
        Assert.False(review.CanCommit);
        Assert.ThrowsAny<BackendException>(() => TeamProjectAdoptionCommand.FromReview(review, now: BeforeExpiry(review)));
        Assert.Null(f.Inspection.ReviewBody(decisions)["recording_policy"]);
        Assert.Equal("published_recordings_v1", f.Inspection.ReviewBody(decisions, recording: TeamProjectRecordingPolicy.Published).Str("recording_policy"));
    }

    [Fact]
    public void ARecordingCapabilityMustMatchTheAvailableInventory()
    {
        var f = Fixture("team-project-recording-transfer-v1", recording: TeamProjectRecordingPolicy.Published);
        foreach (JsonNode? capability in new JsonNode?[] { null, new JsonObject { ["protocol"] = 2, ["supported"] = true }, new JsonObject { ["protocol"] = 1, ["supported"] = "true" }, new JsonObject { ["protocol"] = 1, ["supported"] = true, ["extra"] = true } })
            Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(With(f.Raw.Obj("inspect")!, v => v.Obj("contents")!["recording_transfer"] = capability?.DeepClone()), f.Inspection.Scope));
        foreach (var key in new[] { "pending", "retained", "unavailable" })
            Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(With(f.Raw.Obj("inspect")!, v => v.Obj("contents")!.Obj("recording_custody")![key] = 1), f.Inspection.Scope));
    }

    [Fact]
    public void ASavedRecordingConsentAndItsCountAreBoundTogether()
    {
        var f = Fixture("team-project-recording-transfer-v1", recording: TeamProjectRecordingPolicy.Published);
        foreach (JsonNode? count in new JsonNode?[] { null, 0, -1, 10_001, true })
            Assert.ThrowsAny<BackendException>(() => TeamProjectAdoptionCommand.FromJson(With(Rec.ParseObject(f.Command.ToJson()), o => o["recordingCount"] = count?.DeepClone()).ToJsonString()));
        foreach (JsonNode? count in new JsonNode?[] { null, 1, 2.5, true })
            Assert.ThrowsAny<BackendException>(() => f.Command.Confirmed(With(f.Raw.Obj("receipt")!, v => v["recording_count"] = count?.DeepClone())));
        Assert.ThrowsAny<BackendException>(() => f.Command.Confirmed(With(f.Raw.Obj("receipt")!, v => v["recording_policy"] = null)));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionReview(With(f.Raw.Obj("review")!, v => v["recording_count"] = 1), f.Inspection, f.Review.Decisions, recording: TeamProjectRecordingPolicy.Published));
    }

    [Fact]
    public void ActualSqlMixedRecordingMoveAndStopContract()
    {
        var f = Fixture("team-project-unfinished-recordings-v1", recording: TeamProjectRecordingPolicy.StopUnfinished);
        Assert.Equal(TeamProjectRecordingPolicy.StopUnfinished, f.Inspection.SupportedRecordingPolicy);
        Assert.True(Rec.Same(f.Raw.Obj("command"), f.Command.Body));
        Assert.NotNull(f.Command.UnfinishedRecordingCount); Assert.True(f.Command.UnfinishedRecordingCount > 0);
        Assert.False(f.Command.Confirmed(f.Raw.Obj("receipt")!).Replayed);
        Assert.Equal(f.Command, TeamProjectAdoptionCommand.FromJson(f.Command.ToJson()));
        var policyless = With(f.Raw.Obj("review")!, v => { v.Remove("recording_policy"); v.Remove("recording_count"); v.Remove("unfinished_recording_count"); });
        Assert.False(new TeamProjectAdoptionReview(policyless, f.Inspection, f.Review.Decisions).CanCommit);
        Assert.ThrowsAny<BackendException>(() => f.Command.Confirmed(With(f.Raw.Obj("receipt")!, v => v.Remove("unfinished_recording_count"))));
        Assert.ThrowsAny<BackendException>(() => f.Command.Confirmed(With(f.Raw.Obj("receipt")!, v => v["recording_policy"] = "published_recordings_v1")));
    }

    [Fact]
    public void ActualSqlPrivateHistoryBindsEveryCountAndTheConnectionPause()
    {
        var raw = Load("team-project-private-history-v1");
        var scope = ScopeOf(raw, TeamProjectAdoptionVisibility.Team);
        var inspection = new TeamProjectAdoptionInspection(raw.Obj("inspect")!, scope);
        Assert.Equal(TeamProjectRecordingPolicy.PrivateHistory, inspection.SupportedRecordingPolicy);
        var review = new TeamProjectAdoptionReview(raw.Obj("review")!, inspection, DecisionsOf(raw), TeamProjectConnectionPolicy.Pause, TeamProjectRecordingPolicy.PrivateHistory);
        var command = TeamProjectAdoptionCommand.FromReview(review, raw.Obj("command")!.Str("request_id"), BeforeExpiry(review));
        Assert.True(Rec.Same(raw.Obj("command"), command.Body));
        Assert.NotNull(command.RetainedRecordingCount); Assert.NotNull(command.ConnectionEffects);
        Assert.False(command.Confirmed(raw.Obj("receipt")!).Replayed);
        Assert.Equal(command, TeamProjectAdoptionCommand.FromJson(command.ToJson()));
        Assert.ThrowsAny<BackendException>(() => command.Confirmed(With(raw.Obj("receipt")!, v => v.Remove("retained_recording_count"))));
        var body = command.Body.Clone(); body["retained_recording_count"] = 99;
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionCommand(command.Account, command.Origin, body, command.Projects, command.AssignmentsCleared, command.InvitationsClosed, command.ConnectionEffects, command.RecordingCount, command.UnfinishedRecordingCount, command.RetainedRecordingCount));
    }

    // ---- inspection, review and command rules

    [Fact]
    public void EveryAcceptedCollaboratorNeedsAnExplicitDecision()
    {
        var f = Fixture();
        Assert.ThrowsAny<BackendException>(() => f.Inspection.ReviewBody([]));
        Assert.ThrowsAny<BackendException>(() => f.Inspection.ReviewBody(f.Review.Decisions.Concat([f.Review.Decisions[0]]).ToList()));
        var outsider = f.Inspection.People.First(p => !p.Eligible);
        var bad = f.Review.Decisions.Select(d => new TeamProjectAdoptionDecision(d.Project, d.User, d.User == outsider.User ? TeamProjectAdoptionChoice.Editor : d.Choice)).ToList();
        Assert.ThrowsAny<BackendException>(() => f.Inspection.ReviewBody(bad));
    }

    [Fact]
    public void TheSourceForestCannotBeRetargetedOrFabricated()
    {
        var f = Fixture(); var inspect = f.Raw.Obj("inspect")!;
        foreach (var (key, value) in new (string, JsonNode?)[] { ("account", Rec.NewId()), ("team_id", Rec.NewId()), ("creates_memberships", true), ("automatic_undo", true), ("inspection_token", "bad"), ("destination_archived", null) })
            Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(With(inspect, v => v[key] = value?.DeepClone()), f.Inspection.Scope));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(With(inspect, v => v.Arr("projects")![1]!["parent_id"] = Rec.NewId()), f.Inspection.Scope));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(With(inspect, v => { var p = v.Arr("projects")!; var first = p[0]!.DeepClone(); p.Clear(); p.Add(first.DeepClone()); p.Add(first); }), f.Inspection.Scope));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionScope(f.Inspection.Scope.Account, "http://synthetic.example", f.Inspection.Scope.Team, f.Inspection.Scope.Roots, TeamProjectAdoptionVisibility.Private));
    }

    [Fact]
    public void AReviewCannotChangeAChoiceOrHideAnInvitation()
    {
        var f = Fixture(); var review = f.Raw.Obj("review")!;
        foreach (var (key, value) in new (string, JsonNode)[] { ("assignments_cleared", -1), ("invitations_closed", 0), ("expires_at", "2026-10-25T10:00:00+01:00"), ("review_token", "bad"), ("requires_provider_custody", true) })
            Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionReview(With(review, v => v[key] = value.DeepClone()), f.Inspection, f.Review.Decisions));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionReview(With(review, v => v.Arr("decisions")![0]!["role"] = "viewer"), f.Inspection, f.Review.Decisions));
    }

    [Fact]
    public void FreshAuthoringAndAnExpiredRetryAreDifferent()
    {
        var f = Fixture();
        Assert.ThrowsAny<BackendException>(() => TeamProjectAdoptionCommand.FromReview(f.Review, now: f.Review.Expires));
        Assert.ThrowsAny<BackendException>(() => TeamProjectAdoptionCommand.FromReview(f.Review, now: f.Review.Expires.AddMinutes(-17)));
        Assert.NotEqual(f.Command.Id, TeamProjectAdoptionCommand.FromReview(f.Review, now: BeforeExpiry(f.Review)).Id);
        Assert.Equal(f.Command, TeamProjectAdoptionCommand.FromJson(f.Command.ToJson()));
    }

    [Fact]
    public void OnlyIdentityAndProofFieldsEnterThePrivateRetry()
    {
        var f = Fixture(); var text = f.Command.ToJson();
        foreach (var privateText in new[] { "Studio plan", "Never put task text", "example.invalid", "data:text/plain", "Design Studio" }) Assert.DoesNotContain(privateText, text);
        Assert.Equal("Private project transfer request", f.Command.ToString());
        foreach (var (key, value) in new (string, JsonNode?)[] { ("task", "Private text"), ("review_token", "bad"), ("request_id", null), ("expires_at", "bad") })
            Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionCommand(f.Command.Account, f.Command.Origin, With(f.Command.Body, b => b[key] = value?.DeepClone()), f.Command.Projects, f.Command.AssignmentsCleared, f.Command.InvitationsClosed));
        var withFile = With(Rec.ParseObject(text), o => o["fileConsent"] = new JsonObject());
        Assert.ThrowsAny<BackendException>(() => TeamProjectAdoptionCommand.FromJson(withFile.ToJsonString()));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionCommand(f.Command.Account, f.Command.Origin, With(f.Command.Body, b => b["file_policy"] = "x"), f.Command.Projects, f.Command.AssignmentsCleared, f.Command.InvitationsClosed));
    }

    [Fact]
    public void AReceiptNeedsTheWholeReviewedForestAndExactCounts()
    {
        var f = Fixture();
        foreach (var (key, value) in new (string, JsonNode)[] { ("account", Rec.NewId()), ("request_id", Rec.NewId()), ("project_ids", new JsonArray(f.Command.Projects[0])), ("assignments_cleared", 0), ("invitations_closed", 0), ("applied", false), ("automatic_undo", true) })
            Assert.ThrowsAny<BackendException>(() => f.Command.Confirmed(With(f.Raw.Obj("receipt")!, v => v[key] = value.DeepClone())));
        Assert.ThrowsAny<BackendException>(() => f.Command.Confirmed(With(f.Raw.Obj("receipt")!, v => v["file_transfer"] = new JsonObject())));
    }

    [Fact]
    public void ArchiveStateSeparatesOwnStateFromDestinationInheritance()
    {
        var f = Fixture(); var scope = f.Inspection.Scope;
        Inspect(Mutate(f.Raw.Obj("inspect")!, root => { root["source_ancestor_archived"] = true; root["is_archived"] = false; }, _ => { }, false), out var detached);
        Assert.True(detached.Projects[0].Inherited); Assert.False(detached.InheritsArchiveAfter(detached.Projects[0])); Assert.True(detached.Projects[1].Archived);
        Inspect(Mutate(f.Raw.Obj("inspect")!, root => root["is_archived"] = true, child => { child["is_archived"] = false; child["source_ancestor_archived"] = true; }, false), out var withParent);
        Assert.True(withParent.InheritsArchiveAfter(withParent.Projects[1]));
        Inspect(Mutate(f.Raw.Obj("inspect")!, root => root["is_archived"] = false, child => { child["is_archived"] = false; child["source_ancestor_archived"] = true; }, true), out var archivedDestination);
        Assert.True(archivedDestination.InheritsArchiveAfter(archivedDestination.Projects[0])); Assert.True(archivedDestination.InheritsArchiveAfter(archivedDestination.Projects[1]));
        void Inspect(JsonObject raw, out TeamProjectAdoptionInspection i) => i = new TeamProjectAdoptionInspection(raw, scope);
    }

    static JsonObject Mutate(JsonObject inspect, Action<JsonObject> root, Action<JsonObject> child, bool destinationArchived)
        => With(inspect, v => { var p = v.Arr("projects")!; root(p[0]!.AsObject()); child(p[1]!.AsObject()); v["destination_archived"] = destinationArchived; });

    // ---- connections

    [Fact]
    public void ActualSqlPausePolicyAndReceiptCounts()
    {
        var f = Fixture("team-project-adoption-connections-v1", TeamProjectConnectionPolicy.Pause);
        Assert.True(f.Inspection.HasConnections); Assert.True(f.Inspection.SupportsConnectionPause); Assert.True(f.Inspection.ConnectionPauseSupported); Assert.False(f.Inspection.CommitSupported);
        Assert.True(f.Review.CanCommit); Assert.Equal(TeamProjectConnectionPolicy.Pause, f.Review.ConnectionPolicy);
        var v = f.Review.ConnectionEffects!.Values;
        Assert.Equal(1, v["email_routes_paused"]); Assert.Equal(1, v["project_webhooks_paused"]); Assert.Equal(1, v["pending_webhooks_cancelled"]); Assert.Equal(1, v["global_webhooks_excluded"]); Assert.Equal(2, v["queued_updates_discarded"]);
        Assert.True(Rec.Same(f.Raw.Obj("command"), f.Command.Body));
        Assert.Equal(f.Command, f.Command.Confirmed(f.Raw.Obj("receipt")!).Command);
        Assert.Equal(f.Command, TeamProjectAdoptionCommand.FromJson(f.Command.ToJson()));
    }

    [Fact]
    public void APauseNeedsExplicitConsentAndAMatchingSummary()
    {
        var f = Fixture("team-project-adoption-connections-v1", TeamProjectConnectionPolicy.Pause);
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionReview(f.Raw.Obj("review")!, f.Inspection, f.Review.Decisions));
        var unpaused = With(f.Raw.Obj("review")!, v => { v["connection_policy"] = null; v["connection_effects"] = null; v["requires_integration_pause"] = true; });
        var review = new TeamProjectAdoptionReview(unpaused, f.Inspection, f.Review.Decisions);
        Assert.False(review.CanCommit); Assert.True(review.NeedsIntegrationPause);
        Assert.ThrowsAny<BackendException>(() => TeamProjectAdoptionCommand.FromReview(review, now: BeforeExpiry(review)));
        foreach (var key in TeamProjectConnectionEffects.Keys)
            Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionReview(With(f.Raw.Obj("review")!, v => v.Obj("connection_effects")![key] = 99), f.Inspection, f.Review.Decisions, TeamProjectConnectionPolicy.Pause));
        var plain = Fixture();
        Assert.ThrowsAny<BackendException>(() => plain.Inspection.ReviewBody(plain.Review.Decisions, TeamProjectConnectionPolicy.Pause));
    }

    [Fact]
    public void APauseReceiptCannotHideActionsOrChangeCounts()
    {
        var f = Fixture("team-project-adoption-connections-v1", TeamProjectConnectionPolicy.Pause);
        Assert.ThrowsAny<BackendException>(() => f.Command.Confirmed(With(f.Raw.Obj("receipt")!, v => { v.Remove("connection_policy"); v.Remove("connection_effects"); })));
        foreach (var key in TeamProjectConnectionEffects.Keys)
            Assert.ThrowsAny<BackendException>(() => f.Command.Confirmed(With(f.Raw.Obj("receipt")!, v => v.Obj("connection_effects")![key] = 7)));
        Assert.ThrowsAny<BackendException>(() => f.Command.Confirmed(With(f.Raw.Obj("receipt")!, v => v.Obj("connection_effects")!.Remove("email_routes_paused"))));
    }

    [Fact]
    public void ThePrivatePauseCommandKeepsOnlyTheActionAndBoundedCounts()
    {
        var f = Fixture("team-project-adoption-connections-v1", TeamProjectConnectionPolicy.Pause);
        var text = f.Command.ToJson();
        foreach (var privateText in new[] { "synthetic-secret", "@", "https://example.invalid", "Design Studio" }) Assert.DoesNotContain(privateText, text.Replace(f.Command.Origin, ""), StringComparison.Ordinal);
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionCommand(f.Command.Account, f.Command.Origin, f.Command.Body, f.Command.Projects, f.Command.AssignmentsCleared, f.Command.InvitationsClosed, null));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionCommand(f.Command.Account, f.Command.Origin, With(f.Command.Body, b => b["connection_policy"] = "resume"), f.Command.Projects, f.Command.AssignmentsCleared, f.Command.InvitationsClosed, f.Command.ConnectionEffects));
    }

    // ---- values and scope

    [Fact]
    public void CountsIdsAndDatesAreStrict()
    {
        foreach (JsonNode? bad in new JsonNode?[] { -1, 1.5, "1", null, true, 101 }) Assert.ThrowsAny<BackendException>(() => TeamProjectAdoptionValue.Count(bad, 100));
        Assert.Equal(100, TeamProjectAdoptionValue.Count(100, 100));
        var a = "00000000-0000-4000-8000-00000000000a"; var b = "00000000-0000-4000-8000-00000000000b";
        Assert.Equal([a, b], TeamProjectAdoptionValue.Ids(new JsonArray(a, b), 5));
        Assert.ThrowsAny<BackendException>(() => TeamProjectAdoptionValue.Ids(new JsonArray(b, a), 5));
        Assert.ThrowsAny<BackendException>(() => TeamProjectAdoptionValue.Ids(new JsonArray(a, a), 5));
        Assert.ThrowsAny<BackendException>(() => TeamProjectAdoptionValue.Ids(new JsonArray(), 5));
        Assert.ThrowsAny<BackendException>(() => TeamProjectAdoptionValue.Ids(new JsonArray(a, b), 1));
        Assert.Equal(DateTimeOffset.Parse("2026-10-25T04:38:10.114042Z", System.Globalization.CultureInfo.InvariantCulture), TeamProjectAdoptionValue.Date("2026-10-25T04:38:10.114042Z"));
        foreach (var bad in new[] { "2026-10-25T04:38:10+01:00", "2026-10-25T04:38:10.1234567Z", "2026-10-25 04:38:10Z", "2026-10-25T04:38:10Z\n" })
            Assert.ThrowsAny<BackendException>(() => TeamProjectAdoptionValue.Date(bad));
    }

    [Fact]
    public void ScopeRulesAndBody()
    {
        var f = Fixture(); var s = f.Inspection.Scope;
        var other = Rec.NewId();
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionScope(s.Account, s.Origin, s.Team, [], TeamProjectAdoptionVisibility.Team));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionScope(s.Account, s.Origin, s.Team, s.Roots.Concat(s.Roots), TeamProjectAdoptionVisibility.Team));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionScope(s.Account, s.Origin, s.Team, s.Roots, TeamProjectAdoptionVisibility.Team, parent: s.Roots[0]));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionScope(s.Account, s.Origin, s.Team, Enumerable.Range(0, 101).Select(_ => Rec.NewId()), TeamProjectAdoptionVisibility.Team));
        var withFolder = new TeamProjectAdoptionScope(s.Account, s.Origin, s.Team, s.Roots, TeamProjectAdoptionVisibility.Team, other, Rec.NewId());
        Assert.Equal("team", withFolder.Body.Str("visibility")); Assert.Equal(other, withFolder.Body.Str("folder_id"));
        Assert.True(Rec.Same(f.Raw.Obj("body")!, s.Body));
        Assert.Equal("Team-visible", TeamProjectAdoptionVisibility.Team.Title()); Assert.Equal("Private", TeamProjectAdoptionVisibility.Private.Title());
    }

    [Fact]
    public void ChoiceTitlesAndWire()
    {
        Assert.Equal("Keep as editor", TeamProjectAdoptionChoice.Editor.Title()); Assert.Equal("Keep as viewer", TeamProjectAdoptionChoice.Viewer.Title()); Assert.Equal("Retire personal access", TeamProjectAdoptionChoice.Retire.Title());
        var d = new TeamProjectAdoptionDecision(Rec.NewId(), Rec.NewId(), TeamProjectAdoptionChoice.Retire);
        Assert.Null(d.Body["role"]);
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionDecision(With(d.Body, b => b["role"] = "retire")));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionDecision(With(d.Body, b => b["extra"] = 1)));
    }

    // ---- recovery model

    static (TeamProjectAdoptionModel Model, Peer Peer, TeamCommandVault Vault, FlakyVault Io) Rig(Fix f, Func<bool>? current = null, FlakyVault? io = null, TeamCommandVault? vault = null, Peer? peer = null)
    {
        io ??= new FlakyVault();
        vault ??= new TeamCommandVault(io, TeamProjectAdoptionCommand.StoragePrefix, TeamProjectAdoptionCommand.MaximumStoredBytes);
        peer ??= new Peer(f.Raw.Obj("receipt")!, f.Command.Account, f.Command.Origin);
        return (new TeamProjectAdoptionModel(f.Command.Account, f.Command.Origin, vault, peer, current), peer, vault, io);
    }

    [Fact]
    public async Task ALostReplyIsRetriedAfterARelaunchAsTheExactNonce()
    {
        var f = Fixture(); var (first, peer, vault, _) = Rig(f);
        peer.Lose = true;
        await first.SendAsync(f.Command, () => true, BeforeExpiry(f.Review));
        Assert.Equal(f.Command, first.Pending); Assert.Null(first.Receipt); Assert.Equal(TeamProjectAdoptionModel.NotConfirmed, first.Message); first.Close();
        var second = new TeamProjectAdoptionModel(f.Command.Account, f.Command.Origin, vault, peer);
        await second.LoadAsync(); Assert.Equal(f.Command, second.Pending); await second.RetryAsync();
        Assert.Equal([f.Command, f.Command], peer.Calls); Assert.Equal(f.Command, second.Receipt!.Command); Assert.True(second.Receipt.Replayed); Assert.Null(second.Pending);
        Assert.Null(vault.Pending(f.Command.Account, f.Command.Origin));
    }

    [Fact]
    public async Task NoNetworkWriteHappensBeforeTheDurablePrivateSave()
    {
        var f = Fixture(); var io = new FlakyVault { FailSet = true }; var (model, peer, _, _) = Rig(f, io: io);
        await model.SendAsync(f.Command, () => true, BeforeExpiry(f.Review));
        Assert.Empty(peer.Calls); Assert.Null(model.Receipt); Assert.Equal(TeamProjectAdoptionModel.NotPrepared, model.Message);
    }

    [Fact]
    public async Task AnotherWindowCannotReplaceThePendingTransfer()
    {
        var f = Fixture(); var (first, peer, vault, _) = Rig(f); peer.Lose = true;
        await first.SendAsync(f.Command, () => true, BeforeExpiry(f.Review));
        var second = new TeamProjectAdoptionModel(f.Command.Account, f.Command.Origin, vault, peer);
        var other = TeamProjectAdoptionCommand.FromReview(f.Review, now: BeforeExpiry(f.Review));
        await second.SendAsync(other, () => true, BeforeExpiry(f.Review));
        Assert.Equal([f.Command], peer.Calls); Assert.Equal(f.Command, second.Pending);
        await second.ClearAsync(other); Assert.Equal(f.Command, second.Pending);
    }

    [Fact]
    public async Task AnAccountSwitchDuringTheReplyCannotClearPrivateRecovery()
    {
        var f = Fixture(); var live = true; var (model, peer, vault, _) = Rig(f, () => live);
        peer.OnReply = () => live = false;
        await model.SendAsync(f.Command, () => true, BeforeExpiry(f.Review));
        Assert.Null(model.Receipt);
        Assert.Equal(f.Command, TeamProjectAdoptionCommand.FromJson(vault.Pending(f.Command.Account, f.Command.Origin)!));
    }

    [Fact]
    public async Task AForeignReplyAndACleanupFailureKeepTheRequest()
    {
        var f = Fixture(); var (model, peer, _, io) = Rig(f); peer.Foreign = true;
        await model.SendAsync(f.Command, () => true, BeforeExpiry(f.Review)); Assert.Equal(f.Command, model.Pending);
        peer.Foreign = false; io.FailRemove = true; await model.RetryAsync();
        Assert.Equal(f.Command, model.Pending); Assert.Null(model.Receipt);
        io.FailRemove = false; await model.RetryAsync(); Assert.NotNull(model.Receipt);
    }

    [Fact]
    public async Task NewAuthoringCannotBypassTheCleanWorkspaceGate()
    {
        var f = Fixture(); var (model, peer, _, _) = Rig(f);
        await model.SendAsync(f.Command, () => false, BeforeExpiry(f.Review));
        Assert.Empty(peer.Calls); Assert.Null(model.Pending);
    }

    [Fact]
    public async Task AnExpiredReviewCannotStartANewTransfer()
    {
        var f = Fixture(); var (model, peer, _, _) = Rig(f);
        await model.SendAsync(f.Command, () => true, f.Review.Expires.AddSeconds(5));
        Assert.Empty(peer.Calls); Assert.Null(model.Pending);
    }

    [Fact]
    public async Task AReviewedClearIsLocalAndDoesNotSendOrUndo()
    {
        var f = Fixture(); var (model, peer, vault, _) = Rig(f); peer.Lose = true;
        await model.SendAsync(f.Command, () => true, BeforeExpiry(f.Review)); await model.ClearAsync(f.Command);
        Assert.Null(model.Pending); Assert.Equal([f.Command], peer.Calls); Assert.Null(vault.Pending(f.Command.Account, f.Command.Origin));
    }

    [Fact]
    public async Task UnreadableRecoveryCannotStartAFreshTransfer()
    {
        var f = Fixture(); var io = new FlakyVault();
        io.Set(TeamProjectAdoptionCommand.StoragePrefix + f.Command.Account + "." + CloudText.Sha256Hex(f.Command.Origin), "broken private recovery");
        var (model, peer, _, _) = Rig(f, io: io);
        await model.LoadAsync(); Assert.False(model.RecoveryLoaded);
        await model.SendAsync(f.Command, () => true, BeforeExpiry(f.Review));
        Assert.Empty(peer.Calls); Assert.False(model.RecoveryLoaded);
        Assert.Equal("broken private recovery", io.Get(TeamProjectAdoptionCommand.StoragePrefix + f.Command.Account + "." + CloudText.Sha256Hex(f.Command.Origin)));
    }

    [Fact]
    public async Task ClosingAnInFlightTransferKeepsTheOriginalRecovery()
    {
        var f = Fixture(); var (model, peer, vault, _) = Rig(f);
        peer.OnReply = () => model.Close();
        await model.SendAsync(f.Command, () => true, BeforeExpiry(f.Review));
        Assert.Null(model.Receipt);
        Assert.Equal(f.Command, TeamProjectAdoptionCommand.FromJson(vault.Pending(f.Command.Account, f.Command.Origin)!));
    }

    [Fact]
    public void DifferentOriginAndAccountNeverShareRecovery()
    {
        var f = Fixture(); var vault = new TeamCommandVault(new MemorySecretVault(), TeamProjectAdoptionCommand.StoragePrefix, TeamProjectAdoptionCommand.MaximumStoredBytes);
        vault.Begin(f.Command.Account, f.Command.Origin, f.Command.ToJson());
        Assert.Null(vault.Pending(Rec.NewId(), f.Command.Origin)); Assert.Null(vault.Pending(f.Command.Account, "https://other.example"));
        vault.RemoveAccount(f.Command.Account, "https://other.example");
        Assert.Equal(f.Command, TeamProjectAdoptionCommand.FromJson(vault.Pending(f.Command.Account, f.Command.Origin)!));
    }

    [Fact]
    public void TheVaultHoldsAThousandIdentityOnlyDecisions()
    {
        var f = Fixture();
        var choices = new JsonArray(Enumerable.Range(1, 1000).Select(n => (JsonNode?)new JsonObject { ["project_id"] = f.Command.Scope.Roots[0], ["user_id"] = $"a0000000-0000-4000-8000-{n:D12}", ["role"] = null }).ToArray());
        var body = f.Command.Body.Clone(); body["decisions"] = choices;
        var big = new TeamProjectAdoptionCommand(f.Command.Account, f.Command.Origin, body, f.Command.Projects, 0, 1000);
        var json = big.ToJson();
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(json) > 20_000);
        var vault = new TeamCommandVault(new MemorySecretVault(), TeamProjectAdoptionCommand.StoragePrefix, TeamProjectAdoptionCommand.MaximumStoredBytes);
        vault.Begin(big.Account, big.Origin, json);
        Assert.Equal(big, TeamProjectAdoptionCommand.FromJson(vault.Pending(big.Account, big.Origin)!));
    }

    // ---- request shape

    [Fact]
    public async Task TheClientUsesTheActualAdoptionProtocol()
    {
        var f0 = Fixture();
        await using var fx = new Fx(false);
        var backend = new Backend(Fx.Config, fx.Http, fx.Vault, fx.Time, fx.MakeSession(account: f0.Command.Account));
        var origin = TeamRpc.Origin(backend);
        var scope = new TeamProjectAdoptionScope(f0.Command.Account, origin, f0.Inspection.Scope.Team, f0.Inspection.Scope.Roots, f0.Inspection.Scope.Visibility);
        fx.Http.ReplyWith("POST", "/rest/v1/rpc/taskfold_team_project_adoption", call => call.Json.Str("operation") switch
        {
            "inspect" => (200, f0.Raw.Obj("inspect")!.ToJsonString()),
            "review" => (200, f0.Raw.Obj("review")!.ToJsonString()),
            _ => (200, f0.Raw.Obj("receipt")!.ToJsonString()),
        });
        var client = new TeamProjectAdoptionClient(backend);
        var inspection = await client.InspectAsync(scope);
        var review = await client.ReviewAsync(inspection, f0.Review.Decisions);
        var command = new TeamProjectAdoptionCommand(f0.Command.Account, origin, f0.Command.Body, f0.Command.Projects, f0.Command.AssignmentsCleared, f0.Command.InvitationsClosed);
        var receipt = await client.AdoptAsync(command);
        Assert.Equal(command, receipt.Command); Assert.Equal(f0.Review.Token, review.Token);
        Assert.Equal(["inspect", "review", "adopt"], fx.Http.Requests.Select(r => r.Json.Str("operation")).ToArray());
        foreach (var call in fx.Http.Requests)
        {
            Assert.Equal("POST", call.Method.Method); Assert.Equal("no-store", call.Header("Cache-Control"));
            Assert.Equal(["body", "operation"], call.Json.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        }
        Assert.True(Rec.Same(scope.Body, fx.Http.Requests[0].Json.Obj("body")));
        Assert.True(Rec.Same(inspection.ReviewBody(f0.Review.Decisions), fx.Http.Requests[1].Json.Obj("body")));
        Assert.True(Rec.Same(command.Body, fx.Http.Requests[2].Json.Obj("body")));
    }

    [Fact]
    public async Task TheClientRefusesAForeignAccountBeforeAnyRequest()
    {
        var f = Fixture(); await using var fx = new Fx(true);
        var client = new TeamProjectAdoptionClient(fx.Backend);
        var foreign = new TeamProjectAdoptionCommand(f.Command.Account, TeamRpc.Origin(fx.Backend), f.Command.Body, f.Command.Projects, f.Command.AssignmentsCleared, f.Command.InvitationsClosed);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.AdoptAsync(foreign));
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task ARefusalOtherThanSignInBecomesTheReviewAgainMessageAndAMissingFunctionIsUnavailable()
    {
        var f = Fixture(); await using var fx = new Fx(true);
        var scope = new TeamProjectAdoptionScope(fx.Backend.Session!.User.Id, TeamRpc.Origin(fx.Backend), f.Inspection.Scope.Team, f.Inspection.Scope.Roots, TeamProjectAdoptionVisibility.Private);
        var client = new TeamProjectAdoptionClient(fx.Backend);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_project_adoption", 409, """{"code":"PT409","message":"server words that must not show"}""");
        var refused = await Assert.ThrowsAsync<BackendException>(() => client.InspectAsync(scope));
        Assert.Equal("Refresh and review this project transfer again.", refused.Message);
        await using var fy = new Fx(true);
        fy.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_project_adoption", 404, """{"code":"PGRST202","message":"missing"}""");
        await Assert.ThrowsAsync<TeamWorkspaceUnavailable>(() => new TeamProjectAdoptionClient(fy.Backend).InspectAsync(new TeamProjectAdoptionScope(fy.Backend.Session!.User.Id, TeamRpc.Origin(fy.Backend), f.Inspection.Scope.Team, f.Inspection.Scope.Roots, TeamProjectAdoptionVisibility.Private)));
        await using var fz = new Fx(true);
        fz.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_project_adoption", 403, """{"code":"28000","message":"authorization"}""");
        var auth = await Assert.ThrowsAsync<BackendException>(() => new TeamProjectAdoptionClient(fz.Backend).InspectAsync(new TeamProjectAdoptionScope(fz.Backend.Session!.User.Id, TeamRpc.Origin(fz.Backend), f.Inspection.Scope.Team, f.Inspection.Scope.Roots, TeamProjectAdoptionVisibility.Private)));
        Assert.NotEqual("Refresh and review this project transfer again.", auth.Message);
    }

    [Fact]
    public async Task AnOversizedAnswerIsRefusedWithTheSavedRequestMessage()
    {
        var f = Fixture(); await using var fx = new Fx(true);
        var scope = new TeamProjectAdoptionScope(fx.Backend.Session!.User.Id, TeamRpc.Origin(fx.Backend), f.Inspection.Scope.Team, f.Inspection.Scope.Roots, TeamProjectAdoptionVisibility.Private);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_project_adoption", 200, "{\"pad\":\"" + new string('a', TeamProjectAdoptionClient.MaximumBytes + 10) + "\"}");
        var e = await Assert.ThrowsAsync<BackendException>(() => new TeamProjectAdoptionClient(fx.Backend).InspectAsync(scope));
        Assert.Equal(TeamProjectAdoptionValue.TooLargeMessage, e.Message);
    }
}
