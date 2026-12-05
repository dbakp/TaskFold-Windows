using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>A refused audio value, with the Mac's wording (the Mac's <c>AudioCommentFailure</c>).</summary>
public sealed class AudioCommentException(string message) : Exception(message)
{
    public static AudioCommentException Invalid => new("This recording needs review. Use a complete AAC M4A file of up to two minutes and 8 MB.");
    public static AudioCommentException Changed => new("The workspace or task changed. Your recording has not been published.");
    public static AudioCommentException CaptionTooLong => new("Keep the caption below 4 KB. Your recording is still here.");
}

/// <summary>Strict JSON helpers shared by the audio wire types: exact key sets, canonical ids, integers only.</summary>
static class AudioWire
{
    public static readonly Regex Uuid = new("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", RegexOptions.Compiled);
    public const string Zero = "00000000-0000-0000-0000-000000000000";

    /// <summary>A UUID in any case that is not all zeros, as its lower-case spelling; null otherwise.</summary>
    public static string? Id(string? value) => value is not null && Uuid.IsMatch(value) && value != Zero ? value.ToLowerInvariant() : null;

    public static bool Keys(JsonObject o, params string[] keys) => o.Count == keys.Length && keys.All(o.ContainsKey);

    public static bool IsOne(JsonNode? n) => n is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number && v.ToJsonString() == "1";

    public static string? Text(JsonObject o, string key) => o.TryGetPropertyValue(key, out var n) && n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static bool IsHex64(string? s) => s is { Length: 64 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static JsonObject Object(JsonNode? n) => n is JsonObject o ? o : throw AudioCommentException.Changed;

    /// <summary>An RFC 3339 instant with a zone designator (fraction optional), or null.</summary>
    public static DateTimeOffset? Instant(string? s)
        => s is { Length: > 10 and <= 40 } && Regex.IsMatch(s, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,9})?(Z|[+-]\d{2}:\d{2})$")
            && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}

/// <summary>Which task incarnation a recording belongs to. No URL, filename or path is ever accepted (the Mac's <c>AudioCommentTarget</c>).</summary>
public sealed record AudioCommentTarget
{
    public string TaskId { get; }
    public string Generation { get; }
    public string? Project { get; }

    public AudioCommentTarget(string task, string generation, string? project)
    {
        TaskId = AudioWire.Id(task) ?? throw AudioCommentException.Changed;
        Generation = AudioWire.Id(generation) ?? throw AudioCommentException.Changed;
        Project = project is null ? null : AudioWire.Id(project) ?? throw AudioCommentException.Changed;
    }

    /// <summary>The wire record <c>{task_id, task_generation, project_id|null}</c>.</summary>
    public JsonObject ToJson() => new() { ["task_id"] = TaskId, ["task_generation"] = Generation, ["project_id"] = Project };

    public static AudioCommentTarget Parse(JsonObject o)
    {
        if (!AudioWire.Keys(o, "task_id", "task_generation", "project_id")) throw AudioCommentException.Changed;
        var project = o["project_id"];
        if (project is not null && !(project is JsonValue v && v.TryGetValue<string>(out var s) && AudioWire.Id(s) is not null)) throw AudioCommentException.Changed;
        return new AudioCommentTarget(AudioWire.Text(o, "task_id") ?? "", AudioWire.Text(o, "task_generation") ?? "", AudioWire.Text(o, "project_id"));
    }

    /// <summary>The storage object name of an asset of this target.</summary>
    public string ObjectName(string asset) => $"audio-comments/v1/{TaskId}/{Generation}/{AudioWire.Id(asset) ?? throw AudioCommentException.Invalid}.m4a";
}

/// <summary>The strict, versioned description of one clip (the Mac's <c>AudioCommentDescriptor</c>).</summary>
public sealed record AudioCommentDescriptor
{
    public const int MaximumBytes = 8_000_000;
    public const int MaximumMilliseconds = 120_000;
    public int ByteCount { get; }
    public int Milliseconds { get; }
    public string Sha256 { get; }

