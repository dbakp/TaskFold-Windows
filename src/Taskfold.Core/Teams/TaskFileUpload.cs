using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>The one origin spelling every encrypted journal is bound to (the Mac's <c>AudioCommentPublicationJournal.canonicalOrigin</c>).</summary>
public static class TeamOrigin
{
    /// <summary>An https origin with a lower-case host, no userinfo, path, query or fragment, and no default port. Throws when it is not one.</summary>
    public static string Canonical(string input)
    {
        if (Encoding.UTF8.GetByteCount(input) > 2048 || !Uri.TryCreate(input, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host.Length == 0
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.AbsolutePath is not ("" or "/"))
            throw BackendException.Invalid("Audio comments changed. Reopen the conversation.");
        return uri.IsDefaultPort ? "https://" + uri.Host.ToLowerInvariant() : "https://" + uri.Host.ToLowerInvariant() + ":" + uri.Port;
    }
}

/// <summary>
/// Frozen local bytes and server intent of one shared-file upload (the Mac's <c>TaskFileUploadJournal</c>): queued on this device, attempted
/// (a send may have happened), then a resolved state carried by a verified receipt. Immutable; every transition returns a new journal.
/// Never placed in the optimistic task queue. <see cref="ToString"/> reveals neither the file name nor the account.
/// </summary>
public sealed class TaskFileUploadJournal : IEquatable<TaskFileUploadJournal>
{
    /// <summary>The wording of every refusal about a saved upload.</summary>
    public const string InvalidMessage = "This saved file needs review. Your original copy is kept.";
    /// <summary>Largest encrypted journal body (7,100,000 bytes).</summary>
    public const int MaximumStoredBytes = TaskFileRules.MaximumStoredBytes;
    /// <summary>Prefix of the storage key.</summary>
    public const string StoragePrefix = "task-file-upload-v1.";
    /// <summary>The journal's file name inside its folder.</summary>
    public const string FileName = "upload.taskfoldfile";
    /// <summary>Authenticated-encryption context.</summary>
    public const string EncryptionContext = "com.taskfold.task-file-upload.v1";

    public string Account { get; }
    public string Origin { get; }
    public TaskFileIntent Intent { get; }
    public byte[] Bytes { get; }
    public TaskFilePhase Phase { get; }
    /// <summary>The verified receipt of a resolved journal; null while queued or attempted.</summary>
    public JsonObject? Receipt { get; }

    public string Id => Intent.OperationId;
    public TaskFileTarget Target => Intent.Target;
    public string Name => Intent.Name;
    public bool Resolved => Phase is TaskFilePhase.Published or TaskFilePhase.Cancelled or TaskFilePhase.Expired;
    /// <summary>The storage key: prefix, account, and a digest of the origin.</summary>
    public string StorageKey => StorageKeyFor(Account, Origin);

    public static string StorageKeyFor(string account, string origin) => StoragePrefix + account + "." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(origin))).ToLowerInvariant();
    static BackendException Invalid => BackendException.Invalid(InvalidMessage);

    /// <summary>A new queued journal for these bytes. Throws <see cref="BackendException"/> when the file, name or type is not allowed.</summary>
    public static TaskFileUploadJournal Create(string account, string origin, TaskFileTarget target, byte[] bytes, string name, string type, string? operation = null)
        => new(account, origin, TaskFileIntent.Create(target, bytes, name, type, operation), bytes, TaskFilePhase.Queued, null);

    TaskFileUploadJournal(string account, string origin, TaskFileIntent intent, byte[] bytes, TaskFilePhase phase, JsonObject? receipt)
    {
        if (!TaskFileRules.ValidId(account) || TeamOrigin.Canonical(origin) != origin) throw Invalid;
        intent.Validate();
        if (bytes.Length == 0 || bytes.Length > TaskFileRules.MaximumBytes || intent.ByteCount != bytes.Length || intent.Sha256 != TaskFileRules.Digest(bytes)) throw Invalid;
        if (phase is not (TaskFilePhase.Queued or TaskFilePhase.Attempted) && receipt is null) throw Invalid;
        Account = account; Origin = origin; Intent = intent; Bytes = bytes; Phase = phase; Receipt = receipt;
        if (receipt is not null)
        {
            if (Validated(receipt) != phase || !Resolved) throw Invalid;
        }
        else if (Resolved) throw Invalid;
    }

    TaskFilePhase Validated(JsonObject receipt)
    {
        try { return TaskFileReceipt.Verify(receipt, Account, Intent).Phase; }
        catch (BackendException) { throw Invalid; }
    }

    /// <summary>Queued to attempted (the durable record that must precede any send).</summary>
    public TaskFileUploadJournal MarkingAttempted()
    {
        if (Resolved) throw Invalid;
        return new(Account, Origin, Intent, Bytes, TaskFilePhase.Attempted, null);
    }

    /// <summary>Applies the gateway's answer. Throws unless it is a well-formed receipt for exactly this operation, account and target.</summary>
    public TaskFileUploadJournal Receiving(byte[] data)
    {
        if (data.Length == 0 || data.Length > 64000 || Phase == TaskFilePhase.Queued) throw Invalid;
        JsonObject envelope;
        try { envelope = Rec.Parse(Encoding.UTF8.GetString(data)) as JsonObject ?? throw Invalid; }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException) { throw Invalid; }
        if (envelope.Count != 1 || envelope.Obj("receipt") is not { } receipt) throw Invalid;
        var state = Validated(receipt);
        if (Resolved)
        {
            if (!Rec.Same(Receipt, receipt)) throw Invalid;
            return this;
        }
        return new(Account, Origin, Intent, Bytes, state, state == TaskFilePhase.Attempted ? null : receipt);
    }

    /// <summary>Whether this upload belongs to the task (all four ids equal).</summary>
    public bool MatchesTarget(TaskFileTarget target) => Target == target;

    /// <summary>The journal as the exact six-key JSON object stored (bytes in base64; the receipt key is present, null until resolved).</summary>
    public byte[] Serialize() => Encoding.UTF8.GetBytes(Rec.Text(new JsonObject
    {
        ["account"] = Account, ["origin"] = Origin, ["intent"] = Intent.ToJson(), ["bytes"] = Convert.ToBase64String(Bytes),
        ["phase"] = Phase.ToString().ToLowerInvariant(), ["receipt"] = Receipt?.DeepClone(),
    }));

    /// <summary>Reads a stored journal; every field is revalidated, so tampered bytes or unknown keys are refused.</summary>
    public static TaskFileUploadJournal Deserialize(byte[] data)
    {
        try
        {
            if (Rec.Parse(Encoding.UTF8.GetString(data)) is not JsonObject o || !o.Select(k => k.Key).ToHashSet().SetEquals(["account", "origin", "intent", "bytes", "phase", "receipt"])) throw Invalid;
            var intent = o.Obj("intent") ?? throw Invalid;
            if (!intent.Select(k => k.Key).ToHashSet().SetEquals(["operation_id", "target", "name", "type", "byte_count", "sha256"])) throw Invalid;
            var target = TaskFileTarget.TryParse(intent["target"]) ?? throw Invalid;
            var bytes = Convert.FromBase64String(o.Str("bytes") ?? throw Invalid);
            if (intent.Long("byte_count") is not { } count) throw Invalid;
            var restored = new TaskFileIntent(intent.Str("operation_id") ?? "", target, intent.Str("name") ?? "", intent.Str("type") ?? "", (int)Math.Min(count, int.MaxValue), intent.Str("sha256") ?? "");
            var phase = o.Str("phase") switch
            {
                "queued" => TaskFilePhase.Queued, "attempted" => TaskFilePhase.Attempted, "published" => TaskFilePhase.Published,
                "cancelled" => TaskFilePhase.Cancelled, "expired" => TaskFilePhase.Expired, _ => throw Invalid,
            };
            var receipt = o.IsNull("receipt") ? null : o.Obj("receipt") ?? throw Invalid;
            return new(o.Str("account") ?? "", o.Str("origin") ?? "", restored, bytes, phase, receipt);
        }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException or InvalidOperationException) { throw Invalid; }
    }

    public bool Equals(TaskFileUploadJournal? other)
        => other is not null && Account == other.Account && Origin == other.Origin && Phase == other.Phase && Rec.Same(Intent.ToJson(), other.Intent.ToJson())
           && Bytes.AsSpan().SequenceEqual(other.Bytes) && Rec.Same(Receipt, other.Receipt);
    public override bool Equals(object? obj) => Equals(obj as TaskFileUploadJournal);
    public override int GetHashCode() => HashCode.Combine(Account, Origin, Phase, Intent.OperationId);
    public override string ToString() => "Private saved file upload";
}

