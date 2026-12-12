using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Builders over the Mac's real SQL-output fixtures for the saved team drafts (retirement, copy).</summary>
static class DraftFixtures
{
    public const string Origin = "https://backend.example";

    public sealed class Memory : ISecretVault
    {
        public readonly Dictionary<string, string> Values = [];
        public string? Get(string key) => Values.TryGetValue(key, out var v) ? v : null;
        public void Set(string key, string value) => Values[key] = value;
        public bool Remove(string key) => Values.Remove(key);
    }

    public static JsonObject Load(string name, string? account = null)
    {
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Teams", "Fixtures", name + ".json"));
        if (account is not null) text = text.Replace(Rec.ParseObject(text).Str("account")!, account);
        return Rec.ParseObject(text);
    }

    /// <summary>The completion command, its body and the retirement reply of the "team-provisional-retirement-v1" fixture.</summary>
    public static (TeamCompletion Command, JsonObject Body, JsonObject Reply) Retirement(string? account = null, string? origin = null)
    {
        var root = Load("team-provisional-retirement-v1", account); var body = root.Obj("body")!;
        return (CompletionFixtures.Command(root, body, false, origin ?? Origin), body, root.Obj("retirement")!);
    }

    public static Snapshot Projected(TeamCompletion command)
    {
        var local = CompletionFixtures.Local(command);
        Assert.True(command.Apply(local));
        return local;
    }

    /// <summary>The local state after completing, then editing the provisional next task and drafting a comment on it.</summary>
    public static Snapshot Edited(TeamCompletion command)
    {
        var local = Projected(command); var next = command.Proposed!;
        var fields = new JsonObject { ["title"] = "My unsent design notes", ["description"] = "Keep every edited instruction" };
        var change = new Mutation { Id = Rec.NewId(), Table = "tasks", RecordId = next.Id(), Method = Mutation.Patch, Fields = fields.Clone(), Baseline = CompletionRevision.EditBaseline(fields, next) };
        command.Scope.Attach(change);
        change = command.Scope.Capturing(change, next);
        local.Apply(change); local.Pending.Add(change);
        var comment = SharedCommentChange.Create(command.Scope.Account, next.Id(), next.Str("task_generation")!, command.Scope.Project, body: "Keep this comment draft");
        ConversationOutbox.Enqueue(comment.Record, local, DateTimeOffset.UtcNow);
        return local;
    }

    public static (TeamCompletionDraft Draft, TeamCompletionDraft.CopyCommand Command, JsonObject Root) Copy(string? account = null, string? origin = null)
    {
        var root = Load("team-draft-copy-v1", account); var body = root.Obj("body")!; var original = body.Obj("original")!;
        var command = CompletionFixtures.Command(root, original, false, origin ?? Origin);
        var draft = new TeamCompletionDraft(Rec.NewId(), DateTimeOffset.FromUnixTimeSeconds(1792830000), command, body.Obj("record")!, false, [], []);
        return (draft, CopyOf(body), root);
    }

    public static TeamCompletionDraft.CopyCommand CopyOf(JsonObject body)
        => TeamCompletionDraft.CopyCommand.Create(body.Bool("copy_assignments"), body.Bool("copy_reminders"), body.Str("request_id"), body.Str("task_id"), body.Str("task_generation"));

    public static TeamCompletionDraftVault Vault(TeamCompletionDraft draft, Memory? memory = null, string? origin = null)
        => TeamCompletionDraftVault.Over(memory ?? new Memory(), draft.Scope.Account, origin ?? draft.Scope.Origin);
}

/// <summary>Ported from the Mac's TeamCompletionTests: provisional-task drafts, parking, the draft shelf, retirement and the copy workflow.</summary>
public class TeamCompletionDraftTests
{
    static TeamCompletionDraft.Candidate Candidate(TeamCompletion.ReviewResult review, Snapshot local) => TeamCompletionDraft.Candidate.TryCreate(review, local) ?? throw new Xunit.Sdk.XunitException("no candidate");

    static JsonObject Tamper(JsonObject source, string key, JsonNode? value) { var copy = source.Clone(); copy[key] = value; return copy; }

    static string Fresh() => Rec.NewId();

    // ------------------------------------------------------------------ retirement and parking

