using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Reviewed audience authority, kept separate from the immutable publication (the Mac's <c>AudioCommentPublicationApproval</c>). Parsing proves
/// shape and exact local intent binding; only the server verifies the signature against current access just before it reserves and finalises.
/// </summary>
public sealed class AudioCommentPublicationApproval
{
    public const int FreshnessMinutes = 11;
    public AudioCommentPublication Publication { get; }
    /// <summary>"personal", or "team" with <see cref="TeamId"/>.</summary>
    public string Kind { get; }
    public string? TeamId { get; }
    public bool IsPrivate { get; }
    public DateTimeOffset Expires { get; }
    public JsonObject Record { get; }

    AudioCommentPublicationApproval(JsonObject record, AudioCommentPublication publication, DateTimeOffset now, bool requireFreshness)
    {
        if (!AudioWire.Keys(record, "protocol", "account", "target", "audience", "expires_at", "token") || !AudioWire.IsOne(record["protocol"])
            || AudioWire.Text(record, "account") != publication.Account || !Rec.Same(record["target"], publication.Target.ToJson()) || record["audience"] is not JsonObject scope
            || !AudioWire.Keys(scope, "kind", "team_id", "visibility") || !AudioWire.IsHex64(AudioWire.Text(record, "token")) || AudioWire.Text(record, "expires_at") is not { Length: <= 40 } stamp)
            throw AudioCommentException.Changed;
        switch (AudioWire.Text(scope, "kind"))
        {
            case "personal":
                if (scope["team_id"] is not null || AudioWire.Text(scope, "visibility") != "personal") throw AudioCommentException.Changed;
                Kind = "personal";
                break;
            case "team":
                if (AudioWire.Text(scope, "team_id") is not { } team || AudioWire.Id(team) != team || AudioWire.Text(scope, "visibility") is not ("team" or "private")) throw AudioCommentException.Changed;
                Kind = "team"; TeamId = team; IsPrivate = AudioWire.Text(scope, "visibility") == "private";
                break;
            default: throw AudioCommentException.Changed;
        }
        if (AudioWire.Instant(stamp) is not { } expires || requireFreshness && !(expires > now && expires <= now.AddMinutes(FreshnessMinutes))) throw AudioCommentException.Changed;
        Publication = publication; Expires = expires; Record = (JsonObject)record.DeepClone();
    }

    /// <summary>Parses a proof that must still be fresh.</summary>
    public static AudioCommentPublicationApproval Parse(JsonObject record, AudioCommentPublication publication, DateTimeOffset? now = null) => new(record, publication, now ?? DateTimeOffset.UtcNow, true);

    /// <summary>Historical proof stays readable after it expires; it never authorises a send.</summary>
    public static AudioCommentPublicationApproval Restoring(JsonObject record, AudioCommentPublication publication) => new(record, publication, DateTimeOffset.UtcNow, false);

    public bool Permits(AudioCommentPublication value, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        return Expires > at && Expires <= at.AddMinutes(FreshnessMinutes) && Publication.SameIntent(value);
    }

    /// <summary>Who may listen, in the Mac's words.</summary>
    public string AudienceDescription => Kind == "personal"
        ? Publication.Target.Project is null ? "Only you can access this task." : "People with access to this personal project can listen."
        : IsPrivate ? "People with access to this private team project, including team administrators, can listen." : "Team members with access to this project can listen.";
}

/// <summary>The server's exact publication receipt (the Mac's <c>AudioCommentPublishedReceipt</c>).</summary>
public sealed class AudioCommentPublishedReceipt
{
    internal static readonly string[] Keys = ["protocol", "account", "operation_id", "comment_id", "asset_id", "author_id", "target", "caption", "audio", "state", "reserved_at", "expires_at", "published_at"];
    static readonly string[] NotIntent = ["protocol", "author_id", "state", "reserved_at", "expires_at", "published_at"];
    public AudioCommentPublication Publication { get; }
    public JsonObject Record { get; }

    public AudioCommentPublishedReceipt(JsonObject record, AudioCommentPublication publication)
    {
        if (!AudioWire.Keys(record, Keys) || !AudioWire.IsOne(record["protocol"]) || AudioWire.Text(record, "state") != "published" || AudioWire.Text(record, "author_id") != publication.Account)
            throw AudioCommentException.Invalid;
        if (!IntentOf(record).SameIntent(publication)) throw AudioCommentException.Changed;
        CheckDates(record);
        Publication = publication; Record = (JsonObject)record.DeepClone();
    }

    internal static AudioCommentPublication IntentOf(JsonObject record)
    {
        var intent = (JsonObject)record.DeepClone();
        foreach (var field in NotIntent) intent.Remove(field);
        intent["version"] = 1;
        return AudioCommentPublication.Parse(intent);
    }

    internal static void CheckDates(JsonObject record)
    {
        var dates = new[] { "reserved_at", "expires_at", "published_at" }.Select(n => AudioWire.Instant(AudioWire.Text(record, n)) ?? throw AudioCommentException.Invalid).ToArray();
        if (dates[1] < dates[0] || dates[2] < dates[0] || dates[2] > dates[1]) throw AudioCommentException.Invalid;
    }
}

/// <summary>
/// An exact authenticated terminal result: the original operation cannot resume. It does not claim the comment was never visible or that storage
/// cleanup has finished. Timeouts, absence and permission failures are not this proof.
/// </summary>
public sealed class AudioCommentPublicationClosed : Exception
{
    public AudioCommentPublication Publication { get; }
    public JsonObject Record { get; }
    public override string Message => "The original publication is closed. Your private recording is preserved.";

    public AudioCommentPublicationClosed(JsonObject record, AudioCommentPublication publication)
    {
        if (!AudioWire.Keys(record, "protocol", "intent", "state") || !AudioWire.IsOne(record["protocol"]) || AudioWire.Text(record, "state") != "closed" || record["intent"] is not JsonObject intent
            || !AudioCommentPublication.Parse(intent).SameIntent(publication)) throw AudioCommentException.Changed;
        Publication = publication; Record = (JsonObject)record.DeepClone();
    }
}

/// <summary>The answer to publish or resolve: published, closed, or (resolve only) still unconfirmed.</summary>
public abstract record AudioCommentPublicationStatus
{
    public sealed record Unconfirmed : AudioCommentPublicationStatus;
    public sealed record Published(AudioCommentPublishedReceipt Receipt) : AudioCommentPublicationStatus;
    public sealed record Closed(AudioCommentPublicationClosed Proof) : AudioCommentPublicationStatus;

    public static AudioCommentPublicationStatus Parse(byte[] data, AudioCommentPublication publication, bool allowPending)
    {
        if (data.Length is 0 or > 64000) throw AudioCommentException.Invalid;
        JsonObject envelope;
        try { envelope = Rec.ParseObject(Encoding.UTF8.GetString(data)); } catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { throw AudioCommentException.Invalid; }
        if (AudioWire.Keys(envelope, "receipt") && envelope["receipt"] is JsonObject r) return new Published(new AudioCommentPublishedReceipt(r, publication));
        if (AudioWire.Keys(envelope, "closed") && envelope["closed"] is JsonObject c) return new Closed(new AudioCommentPublicationClosed(c, publication));
        if (!allowPending || !AudioWire.Keys(envelope, "pending") || envelope["pending"] is not JsonObject p) throw AudioCommentException.Invalid;
        if (!AudioWire.Keys(p, "protocol", "intent", "state") || !AudioWire.IsOne(p["protocol"]) || AudioWire.Text(p, "state") != "unconfirmed" || p["intent"] is not JsonObject i
            || !AudioCommentPublication.Parse(i).SameIntent(publication)) throw AudioCommentException.Changed;
        return new Unconfirmed();
    }
}

/// <summary>One published comment as a reader sees it (the Mac's <c>AudioCommentRemote</c>); the author may be a removed account (null).</summary>
public sealed class AudioCommentRemote
{
    public JsonObject Record { get; }
    public AudioCommentPublication Publication { get; }
    public string? Author { get; }
    public string Id => Publication.CommentId;
    public string PublishedAt => AudioWire.Text(Record, "published_at") ?? "";

    public AudioCommentRemote(JsonObject record, string account, AudioCommentTarget target)
    {
        if (!AudioWire.Keys(record, AudioCommentPublishedReceipt.Keys) || !AudioWire.IsOne(record["protocol"]) || AudioWire.Text(record, "state") != "published" || AudioWire.Text(record, "account") != account)
            throw AudioCommentException.Invalid;
        var author = record["author_id"];
        if (author is null) Author = null;
        else if (author is JsonValue v && v.TryGetValue<string>(out var s) && AudioWire.Id(s) == s) Author = s;
        else throw AudioCommentException.Invalid;
        var publication = AudioCommentPublishedReceipt.IntentOf(record);
        if (publication.Target != target) throw AudioCommentException.Changed;
        // Reuse the strict receipt checks without treating the reader as the author. This normalised copy is never stored.
        var validation = (JsonObject)record.DeepClone(); validation["author_id"] = account;
        _ = new AudioCommentPublishedReceipt(validation, publication);
        Record = (JsonObject)record.DeepClone(); Publication = publication;
    }

    /// <summary>A list envelope <c>{protocol, account, items[≤20]}</c> of unique comments.</summary>
    public static List<AudioCommentRemote> List(byte[] data, string account, AudioCommentTarget target)
    {
        if (data.Length is 0 or > 640_000) throw AudioCommentException.Invalid;
        var envelope = Parse(data);
        if (!AudioWire.Keys(envelope, "protocol", "account", "items") || !AudioWire.IsOne(envelope["protocol"]) || AudioWire.Text(envelope, "account") != account
            || envelope["items"] is not JsonArray items || items.Count > 20) throw AudioCommentException.Invalid;
        return Items(items, account, target);
    }

    internal static List<AudioCommentRemote> Items(JsonArray items, string account, AudioCommentTarget target)
    {
        var rows = items.Select(i => i is JsonObject o ? new AudioCommentRemote(o, account, target) : throw AudioCommentException.Invalid).ToList();
        if (rows.Select(r => r.Id).Distinct().Count() != rows.Count || rows.Select(r => r.Publication.OperationId).Distinct().Count() != rows.Count
            || rows.Select(r => r.Publication.AssetId).Distinct().Count() != rows.Count) throw AudioCommentException.Invalid;
        return rows;
    }

    internal static JsonObject Parse(byte[] data)
    {
        try { return Rec.ParseObject(Encoding.UTF8.GetString(data)); } catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { throw AudioCommentException.Invalid; }
    }
}

/// <summary>The server's confirmation that a comment was removed: <c>retired</c> or <c>purged</c>.</summary>
public sealed class AudioCommentRemoteRemoval
{
    public string CommentId { get; }
    public string OperationId { get; }

    public AudioCommentRemoteRemoval(byte[] data, AudioCommentRemote expected)
    {
        if (data.Length is 0 or > 64_000) throw AudioCommentException.Invalid;
        var row = AudioCommentRemote.Parse(data);
        if (!AudioWire.Keys(row, "protocol", "account", "operation_id", "comment_id", "state") || !AudioWire.IsOne(row["protocol"]) || AudioWire.Text(row, "account") != expected.Publication.Account
            || AudioWire.Text(row, "operation_id") != expected.Publication.OperationId || AudioWire.Text(row, "comment_id") != expected.Id || AudioWire.Text(row, "state") is not ("retired" or "purged"))
            throw AudioCommentException.Invalid;
        CommentId = expected.Id; OperationId = expected.Publication.OperationId;
    }
}

/// <summary>A keyset position of a comment page. The original timestamp string is kept: a date type would drop PostgreSQL microseconds.</summary>
public sealed record AudioCommentPageCursor
{
    public string Account { get; }
    public AudioCommentTarget Target { get; }
    public string PublishedAt { get; }
    public string CommentId { get; }

    public AudioCommentPageCursor(JsonObject position, string account, AudioCommentTarget target)
    {
        if (!AudioWire.Keys(position, "published_at", "comment_id") || AudioWire.Text(position, "published_at") is not { } stamp
            || !System.Text.RegularExpressions.Regex.IsMatch(stamp, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,6})?(Z|\+00:00)$") || AudioWire.Instant(stamp) is null
            || AudioWire.Text(position, "comment_id") is not { } id || AudioWire.Id(id) != id) throw AudioCommentException.Invalid;
        Account = account; Target = target; PublishedAt = stamp; CommentId = id;
    }

    public JsonObject ToJson() => new() { ["published_at"] = PublishedAt, ["comment_id"] = CommentId };
}

