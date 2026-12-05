using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>The words shown for a comment write that the server did not save.</summary>
public static class ConversationWording
{
    public static string For(SharedCommentStatus status) => status switch
    {
        SharedCommentStatus.Saved => "",
        SharedCommentStatus.Conflict => "This comment changed elsewhere. Review the latest version and try again.",
        SharedCommentStatus.Unavailable => "This conversation is not available right now. Your text is kept here.",
        SharedCommentStatus.Archived => "This project is archived, so its conversations are read-only.",
        SharedCommentStatus.Forbidden => "You no longer have access to write in this conversation.",
        _ => "The people you can mention changed. Review the mentions and send again.",
    };
}

/// <summary>
/// A shared task's discussion over the Core conversation clients. Comments read from the server are kept in a private in-memory
/// <see cref="Snapshot"/> (the sync engine's own tables are never touched); writes go through <see cref="SharedCommentChange"/>, so account,
/// ids and revisions are validated before and after every call. Nothing here is durable: unsent text stays in the editor.
/// </summary>
public sealed class ConversationService
{
    public static ConversationService Shared { get; } = new();

    readonly Snapshot _cache = new();
    readonly Dictionary<string, (ConversationCursor? Cursor, bool More)> _pages = new();
    readonly object _gate = new();

    /// <summary>Forgets everything (sign-out, or a preview starting over).</summary>
    public void Clear() { lock (_gate) { _cache.Tables.Clear(); _pages.Clear(); _inboxPages.Clear(); } }

    /// <summary>True when the task can have a shared conversation: it is in a project and carries a real generation.</summary>
    public static bool CanDiscuss(JsonObject task)
        => SharedWire.Id(task["project_id"]) is not null && SharedWire.Id(task["id"]) is not null && SharedWire.Generation(task["task_generation"]);

    /// <summary>The cached comments of a task, oldest first.</summary>
    public IReadOnlyList<SharedComment> Comments(JsonObject task) { lock (_gate) return ConversationCache.Comments(_cache, task); }

    /// <summary>Whether older comments can still be fetched.</summary>
    public bool HasEarlier(JsonObject task) { lock (_gate) return _pages.TryGetValue(ConversationCache.Scope(task), out var p) && p.More; }

    /// <summary>Reads the newest page (or the next older one) and merges it into the cache.</summary>
    public async Task RefreshAsync(JsonObject task, bool earlier = false, CancellationToken ct = default)
    {
        var scope = ConversationCache.Scope(task);
        ConversationCursor? cursor = null;
        if (earlier) lock (_gate) { if (!_pages.TryGetValue(scope, out var page) || !page.More) return; cursor = page.Cursor; }
        var result = await CloudServices.Conversation.CommentsPageAsync(task, cursor, ct).ConfigureAwait(false);
        lock (_gate)
        {
            foreach (var row in result.Rows) ConversationCache.Upsert(row, SharedComment.Table, _cache);
            if (earlier || !_pages.ContainsKey(scope)) _pages[scope] = (result.Cursor, result.HasMore);
        }
    }

    /// <summary>Sends a new comment, or an edit of <paramref name="baseline"/>. Returns the server's verdict; throws for transport and validation errors.</summary>
    public Task<SharedCommentReply> WriteAsync(JsonObject task, string body, IEnumerable<string> mentions, SharedComment? baseline = null, CancellationToken ct = default)
        => SendAsync(task, baseline?.Id, baseline?.Revision ?? 0, body, mentions, deleting: false, ct);

    /// <summary>Removes a comment for everyone.</summary>
    public Task<SharedCommentReply> RemoveAsync(JsonObject task, SharedComment comment, CancellationToken ct = default)
        => SendAsync(task, comment.Id, comment.Revision, "", [], deleting: true, ct);

    // ---- Mentions inbox ----

    readonly Dictionary<bool, (ConversationCursor? Cursor, bool More)> _inboxPages = new();

    /// <summary>Whether older mentions can still be fetched.</summary>
    public bool InboxHasMore(bool unreadOnly) { lock (_gate) return _inboxPages.TryGetValue(unreadOnly, out var p) && p.More; }

    /// <summary>The cached mentions with the comment each points at (null when the comment is not readable any more), newest first.</summary>
    public IReadOnlyList<(SharedMention Mention, SharedComment? Comment)> Inbox(bool unreadOnly)
    {
        lock (_gate)
            return ConversationCache.Mentions(_cache, CloudServices.Account).Where(m => !unreadOnly || !m.IsRead)
                .Select(m => (m, _cache.Rows(SharedComment.Table).Select(SharedComment.TryParse).OfType<SharedComment>().FirstOrDefault(c => c.Id == m.CommentId && !c.IsDeleted))).ToList();
    }