    [Fact]
    public void RetirementProofParksOwnDraftWithoutChangingSharedOccurrence()
    {
        var (command, body, raw) = DraftFixtures.Retirement();
        var proof = new TeamCompletionDraft.Retirement(raw, command);
        Assert.True(Rec.Same(body, command.Body()));
        var local = DraftFixtures.Edited(command);
        var unrelated = new Mutation { Table = "labels", RecordId = Fresh(), Method = Mutation.Post, Fields = new JsonObject { ["name"] = "Independent work" } };
        local.Apply(unrelated); local.Pending.Add(unrelated);
        var candidate = Candidate(proof.Review, local); var before = Rec.Text(local.ToJson());
        var next = candidate.Parking(local, proof)!;
        Assert.NotNull(next);
        Assert.Equal([unrelated.Id], next.Pending.Select(p => p.Id));
        Assert.True(Rec.Same(JsonValue.Create(Rec.Text(new JsonArray(next.Rows("labels").ToArray()))), JsonValue.Create(Rec.Text(new JsonArray(local.Rows("labels").ToArray())))));
        Assert.True(Rec.Same(next.Rows("tasks").First(t => t.Id() == proof.CurrentProposed!.Id()), proof.CurrentProposed));
        Assert.Equal("My unsent design notes", candidate.Draft.Record.Str("title"));
        Assert.Equal([local.Pending[0].Id], candidate.Draft.Edits.Select(e => e.Id));
        Assert.True(Rec.Same(new JsonArray(candidate.Draft.Conversations.Select(c => (JsonNode?)c.Clone()).ToArray()), new JsonArray(local.Rows(ConversationOutbox.Table).Select(c => (JsonNode?)c.Clone()).ToArray())));
        Assert.Empty(next.Rows(ConversationOutbox.Table));
        Assert.Equal(before, Rec.Text(local.ToJson()));
        Assert.Contains("Keep this comment draft", candidate.Draft.Text);
    }

    [Fact]
    public void RetirementProofRejectsWrongScopeOrLiveGeneration()
    {
        var (command, _, raw) = DraftFixtures.Retirement();
        foreach (var key in new[] { "account", "team_id", "project_id", "request_id", "task_id", "task_generation" })
            Assert.ThrowsAny<BackendException>(() => new TeamCompletionDraft.Retirement(Tamper(raw, key, Fresh()), command));
        Assert.ThrowsAny<BackendException>(() => new TeamCompletionDraft.Retirement(Tamper(raw, "generation_unavailable", false), command));
        var row = raw.Obj("current_proposed")!.Clone(); row["task_generation"] = command.Proposed!["task_generation"]!.DeepClone();
        Assert.ThrowsAny<BackendException>(() => new TeamCompletionDraft.Retirement(Tamper(raw, "current_proposed", row), command));
        var review = raw.Obj("review")!.Clone(); review["state"] = "unrecorded"; review["receipt"] = null;
        Assert.ThrowsAny<BackendException>(() => new TeamCompletionDraft.Retirement(Tamper(raw, "review", review), command));
    }

    [Fact]
    public void RelatedRootEditsAndForeignReferencesStayQueuedForReview()
    {
        var (command, _, raw) = DraftFixtures.Retirement();
        var proof = new TeamCompletionDraft.Retirement(raw, command);
        var root = new Mutation { Table = "tasks", RecordId = command.Source.Id(), Method = Mutation.Patch, Fields = new JsonObject { ["title"] = "Related root work" } };
        var mentionsProvisional = new Mutation { Table = "labels", RecordId = Fresh(), Method = Mutation.Post, Fields = new JsonObject { ["name"] = "About " + command.Proposed!.Id() } };
        foreach (var related in new[] { root, mentionsProvisional })
        {
            var local = DraftFixtures.Edited(command); local.Pending.Add(related);
            var exact = Rec.Text(local.ToJson());
            Assert.Null(TeamCompletionDraft.Candidate.TryCreate(proof.Review, local));
            Assert.Equal(exact, Rec.Text(local.ToJson()));
        }
    }

    [Fact]
    public void DeletedProvisionalDraftPreservesLastEditedRowAndDeletionIntent()
    {
        var (command, _, raw) = DraftFixtures.Retirement();
        var proof = new TeamCompletionDraft.Retirement(raw, command);
        var local = DraftFixtures.Edited(command); var row = local.Rows("tasks").First(t => t.Id() == command.Proposed!.Id());
        var deletion = new Mutation { Table = "tasks", RecordId = row.Id(), Method = Mutation.Delete, Fields = new JsonObject(), Baseline = row.Clone() };
        command.Scope.Attach(deletion); local.Apply(deletion); local.Pending.Add(deletion);
        var candidate = Candidate(proof.Review, local); var parked = candidate.Parking(local, proof)!;
        Assert.True(candidate.Draft.MarkedForDeletion);
        Assert.True(Rec.Same(candidate.Draft.Record, row));
        Assert.Equal(deletion.Id, candidate.Draft.Edits[^1].Id);
        Assert.True(Rec.Same(parked.Rows("tasks").First(t => t.Id() == row.Id()), proof.CurrentProposed));
        Assert.Empty(parked.Pending);
        Assert.Contains("Marked for deletion in the saved draft.", candidate.Draft.Text);
    }