/// <summary>One page of comments and the cursor of the next (null on the last page).</summary>
public sealed class AudioCommentPage
{
    public List<AudioCommentRemote> Items { get; }
    public AudioCommentPageCursor? Next { get; }

    public AudioCommentPage(byte[] data, string account, AudioCommentTarget target, AudioCommentPageCursor? after)
    {
        if (data.Length > 640_000 || after is not null && !(after.Account == account && after.Target == target)) throw AudioCommentException.Changed;
        var row = AudioCommentRemote.Parse(data);
        if (!AudioWire.Keys(row, "protocol", "account", "items", "next") || !AudioWire.IsOne(row["protocol"]) || AudioWire.Text(row, "account") != account
            || row["items"] is not JsonArray items || items.Count > 20) throw AudioCommentException.Invalid;
        Items = AudioCommentRemote.Items(items, account, target);
        switch (row["next"])
        {
            case null: Next = null; break;
            case JsonObject next:
                var cursor = new AudioCommentPageCursor(next, account, target);
                if (Items.Count != 20 || Items[^1].PublishedAt != cursor.PublishedAt || Items[^1].Id != cursor.CommentId || cursor == after) throw AudioCommentException.Invalid;
                Next = cursor; break;
            default: throw AudioCommentException.Invalid;
        }
    }
}