    public AudioCommentDescriptor(int byteCount, int milliseconds, string sha256)
    {
        if (byteCount is < 1 or > MaximumBytes || milliseconds is < 1 or > MaximumMilliseconds || !AudioWire.IsHex64(sha256)) throw AudioCommentException.Invalid;
        ByteCount = byteCount; Milliseconds = milliseconds; Sha256 = sha256;
    }

    public JsonObject ToJson() => new() { ["version"] = 1, ["mime_type"] = "audio/mp4", ["byte_count"] = ByteCount, ["duration_ms"] = Milliseconds, ["sha256"] = Sha256 };

    public static AudioCommentDescriptor Parse(JsonObject o)
    {
        if (!AudioWire.Keys(o, "version", "mime_type", "byte_count", "duration_ms", "sha256") || !AudioWire.IsOne(o["version"]) || AudioWire.Text(o, "mime_type") != "audio/mp4"
            || o.Long("byte_count") is not { } bytes || o.Long("duration_ms") is not { } ms || bytes > MaximumBytes || ms > MaximumMilliseconds)
            throw AudioCommentException.Invalid;
        return new AudioCommentDescriptor((int)bytes, (int)ms, AudioWire.Text(o, "sha256") ?? "");
    }
}

/// <summary>
/// Bounded M4A container validation: the Mac's <c>AudioM4A</c> reader. Atoms are walked with explicit bounds (32-bit, 64-bit extended and
/// to-the-end sizes), the file must be one AAC track (<c>mp4a</c>) with a non-empty <c>mdat</c> and no fragments, and the movie and track
/// durations must agree. It does not decode AAC; <see cref="IAudioDecoder"/> is the seam for that.
/// </summary>
public static class AudioM4A
{
    /// <summary>The encoded duration in milliseconds, or throws <see cref="AudioCommentException.Invalid"/>.</summary>
    public static int Validate(byte[] bytes)
    {
        if (bytes.Length is 0 or > AudioCommentDescriptor.MaximumBytes) throw AudioCommentException.Invalid;
        var top = Atoms(bytes, 0, bytes.Length);
        var ftyp = Single("ftyp", top);
        var size = ftyp.End - ftyp.Start;
        if (size < 8 || size % 4 != 0) throw AudioCommentException.Invalid;
        var brands = new List<string>();
        for (var p = ftyp.Start; p < ftyp.End; p += 4) if (p != ftyp.Start + 4) brands.Add(Encoding.UTF8.GetString(bytes, p, 4));
        if (!brands.Any(b => b is "M4A " or "isom" or "iso2" or "mp41" or "mp42")
            || !top.Any(a => a.Type == "mdat" && a.End > a.Start) || top.Any(a => a.Type == "moof")) throw AudioCommentException.Invalid;
        var movie = Atoms(bytes, Single("moov", top).Start, Single("moov", top).End);
        var movieDuration = Duration(bytes, Single("mvhd", movie));
        var track = Single("trak", movie);
        var mdia = Single("mdia", Atoms(bytes, track.Start, track.End));
        var media = Atoms(bytes, mdia.Start, mdia.End);
        var trackDuration = Duration(bytes, Single("mdhd", media));
        var handler = Single("hdlr", media);
        if (handler.End - handler.Start < 12 || Encoding.UTF8.GetString(bytes, handler.Start + 8, 4) != "soun") throw AudioCommentException.Invalid;
        var minf = Single("minf", media);
        var stbl = Single("stbl", Atoms(bytes, minf.Start, minf.End));
        var samples = Atoms(bytes, stbl.Start, stbl.End);
        var stsd = Single("stsd", samples);
        if (Number(bytes, stsd.Start + 4, 4, stsd.Start, stsd.End) != 1) throw AudioCommentException.Invalid;
        var entries = Atoms(bytes, stsd.Start + 8, stsd.End);
        var entry = Single("mp4a", entries);
        if (entries.Count != 1 || entry.End - entry.Start < 28 || Math.Abs(trackDuration - movieDuration) > 1000) throw AudioCommentException.Invalid;
        return Math.Max(movieDuration, trackDuration);
    }