    [Fact]
    public void NewEditsDuringRetirementCannotBeDroppedFromSnapshot()
    {
        var (command, _, raw) = DraftFixtures.Retirement();
        var proof = new TeamCompletionDraft.Retirement(raw, command);
        var local = DraftFixtures.Edited(command); var candidate = Candidate(proof.Review, local);
        local.Rows("tasks")[1]["description"] = "New work after draft was saved";
        var exact = Rec.Text(local.ToJson());
        Assert.Null(candidate.Parking(local, proof));
        Assert.Equal(exact, Rec.Text(local.ToJson()));
        local = DraftFixtures.Edited(command); local.Rows("tasks")[0]["description"] = "Unexplained root draft";
        Assert.Null(TeamCompletionDraft.Candidate.TryCreate(proof.Review, local));
    }

    [Fact]
    public void UnknownOrForeignCommentIntentsCannotBeDiscarded()
    {
        var (command, _, raw) = DraftFixtures.Retirement();
        var proof = new TeamCompletionDraft.Retirement(raw, command);
        var local = DraftFixtures.Edited(command);
        local.Rows(ConversationOutbox.Table)[0]["account"] = Fresh();
        Assert.Null(TeamCompletionDraft.Candidate.TryCreate(proof.Review, local));
        local = DraftFixtures.Edited(command);
        local.Rows(ConversationOutbox.Table)[0].Obj("intent")!["kind"] = "future-comment-protocol";
        Assert.Null(TeamCompletionDraft.Candidate.TryCreate(proof.Review, local));
    }

    [Fact]
    public void DraftParkingDoesNotInventWorkForUntouchedOrLiveOwnOccurrences()
    {
        var (command, _, raw) = DraftFixtures.Retirement();
        var proof = new TeamCompletionDraft.Retirement(raw, command);
        Assert.Null(TeamCompletionDraft.Candidate.TryCreate(proof.Review, DraftFixtures.Projected(command)));
        var (own, _, reply) = CompletionFixtures.Review("team-completion-cancellation-v1", "recorded_body", "recorded");
        var review = new TeamCompletion.ReviewResult(reply, own);
        Assert.Null(TeamCompletionDraft.Candidate.TryCreate(review, DraftFixtures.Edited(own)));
    }

    [Fact]
    public void DefaultSharedTextOmitsSupersededPrivateTextButHistoryIsRetained()
    {
        var (command, _, raw) = DraftFixtures.Retirement();
        var proof = new TeamCompletionDraft.Retirement(raw, command);
        var local = DraftFixtures.Edited(command);
        var first = local.Pending[0].Copy(); first.Fields["description"] = "Earlier confidential scratch text"; first.Id = Fresh();
        local.Pending.Insert(0, first);
        var draft = Candidate(proof.Review, local).Draft;
        Assert.DoesNotContain("Earlier confidential scratch text", draft.Text);
        Assert.Contains("Earlier confidential scratch text", draft.HistoryText);
        Assert.Contains("Keep every edited instruction", draft.Text);
        Assert.True(Rec.Same(draft.Record["task_generation"], command.Proposed!["task_generation"]));
    }

    [Fact]
    public void DraftSurvivesItsJsonFormAndRejectsEveryForeignPart()
    {
        var (command, _, raw) = DraftFixtures.Retirement();
        var draft = Candidate(new TeamCompletionDraft.Retirement(raw, command).Review, DraftFixtures.Edited(command)).Draft;
        var again = TeamCompletionDraft.FromJson(Rec.ParseObject(Rec.Text(draft.ToJson())))!;
        again.Validate();
        Assert.True(draft.SameAs(again));
        var foreignEdit = draft.Edits[0].Copy(); foreignEdit.RecordId = Fresh();
        Assert.Throws<BackendException>(() => new TeamCompletionDraft(draft.Id, draft.CreatedAt, command, draft.Record, false, [foreignEdit], []).Validate());
        Assert.Throws<BackendException>(() => new TeamCompletionDraft(draft.Id, draft.CreatedAt, command, draft.Record, false, [draft.Edits[0], draft.Edits[0]], []).Validate());
        var stale = draft.Record.Clone(); stale["task_generation"] = Fresh();
        Assert.Throws<BackendException>(() => new TeamCompletionDraft(draft.Id, draft.CreatedAt, command, stale, false, [], []).Validate());
        Assert.Throws<BackendException>(() => new TeamCompletionDraft(draft.Id, draft.CreatedAt, command, draft.Record, false, draft.Edits, draft.Conversations) { ConnectedRecoveryIds = [] }.Validate());
        Assert.Null(TeamCompletionDraft.FromJson(Tamper(draft.ToJson(), "original", null)));
    }

    // ------------------------------------------------------------------ the shelf