/// <summary>Where one encrypted journal lives. Reads and writes are whole-value and keyed; tests substitute a faulting copy.</summary>
public interface ITaskFileJournalIO
{
    /// <summary>The stored plaintext, or null when absent. Throws when unreadable.</summary>
    byte[]? Read(string key);
    /// <summary>Stores the plaintext atomically.</summary>
    void Write(byte[] data, string key);
    /// <summary>Removes the stored value (no key is needed, so cleanup can run after account removal).</summary>
    void Remove(string key);
}

/// <summary>
/// One AES-256-GCM ciphertext per account and origin, outside portable backups: <c>nonce || ciphertext || tag</c> in
/// <c>&lt;root&gt;/&lt;account&gt;/&lt;origin digest&gt;/upload.taskfoldfile</c>, authenticated with the context and key name so a file cannot be moved to
/// another origin. The device key comes from the secret vault seam (DPAPI on Windows). No plaintext touches the disk.
/// </summary>
public sealed class TaskFileJournalFileIO : ITaskFileJournalIO
{
    readonly string _directory, _expectedKey;
    readonly ISecretVault _keys;
    readonly string _account;

    public TaskFileJournalFileIO(string root, ISecretVault keys, string account, string origin)
    {
        if (!TaskFileRules.ValidId(account) || TeamOrigin.Canonical(origin) != origin) throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage);
        _account = account; _keys = keys; _expectedKey = TaskFileUploadJournal.StorageKeyFor(account, origin);
        _directory = Path.Combine(root, account, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(origin)))[..32].ToLowerInvariant());
    }

    /// <summary>The ciphertext file.</summary>
    public string FilePath => Path.Combine(_directory, TaskFileUploadJournal.FileName);
    string KeyName => "task-file-upload.key." + _account;
    static byte[] Context(string key) => Encoding.UTF8.GetBytes(TaskFileUploadJournal.EncryptionContext + "|" + key);
    void Validate(string key) { if (key != _expectedKey) throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage); }

    byte[] Key(bool create)
    {
        if (_keys.Get(KeyName) is { Length: > 0 } stored) { try { return Convert.FromBase64String(stored); } catch (FormatException) { } }
        if (!create) throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage);
        var key = RecoveryCrypto.NewKey();
        _keys.Set(KeyName, Convert.ToBase64String(key));
        return key;
    }

    /// <inheritdoc />
    public byte[]? Read(string key)
    {
        Validate(key);
        if (!File.Exists(FilePath)) return null;
        var info = new FileInfo(FilePath);
        if (info.LinkTarget is not null || info.Length == 0 || info.Length > TaskFileUploadJournal.MaximumStoredBytes + 1024) throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage);
        var combined = File.ReadAllBytes(FilePath);
        try
        {
            if (combined.Length < 28) throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage);
            var plain = new byte[combined.Length - 28];
            using var aes = new AesGcm(Key(create: false), 16);
            aes.Decrypt(combined.AsSpan(0, 12), combined.AsSpan(12, plain.Length), combined.AsSpan(combined.Length - 16), plain, Context(key));
            return plain.Length <= TaskFileUploadJournal.MaximumStoredBytes ? plain : throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage);
        }
        catch (CryptographicException) { throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage); }
    }

    /// <inheritdoc />
    public void Write(byte[] data, string key)
    {
        Validate(key);
        if (data.Length > TaskFileUploadJournal.MaximumStoredBytes) throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage);
        Directory.CreateDirectory(_directory);
        var nonce = RandomNumberGenerator.GetBytes(12); var cipher = new byte[data.Length]; var tag = new byte[16];
        using (var aes = new AesGcm(Key(create: true), 16)) aes.Encrypt(nonce, data, cipher, tag, Context(key));
        var temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(temp, options)) { stream.Write(nonce); stream.Write(cipher); stream.Write(tag); }
        File.Move(temp, FilePath, overwrite: true);
    }

    /// <inheritdoc />
    public void Remove(string key)
    {
        Validate(key);
        if (File.Exists(FilePath)) File.Delete(FilePath);
    }
}