/// <summary>
/// Presentation admission for reading published audio from the current verified workspace only (the Mac's <c>AudioCommentReadAdmission</c>).
/// The gateway and SQL still reauthorise every request. A personal task needs the signed-in account to own it; a team project needs a manager,
/// editor or viewer grant on a boundary for this account and origin with native team reads on, and a task the boundary has delivered.
/// </summary>
public static class AudioCommentReadAdmission
{
    /// <param name="grants">The live boundary's projects (project id → team and role); <paramref name="knownTaskTeams"/> the project of every delivered team task.</param>
    public static AudioCommentTarget Target(string account, string origin, JsonObject task, IReadOnlyList<JsonObject> projects, bool boundaryBelongs, IReadOnlyDictionary<string, TaskFileGrant> grants,
        ISet<string> knownTasks, bool teamsEnabled)
    {
        string canonical;
        try { canonical = TeamOrigin.Canonical(origin); } catch (BackendException) { throw AudioCommentException.Changed; }
        if (AudioWire.Id(account) != account || Row.Kind(task) != TaskKind.Task || AudioWire.Id(task.Str("id")) is not { } id || AudioWire.Id(task.Str("task_generation")) is not { } generation || canonical != origin)
            throw AudioCommentException.Changed;
        var project = task.StrOr("project_id");
        if (project.Length == 0)
        {
            if (!(task.IsNull("project_id") || task.Str("project_id") == "") || task.StrOr("user_id") != account || knownTasks.Contains(task.Id())) throw AudioCommentException.Changed;
            return new AudioCommentTarget(id, generation, null);
        }
        if (AudioWire.Id(project) != project || projects.Count(p => p.Id() == project) != 1 || !boundaryBelongs || !grants.TryGetValue(project, out var grant)) throw AudioCommentException.Changed;
        var row = projects.First(p => p.Id() == project);
        if (grant.TeamId.Length > 0)
        {
            // A team project: the flag, a delivered task and a reading role (a creator id or an upload receipt never counts).
            if (!teamsEnabled || !knownTasks.Contains(task.Id()) || grant.Role is not ("manager" or "editor" or "viewer")) throw AudioCommentException.Changed;
        }
        else if (knownTasks.Contains(task.Id()) || !(row.IsNull("team_id") || row.Str("team_id") == "")
                 || !(grant.Role == "collaborator" || grant.Role == "owner" && row.StrOr("user_id") == account)) throw AudioCommentException.Changed;
        return new AudioCommentTarget(id, generation, project);
    }