    [Fact]
    public void ShelfIsScopedAndDeduplicatesRetry()
    {
        var (command, _, raw) = DraftFixtures.Retirement();
        var draft = Candidate(new TeamCompletionDraft.Retirement(raw, command).Review, DraftFixtures.Edited(command)).Draft;
        var memory = new DraftFixtures.Memory(); var vault = DraftFixtures.Vault(draft, memory);
        Assert.True(draft.SameAs(vault.Save(draft)));
        Assert.True(draft.SameAs(vault.Load(draft.Id)));
        Assert.All(memory.Values.Keys, k => Assert.StartsWith(TeamCompletionDraftVault.StoragePrefix, k));
        var same = draft.WithId(Fresh(), draft.CreatedAt.AddSeconds(30));
        Assert.Equal(draft.Id, vault.Save(same).Id);
        Assert.Single(vault.Entries());
        Assert.Throws<BackendException>(() => DraftFixtures.Vault(draft, memory, "https://other.example").Load(draft.Id));
        Assert.Throws<BackendException>(() => TeamCompletionDraftVault.Over(memory, Fresh(), draft.Scope.Origin).Load(draft.Id));
        Assert.Throws<BackendException>(() => TeamCompletionDraftVault.Over(memory, Fresh(), draft.Scope.Origin).Save(draft));
    }

    [Fact]
    public void ShelfNeverSilentlyExpiresOrEvictsOlderWork()
    {
        var (command, _, raw) = DraftFixtures.Retirement();
        var draft = Candidate(new TeamCompletionDraft.Retirement(raw, command).Review, DraftFixtures.Edited(command)).Draft;
        var vault = DraftFixtures.Vault(draft); TeamCompletionDraft? first = null;
        for (var n = 0; n < 20; n++)
        {
            var record = draft.Record.Clone(); record["title"] = "Preserved draft " + n;
            var copy = new TeamCompletionDraft(Fresh(), DateTimeOffset.FromUnixTimeSeconds(n), command, record, false, draft.Edits, draft.Conversations);
            vault.Save(copy); first ??= copy;
        }
        Assert.Throws<BackendException>(() => vault.Save(draft));
        Assert.Equal(20, vault.Entries().Count);
        Assert.True(first!.SameAs(vault.Load(first.Id)));
        vault.Remove(first.Id); Assert.Equal(19, vault.Entries().Count);
        vault.Save(draft); Assert.Equal(20, vault.Entries().Count);
        Assert.Contains(vault.Entries(), d => d.Id == draft.Id);
    }

    [Fact]
    public void ShelfRejectsOversizeAndTamperingWithoutEvictingSavedWork()
    {
        var (command, _, raw) = DraftFixtures.Retirement();
        var draft = Candidate(new TeamCompletionDraft.Retirement(raw, command).Review, DraftFixtures.Edited(command)).Draft;
        var memory = new DraftFixtures.Memory(); var vault = DraftFixtures.Vault(draft, memory); vault.Save(draft);
        var large = draft.Record.Clone(); large["description"] = new string('x', 16_000_001);
        var oversized = new TeamCompletionDraft(Fresh(), DateTimeOffset.UtcNow, command, large, false, draft.Edits, draft.Conversations);
        Assert.Throws<BackendException>(() => vault.Save(oversized));
        Assert.Single(vault.Entries());
        var key = memory.Values.Keys.Single(); var saved = memory.Values[key];
        // Authenticity is the secret vault's (DPAPI) job; a readable value that no longer validates is refused whole.
        var broken = Rec.ParseObject(saved); broken.Arr("drafts")![0]!.AsObject().Obj("record")!["task_generation"] = Fresh();
        memory.Values[key] = Rec.Text(broken);
        Assert.Throws<BackendException>(() => vault.Entries());
        Assert.Throws<BackendException>(() => vault.Load(draft.Id));
        Assert.True(memory.Values.ContainsKey(key));
        memory.Values[key] = "{not json";
        Assert.Throws<BackendException>(() => vault.Entries());
    }

    [Fact]
    public void RemovingTheLastDraftClearsTheShelfAndTheAccountCanBeForgotten()
    {
        var (command, _, raw) = DraftFixtures.Retirement();
        var draft = Candidate(new TeamCompletionDraft.Retirement(raw, command).Review, DraftFixtures.Edited(command)).Draft;
        var memory = new DraftFixtures.Memory(); var vault = DraftFixtures.Vault(draft, memory);
        vault.Save(draft); vault.Remove(draft.Id);
        Assert.Empty(memory.Values); Assert.Empty(vault.Entries());
        Assert.Throws<BackendException>(() => vault.Remove(draft.Id));
        vault.Save(draft); vault.RemoveAll();
        Assert.Empty(memory.Values);
    }

    // ------------------------------------------------------------------ copy

