using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Limits and identity rules of the <c>task-files</c> gateway (TaskFileUploadJournal, handler.ts).</summary>
public static class TaskFileRules
{
    /// <summary>Largest file: 5 MiB.</summary>
    public const int MaximumBytes = 5 * 1024 * 1024;
    /// <summary>Largest request body the Mac will build (the base64 payload plus the intent).</summary>
    public const int MaximumStoredBytes = 7_100_000;
    /// <summary>Longest file name, in UTF-16 units.</summary>
    public const int MaximumNameLength = 240;
    /// <summary>Accepted media types.</summary>
    public static readonly IReadOnlyList<string> Types = ["application/pdf", "application/octet-stream", "application/zip", "image/png", "image/jpeg", "image/webp", "text/plain"];
    const string Zero = "00000000-0000-0000-0000-000000000000";

    /// <summary>A lower-case hyphenated UUID other than the all-zero one.</summary>
    public static bool ValidId(string? value)
        => value is { Length: 36 } && Guid.TryParseExact(value, "D", out var g) && g.ToString("D") == value && value != Zero;

    /// <summary>Lower-case hex SHA-256 of the bytes.</summary>
    public static string Digest(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>Whether a name is acceptable: 1..240 units, not "." or "..", no control characters, no slash or backslash.</summary>
    public static bool ValidName(string? name)
        => name is { Length: >= 1 and <= MaximumNameLength } && name is not ("." or "..") && !name.Any(c => char.IsControl(c) || c is '/' or '\\');

    /// <summary>Whether a media type is accepted.</summary>
    public static bool ValidType(string? type) => type is not null && Types.Contains(type);

    /// <summary>Whether a size is a positive integer within the limit.</summary>
    public static bool ValidSize(long size) => size > 0 && size <= MaximumBytes;

    static readonly Dictionary<string, string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = "application/pdf", [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".jpe"] = "image/jpeg", [".webp"] = "image/webp",
        [".txt"] = "text/plain", [".text"] = "text/plain", [".zip"] = "application/zip",
    };

    /// <summary>
    /// The media type to upload a file under. The Mac asks the system for the file's preferred type and keeps it only when the gateway
    /// accepts it; every other file is stored under the opaque binary type (it is never refused for its extension).
    /// </summary>
    public static string TypeFor(string fileName) => Extensions.TryGetValue(Path.GetExtension(fileName), out var t) && Types.Contains(t) ? t : "application/octet-stream";
}

/// <summary>The task a file is attached to (team project tasks only: the gateway needs the team and project).</summary>
public sealed record TaskFileTarget(string TeamId, string ProjectId, string TaskId, string TaskGeneration)
{
    /// <summary>The four-key object the gateway expects.</summary>
    public JsonObject ToJson() => new() { ["team_id"] = TeamId, ["project_id"] = ProjectId, ["task_id"] = TaskId, ["task_generation"] = TaskGeneration };

    /// <summary>Parses the exact four-key object; null otherwise.</summary>
    public static TaskFileTarget? TryParse(JsonNode? node)
    {
        if (node is not JsonObject o || !o.Select(k => k.Key).ToHashSet().SetEquals(["team_id", "project_id", "task_id", "task_generation"])) return null;
        var t = new TaskFileTarget(o.StrOr("team_id"), o.StrOr("project_id"), o.StrOr("task_id"), o.StrOr("task_generation"));
        return t.All(TaskFileRules.ValidId) ? t : null;
    }

    bool All(Func<string, bool> test) => test(TeamId) && test(ProjectId) && test(TaskId) && test(TaskGeneration);
}

/// <summary>What the user wants uploaded: frozen server intent (the bytes travel separately).</summary>
public sealed record TaskFileIntent(string OperationId, TaskFileTarget Target, string Name, string Type, int ByteCount, string Sha256)
{
    /// <summary>Builds an intent for these bytes; throws <see cref="BackendException"/> (InvalidRequest) when the file is not allowed.</summary>
    public static TaskFileIntent Create(TaskFileTarget target, ReadOnlySpan<byte> bytes, string name, string type, string? operationId = null)
    {
        var intent = new TaskFileIntent(operationId ?? Rec.NewId(), target, name, type, bytes.Length, TaskFileRules.Digest(bytes));
        return intent.Validate();
    }

