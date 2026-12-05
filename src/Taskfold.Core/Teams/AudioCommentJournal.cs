using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// The durable record of one audio publication (the Mac's <c>AudioCommentPublicationJournal</c>): the frozen intent and the exact audio bytes,
/// written before any send, then a receipt (published) or a closed proof. Immutable; every transition returns a new journal. Windows keeps one
/// JSON format (<c>taskfold-audio-publication-win1</c>) where the Mac has four binary-plist generations; a Mac journal is never read here.
/// </summary>
public sealed class AudioCommentJournal
{
    public const string Format = "taskfold-audio-publication-win1";
    public const int MaximumStoredBytes = 11_000_000;
    public string Origin { get; }
    /// <summary>The saved recording this was prepared from, and its revision (a never-saved recording uses its asset and operation ids).</summary>
    public string Source { get; }
    public string Revision { get; }
    public AudioCommentPublication Publication { get; }
    public AudioCommentClip? Clip { get; }
    public AudioCommentPublishedReceipt? Receipt { get; }
    public AudioCommentPublicationClosed? ClosedProof { get; }
    public AudioCommentPublicationApproval? Approval { get; }
    public bool IsPending => Receipt is null && ClosedProof is null;
    public bool IsResolved => !IsPending;

    AudioCommentJournal(string origin, string source, string revision, AudioCommentPublication publication, AudioCommentClip? clip, AudioCommentPublishedReceipt? receipt,
        AudioCommentPublicationClosed? closed, AudioCommentPublicationApproval? approval)
    {
        Origin = origin; Source = source; Revision = revision; Publication = publication; Clip = clip; Receipt = receipt; ClosedProof = closed; Approval = approval;
    }

    /// <summary>A new pending journal for <paramref name="clip"/>.</summary>
    public static AudioCommentJournal Create(string origin, AudioCommentPublication publication, AudioCommentClip clip, string? source = null, string? revision = null)
    {
        if (!clip.Verifies(publication.Descriptor)) throw AudioCommentException.Changed;
        return new(TeamOrigin.Canonical(origin), source ?? publication.AssetId, revision ?? publication.OperationId, publication, clip, null, null, null);
    }

    public AudioCommentJournal Approving(AudioCommentPublicationApproval proof)
        => IsPending && proof.Permits(Publication) ? new(Origin, Source, Revision, Publication, Clip, null, null, proof) : throw AudioCommentException.Changed;

    public AudioCommentJournal Confirmed(AudioCommentPublishedReceipt receipt, bool retainingAudio = false)
        => ClosedProof is null && receipt.Publication.SameIntent(Publication) ? new(Origin, Source, Revision, Publication, retainingAudio ? Clip : null, receipt, null, Approval) : throw AudioCommentException.Changed;

    public AudioCommentJournal Closed(AudioCommentPublicationClosed proof)
        => Receipt is null && proof.Publication.SameIntent(Publication) ? new(Origin, Source, Revision, Publication, Clip, null, proof, Approval) : throw AudioCommentException.Changed;

    /// <summary>The same journal with its local audio released once its outcome is proven. The proof stays.</summary>
    public AudioCommentJournal ReleasingAudio()
        => IsPending ? throw AudioCommentException.Changed : new(Origin, Source, Revision, Publication, null, Receipt, ClosedProof, Approval);

    /// <summary>True when this journal is the one a saved recording was published as.</summary>
    public bool Represents(string source, string revision) => Source == source && Revision == revision || Publication.AssetId == source && Publication.OperationId == revision;

    public byte[] Serialize()
    {
        var o = new JsonObject
        {
            ["format"] = Format, ["origin"] = Origin, ["source"] = Source, ["revision"] = Revision, ["intent"] = Publication.ToJson(),
            ["audio"] = Clip is null ? "" : Convert.ToBase64String(Clip.Data), ["receipt"] = Receipt?.Record.DeepClone(), ["closed"] = ClosedProof?.Record.DeepClone(), ["approval"] = Approval?.Record.DeepClone(),
        };
        var bytes = Encoding.UTF8.GetBytes(Rec.Text(o));
        return bytes.Length <= MaximumStoredBytes ? bytes : throw AudioCommentException.Invalid;
    }