/// <summary>An in-memory journal store for tests and previews.</summary>
public sealed class MemoryTaskFileJournalIO : ITaskFileJournalIO
{
    readonly Dictionary<string, byte[]> _items = [];
    /// <inheritdoc />
    public byte[]? Read(string key) { lock (_items) return _items.TryGetValue(key, out var v) ? v.ToArray() : null; }
    /// <inheritdoc />
    public void Write(byte[] data, string key) { lock (_items) _items[key] = data.ToArray(); }
    /// <inheritdoc />
    public void Remove(string key) { lock (_items) _items.Remove(key); }
}

/// <summary>
/// The conditional store of the single pending upload per account and origin (the Mac's <c>ReviewedTeamCommandVault</c>): begin refuses
/// when something is pending, replace and clear only act when the stored value still equals the one the caller saw, so a stale window can
/// neither overwrite nor resurrect newer recovery. One gate serialises every access.
/// </summary>
public sealed class TaskFileUploadVault(ITaskFileJournalIO io)
{
    readonly SemaphoreSlim _gate = new(1, 1);

    async Task<T> Locked<T>(Func<T> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { return work(); } finally { _gate.Release(); }
    }

    /// <summary>The pending journal, or null. Throws when the stored value is unreadable (never reported as absent).</summary>
    public Task<TaskFileUploadJournal?> PendingAsync(string account, string origin, CancellationToken ct = default)
        => Locked<TaskFileUploadJournal?>(() => Load(TaskFileUploadJournal.StorageKeyFor(account, origin), account, origin), ct);

