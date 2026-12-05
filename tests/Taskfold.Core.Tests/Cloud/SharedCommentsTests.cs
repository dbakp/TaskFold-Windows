using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class SharedCommentsTests
{
    static string Id(int n) => $"f1781000-0000-4000-8000-{n:D12}";
    static string Owner => Id(1);

    static JsonObject Comment() => new()
    {
        ["id"] = Id(10), ["task_id"] = Id(20), ["task_generation"] = Id(30), ["project_id"] = Id(40), ["author_id"] = Owner, ["body"] = "Useful discussion",
        ["mention_ids"] = new JsonArray(Id(2)), ["revision"] = 1, ["created_at"] = "2026-10-21T02:00:00.123456+00:00", ["updated_at"] = "2026-10-21T02:00:00.123456+00:00", ["deleted_at"] = null,
    };

    static JsonObject Mention() => new() { ["id"] = Id(50), ["comment_id"] = Id(10), ["recipient_id"] = Owner, ["revision"] = 1, ["created_at"] = "2026-10-21T02:00:00Z", ["read_at"] = null };

    static SharedCommentChange Change(long revision = 0, bool deleting = false)
        => SharedCommentChange.Create(Owner, Id(20), Id(30), Id(40), Id(10), revision, deleting ? "" : "Useful discussion", deleting ? [] : [Id(2)], deleting, Id(60));

    static JsonObject Response(JsonObject row, string status = "saved", int revision = 1, string? operation = null)
        => new() { ["status"] = status, ["operation_id"] = operation ?? Id(60), ["acknowledged_revision"] = revision, ["current"] = row.Clone() };

    static Snapshot ConversationSnapshot()
    {
        var s = new Snapshot();
        s.Tables["tasks"] = [new JsonObject { ["id"] = Id(20), ["task_generation"] = Id(30), ["project_id"] = Id(40), ["user_id"] = Owner, ["title"] = "T" }];
        s.Tables["projects"] = [new JsonObject { ["id"] = Id(40), ["user_id"] = Owner, ["name"] = "P" }];
        s.Tables[SharedComment.Table] = [Comment()];
        s.Tables[SharedMention.Table] = [Mention()];
        return s;
    }

    // ---------------------------------------------------------------- records

    [Fact]
    public void LosslessRecordsRetainUnknownMetadataAndAbsentAuthorWithoutInventingIdentity()
    {
        var row = Comment(); row["future"] = new JsonObject { ["opaque"] = "retained" }; row["author_id"] = null;
        var parsed = SharedComment.TryParse(row)!;
        Assert.Null(parsed.AuthorId);
        Assert.True(Rec.Same(row, parsed.Row));
        var n = Mention(); n["future"] = 3;
        Assert.True(Rec.Same(n, SharedMention.TryParse(n)!.Row));
        Assert.False(SharedMention.TryParse(n)!.IsRead);
    }

    [Fact]
    public void StrictCommentRecordBoundsTypesIdentitiesAndTombstones()
    {
        (string, JsonNode?)[] bad =
        [
            ("id", "bad"), ("task_generation", "00000000-0000-0000-0000-000000000000"), ("author_id", ""), ("revision", 1.5), ("revision", 0),
            ("revision", 9_007_199_254_740_992.0), ("created_at", "bad"), ("deleted_at", false), ("body", 5), ("body", new string('x', 16001)),
            ("body", "nul\0"), ("mention_ids", new JsonArray(Id(2), Id(2))), ("mention_ids", new JsonArray("nope")),
        ];
        foreach (var (key, value) in bad) { var row = Comment(); row[key] = value; Assert.Null(SharedComment.TryParse(row)); }
        var r = Comment(); r.Remove("author_id"); Assert.Null(SharedComment.TryParse(r));
        r = Comment(); r["deleted_at"] = "2026-10-21T02:01:00Z"; Assert.Null(SharedComment.TryParse(r));
        r["body"] = ""; r["mention_ids"] = new JsonArray(); Assert.True(SharedComment.TryParse(r)!.IsDeleted);
        r = Comment(); r["mention_ids"] = new JsonArray(Enumerable.Range(0, 26).Select(i => (JsonNode?)Id(100 + i)).ToArray()); Assert.Null(SharedComment.TryParse(r));
    }

    [Fact]
    public void StrictMentionRecordReadStateAndRecipientIdentity()
    {
        (string, JsonNode?)[] bad = [("recipient_id", "unknown"), ("comment_id", null), ("revision", -1), ("read_at", true), ("created_at", "infinity")];
        foreach (var (key, value) in bad) { var row = Mention(); row[key] = value; Assert.Null(SharedMention.TryParse(row)); }
        var r = Mention(); r["read_at"] = "2026-10-21T02:01:00Z"; Assert.True(SharedMention.TryParse(r)!.IsRead);
    }

    [Fact]
    public void DurableCommentIntentNormalizesRecipientsAndPayloadCannotSupplyAuthorship()
    {
        var value = SharedCommentChange.Create(Owner.ToUpperInvariant(), Id(20), Id(30), Id(40), Id(10), 0, "Literal @person", [Id(3), Id(2).ToUpperInvariant(), Id(2)], false, Id(60));
        Assert.Equal(Owner, value.Account);
        Assert.Equal(new[] { Id(2), Id(3) }, value.MentionIds);
        var payload = value.Payload();
        Assert.Equal(new[] { "_operation_id", "_comment_id", "_task_id", "_task_generation", "_project_id", "_expected_revision", "_body", "_mentions", "_delete" }.Order(), payload.Select(k => k.Key).Order());
        Assert.Equal(2, payload.Arr("_mentions")!.Count);
        Assert.Equal("Literal @person", value.Body);
        Assert.False(payload.ContainsKey("author_id") || payload.ContainsKey("authorName") || payload.ContainsKey("account"));
        Assert.True(SharedCommentChange.FromRecord(Rec.ParseObject(value.Record.ToJsonString())).SameAs(value));
    }

    [Fact]
    public void InvalidOrNewerSavedIntentsAreRefused()
    {
        var good = Change().Record;
        (string, JsonNode?)[] bad =
        [
            ("version", 2), ("kind", "future"), ("task_generation", "00000000-0000-0000-0000-000000000000"), ("body", " \n\t"), ("body", "nul\0"),
            ("body", string.Concat(Enumerable.Repeat("😀", 4001))), ("delete", "no"), ("expected_revision", -1), ("expected_revision", 1.5),
        ];
        foreach (var (key, value) in bad)
        {
            var row = good.Clone(); row[key] = value;
            var e = Assert.Throws<BackendException>(() => SharedCommentChange.FromRecord(row));
            Assert.Equal(BackendErrorKind.InvalidRequest, e.Kind);
        }
        var extra = good.Clone(); extra["extra"] = 1; Assert.Throws<BackendException>(() => SharedCommentChange.FromRecord(extra));
        SharedCommentChange.Create(Owner, Id(20), Id(30), Id(40), body: string.Concat(Enumerable.Repeat("😀", 4000)));
        Assert.Throws<BackendException>(() => SharedCommentChange.Create(Owner, Id(20), Id(30), Id(40), expectedRevision: long.MaxValue, body: "Too new"));
        Assert.Throws<BackendException>(() => SharedCommentChange.Create(Owner, Id(20), Id(30), Id(40), Id(10), 0, "", [], true));
    }

    // ---------------------------------------------------------------- replies

    [Fact]
    public void SavedReplyAcknowledgesOriginalWriteButPreservesNewerCurrentTombstone()
    {
        var row = Comment(); row["revision"] = 5; row["body"] = ""; row["mention_ids"] = new JsonArray(); row["deleted_at"] = "2026-10-21T02:01:00Z";
        var reply = new SharedCommentReply(Response(row), Change());
        Assert.Equal(1, reply.AcknowledgedRevision); Assert.Equal(5, reply.Current!.Revision); Assert.True(reply.Current.IsDeleted);
        var moderated = row.Clone(); moderated["author_id"] = Id(2);
        var deletion = new SharedCommentReply(Response(moderated, revision: 5), Change(4, true));
        Assert.Equal(Id(2), deletion.Current!.AuthorId); Assert.Equal(5, deletion.AcknowledgedRevision);
    }

    [Fact]
    public void ReplyCannotCrossTaskGenerationProjectAuthorOrOperationAndCannotForgeRevision()
    {
        foreach (var (key, value) in new (string, string)[] { ("id", Id(11)), ("task_id", Id(21)), ("task_generation", Id(31)), ("project_id", Id(41)), ("author_id", Id(2)) })
        {
            var row = Comment(); row[key] = value;
            Assert.Throws<BackendException>(() => new SharedCommentReply(Response(row), Change()));
        }
        Assert.Throws<BackendException>(() => new SharedCommentReply(Response(Comment(), operation: Id(61)), Change()));
        Assert.Throws<BackendException>(() => new SharedCommentReply(Response(Comment(), revision: 2), Change()));
        var r = Comment(); r["revision"] = 8;
        Assert.Throws<BackendException>(() => new SharedCommentReply(Response(r, revision: 8), Change(1)));
        var conflict = new SharedCommentReply(Response(r, "conflict"), Change(1));
        Assert.Equal(SharedCommentStatus.Conflict, conflict.Status); Assert.Null(conflict.AcknowledgedRevision);
    }

    [Fact]
    public void CurrentAcknowledgementMustActuallyMatchTheRequestedCommentOrReadState()
    {
        var row = Comment(); row["body"] = "Different content";
        Assert.Throws<BackendException>(() => new SharedCommentReply(Response(row), Change()));
        row = Comment(); row["mention_ids"] = new JsonArray();
        Assert.Throws<BackendException>(() => new SharedCommentReply(Response(row), Change()));
        Assert.Throws<BackendException>(() => new SharedCommentReply(Response(Comment()), Change(1, true)));
        var read = SharedMentionChange.Create(SharedMention.TryParse(Mention())!, Owner, true, Id(60));
        Assert.Throws<BackendException>(() => new SharedMentionReply(Response(Mention()), read));
    }

    [Fact]
    public void UnavailableStatusesNeverAcknowledgeOrApplyPayload()
    {
        foreach (var status in new[] { "unavailable", "archived", "forbidden", "recipients_changed" })
        {
            var reply = new SharedCommentReply(new JsonObject { ["status"] = status }, Change());
            Assert.Null(reply.Current); Assert.Null(reply.AcknowledgedRevision);
            Assert.Throws<BackendException>(() => new SharedCommentReply(Response(Comment(), status), Change()));
        }
        Assert.Throws<BackendException>(() => new SharedCommentReply(new JsonObject { ["status"] = "future" }, Change()));
    }

    [Fact]
    public void MentionIntentAndLateReadAcknowledgementKeepTheNewerUnreadState()
    {
        var original = SharedMention.TryParse(Mention())!;
        var change = SharedMentionChange.Create(original, Owner, true, Id(60));
        Assert.True(SharedMentionChange.FromRecord(Rec.ParseObject(change.Record.ToJsonString())).SameAs(change));
        Assert.Equal(new[] { "_operation_id", "_mention_id", "_expected_revision", "_read" }.Order(), change.Payload().Select(k => k.Key).Order());
        var newer = Mention(); newer["revision"] = 3;
        var reply = new SharedMentionReply(Response(newer, revision: 2), change);
        Assert.Equal(2, reply.AcknowledgedRevision); Assert.Equal(3, reply.Current!.Revision); Assert.False(reply.Current.IsRead);
        Assert.Throws<BackendException>(() => SharedMentionChange.Create(original, Id(2), true));
        var raw = change.Record.Clone(); raw["version"] = 2; Assert.Throws<BackendException>(() => SharedMentionChange.FromRecord(raw));
    }

    [Fact]
    public void MentionReplyCannotApplyAnotherRecipientCommentOrIdentity()
    {
        var value = SharedMentionChange.Create(SharedMention.TryParse(Mention())!, Owner, true, Id(60));
        foreach (var key in new[] { "id", "recipient_id", "comment_id" })
        {
            var row = Mention(); row[key] = Id(99);
            Assert.Throws<BackendException>(() => new SharedMentionReply(Response(row), value));
        }
        Assert.Throws<BackendException>(() => new SharedMentionReply(new JsonObject { ["status"] = "archived" }, value));
        Assert.Equal(SharedCommentStatus.Unavailable, new SharedMentionReply(new JsonObject { ["status"] = "unavailable" }, value).Status);
    }

    // ---------------------------------------------------------------- outbox, cache, archive

    [Fact]
    public void OutboxKeepsExactAccountAndOperationAndRefusesPayloadReuse()
    {
        var snapshot = ConversationSnapshot(); var value = Change();
        ConversationOutbox.Enqueue(value.Record, snapshot, new DateTimeOffset(2026, 10, 21, 2, 0, 0, TimeSpan.Zero));
        ConversationOutbox.Enqueue(value.Record, snapshot, DateTimeOffset.UnixEpoch);
        var row = Assert.Single(ConversationOutbox.Rows(snapshot, Owner));
        Assert.Equal("pending", row.Str("state")); Assert.Equal("2026-10-21T02:00:00.000Z", row.Str("created_at"));
        Assert.True(ConversationOutbox.Valid(row));
        var altered = value.Record.Clone(); altered["body"] = "Different intent";
        Assert.Throws<InvalidOperationException>(() => ConversationOutbox.Enqueue(altered, snapshot, DateTimeOffset.UnixEpoch));
        var second = value.Record.Clone(); second["operation_id"] = Id(61);
        Assert.Throws<InvalidOperationException>(() => ConversationOutbox.Enqueue(second, snapshot, DateTimeOffset.UnixEpoch));
        ConversationOutbox.Remove(value.OperationId, Id(2), snapshot);
        Assert.Single(ConversationOutbox.Rows(snapshot, Owner));
    }

    [Fact]
    public void CommentConflictKeepsAuthoredDraftAndAcknowledgementUsesNewerCanonicalRow()
    {
        var snapshot = ConversationSnapshot(); var value = Change(1);
        ConversationOutbox.Enqueue(value.Record, snapshot, DateTimeOffset.UnixEpoch);
        var remote = Comment(); remote["revision"] = 2; remote["body"] = "Another device’s version";
        ConversationOutbox.Apply(new SharedCommentReply(new JsonObject { ["status"] = "conflict", ["current"] = remote.Clone() }, value), value, snapshot);
        var saved = ConversationOutbox.Rows(snapshot, Owner).First();
        Assert.Equal("conflict", saved.Str("state")); Assert.Equal(value.Body, ConversationOutbox.Comment(saved)!.Body);
        Assert.Equal("Another device’s version", snapshot.Rows(SharedComment.Table)[0].Str("body"));
        remote["revision"] = 3;
        ConversationOutbox.Apply(new SharedCommentReply(Response(remote, revision: 2), value), value, snapshot);
        Assert.Empty(ConversationOutbox.Rows(snapshot, Owner));
        Assert.Equal(3, snapshot.Rows(SharedComment.Table)[0].Long("revision"));
    }

    [Fact]
    public void CacheRejectsOlderRevisionsAndNeverReintroducesDeletedAttributionAtEqualRevision()
    {
        var snapshot = ConversationSnapshot(); var row = Comment(); row["revision"] = 3; row["body"] = "Latest"; row["author_id"] = null;
        ConversationCache.Upsert(row, SharedComment.Table, snapshot);
        ConversationCache.Upsert(Comment(), SharedComment.Table, snapshot);
        Assert.Equal("Latest", snapshot.Rows(SharedComment.Table)[0].Str("body"));
        row["author_id"] = Owner; ConversationCache.Upsert(row, SharedComment.Table, snapshot);
        Assert.True(snapshot.Rows(SharedComment.Table)[0].IsNull("author_id"));
    }

    [Fact]
    public void NewerReadStateWinsOverLateAcknowledgementWithoutReplayingOldIntent()
    {
        var snapshot = ConversationSnapshot();
        var value = SharedMentionChange.Create(SharedMention.TryParse(Mention())!, Owner, true, Id(60));
        ConversationOutbox.Enqueue(value.Record, snapshot, DateTimeOffset.UnixEpoch);
        var newest = Mention(); newest["revision"] = 3; ConversationCache.Upsert(newest, SharedMention.Table, snapshot);
        var ack = Mention(); ack["revision"] = 2; ack["read_at"] = "2026-10-21T03:00:00Z";
        ConversationOutbox.Apply(new SharedMentionReply(Response(ack, revision: 2), value), value, snapshot);
        Assert.Empty(ConversationOutbox.Rows(snapshot, Owner));
        Assert.Equal(3, snapshot.Rows(SharedMention.Table)[0].Long("revision"));
        Assert.True(snapshot.Rows(SharedMention.Table)[0].IsNull("read_at"));
    }

    [Theory]
    [InlineData("project_id")]
    [InlineData("task_generation")]
    [InlineData("removed-project")]
    public void PrivateMoveRecreationAndLostProjectPurgeCacheButRetainUnsentText(string field)
    {
        var snapshot = ConversationSnapshot(); ConversationOutbox.Enqueue(Change().Record, snapshot, DateTimeOffset.UnixEpoch);
        snapshot.Tables[ConversationOutbox.ViewsTable] = [new JsonObject { ["id"] = "summary" }, new JsonObject { ["id"] = "inbox-unread" }];
        if (field == "removed-project") snapshot.Tables["projects"] = []; else snapshot.Tables["tasks"][0][field] = Id(99);
        ConversationCache.Prune(snapshot);
        Assert.Empty(snapshot.Tables[SharedComment.Table]); Assert.Empty(snapshot.Tables[SharedMention.Table]);
        Assert.Equal("Useful discussion", ConversationOutbox.Comment(snapshot.Tables[ConversationOutbox.Table][0])!.Body);
        Assert.Empty(snapshot.Tables[ConversationOutbox.ViewsTable]);
    }

    [Fact]
    public void PruneLeavesAnAccessibleThreadAlone()
    {
        var snapshot = ConversationSnapshot();
        snapshot.Tables[ConversationOutbox.ViewsTable] = [new JsonObject { ["id"] = "summary" }];
        ConversationCache.Prune(snapshot);
        Assert.Single(snapshot.Tables[SharedComment.Table]); Assert.Single(snapshot.Tables[SharedMention.Table]); Assert.Single(snapshot.Tables[ConversationOutbox.ViewsTable]);
    }

    [Fact]
    public void ArchivePreservesCollisionAndDeduplicatesIdenticalArchivedSource()
    {
        var snapshot = ConversationSnapshot(); var task = snapshot.Tables["tasks"][0];
        task["comments"] = new JsonArray(new JsonObject { ["id"] = "shared-archive-" + Id(10), ["text"] = "Collision retained" });
        var first = ConversationArchive.Comments(task, snapshot.Tables);
        Assert.Equal(2, first.Count);
        Assert.Equal("shared-archive-" + Id(10) + "-1", ((JsonObject)first[1]!).Str("id"));
        task["comments"] = new JsonArray(first.Select(f => f?.DeepClone()).ToArray());
        var again = ConversationArchive.Comments(task, snapshot.Tables);
        Assert.Equal(first.Count, again.Count);
        for (var i = 0; i < first.Count; i++) Assert.True(Rec.Same(first[i], again[i]));
    }

    [Fact]
    public void ArchiveAddsSharedTextAndUnsentDraft()
    {
        var snapshot = ConversationSnapshot(); ConversationOutbox.Enqueue(Change().Record, snapshot, DateTimeOffset.UnixEpoch);
        var task = snapshot.Tables["tasks"][0];
        task["comments"] = new JsonArray(new JsonObject { ["id"] = "legacy", ["text"] = "Original", ["opaque"] = new JsonObject { ["keep"] = 7 } });
        var comments = ConversationArchive.Comments(task, snapshot.Tables);
        Assert.Equal(3, comments.Count);
        Assert.Equal("Archived shared comment", ((JsonObject)comments[1]!).Str("authorName"));
        Assert.Equal("Unsent comment draft", ((JsonObject)comments[2]!).Str("authorName"));
        Assert.True(Rec.Same(Comment(), ((JsonObject)comments[1]!)["sharedCommentArchive"]));
        Assert.True(Rec.Same(Change().Record, ((JsonObject)comments[2]!)["sharedDraftArchive"]));
    }

    [Fact]
    public void SummaryRefusesNegativeFractionalUnsafeAndInconsistentCounts()
    {
        foreach (var (total, unread) in new (double, double)[] { (1, 2), (-1, 0), (1, -1), (1.5, 1), (9_007_199_254_740_992.0, 0) })
            Assert.Throws<BackendException>(() => ConversationSummary.Parse(new JsonObject { ["total"] = total, ["unread"] = unread }));
        Assert.Equal(2, ConversationSummary.Parse(new JsonObject { ["total"] = 3, ["unread"] = 2 }).Unread);
    }

    [Fact]
    public void CachedThreadAndInboxAreOrdered()
    {
        var snapshot = ConversationSnapshot();
        var later = Comment(); later["id"] = Id(11); later["created_at"] = "2026-10-21T02:00:01Z"; later["updated_at"] = "2026-10-21T02:00:01Z";
        var gone = Comment(); gone["id"] = Id(12); gone["body"] = ""; gone["mention_ids"] = new JsonArray(); gone["deleted_at"] = "2026-10-21T02:00:02Z";
        snapshot.Tables[SharedComment.Table].AddRange([later, gone]);
        Assert.Equal(new[] { Id(10), Id(11) }, ConversationCache.Comments(snapshot, snapshot.Tables["tasks"][0]).Select(c => c.Id));
        var second = Mention(); second["id"] = Id(51); second["created_at"] = "2026-10-21T02:00:05Z";
        var other = Mention(); other["id"] = Id(52); other["recipient_id"] = Id(2);
        snapshot.Tables[SharedMention.Table].AddRange([second, other]);
        Assert.Equal(new[] { Id(51), Id(50) }, ConversationCache.Mentions(snapshot, Owner).Select(m => m.Id));
        Assert.Equal("thread:" + Id(20) + ":" + Id(30), ConversationCache.Scope(snapshot.Tables["tasks"][0]));
    }

    // ---------------------------------------------------------------- wire

    static async Task<(Fx Fx, ConversationClient Client)> Signed(string account)
    {
        await Task.CompletedTask;
        var fx = new Fx();
        fx.Backend.Dispose();
        var http = fx.Http;
        var backend = new Backend(Fx.Config, http, fx.Vault, fx.Time, new Session("access-1", "refresh-1", fx.Time.GetUtcNow().ToUnixTimeSeconds() + 3600, new SessionUser(Fx.User(account))));
        return (fx, new ConversationClient(backend));
    }

    [Fact]
    public async Task WritingACommentSendsExactlyTheVerifiedRpcArguments()
    {
        var (fx, client) = await Signed(Owner);
        await using var _ = fx;
        var change = Change();
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_write_comment", 200, Response(Comment()).ToJsonString());
        var reply = await client.WriteCommentAsync(change);
        Assert.Equal(SharedCommentStatus.Saved, reply.Status);
        var r = fx.Http.Requests.Single();
        Assert.Equal("https://example.test/rest/v1/rpc/taskfold_write_comment", r.Url);
        Assert.Equal("Bearer access-1", r.Header("Authorization"));
        Assert.True(Rec.Same(change.Payload(), r.Json));
    }

    [Fact]
    public async Task AStaleAccountIsRefusedBeforeAnyHttp()
    {
        var (fx, client) = await Signed(Id(2));
        await using var _ = fx;
        await Assert.ThrowsAsync<OperationCanceledException>(() => client.WriteCommentAsync(Change()));
        await Assert.ThrowsAsync<OperationCanceledException>(() => client.MarkMentionAsync(SharedMentionChange.Create(SharedMention.TryParse(Mention())!, Owner, true)));
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task MarkingAMentionSendsTheReadArguments()
    {
        var (fx, client) = await Signed(Owner);
        await using var _ = fx;
        var read = SharedMentionChange.Create(SharedMention.TryParse(Mention())!, Owner, true, Id(60));
        var next = Mention(); next["revision"] = 2; next["read_at"] = "2026-10-21T02:01:00Z";
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_mark_mention", 200, Response(next, revision: 2).ToJsonString());
        var marked = await client.MarkMentionAsync(read);
        Assert.True(marked.Current!.IsRead);
        Assert.True(Rec.Same(read.Payload(), fx.Http.Requests.Single().Json));
    }

    [Fact]
    public async Task ThePagedCommentQueryIsExactAndKeepsTheMicrosecondCursorWithEncodedPlus()
    {
        var (fx, client) = await Signed(Owner);
        await using var _ = fx;
        var row = Comment();
        fx.Http.Reply("GET", "/rest/v1/task_comments", 200, new JsonArray(row.Clone()).ToJsonString());
        var task = ConversationSnapshot().Tables["tasks"][0];
        var first = await client.CommentsPageAsync(task);
        Assert.Equal($"/rest/v1/task_comments?select=*&order=created_at.desc,id.desc&limit=50&task_id=eq.{Id(20)}&task_generation=eq.{Id(30)}&project_id=eq.{Id(40)}", fx.Http.Requests[0].Path);
        Assert.False(first.HasMore);
        var cursor = ConversationCursor.From(row)!;
        // a server page repeating its last identity is rejected rather than looping
        await Assert.ThrowsAsync<BackendException>(() => client.CommentsPageAsync(task, cursor));
        Assert.Equal($"/rest/v1/task_comments?select=*&order=created_at.desc,id.desc&limit=50&task_id=eq.{Id(20)}&task_generation=eq.{Id(30)}&project_id=eq.{Id(40)}"
            + $"&or=(created_at.lt.2026-10-21T02:00:00.123456%2B00:00,and(created_at.eq.2026-10-21T02:00:00.123456%2B00:00,id.lt.{Id(10)}))", fx.Http.Requests[1].Path);
        var wrong = task.Clone(); wrong["task_generation"] = Id(31);
        await Assert.ThrowsAsync<BackendException>(() => client.CommentsPageAsync(wrong));
    }

    [Fact]
    public async Task TheUnreadPageUsesTheServerFilterAndRefusesReadOrForeignRecords()
    {
        var (fx, client) = await Signed(Owner);
        await using var _ = fx;
        var read = Mention(); read["read_at"] = "2026-10-21T03:00:00Z";
        fx.Http.Reply("GET", "/rest/v1/task_mentions", 200, new JsonArray(read).ToJsonString(), once: true);
        await Assert.ThrowsAsync<BackendException>(() => client.MentionsPageAsync(unreadOnly: true));
        Assert.Equal($"/rest/v1/task_mentions?select=*&order=created_at.desc,id.desc&limit=50&recipient_id=eq.{Owner}&read_at=is.null", fx.Http.Requests[0].Path);
        fx.Http.Clear();
        fx.Http.Reply("GET", "/rest/v1/task_mentions", 200, new JsonArray(Mention()).ToJsonString());
        var page = await client.MentionsPageAsync();
        Assert.Equal($"/rest/v1/task_mentions?select=*&order=created_at.desc,id.desc&limit=50&recipient_id=eq.{Owner}", fx.Http.Requests[1].Path);
        Assert.Single(page.Rows);
        var foreign = Mention(); foreign["recipient_id"] = Id(2);
        fx.Http.Clear();
        fx.Http.Reply("GET", "/rest/v1/task_mentions", 200, new JsonArray(foreign).ToJsonString());
        await Assert.ThrowsAsync<BackendException>(() => client.MentionsPageAsync());
    }

    [Fact]
    public async Task CommentsByIdAreSortedLowerCasedAndBoundToTheRequest()
    {
        var (fx, client) = await Signed(Owner);
        await using var _ = fx;
        fx.Http.Reply("GET", "/rest/v1/task_comments", 200, new JsonArray(Comment()).ToJsonString());
        var rows = await client.CommentsByIdAsync([Id(10).ToUpperInvariant(), Id(9)]);
        Assert.Single(rows);
        Assert.Equal($"/rest/v1/task_comments?select=*&id=in.({Id(9)},{Id(10)})&limit=50", fx.Http.Requests.Single().Path);
        Assert.Empty(await client.CommentsByIdAsync([]));
        await Assert.ThrowsAsync<BackendException>(() => client.CommentsByIdAsync(["not-a-uuid"]));
        fx.Http.Clear();
        var other = Comment(); other["id"] = Id(77);
        fx.Http.Reply("GET", "/rest/v1/task_comments", 200, new JsonArray(other).ToJsonString());
        await Assert.ThrowsAsync<BackendException>(() => client.CommentsByIdAsync([Id(10)]));
    }

    [Fact]
    public async Task TheMentionSummaryIsAnEmptyRpcPostAndVerified()
    {
        var (fx, client) = await Signed(Owner);
        await using var _ = fx;
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_mentions_summary", 200, """{"total":3,"unread":2}""");
        var s = await client.MentionsSummaryAsync();
        Assert.Equal((3, 2), (s.Total, s.Unread));
        Assert.Equal("{}", fx.Http.Requests.Single().Body);
        fx.Http.Clear();
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_mentions_summary", 200, """{"total":1,"unread":2}""");
        await Assert.ThrowsAsync<BackendException>(() => client.MentionsSummaryAsync());
    }
}