    readonly record struct Atom(string Type, int Start, int End);

    static ulong Number(byte[] bytes, int start, int size, int lower, int upper)
    {
        if (size is not (2 or 4 or 8) || start < lower || start > upper - size) throw AudioCommentException.Invalid;
        ulong v = 0;
        for (var i = 0; i < size; i++) v = (v << 8) | bytes[start + i];
        return v;
    }

    static List<Atom> Atoms(byte[] bytes, int lower, int upper)
    {
        var position = lower; var result = new List<Atom>();
        if (lower > upper) throw AudioCommentException.Invalid;
        while (position < upper)
        {
            if (result.Count >= 4096) throw AudioCommentException.Invalid;
            var size = Number(bytes, position, 4, lower, upper); var header = 8;
            if (position > upper - header) throw AudioCommentException.Invalid;
            var type = Encoding.UTF8.GetString(bytes, position + 4, 4);
            if (size == 1) { header = 16; size = Number(bytes, position + 8, 8, lower, upper); }
            if (size == 0) size = (ulong)(upper - position);
            if (size < (ulong)header || size > (ulong)(upper - position)) throw AudioCommentException.Invalid;
            var end = position + (int)size;
            result.Add(new Atom(type, position + header, end)); position = end;
        }
        return result;
    }

    static Atom Single(string name, List<Atom> atoms)
    {
        Atom? found = null;
        foreach (var a in atoms) if (a.Type == name) { if (found is not null) throw AudioCommentException.Invalid; found = a; }
        return found ?? throw AudioCommentException.Invalid;
    }

    static int Duration(byte[] bytes, Atom atom)
    {
        if (atom.End <= atom.Start) throw AudioCommentException.Invalid;
        var version = bytes[atom.Start];
        if (version > 1) throw AudioCommentException.Invalid;
        var offset = atom.Start + (version == 0 ? 12 : 20);
        var scale = Number(bytes, offset, 4, atom.Start, atom.End); var ticks = Number(bytes, offset + 4, version == 0 ? 4 : 8, atom.Start, atom.End);
        if (scale == 0 || ticks == 0 || ticks > (ulong)(AudioCommentDescriptor.MaximumMilliseconds + 1000) * scale / 1000) throw AudioCommentException.Invalid;
        return (int)((ticks * 1000 + scale - 1) / scale);
    }
}

/// <summary>
/// A validated clip: exact bytes plus their descriptor (the Mac's <c>AudioCommentClip</c>). Container validation and exact binary integrity only;
/// a native adapter must still prove the audio decodes before it is played (see <see cref="IAudioDecoder"/>).
/// </summary>
public sealed class AudioCommentClip
{
    public byte[] Data { get; }
    public AudioCommentDescriptor Descriptor { get; }

    AudioCommentClip(byte[] data, int milliseconds)
    {
        var encoded = EncodedMilliseconds(data);
        if (milliseconds is < 1 or > AudioCommentDescriptor.MaximumMilliseconds || Math.Abs(encoded - milliseconds) > 1000) throw AudioCommentException.Invalid;
        Data = data.ToArray();
        Descriptor = new AudioCommentDescriptor(data.Length, milliseconds, AudioWire.Hex(data));
    }

    /// <summary>Admission by the encoded duration (no decode proof).</summary>
    public static AudioCommentClip FromData(byte[] data) => new(data, EncodedMilliseconds(data));

    /// <summary>A saved descriptor bound to exact bytes; AAC priming and remainder are tolerated.</summary>
    public static AudioCommentClip Restoring(byte[] data, AudioCommentDescriptor descriptor)
    {
        var clip = new AudioCommentClip(data, descriptor.Milliseconds);
        return clip.Descriptor == descriptor ? clip : throw AudioCommentException.Invalid;
    }