    TaskFileUploadJournal? Load(string key, string account, string origin)
    {
        if (io.Read(key) is not { } data) return null;
        var value = TaskFileUploadJournal.Deserialize(data);
        return value.Account == account && value.Origin == origin ? value : throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage);
    }

    /// <summary>Stores a new journal; refuses when any journal is already pending.</summary>
    public Task BeginAsync(TaskFileUploadJournal value, CancellationToken ct = default)
        => Locked(() =>
        {
            if (value.Resolved || Load(value.StorageKey, value.Account, value.Origin) is not null) throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage);
            io.Write(value.Serialize(), value.StorageKey);
            return 0;
        }, ct);

    /// <summary>Replaces <paramref name="expected"/> with a later state of the same operation, only while the stored value still equals it.</summary>
    public Task ReplaceAsync(TaskFileUploadJournal expected, TaskFileUploadJournal replacement, CancellationToken ct = default)
        => Locked(() =>
        {
            if (expected.StorageKey != replacement.StorageKey || expected.Id != replacement.Id || expected.Resolved && !expected.Equals(replacement)
                || Load(expected.StorageKey, expected.Account, expected.Origin) is not { } stored || !stored.Equals(expected)) throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage);
            io.Write(replacement.Serialize(), replacement.StorageKey);
            return 0;
        }, ct);

    /// <summary>Removes <paramref name="expected"/>, only while the stored value still equals it.</summary>
    public Task ClearAsync(TaskFileUploadJournal expected, CancellationToken ct = default)
        => Locked(() =>
        {
            if (Load(expected.StorageKey, expected.Account, expected.Origin) is not { } stored || !stored.Equals(expected)) throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage);
            io.Remove(expected.StorageKey);
            return 0;
        }, ct);
}

/// <summary>The send of one frozen upload. The real one is <see cref="TaskFileClient.ReplyAsync"/>; tests script their own.</summary>
public interface ITaskFileUploadTransport
{
    /// <summary>Sends <c>publish</c>, <c>resolve</c> or <c>cancel</c> for an attempted journal and returns the raw answer.</summary>
    Task<byte[]> ReplyAsync(TaskFileUploadJournal journal, string action, CancellationToken ct);
}

/// <summary>Adapts <see cref="TaskFileClient"/> to the model's transport.</summary>
public sealed class TaskFileClientTransport(TaskFileClient client) : ITaskFileUploadTransport
{
    /// <inheritdoc />
    public Task<byte[]> ReplyAsync(TaskFileUploadJournal journal, string action, CancellationToken ct) => client.ReplyAsync(journal, action, ct);
}

/// <summary>
/// The upload state machine behind the shared-files panel (the Mac's <c>TaskFileUploadModel</c>). Every possible network send follows a durable
/// attempted-state write; a late reply after a scope change leaves that attempted original for later authenticated recovery and the next
/// workspace is never touched. Same wording as the Mac. Not thread-safe: drive it from one context (the UI thread).
/// </summary>
public sealed class TaskFileUploadModel
{
    readonly TaskFileUploadVault _vault;
    readonly ITaskFileUploadTransport _service;
    readonly Func<bool> _current, _publishAllowed;
    readonly Func<Task> _publicationConfirmed;
    readonly CancellationTokenSource _lease = new();
    bool _closed;