    /// <summary>Checks every rule the gateway checks; returns this intent or throws.</summary>
    public TaskFileIntent Validate()
    {
        if (!TaskFileRules.ValidId(OperationId) || !TaskFileRules.ValidId(Target.TeamId) || !TaskFileRules.ValidId(Target.ProjectId) || !TaskFileRules.ValidId(Target.TaskId)
            || !TaskFileRules.ValidId(Target.TaskGeneration) || !TaskFileRules.ValidSize(ByteCount) || !TaskFileRules.ValidName(Name) || !TaskFileRules.ValidType(Type)
            || Sha256.Length != 64 || !Sha256.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')))
            throw BackendException.Invalid("This saved file needs review. Your original copy is kept.");
        return this;
    }

    /// <summary>The six-key wire object.</summary>
    public JsonObject ToJson() => new() { ["operation_id"] = OperationId, ["target"] = Target.ToJson(), ["name"] = Name, ["type"] = Type, ["byte_count"] = ByteCount, ["sha256"] = Sha256 };
}

/// <summary>Where an upload stands according to the server.</summary>
public enum TaskFilePhase { Queued, Attempted, Published, Cancelled, Expired }

/// <summary>A validated receipt from the gateway: <c>reserved</c> (still pending), <c>published</c> (with the attachment), <c>cancelled</c> or <c>expired</c>.</summary>
public sealed record TaskFileReceipt(TaskFilePhase Phase, JsonObject Raw, JsonObject? Attachment)
{
    /// <summary>Whether this is a final answer.</summary>
    public bool Resolved => Phase is TaskFilePhase.Published or TaskFilePhase.Cancelled or TaskFilePhase.Expired;

    /// <summary>
    /// Parses and verifies <c>{"receipt":{...}}</c> against the account and intent: exact key sets, protocol 1, same account, operation,
    /// target, and for a published file the attachment fields equal the intent's. Throws on any mismatch.
    /// </summary>
    public static TaskFileReceipt Parse(string responseText, string account, TaskFileIntent intent)
    {
        JsonObject envelope;
        try { envelope = Rec.Parse(responseText) as JsonObject ?? throw new FormatException(); }
        catch (Exception e) when (e is FormatException or JsonException) { throw Invalid(); }
        if (envelope.Count != 1 || envelope.Obj("receipt") is not { } r) throw Invalid();
        return Verify(r, account, intent);
    }

    /// <summary>Verifies an already parsed receipt object.</summary>
    public static TaskFileReceipt Verify(JsonObject r, string account, TaskFileIntent intent)
    {
        if (r.ContainsKey("sender_stop_protocol"))
        {
            if (!r.Select(k => k.Key).ToHashSet().SetEquals(["protocol", "sender_stop_protocol", "account", "operation_id", "state"])
                || r.Long("protocol") != 1 || r.Long("sender_stop_protocol") != 1 || r.Str("account") != account
                || r.Str("operation_id") != intent.OperationId || r.Str("state") != "cancelled") throw Invalid();
            return new TaskFileReceipt(TaskFilePhase.Cancelled, r, null);
        }
        if (!r.Select(k => k.Key).ToHashSet().SetEquals(["protocol", "account", "operation_id", "target", "state", "attachment"])
            || r.Long("protocol") != 1 || r.Str("account") != account || r.Str("operation_id") != intent.OperationId || !Rec.Same(r["target"], intent.Target.ToJson())) throw Invalid();
        var phase = r.Str("state") switch
        {
            "reserved" => TaskFilePhase.Attempted, "published" => TaskFilePhase.Published, "cancelled" => TaskFilePhase.Cancelled, "expired" => TaskFilePhase.Expired,
            _ => throw Invalid(),
        };
        if (phase != TaskFilePhase.Published)
        {
            if (!r.IsNull("attachment")) throw Invalid();
            return new TaskFileReceipt(phase, r, null);
        }
        if (r.Obj("attachment") is not { } a || !a.Select(k => k.Key).ToHashSet().SetEquals(["id", "storage_object_id", "name", "size", "type", "sha256", "uploadedAt"])
            || a.Str("id") != intent.OperationId || a.Str("name") != intent.Name || a.Long("size") != intent.ByteCount || a.Str("type") != intent.Type || a.Str("sha256") != intent.Sha256
            || !TaskFileRules.ValidId(a.Str("storage_object_id")) || a.Str("uploadedAt") is not { } time || time.Length > 40 || SharedWire.Instant(time) is null) throw Invalid();
        return new TaskFileReceipt(phase, r, a);
    }