    public static AudioCommentJournal Deserialize(byte[] data, string account, string origin)
    {
        if (data.Length is 0 or > MaximumStoredBytes) throw AudioCommentException.Invalid;
        JsonObject o;
        try { o = Rec.ParseObject(Encoding.UTF8.GetString(data)); } catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { throw AudioCommentException.Invalid; }
        if (!AudioWire.Keys(o, "format", "origin", "source", "revision", "intent", "audio", "receipt", "closed", "approval") || AudioWire.Text(o, "format") != Format
            || AudioWire.Text(o, "origin") != TeamOrigin.Canonical(origin) || AudioWire.Id(AudioWire.Text(o, "source")) is not { } source || AudioWire.Id(AudioWire.Text(o, "revision")) is not { } revision
            || o["intent"] is not JsonObject intent || AudioWire.Text(o, "audio") is not { } audio) throw AudioCommentException.Invalid;
        var publication = AudioCommentPublication.Parse(intent);
        if (publication.Account != account) throw AudioCommentException.Changed;
        AudioCommentClip? clip = null;
        if (audio.Length > 0)
        {
            try { clip = AudioCommentClip.Restoring(Convert.FromBase64String(audio), publication.Descriptor); } catch (FormatException) { throw AudioCommentException.Invalid; }
        }
        var receipt = o["receipt"] is JsonObject r ? new AudioCommentPublishedReceipt(r, publication) : o["receipt"] is null ? null : throw AudioCommentException.Invalid;
        var closed = o["closed"] is JsonObject c ? new AudioCommentPublicationClosed(c, publication) : o["closed"] is null ? null : throw AudioCommentException.Invalid;
        var approval = o["approval"] is JsonObject a ? AudioCommentPublicationApproval.Restoring(a, publication) : o["approval"] is null ? null : throw AudioCommentException.Invalid;
        if (receipt is not null && closed is not null || receipt is null && closed is null && clip is null) throw AudioCommentException.Invalid;
        return new(TeamOrigin.Canonical(origin), source, revision, publication, clip, receipt, closed, approval);
    }
}

/// <summary>Where journals live: one value per operation.</summary>
public interface IAudioJournalStore
{
    /// <summary>Every stored value (an unreadable one throws).</summary>
    IReadOnlyList<(string Operation, byte[] Data)> All();
    void Write(string operation, byte[] data);
}

/// <summary>An in-memory store for tests and previews.</summary>
public sealed class MemoryAudioJournalStore : IAudioJournalStore
{
    readonly SortedDictionary<string, byte[]> _items = new(StringComparer.Ordinal);
    public IReadOnlyList<(string Operation, byte[] Data)> All() { lock (_items) return _items.Select(i => (i.Key, i.Value.ToArray())).ToList(); }
    public void Write(string operation, byte[] data) { lock (_items) _items[operation] = data.ToArray(); }
}

/// <summary>
/// One AES-256-GCM file per operation under <c>&lt;root&gt;/&lt;account&gt;/&lt;origin digest&gt;/&lt;operation&gt;.taskfoldaudio</c>, authenticated with the
/// operation id so a file cannot be moved to another name. The key lives in the secret vault (DPAPI on Windows), outside portable backups.
/// </summary>
public sealed class FileAudioJournalStore : IAudioJournalStore
{
    const string Context = "taskfold-audio-publication-win1";
    readonly string _directory, _account;
    readonly ISecretVault _keys;