    public TaskFileUploadJournal? Pending { get; private set; }
    public bool Loaded { get; private set; }
    public bool Busy { get; private set; }
    public string? Message { get; private set; }
    public bool NeedsRefresh { get; private set; }
    public string Account { get; }
    public string Origin { get; }
    public TaskFileTarget Target { get; }
    /// <summary>Raised after every state change (the panel re-renders).</summary>
    public event Action? Changed;

    public TaskFileUploadModel(string account, string origin, TaskFileTarget target, TaskFileUploadVault vault, ITaskFileUploadTransport service, Func<bool> current,
        Func<bool>? publishAllowed = null, Func<Task>? publicationConfirmed = null)
    {
        Account = account; Origin = origin; Target = target; _vault = vault; _service = service; _current = current;
        _publishAllowed = publishAllowed ?? (() => true); _publicationConfirmed = publicationConfirmed ?? (() => Task.CompletedTask);
    }

    public bool Available => !_closed && _current();
    public bool SameTarget => Pending?.MatchesTarget(Target) == true;
    public bool CanPublish => Available && !NeedsRefresh && SameTarget && _publishAllowed();

    /// <summary>Stops using this model: forgets what it shows. An attempted original stays durable for recovery.</summary>
    public void Close() { _closed = true; _lease.Cancel(); Pending = null; Loaded = false; Message = null; NeedsRefresh = false; Changed?.Invoke(); }

    void Check()
    {
        if (_lease.IsCancellationRequested || !Available) throw new OperationCanceledException();
    }

    void Set(Action change) { change(); Changed?.Invoke(); }

    /// <summary>Reads recovery from the vault. Makes no network request.</summary>
    public async Task LoadAsync()
    {
        if (Busy) return;
        Set(() => Busy = true);
        try
        {
            Check(); var saved = await _vault.PendingAsync(Account, Origin).ConfigureAwait(false); Check();
            Set(() => { Pending = saved; Loaded = true; NeedsRefresh = false; Message = null; });
        }
        catch (Exception)
        {
            if (Available) Set(() => { NeedsRefresh = true; Message = Pending is null ? "Your saved upload couldn’t be opened. Nothing new was sent." : "Saved recovery couldn’t be refreshed. Your current local copy is kept."; });
        }
        finally { Set(() => Busy = false); }
    }

    /// <summary>Freezes a chosen file as the one pending upload. Nothing is sent.</summary>
    public async Task ChooseAsync(byte[] data, string name, string type)
    {
        if (Busy || !Loaded || NeedsRefresh || Pending is not null) return;
        Set(() => Busy = true);
        try
        {
            Check();
            var value = TaskFileUploadJournal.Create(Account, Origin, Target, data, name, type);
            await _vault.BeginAsync(value).ConfigureAwait(false); Check();
            Set(() => { Pending = value; Message = null; });
        }
        catch (Exception)
        {
            if (Available) Set(() => Message = "The file couldn’t be saved for upload. Choose a supported file up to 5 MB, or reopen saved recovery.");
        }
        finally { Set(() => Busy = false); }
    }

    /// <summary>Publishes, checks the status of, or stops the pending upload (<c>publish</c>, <c>resolve</c>, <c>cancel</c>).</summary>
    public async Task ActAsync(string action)
    {
        if (Busy || !Loaded || NeedsRefresh || Pending is not { } expected || expected.Resolved || action is not ("publish" or "resolve" or "cancel")
            || action == "publish" && !CanPublish || action == "resolve" && expected.Phase != TaskFilePhase.Attempted) return;
        Set(() => Busy = true);
        var updatingRecovery = true;
        try
        {
            Check();
            if (action == "cancel" && expected.Phase == TaskFilePhase.Queued)
            {
                await _vault.ClearAsync(expected).ConfigureAwait(false); Check();
                Set(() => { Pending = null; Message = "The local upload was removed before sending."; });
                return;
            }
            var attempted = expected.MarkingAttempted();
            await _vault.ReplaceAsync(expected, attempted).ConfigureAwait(false);
            Check(); Set(() => Pending = attempted);
            updatingRecovery = false;
            var data = await _service.ReplyAsync(attempted, action, _lease.Token).ConfigureAwait(false);
            var received = attempted.Receiving(data);
            // A scope or lease change keeps the attempted original for authenticated recovery instead of accepting a late reply.
            Check(); updatingRecovery = true;
            await _vault.ReplaceAsync(attempted, received).ConfigureAwait(false); Check();
            Set(() =>
            {
                Pending = received;
                Message = received.Phase == TaskFilePhase.Published ? "File shared" : received.Resolved ? "Upload stopped. Your local copy is kept." : "This upload is still pending. Its original file is saved.";
            });
            // Refresh the workspace only after the validated receipt is durable (also when Stop returns an already-published result).
            if (received.Phase == TaskFilePhase.Published) await _publicationConfirmed().ConfigureAwait(false);
        }
        catch (Exception)
        {
            if (Available)
                Set(() =>
                {
                    NeedsRefresh = updatingRecovery;
                    Message = updatingRecovery ? "Saved recovery changed or couldn’t be updated. Refresh saved upload before continuing. Your current local copy is kept."
                                               : "The result couldn’t be confirmed. Your file is saved. Check its status or retry the same upload.";
                });
        }
        finally { Set(() => Busy = false); }
    }