    [Fact]
    public void SavedDraftCopyMatchesActualSqlRequestAndFreshReceipt()
    {
        var (draft, command, fixture) = DraftFixtures.Copy();
        Assert.True(Rec.Same(command.Body(draft), fixture.Obj("body")));
        var preview = new TeamCompletionDraft.CopyReview(fixture.Obj("preview")!, draft, command);
        Assert.False(preview.Recorded); Assert.Null(preview.Installing(new Snapshot()));
        var created = new TeamCompletionDraft.CopyReview(fixture.Obj("created")!, draft, command);
        Assert.True(created.Recorded); Assert.False(created.Replayed);
        Assert.True(Rec.Same(created.Task!["attachments"], draft.Record["attachments"]));
        Assert.True(Rec.Same(created.Task["source_metadata"]!["future"], draft.Record["source_metadata"]!["future"]));
        Assert.Null(created.Task["recurrence_parent_id"]);
        var local = new Snapshot();
        local.Tables["projects"] = [new JsonObject { ["id"] = draft.Scope.Project }]; local.Tables["tasks"] = [draft.Original.Source.Clone()];
        var installed = created.Installing(local)!;
        Assert.Equal(2, installed.Rows("tasks").Count);
        Assert.True(Rec.Same(installed.Rows("tasks")[0], local.Rows("tasks")[0]));
        Assert.Empty(installed.Pending); Assert.Single(local.Rows("tasks"));
    }

    [Fact]
    public void SavedDraftCopyRejectsWrongScopeIdentityAndChoiceReceipts()
    {
        var (draft, command, fixture) = DraftFixtures.Copy(); var reply = fixture.Obj("created")!;
        foreach (var key in new[] { "account", "team_id", "project_id", "original_request_id", "request_id", "task_id", "task_generation" })
            Assert.ThrowsAny<BackendException>(() => new TeamCompletionDraft.CopyReview(Tamper(reply, key, Fresh()), draft, command));
        foreach (var key in new[] { "copy_assignments", "copy_reminders" })
            Assert.ThrowsAny<BackendException>(() => new TeamCompletionDraft.CopyReview(Tamper(reply, key, true), draft, command));
        foreach (var key in new[] { "recorded", "replayed", "unavailable", "cancelled" })
            Assert.ThrowsAny<BackendException>(() => new TeamCompletionDraft.CopyReview(Tamper(reply, key, "true"), draft, command));
        Assert.ThrowsAny<BackendException>(() => new TeamCompletionDraft.CopyReview(Tamper(fixture.Obj("preview")!, "replayed", true), draft, command));
        Assert.ThrowsAny<BackendException>(() => new TeamCompletionDraft.CopyReview(Tamper(reply, "task", null), draft, command));
    }

    [Fact]
    public void SavedDraftCopyCannotClaimOldRootOrChildCompletionHistoryAsFresh()
    {
        var (draft, command, fixture) = DraftFixtures.Copy(); var reply = fixture.Obj("created")!;
        (string Key, JsonNode? Value)[] cases = [("completion_version", 5), ("recurrence_parent_id", draft.Record.Id()), ("comments", new JsonArray("old discussion")), ("notification_sent_at", "2026-10-24T12:00:00Z")];
        foreach (var (key, value) in cases)
            Assert.ThrowsAny<BackendException>(() => new TeamCompletionDraft.CopyReview(Tamper(reply, "task", Tamper(reply.Obj("task")!, key, value)), draft, command));
    }

    [Fact]
    public void SavedDraftCopyRetryAcceptsCurrentEditedRowAndUnavailableDeletion()
    {
        var (draft, command, fixture) = DraftFixtures.Copy();
        var edited = new TeamCompletionDraft.CopyReview(fixture.Obj("editedReplay")!, draft, command);
        Assert.True(edited.Replayed); Assert.Equal("Another edit after creation", edited.Task!.Str("description"));
        var unavailable = new TeamCompletionDraft.CopyReview(fixture.Obj("unavailableReplay")!, draft, command);
        Assert.True(unavailable.Recorded); Assert.Null(unavailable.Task);
        var local = new Snapshot(); local.Tables["tasks"] = [draft.Record.Clone()];
        Assert.Same(local, unavailable.Installing(local));
    }

    [Fact]
    public void SavedDraftCopyInstallationNeverOverwritesNewLocalWorkOrGeneration()
    {
        var (draft, command, fixture) = DraftFixtures.Copy();
        var review = new TeamCompletionDraft.CopyReview(fixture.Obj("created")!, draft, command);
        var local = new Snapshot();
        local.Tables["projects"] = [new JsonObject { ["id"] = draft.Scope.Project }]; local.Tables["tasks"] = [review.Task!.Clone()];
        local.Rows("tasks")[0]["description"] = "New local instructions";
        var before = Rec.Text(local.ToJson());
        Assert.Null(review.Installing(local)); Assert.Equal(before, Rec.Text(local.ToJson()));
        local.Rows("tasks")[0]["task_generation"] = Fresh();
        Assert.Null(review.Installing(local));
        local.Tables["tasks"] = [];
        var deletion = new Mutation { Table = "tasks", RecordId = command.TaskId, Method = Mutation.Delete, Fields = new JsonObject() };
        local.Pending = [deletion];
        Assert.Null(review.Installing(local)); Assert.Equal([deletion.Id], local.Pending.Select(p => p.Id));
        local.Pending = []; local.Tables.Remove("projects");
        Assert.Null(review.Installing(local));
    }