    /// <summary>After full decoding: the presentation duration measured by the decoder.</summary>
    public static AudioCommentClip Decoded(byte[] data, int milliseconds) => new(data, milliseconds);

    public static int EncodedMilliseconds(byte[] data) => data.Length is 0 or > AudioCommentDescriptor.MaximumBytes ? throw AudioCommentException.Invalid : AudioM4A.Validate(data);

    public bool Verifies(AudioCommentDescriptor descriptor) => Descriptor == descriptor;
}

/// <summary>
/// Full AAC decoding, which Core cannot do on its own (the Mac uses AVFoundation). A platform adapter measures the decoded duration; the
/// default (<see cref="ContainerOnly"/>) admits on container validation and exact digest only, and is reported as such.
/// </summary>
public interface IAudioDecoder
{
    /// <summary>Decodes the bytes completely and returns the clip with its measured duration, or throws <see cref="AudioCommentException"/>.</summary>
    Task<AudioCommentClip> ValidateAsync(byte[] data, CancellationToken ct = default);

    /// <summary>Container validation only.</summary>
    public static IAudioDecoder ContainerOnly { get; } = new ContainerOnlyDecoder();

    sealed class ContainerOnlyDecoder : IAudioDecoder
    {
        public Task<AudioCommentClip> ValidateAsync(byte[] data, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(AudioCommentClip.FromData(data));
        }
    }
}

/// <summary>
/// The frozen publication intent (the Mac's <c>AudioCommentPublication</c>). It survives an uncertain response; editing may not create another
/// comment until the previous operation has been reconciled.
/// </summary>
public sealed record AudioCommentPublication
{
    public string Account { get; }
    public string OperationId { get; }
    public string CommentId { get; }
    public string AssetId { get; }
    public AudioCommentTarget Target { get; }
    public string Caption { get; }
    public AudioCommentDescriptor Descriptor { get; }

    public AudioCommentPublication(string account, AudioCommentTarget target, string caption, AudioCommentDescriptor descriptor, string? operation = null, string? comment = null, string? asset = null)
    {
        Account = AudioWire.Id(account) ?? throw AudioCommentException.Changed;
        OperationId = AudioWire.Id(operation ?? Guid.NewGuid().ToString()) ?? throw AudioCommentException.Changed;
        CommentId = AudioWire.Id(comment ?? Guid.NewGuid().ToString()) ?? throw AudioCommentException.Changed;
        AssetId = AudioWire.Id(asset ?? Guid.NewGuid().ToString()) ?? throw AudioCommentException.Changed;
        ValidateCaption(caption);
        Target = target; Caption = caption; Descriptor = descriptor;
    }

    public static void ValidateCaption(string caption)
    {
        if (Encoding.UTF8.GetByteCount(caption) > 4000 || caption.Contains('\0')) throw AudioCommentException.CaptionTooLong;
    }

    public JsonObject ToJson() => new()
    {
        ["version"] = 1, ["account"] = Account, ["operation_id"] = OperationId, ["comment_id"] = CommentId, ["asset_id"] = AssetId,
        ["target"] = Target.ToJson(), ["caption"] = Caption, ["audio"] = Descriptor.ToJson(),
    };

    public static AudioCommentPublication Parse(JsonObject o)
    {
        if (!AudioWire.Keys(o, "version", "account", "operation_id", "comment_id", "asset_id", "target", "caption", "audio") || !AudioWire.IsOne(o["version"])
            || AudioWire.Text(o, "account") is not { } account || AudioWire.Text(o, "operation_id") is not { } op || AudioWire.Text(o, "comment_id") is not { } comment
            || AudioWire.Text(o, "asset_id") is not { } asset || AudioWire.Text(o, "caption") is not { } caption) throw AudioCommentException.Changed;
        return new AudioCommentPublication(account, AudioCommentTarget.Parse(AudioWire.Object(o["target"])), caption, AudioCommentDescriptor.Parse(AudioWire.Object(o["audio"])), op, comment, asset);
    }