    /// <summary>Whether the removal control is offered: the author, or the owner of a personal project; a team comment also needs team writing.</summary>
    public static bool MayRemove(string? author, string account, AudioCommentTarget target, IReadOnlyList<JsonObject> projects, string? role = null, bool teamWritable = false)
    {
        if (target.Project is { } project && projects.FirstOrDefault(p => p.Id() == project) is { } row && !row.IsNull("team_id") && row.StrOr("team_id").Length > 0)
            return teamWritable && !ProjectOrganization.ArchivedIds(projects).Contains(project) && (author == account || role == "manager");
        return author == account || target.Project is { } id && projects.Count(p => p.Id() == id && p.StrOr("user_id") == account) == 1;
    }

    public const string Unavailable = "This audio conversation is no longer available. Refresh access before reopening it.";
}

/// <summary>
/// Presentation permission to record or remove in a team project; every gateway operation rechecks live authority. Team authorship never grants
/// access or changes the private recording's owner (the Mac's <c>AudioCommentWriteAdmission</c>). Off while <c>TeamAudioPublishingEnabled</c> is off.
/// </summary>
public static class AudioCommentWriteAdmission
{
    /// <param name="grant">The boundary project; <paramref name="canSend"/> and <paramref name="archived"/> come from it, <paramref name="teamActive"/> from the boundary's team state.</param>
    public static bool TeamWritable(bool enabled, bool boundaryBelongs, bool setupPaused, TaskFileGrant? grant, bool canSend, bool archived, bool teamActive)
        => enabled && boundaryBelongs && !setupPaused && grant is { TeamId.Length: > 0 } && canSend && !archived && teamActive && grant.Role is "editor" or "manager";