    /// <summary>Clears the recovery copy of a resolved upload (explicit; never automatic).</summary>
    public async Task FinishAsync()
    {
        if (Busy || NeedsRefresh || Pending is not { } expected || !expected.Resolved) return;
        Set(() => Busy = true);
        try
        {
            Check(); await _vault.ClearAsync(expected).ConfigureAwait(false); Check();
            Set(() => { Pending = null; Message = "Recovery copy cleared. Shared files are unchanged."; });
        }
        catch (Exception)
        {
            if (Available) Set(() => { NeedsRefresh = true; Message = "Recovery changed or couldn’t be cleared. Refresh saved upload before continuing."; });
        }
        finally { Set(() => Busy = false); }
    }

    /// <summary>The wording of a pending upload's state on the panel.</summary>
    public static string StatusOf(TaskFileUploadJournal value) => value.Phase switch
    {
        TaskFilePhase.Queued => "Saved on this device", TaskFilePhase.Attempted => "Result not yet confirmed", TaskFilePhase.Published => "Shared successfully",
        TaskFilePhase.Cancelled => "Upload stopped", _ => "Upload expired",
    };
}

/// <summary>What the team workspace boundary says about one project the signed-in account can reach (role: manager, editor or viewer).</summary>
public sealed record TaskFileGrant(string ProjectId, string TeamId, string Role);

/// <summary>
/// Read authority for existing shared files, from the current verified workspace only: never a creator id, historical custody, editor admission
/// or an upload receipt (the Mac's <c>TaskFileReadAdmission</c>). Paused or archived projects still permit reading.
/// </summary>
public static class TaskFileReadAdmission
{
    /// <summary>
    /// The four-key target of a task's files, or throws. <paramref name="grants"/> are the live boundary's projects, <paramref name="knownTasks"/> the task
    /// ids the boundary has delivered, <paramref name="boundaryBelongs"/> whether the boundary is for this account and origin with native reads on.
    /// </summary>
    public static TaskFileTarget Target(string account, JsonObject task, IReadOnlyList<JsonObject> projects, bool boundaryBelongs, IReadOnlyDictionary<string, TaskFileGrant> grants,
        ISet<string> knownTasks, bool teamsEnabled)
    {
        var project = task.StrOr("project_id");
        if (teamsEnabled && boundaryBelongs && TaskFileRules.ValidId(account) && TaskFileRules.ValidId(task.Id()) && TaskFileRules.ValidId(task.StrOr("task_generation"))
            && projects.Count(p => p.Id() == project) == 1 && grants.TryGetValue(project, out var grant) && grant.ProjectId == project && TaskFileRules.ValidId(grant.TeamId)
            && knownTasks.Contains(task.Id()) && grant.Role is "manager" or "editor" or "viewer")
            return new TaskFileTarget(grant.TeamId, grant.ProjectId, task.Id(), task.StrOr("task_generation"));
        throw BackendException.Invalid(TaskFileUploadJournal.InvalidMessage);
    }

    /// <summary>Whether a task row is still the one a target was admitted for (same id, generation and project).</summary>
    public static bool Matches(TaskFileTarget target, JsonObject source)
        => source.Id() == target.TaskId && source.StrOr("task_generation") == target.TaskGeneration && source.StrOr("project_id") == target.ProjectId;
}
