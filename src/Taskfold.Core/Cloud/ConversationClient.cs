using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Reads and writes of shared conversations over REST and RPC (SharedComments.swift Backend extensions). Every answer is verified
/// against the request before it is returned; a mismatch throws a <see cref="BackendErrorKind.Rejected"/> error.
/// </summary>
public sealed class ConversationClient(Backend backend)
{
    string Account => SharedWire.Id(JsonValue.Create((backend.Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.")).User.Id))
        ?? throw SharedWire.InvalidChange;

    /// <summary>
    /// Sends a comment write through <c>taskfold_write_comment</c> (via <see cref="Backend.WriteCommentAsync"/>) and verifies the reply.
    /// </summary>
    public async Task<SharedCommentReply> WriteCommentAsync(SharedCommentChange change, CancellationToken ct = default)
    {
        if (!string.Equals(Account, change.Account, StringComparison.OrdinalIgnoreCase)) throw new OperationCanceledException("The account changed.");
        var answer = await backend.WriteCommentAsync(new CommentWrite(change.OperationId, change.CommentId, change.TaskId, change.TaskGeneration, change.ProjectId,
            change.ExpectedRevision, change.Body, change.MentionIds, change.Deleting), ct).ConfigureAwait(false);
        return new SharedCommentReply(answer ?? throw SharedWire.InvalidReply, change);
    }

    /// <summary>Marks a mention read or unread through <c>taskfold_mark_mention</c> and verifies the reply.</summary>
    public async Task<SharedMentionReply> MarkMentionAsync(SharedMentionChange change, CancellationToken ct = default)
    {
        if (!string.Equals(Account, change.Account, StringComparison.OrdinalIgnoreCase)) throw new OperationCanceledException("The account changed.");
        var text = await backend.RequestAsync(HttpMethod.Post, "/rest/v1/rpc/taskfold_mark_mention", change.Payload(), true, null, ct).ConfigureAwait(false);
        return new SharedMentionReply(SharedWire.Reply(text), change);
    }

    /// <summary>One page of a task incarnation's comments (newest first). Every row must belong to that task, generation and project.</summary>
    public async Task<ConversationPage> CommentsPageAsync(JsonObject task, ConversationCursor? cursor = null, CancellationToken ct = default)
    {
        _ = Account;
        if (SharedWire.Id(task["id"]) is not { } taskId || SharedWire.Id(task["task_generation"]) is not { } generation || SharedWire.Id(task["project_id"]) is not { } project) throw SharedWire.InvalidChange;
        var rows = CloudWire.Rows(await backend.RequestAsync(HttpMethod.Get, ConversationQueries.CommentsPage(taskId, generation, project, cursor), null, true, null, ct).ConfigureAwait(false));
        if (rows.Count > ConversationPage.Size || rows.Select(r => r.Id()).Distinct().Count() != rows.Count
            || !rows.All(r => SharedComment.TryParse(r) is { } v && v.TaskId == taskId && v.TaskGeneration == generation && v.ProjectId == project)) throw SharedWire.InvalidReply;
        return Page(rows, cursor);
    }

    /// <summary>One page of the signed-in user's mentions, newest first; with <paramref name="unreadOnly"/> the server filters and read rows are refused.</summary>
    public async Task<ConversationPage> MentionsPageAsync(ConversationCursor? cursor = null, bool unreadOnly = false, CancellationToken ct = default)
    {
        var account = Account;
        var rows = CloudWire.Rows(await backend.RequestAsync(HttpMethod.Get, ConversationQueries.MentionsPage(account, cursor, unreadOnly), null, true, null, ct).ConfigureAwait(false));
        if (rows.Count > ConversationPage.Size || rows.Select(r => r.Id()).Distinct().Count() != rows.Count
            || !rows.All(r => SharedMention.TryParse(r) is { } m && m.RecipientId == account && (!unreadOnly || !m.IsRead))) throw SharedWire.InvalidReply;
        return Page(rows, cursor);
    }

    /// <summary>Fetches up to 50 comments by id (the comments behind an inbox page).</summary>
    public async Task<List<JsonObject>> CommentsByIdAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        _ = Account;
        if (ids.Count > 50 || !ids.All(i => SharedWire.Id(JsonValue.Create(i)) is not null)) throw SharedWire.InvalidChange;
        if (ids.Count == 0) return [];
        var rows = CloudWire.Rows(await backend.RequestAsync(HttpMethod.Get, ConversationQueries.CommentsByIds(ids), null, true, null, ct).ConfigureAwait(false));
        var requested = ids.Select(i => i.ToLowerInvariant()).ToHashSet();
        if (rows.Count > 50 || rows.Select(r => r.Id()).Distinct().Count() != rows.Count || !rows.All(r => SharedComment.TryParse(r) is { } c && requested.Contains(c.Id))) throw SharedWire.InvalidReply;
        return rows;
    }

    /// <summary><c>POST rpc/taskfold_mentions_summary {}</c>: total and unread mention counts.</summary>
    public async Task<ConversationSummary> MentionsSummaryAsync(CancellationToken ct = default)
    {
        _ = Account;
        var text = await backend.RequestAsync(HttpMethod.Post, "/rest/v1/rpc/taskfold_mentions_summary", new JsonObject(), true, null, ct).ConfigureAwait(false);
        return ConversationSummary.Parse(SharedWire.Reply(text));
    }

    static ConversationPage Page(List<JsonObject> rows, ConversationCursor? previous)
    {
        var next = rows.Count == 0 ? null : ConversationCursor.From(rows[^1]);
        if (next is not null && next == previous) throw SharedWire.InvalidReply;
        return new ConversationPage(rows, next);
    }
}