    /// <summary>The target for recording into a team task: read admission plus current write authority and an unarchived project.</summary>
    public static AudioCommentTarget Target(string account, string origin, JsonObject task, IReadOnlyList<JsonObject> projects, bool boundaryBelongs, IReadOnlyDictionary<string, TaskFileGrant> grants,
        ISet<string> knownTasks, bool teamsEnabled, bool enabled, bool setupPaused, bool canSend, bool archived, bool teamActive)
    {
        var target = AudioCommentReadAdmission.Target(account, origin, task, projects, boundaryBelongs, grants, knownTasks, teamsEnabled);
        if (target.Project is not { } project || !grants.TryGetValue(project, out var grant) || !TeamWritable(enabled, boundaryBelongs, setupPaused, grant, canSend, archived, teamActive)
            || !(projects.First(p => p.Id() == project) is var row && (row.IsNull("is_archived") || !row.Bool("is_archived"))) || ProjectOrganization.ArchivedIds(projects).Contains(project))
            throw AudioCommentException.Changed;
        return target;
    }
}

/// <summary>The reading half of the audio service, so screens can be driven without a server.</summary>
public interface IAudioCommentReader
{
    Task<AudioCommentPage> PageAsync(AudioCommentTarget target, AudioCommentPageCursor? after, CancellationToken ct = default);
    Task<AudioCommentClip> DownloadAsync(AudioCommentRemote comment, CancellationToken ct = default);
    Task<AudioCommentRemoteRemoval> RemoveAsync(AudioCommentRemote comment, CancellationToken ct = default);
}

/// <summary>
/// The <c>audio-comments</c> edge function (<c>/functions/v1/audio-comments?action=…</c>). The request bodies follow the Mac client byte for byte
/// where the Mac source shows them; the action query shape is inferred from the sibling <c>task-files</c> function (see the final report).
/// </summary>
public sealed class AudioCommentClient(Backend backend, CloudTransport transport, IAudioDecoder? decoder = null) : IAudioCommentReader
{
    public const string ReadFailed = "Recordings couldn’t be loaded. Refresh to try again.";
    public const string RemoveFailed = "Removal couldn’t be confirmed. Refresh the conversation before trying again.";
    public const string PublishBusy = "Wait briefly, then check this recording again. Your local copy is safe.";
    public const string PublishUnconfirmed = "Publication couldn’t be confirmed. Your private recording is preserved.";
    readonly IAudioDecoder _decoder = decoder ?? IAudioDecoder.ContainerOnly;