    /// <summary>Exact equality of every wire field (the caption compared byte for byte).</summary>
    public bool SameIntent(AudioCommentPublication other) => Rec.Same(ToJson(), other.ToJson());
}

/// <summary>A workspace identity a draft is bound to: the signed-in account and its generation.</summary>
public readonly record struct AudioWorkspaceBinding(string Account, long Generation);

/// <summary>Where a draft stands (the Mac's <c>AudioCommentDraft.Phase</c>).</summary>
public enum AudioDraftPhase { Ready, Authorizing, Recording, Finishing, Review, Sending, Unconfirmed, Published, Closed }

/// <summary>
/// The draft state machine: one token per recording attempt, bound to the workspace and target it began in. A result for any other token,
/// workspace or target is ignored, so a late recorder callback can never publish into a changed task. Mirrors the Mac's <c>AudioCommentDraft</c>.
/// </summary>
public sealed class AudioCommentDraft(AudioWorkspaceBinding workspace, AudioCommentTarget target)
{
    public AudioWorkspaceBinding Workspace { get; } = workspace;
    public AudioCommentTarget Target { get; } = target;
    public AudioDraftPhase Phase { get; private set; } = AudioDraftPhase.Ready;
    public Guid? Token { get; private set; }
    public AudioCommentClip? Clip { get; private set; }
    public string Caption { get; private set; } = "";
    public AudioCommentPublication? Publication { get; private set; }

    public bool Matches(AudioWorkspaceBinding w, AudioCommentTarget t)
        => Target == t && Workspace.Generation == w.Generation && Workspace.Account.Length > 0 && string.Equals(Workspace.Account, w.Account, StringComparison.Ordinal);

    public Guid Begin(AudioWorkspaceBinding w, AudioCommentTarget t)
    {
        if (!Matches(w, t) || Phase is not (AudioDraftPhase.Ready or AudioDraftPhase.Review) || Publication is not null) throw AudioCommentException.Changed;
        Token = Guid.NewGuid(); Phase = AudioDraftPhase.Authorizing; return Token.Value;
    }

    public bool Accepts(Guid token, AudioWorkspaceBinding w, AudioCommentTarget t)
        => Token == token && Phase is AudioDraftPhase.Authorizing or AudioDraftPhase.Recording or AudioDraftPhase.Finishing && Matches(w, t);

    public void Started(Guid token, AudioWorkspaceBinding w, AudioCommentTarget t)
    {
        if (Phase == AudioDraftPhase.Authorizing && Accepts(token, w, t)) Phase = AudioDraftPhase.Recording;
    }

    public void Finishing() { if (Phase == AudioDraftPhase.Recording) Phase = AudioDraftPhase.Finishing; }

    public bool Receive(AudioCommentClip clip, Guid token, AudioWorkspaceBinding w, AudioCommentTarget t)
    {
        if (Phase is not (AudioDraftPhase.Recording or AudioDraftPhase.Finishing) || !Accepts(token, w, t)) return false;
        Clip = clip; Token = null; Phase = AudioDraftPhase.Review; return true;
    }

    public void Failed(Guid token)
    {
        if (Token != token) return;
        Token = null; Phase = Clip is null ? AudioDraftPhase.Ready : AudioDraftPhase.Review;
    }

    public void EditCaption(string caption)
    {
        if (Phase is not (AudioDraftPhase.Ready or AudioDraftPhase.Review) || Publication is not null) throw AudioCommentException.Changed;
        AudioCommentPublication.ValidateCaption(caption); Caption = caption;
    }

    public AudioCommentPublication PreparePublication(AudioWorkspaceBinding w, AudioCommentTarget t)
    {
        if (!Matches(w, t) || Phase != AudioDraftPhase.Review || Publication is not null || Clip is null || AudioWire.Id(w.Account) is null) throw AudioCommentException.Changed;
        Publication = new AudioCommentPublication(w.Account, t, Caption, Clip.Descriptor); Phase = AudioDraftPhase.Sending; return Publication;
    }