    static BackendException Invalid() => BackendException.Invalid("This saved file needs review. Your original copy is kept.");
}

/// <summary>A wait the file gateway asked for: 1..60 whole seconds, only from a well-formed <c>rate_limited</c> notice.</summary>
public sealed record FileServiceRetryDelay(int Seconds)
{
    /// <summary>Waits the asked time in tenth-of-a-second steps, calling <paramref name="check"/> before every step (the Mac's <c>wait(check:)</c>).</summary>
    public async Task WaitAsync(Func<Task> check, Func<TimeSpan, CancellationToken, Task>? sleep = null, CancellationToken ct = default)
    {
        sleep ??= (t, c) => Task.Delay(t, c);
        for (var i = 0; i < Seconds * 10; i++) { ct.ThrowIfCancellationRequested(); await check().ConfigureAwait(false); await sleep(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false); }
        ct.ThrowIfCancellationRequested(); await check().ConfigureAwait(false);
    }

    /// <summary>
    /// Accepts a <c>Retry-After</c> header that is an exact integer 1..60 together with a body of at most 1024 bytes that is exactly
    /// <c>{"code":"rate_limited"}</c> or <c>{"error":"rate_limited"}</c>; otherwise null.
    /// </summary>
    public static FileServiceRetryDelay? TryParse(string? header, byte[] body)
    {
        if (header is null || !int.TryParse(header, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds.ToString(CultureInfo.InvariantCulture) != header
            || seconds is < 1 or > 60 || body.Length > 1024) return null;
        try
        {
            if (Rec.Parse(Encoding.UTF8.GetString(body)) is not JsonObject o || o.Count != 1) return null;
            var key = o.First().Key;
            return key is "code" or "error" && o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s == "rate_limited" ? new FileServiceRetryDelay(seconds) : null;
        }
        catch (Exception e) when (e is FormatException or JsonException) { return null; }
    }
}

/// <summary>
/// The <c>task-files</c> edge function client (team project tasks): publish a file, resolve or cancel an upload, download an
/// attachment. Every call is a JSON <c>POST /functions/v1/task-files?action=…</c> with <c>apikey</c>, bearer, and <c>Cache-Control: no-store</c>.
/// The personal workspace has no upload path on the Mac, so there is none here either.
/// </summary>
public sealed class TaskFileClient(Backend backend, CloudTransport transport, Func<TimeSpan, CancellationToken, Task>? sleep = null)
{
    string Account => (backend.Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.")).User.Id;

    /// <summary>The request body of <c>publish</c>: <c>{"intent":{…},"bytes_base64":"…"}</c> (standard base64 with padding).</summary>
    public static byte[] PublishBody(TaskFileIntent intent, byte[] bytes)
    {
        if (bytes.Length != intent.ByteCount || TaskFileRules.Digest(bytes) != intent.Sha256) throw BackendException.Invalid("This saved file needs review. Your original copy is kept.");
        var body = new JsonObject { ["intent"] = intent.Validate().ToJson(), ["bytes_base64"] = Convert.ToBase64String(bytes) };
        var encoded = Encoding.UTF8.GetBytes(Rec.Text(body));
        if (encoded.Length > TaskFileRules.MaximumStoredBytes) throw BackendException.Invalid("This saved file needs review. Your original copy is kept.");
        return encoded;
    }

    /// <summary>The request body of <c>resolve</c> and <c>cancel</c>: <c>{"operation_id":"…"}</c>.</summary>
    public static byte[] OperationBody(string operationId) => Encoding.UTF8.GetBytes(Rec.Text(new JsonObject { ["operation_id"] = operationId }));

    /// <summary>The request body of <c>download</c>: <c>{"object_id","task_id","task_generation"}</c>.</summary>
    public static byte[] DownloadBody(JsonObject attachment, TaskFileTarget target)
        => Encoding.UTF8.GetBytes(Rec.Text(new JsonObject { ["object_id"] = attachment["storage_object_id"]?.DeepClone(), ["task_id"] = target.TaskId, ["task_generation"] = target.TaskGeneration }));

    static readonly IReadOnlyDictionary<string, string> Headers = CloudWire.NoStore;

    async Task<CloudResponse> Call(string action, byte[] body, int maximum, CancellationToken ct)
    {
        var r = await transport.SendAsync(HttpMethod.Post, "/functions/v1/task-files?action=" + action, body, Headers, maximum, null, ct).ConfigureAwait(false);
        if (r.Status == 429 && FileServiceRetryDelay.TryParse(r.Header("Retry-After"), r.Body) is { } delay)
            throw new BackendException(BackendErrorKind.RateLimited, "The file service is busy. Try again shortly.", 429, "rate_limited", delay.Seconds.ToString(CultureInfo.InvariantCulture));
        return CloudTransport.Require(r);
    }

    /// <summary>Uploads the file and returns the verified receipt (published, or still pending).</summary>
    public async Task<TaskFileReceipt> PublishAsync(TaskFileIntent intent, byte[] bytes, CancellationToken ct = default)
        => TaskFileReceipt.Parse((await Call("publish", PublishBody(intent, bytes), 64000, ct).ConfigureAwait(false)).Text, Account, intent);

    /// <summary>Asks what became of an attempted upload.</summary>
    public async Task<TaskFileReceipt> ResolveAsync(TaskFileIntent intent, CancellationToken ct = default)
        => TaskFileReceipt.Parse((await Call("resolve", OperationBody(intent.OperationId), 64000, ct).ConfigureAwait(false)).Text, Account, intent);

    /// <summary>Stops an attempted upload.</summary>
    public async Task<TaskFileReceipt> CancelAsync(TaskFileIntent intent, CancellationToken ct = default)
        => TaskFileReceipt.Parse((await Call("cancel", OperationBody(intent.OperationId), 64000, ct).ConfigureAwait(false)).Text, Account, intent);

    /// <summary>
    /// The upload journal's send: <c>publish</c> posts the frozen intent and bytes, <c>resolve</c> and <c>cancel</c> only the operation id.
    /// Only an attempted journal of the signed-in account may be sent (the Mac refuses a changed session before any request).
    /// Returns the raw answer for <see cref="TaskFileUploadJournal.Receiving"/>.
    /// </summary>
    public async Task<byte[]> ReplyAsync(TaskFileUploadJournal journal, string action, CancellationToken ct = default)
    {
        if (action is not ("publish" or "resolve" or "cancel") || journal.Phase != TaskFilePhase.Attempted) throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage);
        if (backend.Session is not { } session || session.User.Id != journal.Account) throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.");
        var body = action == "publish" ? PublishBody(journal.Intent, journal.Bytes) : OperationBody(journal.Intent.OperationId);
        return (await Call(action, body, 64000, ct).ConfigureAwait(false)).Body;
    }