    string Account => (backend.Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.")).User.Id;

    static readonly IReadOnlyDictionary<string, string> ReadHeaders = new Dictionary<string, string> { ["Cache-Control"] = "no-store", ["Accept-Encoding"] = "identity" };

    static byte[] Bytes(JsonNode node) => Encoding.UTF8.GetBytes(Rec.Text(node));

    public static byte[] ListBody(AudioCommentTarget target) => Bytes(target.ToJson());
    public static byte[] PageBody(AudioCommentTarget target, AudioCommentPageCursor? after) => Bytes(new JsonObject { ["target"] = target.ToJson(), ["after"] = after?.ToJson() });
    public static byte[] CommentBody(string commentId) => Bytes(new JsonObject { ["comment_id"] = commentId });
    public static byte[] ReviewBody(AudioCommentPublication publication) => Bytes(new JsonObject { ["intent"] = publication.ToJson() });
    public static byte[] ResolveBody(AudioCommentPublication publication, bool close) => Bytes(new JsonObject { ["intent"] = publication.ToJson(), ["close"] = close });

    public static byte[] PublishBody(AudioCommentPublication publication, byte[] audio, AudioCommentPublicationApproval? approval)
    {
        if (audio.Length != publication.Descriptor.ByteCount || AudioWire.Hex(audio) != publication.Descriptor.Sha256) throw AudioCommentException.Invalid;
        var body = new JsonObject { ["intent"] = publication.ToJson(), ["audio_base64"] = Convert.ToBase64String(audio) };
        if (approval is not null) body["approval"] = approval.Record.DeepClone();
        return Bytes(body);
    }

    async Task<CloudResponse> Send(string action, byte[] body, int maximum, bool read, CancellationToken ct)
        => await transport.SendAsync(HttpMethod.Post, "/functions/v1/audio-comments?action=" + action, body, read ? ReadHeaders : CloudWire.NoStore, maximum, null, ct).ConfigureAwait(false);

    static BackendException ReadError(CloudResponse r, string fallback) => r.Status switch
    {
        401 => new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.", 401),
        403 or 404 => new BackendException(BackendErrorKind.Rejected, AudioCommentReadAdmission.Unavailable, r.Status),
        _ => new BackendException(BackendErrorKind.Transient, fallback, r.Status),
    };

    static BackendException PublishError(CloudResponse r) => r.Status switch
    {
        401 => new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.", 401),
        429 => new BackendException(BackendErrorKind.RateLimited, PublishBusy, 429),
        _ => new BackendException(BackendErrorKind.Unconfirmed, PublishUnconfirmed, r.Status),
    };

    /// <summary>The newest comments of a task (at most 20).</summary>
    public async Task<List<AudioCommentRemote>> ListAsync(AudioCommentTarget target, CancellationToken ct = default)
    {
        var account = Account;
        var r = await Send("list", ListBody(target), 640_000, true, ct).ConfigureAwait(false);
        if (r.Status != 200) throw ReadError(r, ReadFailed);
        return AudioCommentRemote.List(r.Body, account, target);
    }

    /// <summary>One keyset page of comments.</summary>
    public async Task<AudioCommentPage> PageAsync(AudioCommentTarget target, AudioCommentPageCursor? after, CancellationToken ct = default)
    {
        var account = Account;
        var r = await Send("page", PageBody(target, after), 640_000, true, ct).ConfigureAwait(false);
        if (r.Status != 200) throw ReadError(r, ReadFailed);
        return new AudioCommentPage(r.Body, account, target, after);
    }

    /// <summary>
    /// Downloads one clip. The answer must be <c>audio/mp4</c> with an <c>X-Audio-SHA256</c> header equal to the descriptor's digest and bytes of the
    /// descriptor's size and digest, and must pass decoding with a duration within a second of the descriptor's.
    /// </summary>
    public async Task<AudioCommentClip> DownloadAsync(AudioCommentRemote comment, CancellationToken ct = default)
    {
        var d = comment.Publication.Descriptor;
        var r = await Send("download", CommentBody(comment.Id), AudioCommentDescriptor.MaximumBytes, true, ct).ConfigureAwait(false);
        if (r.Status != 200) throw ReadError(r, ReadFailed);
        var type = (r.Header("Content-Type") ?? "").Split(';')[0].Trim();
        if (!string.Equals(type, "audio/mp4", StringComparison.OrdinalIgnoreCase) || r.Header("X-Audio-SHA256") != d.Sha256 || r.Body.Length != d.ByteCount || AudioWire.Hex(r.Body) != d.Sha256)
            throw AudioCommentException.Invalid;
        var clip = await _decoder.ValidateAsync(r.Body, ct).ConfigureAwait(false);
        if (clip.Descriptor.ByteCount != d.ByteCount || clip.Descriptor.Sha256 != d.Sha256 || Math.Abs(clip.Descriptor.Milliseconds - d.Milliseconds) > 1000) throw AudioCommentException.Invalid;
        return AudioCommentClip.Restoring(r.Body, d);
    }

    /// <summary>Removes one comment; the answer must name this comment and operation.</summary>
    public async Task<AudioCommentRemoteRemoval> RemoveAsync(AudioCommentRemote comment, CancellationToken ct = default)
    {
        var r = await Send("remove", CommentBody(comment.Id), 64_000, false, ct).ConfigureAwait(false);
        if (r.Status == 401) throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.", 401);
        if (r.Status != 200) throw new BackendException(r.Status is 403 or 404 ? BackendErrorKind.Rejected : BackendErrorKind.Transient, r.Status is 403 or 404 ? AudioCommentReadAdmission.Unavailable : RemoveFailed, r.Status);
        return new AudioCommentRemoteRemoval(r.Body, comment);
    }

    /// <summary>Asks the server who may listen to this publication (the audience review).</summary>
    public async Task<AudioCommentPublicationApproval> ReviewAsync(AudioCommentPublication publication, CancellationToken ct = default)
    {
        var r = await Send("review", ReviewBody(publication), 32_000, false, ct).ConfigureAwait(false);
        if (r.Status != 200) throw PublishError(r);
        var envelope = AudioCommentRemote.Parse(r.Body);
        if (!AudioWire.Keys(envelope, "approval") || envelope["approval"] is not JsonObject approval) throw AudioCommentException.Invalid;
        var proof = AudioCommentPublicationApproval.Parse(approval, publication);
        return proof.Permits(publication) ? proof : throw AudioCommentException.Changed;
    }

    /// <summary>Uploads the recording. A closed answer throws <see cref="AudioCommentPublicationClosed"/>; anything unconfirmed throws an Unconfirmed <see cref="BackendException"/>.</summary>
    public async Task<AudioCommentPublishedReceipt> PublishAsync(AudioCommentPublication publication, byte[] audio, AudioCommentPublicationApproval? approval, CancellationToken ct = default)
    {
        var r = await Send("publish", PublishBody(publication, audio, approval), 64_000, false, ct).ConfigureAwait(false);
        if (r.Status != 200) throw PublishError(r);
        return AudioCommentPublicationStatus.Parse(r.Body, publication, allowPending: false) switch
        {
            AudioCommentPublicationStatus.Published p => p.Receipt,
            AudioCommentPublicationStatus.Closed c => throw c.Proof,
            _ => throw new BackendException(BackendErrorKind.Unconfirmed, PublishUnconfirmed),
        };
    }

    /// <summary>Asks (or, with <paramref name="close"/>, fences) what became of an attempted publication. No audio is sent.</summary>
    public async Task<AudioCommentPublicationStatus> ResolveAsync(AudioCommentPublication publication, bool close, CancellationToken ct = default)
    {
        var r = await Send("resolve", ResolveBody(publication, close), 64_000, false, ct).ConfigureAwait(false);
        if (r.Status != 200) throw PublishError(r);
        return AudioCommentPublicationStatus.Parse(r.Body, publication, allowPending: true);
    }
}