    public FileAudioJournalStore(string root, ISecretVault keys, string account, string origin)
    {
        if (AudioWire.Id(account) != account) throw AudioCommentException.Changed;
        _account = account; _keys = keys;
        _directory = Path.Combine(root, account, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(TeamOrigin.Canonical(origin))))[..32].ToLowerInvariant());
    }

    string KeyName => "audio-publication.key." + _account;
    static byte[] Aad(string operation) => Encoding.UTF8.GetBytes(Context + "|" + operation);

    byte[] Key(bool create)
    {
        if (_keys.Get(KeyName) is { Length: > 0 } stored) { try { return Convert.FromBase64String(stored); } catch (FormatException) { } }
        if (!create) throw AudioCommentException.Invalid;
        var key = RecoveryCrypto.NewKey();
        _keys.Set(KeyName, Convert.ToBase64String(key));
        return key;
    }

    public IReadOnlyList<(string Operation, byte[] Data)> All()
    {
        if (!Directory.Exists(_directory)) return [];
        var result = new List<(string, byte[])>();
        foreach (var path in Directory.EnumerateFiles(_directory).OrderBy(p => p, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(path);
            if (name.Contains(".tmp")) { File.Delete(path); continue; }
            if (!name.EndsWith(".taskfoldaudio") || AudioWire.Id(name[..^".taskfoldaudio".Length]) != name[..^".taskfoldaudio".Length]) throw AudioCommentException.Invalid;
            var operation = name[..^".taskfoldaudio".Length];
            var info = new FileInfo(path);
            if (info.LinkTarget is not null || info.Length < 28 || info.Length > AudioCommentJournal.MaximumStoredBytes + 64) throw AudioCommentException.Invalid;
            var combined = File.ReadAllBytes(path);
            try
            {
                var plain = new byte[combined.Length - 28];
                using var aes = new AesGcm(Key(create: false), 16);
                aes.Decrypt(combined.AsSpan(0, 12), combined.AsSpan(12, plain.Length), combined.AsSpan(combined.Length - 16), plain, Aad(operation));
                result.Add((operation, plain));
            }
            catch (CryptographicException) { throw AudioCommentException.Invalid; }
        }
        return result;
    }

    public void Write(string operation, byte[] data)
    {
        if (AudioWire.Id(operation) != operation || data.Length > AudioCommentJournal.MaximumStoredBytes) throw AudioCommentException.Invalid;
        Directory.CreateDirectory(_directory);
        var nonce = RandomNumberGenerator.GetBytes(12); var cipher = new byte[data.Length]; var tag = new byte[16];
        using (var aes = new AesGcm(Key(create: true), 16)) aes.Encrypt(nonce, data, cipher, tag, Aad(operation));
        var path = Path.Combine(_directory, operation + ".taskfoldaudio");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(temp, options)) { stream.Write(nonce); stream.Write(cipher); stream.Write(tag); }
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>The network side of publishing, so the state machine can be driven without a server.</summary>
public interface IAudioPublishingTransport
{
    Task<AudioCommentPublicationApproval> ReviewAsync(AudioCommentPublication publication, CancellationToken ct);
    Task<AudioCommentPublishedReceipt> PublishAsync(AudioCommentPublication publication, byte[] audio, AudioCommentPublicationApproval? approval, CancellationToken ct);
    Task<AudioCommentPublicationStatus> ResolveAsync(AudioCommentPublication publication, bool close, CancellationToken ct);
}

/// <summary><see cref="IAudioPublishingTransport"/> over the real client.</summary>
public sealed class AudioCommentClientTransport(AudioCommentClient client) : IAudioPublishingTransport
{
    public Task<AudioCommentPublicationApproval> ReviewAsync(AudioCommentPublication p, CancellationToken ct) => client.ReviewAsync(p, ct);
    public Task<AudioCommentPublishedReceipt> PublishAsync(AudioCommentPublication p, byte[] audio, AudioCommentPublicationApproval? a, CancellationToken ct) => client.PublishAsync(p, audio, a, ct);
    public Task<AudioCommentPublicationStatus> ResolveAsync(AudioCommentPublication p, bool close, CancellationToken ct) => client.ResolveAsync(p, close, ct);
}

/// <summary>Where a publication stands for the UI (the Mac's <c>AudioCommentPublicationModel</c> states, minus the screen).</summary>
public enum AudioPublicationState { Ready, Saving, Sending, Unconfirmed, Published, Closed }

/// <summary>
/// The publishing flow: durable before send, the same operation on every retry, an explicit audience review before any send, and a server
/// receipt or closed proof as the only way out of an uncertain state (the Mac's <c>AudioCommentPublicationModel</c>). Never hits the network
/// while restoring. A journal is written and flushed before the first request.
/// </summary>
public sealed class AudioCommentPublisher(IAudioJournalStore store, IAudioPublishingTransport transport, string account, string origin, bool allowsPublishing = true, bool requiresAudienceReview = true)
{
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly string _origin = TeamOrigin.Canonical(origin);
    public AudioPublicationState State { get; private set; } = AudioPublicationState.Ready;
    public AudioCommentJournal? Journal { get; private set; }
    public AudioCommentPublicationApproval? ReviewedApproval { get; private set; }
    public event Action? Changed;

    void Set(AudioPublicationState state) { State = state; Changed?.Invoke(); }

    /// <summary>Every journal of this account and origin; an unreadable one throws rather than being hidden.</summary>
    public IReadOnlyList<AudioCommentJournal> Journals()
    {
        var rows = store.All().Select(i =>
        {
            var j = AudioCommentJournal.Deserialize(i.Data, account, _origin);
            return j.Publication.OperationId == i.Operation ? j : throw AudioCommentException.Invalid;
        }).ToList();
        return rows.Select(r => r.Source + ":" + r.Revision).Distinct().Count() == rows.Count ? rows : throw AudioCommentException.Invalid;
    }

    /// <summary>Freezes a recording as a pending journal (idempotent for the same source and revision); refuses while another version is unconfirmed.</summary>
    public AudioCommentJournal Prepare(AudioCommentTarget target, string caption, AudioCommentClip clip, string source, string revision)
    {
        var existing = Journals().Where(j => j.Source == source || j.Publication.AssetId == source).ToList();
        if (existing.FirstOrDefault(j => j.Represents(source, revision)) is { } same)
        {
            if (same.Publication.Target != target || !string.Equals(same.Publication.Caption, caption, StringComparison.Ordinal) || same.Publication.Descriptor != clip.Descriptor) throw AudioCommentException.Changed;
            return same;
        }
        if (existing.Any(j => j.IsPending)) throw new AudioCommentException("An earlier version is still awaiting confirmation. Check it before publishing another version.");
        var journal = AudioCommentJournal.Create(_origin, new AudioCommentPublication(account, target, caption, clip.Descriptor), clip, source, revision);
        store.Write(journal.Publication.OperationId, journal.Serialize());
        return journal;
    }

    void Save(AudioCommentJournal journal) => store.Write(journal.Publication.OperationId, journal.Serialize());

    /// <summary>The explicit "Who can listen" review. Nothing is sent but the metadata.</summary>
    public async Task ReviewAudienceAsync(AudioCommentJournal prepared, CancellationToken ct = default)
    {
        if (!allowsPublishing || State is AudioPublicationState.Saving or AudioPublicationState.Sending) throw new OperationCanceledException();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Journal = prepared; ReviewedApproval = null; Set(AudioPublicationState.Saving);
            if (prepared.IsResolved) { Set(prepared.Receipt is not null ? AudioPublicationState.Published : AudioPublicationState.Closed); return; }
            try
            {
                var proof = await transport.ReviewAsync(prepared.Publication, ct).ConfigureAwait(false);
                if (!proof.Permits(prepared.Publication)) throw AudioCommentException.Changed;
                ReviewedApproval = proof; Set(AudioPublicationState.Unconfirmed);
            }
            catch { Set(AudioPublicationState.Unconfirmed); throw; }
        }
        finally { _gate.Release(); }
    }

    /// <summary>Publishes after the audience was reviewed (when review is required); persists the approval before the first byte is sent.</summary>
    public async Task PublishAsync(AudioCommentJournal prepared, CancellationToken ct = default)
    {
        if (!allowsPublishing || State is AudioPublicationState.Saving or AudioPublicationState.Sending) throw new OperationCanceledException();
        var proof = ReviewedApproval;
        if (requiresAudienceReview && !(proof is not null && proof.Permits(prepared.Publication)))
            throw new AudioCommentException("Review who can listen before publishing. Your private recording is preserved.");
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var live = Journals().FirstOrDefault(j => j.Publication.SameIntent(prepared.Publication) && j.Source == prepared.Source && j.Revision == prepared.Revision) ?? throw AudioCommentException.Changed;
            if (requiresAudienceReview && !live.IsResolved && !(live.Approval?.Record is { } r && proof is not null && Rec.Same(r, proof.Record)))
            {
                live = live.Approving(proof!); Save(live);
            }
            Journal = live; ReviewedApproval = null;
            await SendAsync(live, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Sends a saved journal again, unchanged (the same operation, comment and asset).</summary>
    public async Task RetryAsync(AudioCommentJournal prepared, CancellationToken ct = default)
    {
        if (!allowsPublishing || State is AudioPublicationState.Saving or AudioPublicationState.Sending || prepared.Origin != _origin || prepared.Publication.Account != account) throw new OperationCanceledException();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var live = Journals().FirstOrDefault(j => j.Publication.SameIntent(prepared.Publication) && j.Source == prepared.Source && j.Revision == prepared.Revision) ?? throw AudioCommentException.Changed;
            if (requiresAudienceReview && !(live.Approval is null && prepared.Approval is null || live.Approval is not null && prepared.Approval is not null && Rec.Same(live.Approval.Record, prepared.Approval.Record))) throw AudioCommentException.Changed;
            Journal = live; ReviewedApproval = null;
            await SendAsync(live, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Explicit metadata check, or with <paramref name="closing"/> a fence that closes the original operation. No audio is sent and an
    /// unconfirmed answer leaves the journal intact.
    /// </summary>
    public async Task CheckAsync(AudioCommentJournal expected, bool closing = false, CancellationToken ct = default)
    {
        if (State is AudioPublicationState.Saving or AudioPublicationState.Sending) throw new OperationCanceledException();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var live = Journals().FirstOrDefault(j => j.Source == expected.Source && j.Revision == expected.Revision && j.Publication.SameIntent(expected.Publication)) ?? throw AudioCommentException.Changed;
            Journal = live; ReviewedApproval = null;
            if (live.ClosedProof is not null) { Set(AudioPublicationState.Closed); return; }
            if (live.Receipt is not null) { Set(AudioPublicationState.Published); return; }
            Set(AudioPublicationState.Sending);
            try
            {
                switch (await transport.ResolveAsync(live.Publication, closing, ct).ConfigureAwait(false))
                {
                    case AudioCommentPublicationStatus.Unconfirmed: Set(AudioPublicationState.Unconfirmed); break;
                    case AudioCommentPublicationStatus.Published p:
                        Journal = live.Confirmed(p.Receipt, retainingAudio: true); Save(Journal); Set(AudioPublicationState.Published); break;
                    case AudioCommentPublicationStatus.Closed c:
                        Journal = live.Closed(c.Proof); Save(Journal); Set(AudioPublicationState.Closed); break;
                }
            }
            catch { if (State == AudioPublicationState.Sending) Set(AudioPublicationState.Unconfirmed); throw; }
        }
        finally { _gate.Release(); }
    }

    async Task SendAsync(AudioCommentJournal prepared, CancellationToken ct)
    {
        if (!allowsPublishing) throw AudioCommentException.Changed;
        if (prepared.Receipt is not null) { Set(AudioPublicationState.Published); return; }
        if (prepared.ClosedProof is not null) { Set(AudioPublicationState.Closed); return; }
        var clip = prepared.Clip ?? throw new OperationCanceledException();
        Set(AudioPublicationState.Sending);
        try
        {
            AudioCommentPublicationApproval? proof = null;
            if (requiresAudienceReview)
                proof = prepared.Approval is { } a && a.Permits(prepared.Publication) ? a
                    : throw new AudioCommentException("The saved audience review expired or is missing. Check the original send, or explicitly review who can listen. Your private recording is preserved.");
            var receipt = await transport.PublishAsync(prepared.Publication, clip.Data, proof, ct).ConfigureAwait(false);
            var committed = prepared.Confirmed(receipt, retainingAudio: false);
            Save(committed); Journal = committed; Set(AudioPublicationState.Published);
        }
        catch (AudioCommentPublicationClosed closed)
        {
            var settled = prepared.Closed(closed); Save(settled); Journal = settled; Set(AudioPublicationState.Closed);
        }
        catch { Set(AudioPublicationState.Unconfirmed); throw; }
    }
}