    [Fact]
    public void SavedDraftCopyPreservesIndependentQueueAndProtectsCommentOutbox()
    {
        var (draft, command, fixture) = DraftFixtures.Copy();
        var review = new TeamCompletionDraft.CopyReview(fixture.Obj("created")!, draft, command);
        var independent = new Mutation { Table = "labels", RecordId = Fresh(), Method = Mutation.Post, Fields = new JsonObject { ["name"] = "Independent work" } };
        var local = new Snapshot { Pending = [independent] };
        local.Tables["projects"] = [new JsonObject { ["id"] = draft.Scope.Project }];
        local.Apply(independent);
        var installed = review.Installing(local)!;
        Assert.Equal([independent.Id], installed.Pending.Select(p => p.Id));
        Assert.Equal(local.Rows("labels").Count, installed.Rows("labels").Count);
        var comment = SharedCommentChange.Create(draft.Scope.Account, command.TaskId, command.Generation, draft.Scope.Project, body: "Queued comment");
        ConversationOutbox.Enqueue(comment.Record, local, DateTimeOffset.UtcNow);
        Assert.Null(review.Installing(local));
        Assert.NotEmpty(local.Rows(ConversationOutbox.Table));
    }

    [Fact]
    public void SavedDraftCopyCommandUsesFreshIdentitiesAndBoundedFullContent()
    {
        var (draft, command, _) = DraftFixtures.Copy();
        TeamCompletionDraft.CopyCommand[] invalid =
        [
            TeamCompletionDraft.CopyCommand.Create(requestId: draft.Original.RequestId), TeamCompletionDraft.CopyCommand.Create(taskId: draft.Record.Id()),
            TeamCompletionDraft.CopyCommand.Create(generation: draft.Record.Str("task_generation")), TeamCompletionDraft.CopyCommand.Create(taskId: "00000000-0000-0000-0000-000000000000"),
        ];
        foreach (var value in invalid) Assert.ThrowsAny<BackendException>(() => value.Body(draft));
        var large = draft.Record.Clone(); large["description"] = new string('x', 900_001);
        var huge = new TeamCompletionDraft(Fresh(), DateTimeOffset.UtcNow, draft.Original, large, false, [], []);
        Assert.ThrowsAny<BackendException>(() => command.Body(huge));
    }

    [Fact]
    public void SavedDraftCopyAttemptSurvivesEncryptedRelaunchAndCannotChangeChoices()
    {
        var (draft, command, _) = DraftFixtures.Copy();
        var memory = new DraftFixtures.Memory(); var vault = DraftFixtures.Vault(draft, memory); vault.Save(draft);
        var prepared = vault.PrepareCopy(draft, command); var reloaded = DraftFixtures.Vault(draft, memory).Load(draft.Id);
        Assert.Equal(command, prepared.CopyAttempt); Assert.True(prepared.SameAs(reloaded));
        Assert.True(Rec.Same(command.Body(reloaded), command.Body(draft)));
        Assert.True(prepared.SameAs(vault.PrepareCopy(draft, command)));
        var before = memory.Values.Values.Single();
        Assert.Throws<BackendException>(() => vault.PrepareCopy(draft, TeamCompletionDraft.CopyCommand.Create(assignments: true)));
        Assert.Equal(before, memory.Values.Values.Single());
        Assert.Equal(command, vault.Save(draft).CopyAttempt);
        Assert.Single(vault.Entries());
        var older = draft.ToJson(); older.Remove("copyAttempt");
        Assert.Null(TeamCompletionDraft.FromJson(older)!.CopyAttempt);
    }

    [Fact]
    public void SavedDraftCopyAttemptRequiresExistingUnchangedArchive()
    {
        var (draft, command, _) = DraftFixtures.Copy(); var vault = DraftFixtures.Vault(draft);
        Assert.Throws<BackendException>(() => vault.PrepareCopy(draft, command));
        vault.Save(draft);
        var record = draft.Record.Clone(); record["title"] = "Unexpected archive change";
        var changed = new TeamCompletionDraft(draft.Id, draft.CreatedAt, draft.Original, record, false, [], []);
        Assert.Throws<BackendException>(() => vault.PrepareCopy(changed, command));
        Assert.Null(vault.Load(draft.Id).CopyAttempt);
    }

    [Fact]
    public void SavedDraftCopyPreviewBindsEveryAuthoredFieldBeforeConfirmation()
    {
        var (draft, command, fixture) = DraftFixtures.Copy();
        var review = new TeamCompletionDraft.CopyReview(fixture.Obj("preview")!, draft, command);
        Assert.True(review.Matches(draft));
        var changed = draft.Record.Clone(); changed["description"] = "Content changed after preview";
        Assert.False(review.Matches(new TeamCompletionDraft(draft.Id, draft.CreatedAt, draft.Original, changed, false, [], [])));
        Assert.True(review.Matches(draft.WithCopyAttempt(command)));
    }