    /// <summary>
    /// Downloads an attachment's bytes and checks size and SHA-256 against the attachment record. A well-formed rate-limit notice is waited
    /// out (at most two waits, three attempts), as on the Mac.
    /// </summary>
    public async Task<byte[]> DownloadAsync(JsonObject attachment, TaskFileTarget target, CancellationToken ct = default)
    {
        if (!TaskFileRules.ValidId(attachment.Str("storage_object_id")) || !TaskFileRules.ValidType(attachment.Str("type")) || attachment.Long("size") is not { } size
            || !TaskFileRules.ValidSize(size) || attachment.StrOr("sha256").Length != 64 || !TaskFileRules.ValidId(target.TaskId) || !TaskFileRules.ValidId(target.TaskGeneration))
            throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                var bytes = (await Call("download", DownloadBody(attachment, target), TaskFileRules.MaximumBytes, ct).ConfigureAwait(false)).Body;
                if (bytes.Length != size || TaskFileRules.Digest(bytes) != attachment.Str("sha256")) throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage);
                return bytes;
            }
            catch (BackendException e) when (e.Kind == BackendErrorKind.RateLimited && e.ServerMessage is { } wait && int.TryParse(wait, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var seconds) && attempt < 2)
            {
                await new FileServiceRetryDelay(seconds).WaitAsync(() => Task.CompletedTask, sleep, ct).ConfigureAwait(false);
            }
        }
        throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage);
    }
}