    /// <summary>Reads the newest (or next older) page of mentions and the comments behind it.</summary>
    public async Task RefreshInboxAsync(bool unreadOnly, bool earlier = false, CancellationToken ct = default)
    {
        ConversationCursor? cursor = null;
        if (earlier) lock (_gate) { if (!_inboxPages.TryGetValue(unreadOnly, out var page) || !page.More) return; cursor = page.Cursor; }
        var result = await CloudServices.Conversation.MentionsPageAsync(cursor, unreadOnly, ct).ConfigureAwait(false);
        var commentIds = result.Rows.Select(r => SharedMention.TryParse(r)!.CommentId).Distinct().Take(50).ToList();
        var comments = await CloudServices.Conversation.CommentsByIdAsync(commentIds, ct).ConfigureAwait(false);
        lock (_gate)
        {
            foreach (var row in result.Rows) ConversationCache.Upsert(row, SharedMention.Table, _cache);
            foreach (var row in comments) ConversationCache.Upsert(row, SharedComment.Table, _cache);
            if (earlier || !_inboxPages.ContainsKey(unreadOnly)) _inboxPages[unreadOnly] = (result.Cursor, result.HasMore);
        }
    }

    /// <summary>Marks a mention read or unread. Returns the server's verdict.</summary>
    public async Task<SharedMentionReply> MarkAsync(SharedMention mention, bool read, CancellationToken ct = default)
    {
        var change = SharedMentionChange.Create(mention, CloudServices.Account, read);
        lock (_gate) ConversationOutbox.Enqueue(change.Record, _cache, DateTimeOffset.UtcNow);
        SharedMentionReply reply;
        try { reply = await CloudServices.Conversation.MarkMentionAsync(change, ct).ConfigureAwait(false); }
        catch { lock (_gate) ConversationOutbox.Remove(change.OperationId, change.Account, _cache); throw; }
        lock (_gate)
        {
            ConversationOutbox.Apply(reply, change, _cache);
            if (reply.Status != SharedCommentStatus.Saved) ConversationOutbox.Remove(change.OperationId, change.Account, _cache);
        }
        return reply;
    }

    async Task<SharedCommentReply> SendAsync(JsonObject task, string? commentId, long revision, string body, IEnumerable<string> mentions, bool deleting, CancellationToken ct)
    {
        var account = CloudServices.Account;
        var change = SharedCommentChange.Create(account, task.Id().ToLowerInvariant(), task.StrOr("task_generation").ToLowerInvariant(), task.StrOr("project_id").ToLowerInvariant(),
            commentId, revision, deleting ? "" : body, deleting ? [] : mentions, deleting);
        lock (_gate) ConversationOutbox.Enqueue(change.Record, _cache, DateTimeOffset.UtcNow);
        SharedCommentReply reply;
        try { reply = await CloudServices.Conversation.WriteCommentAsync(change, ct).ConfigureAwait(false); }
        catch { lock (_gate) ConversationOutbox.Remove(change.OperationId, change.Account, _cache); throw; }
        lock (_gate)
        {
            ConversationOutbox.Apply(reply, change, _cache);
            if (reply.Status != SharedCommentStatus.Saved) ConversationOutbox.Remove(change.OperationId, change.Account, _cache);
        }
        return reply;
    }
}

/// <summary>
/// Unread mentions for the sidebar. The count is one small call (<c>taskfold_mentions_summary</c>), made after sign-in and after a sync at most
/// every few minutes, and only when some project is shared (mentions cannot exist otherwise).
/// </summary>
public static class MentionState
{
    static DateTimeOffset _checked = DateTimeOffset.MinValue;
    static readonly TimeSpan Every = TimeSpan.FromMinutes(3);
    static int _busy;

    /// <summary>Unread mentions; 0 while unknown.</summary>
    public static int Unread { get; private set; }
    /// <summary>Raised on any thread when <see cref="Unread"/> changed.</summary>
    public static event Action? Changed;

    public static void Reset() { _checked = DateTimeOffset.MinValue; Set(0); }

    /// <summary>Sets the count directly (previews, tests, and after marking one read).</summary>
    public static void Set(int unread)
    {
        if (unread == Unread) return;
        Unread = unread; Changed?.Invoke();
    }

    /// <summary>Refreshes the count when it is due. Quiet on failure.</summary>
    public static async Task RefreshAsync(AppHost host, bool force = false)
    {
        if (!CloudServices.Available) return;
        if (!force && DateTimeOffset.UtcNow - _checked < Every) return;
        if (!host.Rows("projects").Any(p => MemberDirectory.IsShared(p, host.Snapshot, host.UserId))) { Set(0); return; }
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            _checked = DateTimeOffset.UtcNow;
            var summary = await CloudServices.Conversation.MentionsSummaryAsync();
            Set(summary.Unread);
        }
        catch { /* keep the last count */ }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }
}