    [Fact]
    public void FreshSavedDraftCopyProofHonorsChoicesAndCannotInventChecklistHistory()
    {
        var (draft, command, fixture) = DraftFixtures.Copy(); var reply = fixture.Obj("created")!;
        (string Key, JsonNode Value)[] cases = [("assigned_to", draft.Scope.Account), ("reminder_specs", new JsonArray(new JsonObject { ["kind"] = "location" }))];
        foreach (var (key, value) in cases)
            Assert.ThrowsAny<BackendException>(() => new TeamCompletionDraft.CopyReview(Tamper(reply, "task", Tamper(reply.Obj("task")!, key, value)), draft, command));
    }

    private static (TeamCompletionDraft Draft, TeamCompletionDraft.CopyCommand Command, JsonObject Reply) CancelledCopy()
    {
        var (draft, _, root) = DraftFixtures.Copy(); var body = root.Obj("cancelBody")!;
        var command = DraftFixtures.CopyOf(body);
        Assert.True(Rec.Same(command.Body(draft), body));
        return (draft, command, root.Obj("cancelledCopy")!);
    }

    [Fact]
    public void SavedDraftCopyCancellationIsDistinctFromCreationOrUnavailableCopy()
    {
        var (draft, command, reply) = CancelledCopy();
        var cancelled = new TeamCompletionDraft.CopyReview(reply, draft, command);
        Assert.True(cancelled.Cancelled); Assert.False(cancelled.Recorded); Assert.Null(cancelled.Task);
        Assert.Null(cancelled.Installing(new Snapshot()));
        Assert.ThrowsAny<BackendException>(() => new TeamCompletionDraft.CopyReview(Tamper(reply, "recorded", true), draft, command));
        Assert.ThrowsAny<BackendException>(() => new TeamCompletionDraft.CopyReview(Tamper(reply, "unavailable", false), draft, command));
    }

    [Fact]
    public void SavedDraftCopyCanChangeChoicesOnlyAfterBoundDurableCancellation()
    {
        var (draft, command, reply) = CancelledCopy(); var proof = new TeamCompletionDraft.CopyReview(reply, draft, command);
        var vault = DraftFixtures.Vault(draft); vault.Save(draft);
        var saved = vault.PrepareCopy(draft, command);
        Assert.Throws<BackendException>(() => vault.PrepareCopy(draft, TeamCompletionDraft.CopyCommand.Create()));
        vault.ClearCopyAttempt(saved, proof);
        var cleared = vault.Load(draft.Id); Assert.Null(cleared.CopyAttempt); Assert.True(cleared.SameWork(draft));
        var fresh = TeamCompletionDraft.CopyCommand.Create();
        Assert.Equal(fresh, vault.PrepareCopy(cleared, fresh).CopyAttempt);
        Assert.Throws<BackendException>(() => vault.ClearCopyAttempt(saved, proof));
        Assert.Equal(fresh, vault.Load(draft.Id).CopyAttempt);
    }

    [Fact]
    public void RecordedCopyProofCannotReleaseItsRequestForDuplicateCreation()
    {
        var (draft, command, fixture) = DraftFixtures.Copy();
        var proof = new TeamCompletionDraft.CopyReview(fixture.Obj("created")!, draft, command);
        var vault = DraftFixtures.Vault(draft); vault.Save(draft);
        var saved = vault.PrepareCopy(draft, command);
        Assert.Throws<BackendException>(() => vault.ClearCopyAttempt(saved, proof));
        Assert.Equal(command, vault.Load(draft.Id).CopyAttempt);
    }

    // ------------------------------------------------------------------ transport