    public void Unconfirmed() { if (Phase == AudioDraftPhase.Sending) Phase = AudioDraftPhase.Unconfirmed; }

    public AudioCommentPublication Retry(AudioWorkspaceBinding w, AudioCommentTarget t)
    {
        if (Phase != AudioDraftPhase.Unconfirmed || !Matches(w, t) || Publication is null) throw AudioCommentException.Changed;
        Phase = AudioDraftPhase.Sending; return Publication;
    }

    public bool Confirmed(AudioCommentPublication intent, AudioWorkspaceBinding w, AudioCommentTarget t)
    {
        if (Phase is not (AudioDraftPhase.Sending or AudioDraftPhase.Unconfirmed) || !Matches(w, t) || Publication?.SameIntent(intent) != true) return false;
        Phase = AudioDraftPhase.Published; return true;
    }

    public void Restore(AudioCommentClip clip, string caption, AudioWorkspaceBinding w, AudioCommentTarget t)
    {
        if (!Matches(w, t) || Phase is not (AudioDraftPhase.Ready or AudioDraftPhase.Review) || Publication is not null) throw AudioCommentException.Changed;
        AudioCommentPublication.ValidateCaption(caption);
        Clip = clip; Caption = caption; Token = null; Phase = AudioDraftPhase.Review;
    }

    public void Close() { Token = null; Phase = AudioDraftPhase.Closed; Clip = null; Caption = ""; Publication = null; }
}

/// <summary>
/// Which tasks may carry a recording (the Mac's <c>AudioCommentTaskAdmission</c> for the personal root) and which switches decide whether the
/// recording controls appear at all. Editing permission and live workspace availability stay the app's independent responsibility.
/// </summary>
public static class AudioCommentTaskAdmission
{
    /// <summary>The target of a task owned by <paramref name="account"/>, in the Inbox or an unarchived, non-team project the account owns.</summary>
    public static AudioCommentTarget Target(string account, JsonObject task, IReadOnlyList<JsonObject> projects)
    {
        if (account.Length == 0 || account.Length > 256 || account.Contains('\0') || !string.Equals(task.StrOr("user_id"), account, StringComparison.Ordinal)
            || Row.Kind(task) == TaskKind.Unsupported) throw AudioCommentException.Changed;
        var id = AudioWire.Id(task.Str("id")); var generation = AudioWire.Id(task.Str("task_generation"));
        if (id is null || generation is null) throw AudioCommentException.Changed;
        string? project;
        var node = task["project_id"];
        if (node is null) project = null;
        else if (node is JsonValue v && v.TryGetValue<string>(out var s))
        {
            if (s.Length == 0) project = null;
            else
            {
                var parsed = AudioWire.Id(s) ?? throw AudioCommentException.Changed;
                var matches = projects.Where(p => string.Equals(p.Id(), s, StringComparison.Ordinal)).ToList();
                if (matches.Count != 1) throw AudioCommentException.Changed;
                var p = matches[0];
                if (!string.Equals(p.StrOr("user_id"), account, StringComparison.Ordinal) || !(p.IsNull("team_id") || p.Str("team_id") == "")
                    || !(p.IsNull("is_archived") || p["is_archived"] is JsonValue a && a.GetValueKind() == System.Text.Json.JsonValueKind.False)
                    || ProjectOrganization.ArchivedIds(projects).Contains(s)) throw AudioCommentException.Changed;
                project = parsed;
            }
        }
        else throw AudioCommentException.Changed;
        return new AudioCommentTarget(id, generation, project);
    }

    /// <summary>A directory name private to one application identity.</summary>
    public static string ApplicationDirectory(string applicationIdentifier)
    {
        if (applicationIdentifier.Length == 0 || Encoding.UTF8.GetByteCount(applicationIdentifier) > 256 || applicationIdentifier.Contains('\0')) throw AudioCommentException.Changed;
        return "app-v1-" + AudioWire.Hex(Encoding.UTF8.GetBytes(applicationIdentifier));
    }

    /// <summary>A directory name private to one server origin (or the local workspace).</summary>
    public static string StorageDirectory(string? origin)
    {
        if (origin is null) return "local-v1";
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Host.Length == 0 || uri.UserInfo.Length > 0 || uri.Query.Length > 0
            || uri.Fragment.Length > 0 || uri.AbsolutePath != "/" || origin.EndsWith('/')) throw AudioCommentException.Changed;
        return "origin-v1-" + AudioWire.Hex(Encoding.UTF8.GetBytes(origin));
    }

    /// <summary>
    /// Whether the recording controls are offered for a task, by the Mac's switches: a personal task needs <c>AudioDraftsEnabled</c> (and publishing
    /// needs <c>AudioPublishingEnabled</c>); a task in a team project needs <c>TeamAudioPublishingEnabled</c>, which ships off, so team-task
    /// recording stays hidden.
    /// </summary>
    public static bool RecordingOffered(JsonObject task, IReadOnlyList<JsonObject> projects, TeamFeatureFlags? flags = null)
    {
        flags ??= TeamFeatureFlags.Current;
        var teamProject = !task.IsNull("team_id") && task.StrOr("team_id").Length > 0
            || task.Str("project_id") is { Length: > 0 } pid && projects.FirstOrDefault(p => p.Id() == pid) is { } p && !p.IsNull("team_id") && p.StrOr("team_id").Length > 0;
        return teamProject ? flags.TeamAudioPublishingEnabled : flags.AudioDraftsEnabled;
    }
}

/// <summary>
/// A portable, account-free copy of one recording (the Mac's <c>AudioCommentPortableRecording</c>). Decoding admits only bounded container and
/// integrity data; a consumer must still decode the AAC before playing or importing it.
/// </summary>
public sealed class AudioCommentPortableRecording
{
    public const string Format = "taskfold-recording-backup-v1";
    public const int MaximumFileBytes = (AudioCommentDescriptor.MaximumBytes + 2) / 3 * 4 + 40_000;
    public string Caption { get; }
    public AudioCommentClip Clip { get; }

    public AudioCommentPortableRecording(string caption, AudioCommentClip clip)
    {
        AudioCommentPublication.ValidateCaption(caption);
        Caption = caption; Clip = clip;
    }

    public byte[] Encoded()
    {
        var value = new JsonObject { ["format"] = Format, ["caption"] = Caption, ["descriptor"] = Clip.Descriptor.ToJson(), ["audio_base64"] = Convert.ToBase64String(Clip.Data) };
        var bytes = Encoding.UTF8.GetBytes(Rec.Text(value));
        return bytes.Length <= MaximumFileBytes ? bytes : throw AudioCommentException.Invalid;
    }

    public static AudioCommentPortableRecording Decode(byte[] data)
    {
        if (data.Length is 0 || data.Length > MaximumFileBytes) throw AudioCommentException.Invalid;
        JsonObject o;
        try { o = Rec.ParseObject(Encoding.UTF8.GetString(data)); } catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { throw AudioCommentException.Invalid; }
        if (!AudioWire.Keys(o, "format", "caption", "descriptor", "audio_base64") || AudioWire.Text(o, "format") != Format || AudioWire.Text(o, "caption") is not { } caption
            || o["descriptor"] is not JsonObject descriptor || AudioWire.Text(o, "audio_base64") is not { } audio || audio.Length > (AudioCommentDescriptor.MaximumBytes + 2) / 3 * 4)
            throw AudioCommentException.Invalid;
        byte[] bytes;
        try { bytes = Convert.FromBase64String(audio); } catch (FormatException) { throw AudioCommentException.Invalid; }
        return new AudioCommentPortableRecording(caption, AudioCommentClip.Restoring(bytes, AudioCommentDescriptor.Parse(descriptor)));
    }
}