    [Fact]
    public async Task RetirementTransportBindsOriginalBodyAndBoundsProof()
    {
        await using var fx = new Fx();
        var (command, body, reply) = DraftFixtures.Retirement(Fx.Account, Fx.Host);
        const string path = "/rest/v1/rpc/taskfold_retire_team_provisional";
        fx.Http.Reply("POST", path, 200, reply.ToJsonString(), once: true);
        var client = new TeamCompletionDraftClient(fx.Backend);
        var proof = await client.RetireAsync(command);
        Assert.True(proof.Review.IsRecorded);
        var request = fx.Http.Matching("POST", path).Single();
        Assert.True(Rec.Same(body, request.Json!["_body"]));
        Assert.Equal("no-store", request.Header("Cache-Control"));
        var elsewhere = DraftFixtures.Retirement(Fx.Account, "https://other.example").Command;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.RetireAsync(elsewhere));
        fx.Http.Reply("POST", path, 200, new string(' ', 2_000_001), once: true);
        Assert.Contains("too large", (await Assert.ThrowsAsync<BackendException>(() => client.RetireAsync(command))).Message);
        fx.Http.Reply("POST", path, 400, """{"code":"22023","message":"do not reflect this secret"}""", once: true);
        Assert.Equal(TeamCompletionDraft.InvalidMessage, (await Assert.ThrowsAsync<BackendException>(() => client.RetireAsync(command))).Message);
        fx.Http.Reply("POST", path, 400, """{"code":"28000"}""", once: true);
        Assert.Equal(BackendErrorKind.AuthRequired, (await Assert.ThrowsAsync<BackendException>(() => client.RetireAsync(command))).Kind);
    }

    [Fact]
    public async Task SavedDraftCopyBackendBindsAccountChoicesAndReadOnlyPreview()
    {
        await using var fx = new Fx();
        var (draft, command, fixture) = DraftFixtures.Copy(Fx.Account, Fx.Host);
        const string path = "/rest/v1/rpc/taskfold_copy_team_draft";
        fx.Http.Reply("POST", path, 200, fixture.Obj("preview")!.ToJsonString());
        var client = new TeamCompletionDraftClient(fx.Backend);
        var review = await client.CopyAsync(draft, command, commit: false);
        Assert.False(review.Recorded);
        var request = fx.Http.Matching("POST", path).Single();
        Assert.False(request.Json!["_commit"]!.GetValue<bool>()); Assert.False(request.Json["_cancel"]!.GetValue<bool>());
        Assert.True(Rec.Same(command.Body(draft), request.Json["_body"]));
        Assert.Equal("no-store", request.Header("Cache-Control"));
        var foreign = DraftFixtures.Copy(Rec.NewId(), Fx.Host).Draft;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CopyAsync(foreign, command, commit: false));
        Assert.Single(fx.Http.Matching("POST", path));
        await Assert.ThrowsAsync<BackendException>(() => client.CopyAsync(draft, command, commit: true));
        using (TeamFeatureFlags.Override(TeamFeatureFlags.Current with { TeamsEnabled = false }))
            await Assert.ThrowsAsync<TeamWorkspaceUnavailable>(() => client.CopyAsync(draft, command, commit: false));
    }

    [Fact]
    public async Task SavedDraftCopyBackendCapsResponsesAndDoesNotReflectServerText()
    {
        await using var fx = new Fx();
        var (draft, command, _) = DraftFixtures.Copy(Fx.Account, Fx.Host);
        const string path = "/rest/v1/rpc/taskfold_copy_team_draft";
        var client = new TeamCompletionDraftClient(fx.Backend);
        fx.Http.Reply("POST", path, 200, new string(' ', 2_000_001), once: true);
        await Assert.ThrowsAsync<BackendException>(() => client.CopyAsync(draft, command, commit: false));
        fx.Http.Reply("POST", path, 400, """{"code":"22023","message":"do not reflect this secret"}""", once: true);
        var refused = await Assert.ThrowsAsync<BackendException>(() => client.CopyAsync(draft, command, commit: false));
        Assert.DoesNotContain("do not reflect", refused.Message); Assert.Equal(TeamCompletionDraft.CopyUnconfirmedMessage, refused.Message);
        fx.Http.Reply("POST", path, 403, """{"code":"42501"}""", once: true);
        Assert.Equal(TeamCompletionDraft.CopyUnavailableMessage, (await Assert.ThrowsAsync<BackendException>(() => client.CopyAsync(draft, command, commit: false))).Message);
        fx.Http.Reply("POST", path, 400, """{"code":"28000"}""", once: true);
        Assert.Equal(BackendErrorKind.AuthRequired, (await Assert.ThrowsAsync<BackendException>(() => client.CopyAsync(draft, command, commit: false))).Kind);
    }

    [Fact]
    public async Task SavedDraftCopyCancellationTransportRequiresDurableOutcome()
    {
        await using var fx = new Fx();
        var root = DraftFixtures.Load("team-draft-copy-v1", Fx.Account);
        var (draft, _, _) = DraftFixtures.Copy(Fx.Account, Fx.Host);
        var command = DraftFixtures.CopyOf(root.Obj("cancelBody")!);
        const string path = "/rest/v1/rpc/taskfold_copy_team_draft";
        fx.Http.Reply("POST", path, 200, root.Obj("cancelledCopy")!.ToJsonString(), once: true);
        var client = new TeamCompletionDraftClient(fx.Backend);
        var proof = await client.CopyAsync(draft, command, commit: false, cancel: true);
        Assert.True(proof.Cancelled);
        var request = fx.Http.Matching("POST", path).Single();
        Assert.True(request.Json!["_cancel"]!.GetValue<bool>()); Assert.False(request.Json["_commit"]!.GetValue<bool>());
        Assert.True(Rec.Same(command.Body(draft), request.Json["_body"]));
        await Assert.ThrowsAsync<BackendException>(() => client.CopyAsync(draft, command, commit: true, cancel: true));
        // A cancel answered by a plain preview is not a durable outcome.
        fx.Http.Reply("POST", path, 200, DraftFixtures.Load("team-draft-copy-v1", Fx.Account).Obj("preview")!.ToJsonString(), once: true);
        await Assert.ThrowsAnyAsync<BackendException>(() => client.CopyAsync(draft, DraftFixtures.CopyOf(root.Obj("body")!), commit: false, cancel: true));
    }
}
