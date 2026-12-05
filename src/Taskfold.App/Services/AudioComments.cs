using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Taskfold.App.Platform;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>What the signed-in account may do with the audio comments of one task.</summary>
/// <param name="Target">The task incarnation the comments belong to (the same four facts the Mac binds a recording to).</param>
/// <param name="CanRecord">Recording controls are offered (personal root only; team recording is off with the Mac's switch).</param>
/// <param name="Role">The account's role in a team project ("manager", "editor", "viewer"), or null.</param>
public sealed record AudioAccess(AudioCommentTarget Target, bool CanRecord, string? Role = null, bool TeamWritable = false)
{
    /// <summary>
    /// Resolves a task from the live workspace: the Mac's read admission (own Inbox needs no boundary; a project needs a current boundary for
    /// this account) and, for recording, its personal-root admission plus the <see cref="TeamFeatureFlags"/>. Null when the task cannot carry audio.
    /// </summary>
    public static AudioAccess? For(JsonObject task, AppHost host)
    {
        if (host.Mode != AccountMode.Cloud || !CloudServices.Available || task.Bool("is_heading")) return null;
        var account = host.UserId.ToLowerInvariant();
        string origin;
        try { origin = TeamOrigin.Canonical(CloudServices.Origin); } catch (BackendException) { return null; }
        var boundary = host.Engine?.Boundary;
        var projects = host.Rows("projects").ToList();
        var grants = boundary?.Projects.ToDictionary(p => p.Key, p => new TaskFileGrant(p.Key, p.Value.TeamId ?? "", p.Value.Role)) ?? [];
        var teamTasks = boundary is null ? [] : host.Rows("tasks").Where(t => boundary.IsTeamProject(t.Str("project_id"))).Select(t => t.Id()).ToHashSet();
        try
        {
            var target = AudioCommentReadAdmission.Target(account, origin, task, projects, boundary is not null && boundary.Account.Equals(host.UserId, StringComparison.OrdinalIgnoreCase),
                grants, teamTasks, TeamFeatureFlags.Current.TeamsEnabled);
            var role = target.Project is { } p && boundary?.Projects.TryGetValue(p, out var bp) == true ? bp.Role : null;
            var personal = false;
            try { _ = AudioCommentTaskAdmission.Target(account, task, projects); personal = true; } catch (AudioCommentException) { }
            return new AudioAccess(target, personal && AudioCommentTaskAdmission.RecordingOffered(task, projects), role);
        }
        catch (AudioCommentException) { return null; }
    }
}

/// <summary>
/// The published audio comments of tasks, read through the Core <see cref="IAudioCommentReader"/> and held in memory (nothing here is durable;
/// the private recording lives in the publisher's encrypted journal). Playback downloads the clip, verifies it against its descriptor, and hands
/// the verified bytes to the <see cref="IAudioPlayer"/>.
/// </summary>
public sealed class AudioCommentsService
{
    public static AudioCommentsService Shared { get; } = new();

    sealed class Scope { public List<AudioCommentRemote> Items = []; public AudioCommentPageCursor? Next; public bool Loaded; public AudioCommentTarget? Target; }

    readonly Dictionary<string, Scope> _scopes = [];
    readonly Dictionary<string, AudioCommentClip> _clips = [];
    readonly object _gate = new();
    IAudioPlayer? _hooked;

    /// <summary>The reader; defaults to the cloud client, null when signed out.</summary>
    public Func<IAudioCommentReader?> Reader { get; set; } = () => CloudServices.Backend is { } b ? new AudioCommentClient(b, CloudServices.Transport) : null;
    /// <summary>The audio player; previews and self tests replace it.</summary>
    public Func<IAudioPlayer> Player { get; set; } = () => AudioDevices.Player;
    public int Version { get; private set; }
    public string Message { get; private set; } = "";
    public event Action? Changed;

    static string Key(JsonObject task) => task.Id().ToLowerInvariant() + "|" + task.StrOr("task_generation").ToLowerInvariant();

    void Raise() { Version++; Changed?.Invoke(); }

    public void Clear() { lock (_gate) { _scopes.Clear(); _clips.Clear(); Message = ""; } Raise(); }

    /// <summary>The cached comments of a task as timeline entries, oldest first (the timeline orders them with the text).</summary>
    public IReadOnlyList<TimelineAudio> Timeline(JsonObject task)
    {
        lock (_gate)
            return _scopes.TryGetValue(Key(task), out var s) && s.Target is { } t
                ? s.Items.Select(r => new TimelineAudio(r.Id, CloudServices.Account, t.TaskId, t.Generation, t.Project, r.PublishedAt)).ToList() : [];
    }

    public AudioCommentRemote? Find(JsonObject task, string id) { lock (_gate) return _scopes.TryGetValue(Key(task), out var s) ? s.Items.FirstOrDefault(r => r.Id == id) : null; }
    public bool HasEarlier(JsonObject task) { lock (_gate) return _scopes.TryGetValue(Key(task), out var s) && s.Next is not null; }
    public bool Loaded(JsonObject task) { lock (_gate) return _scopes.TryGetValue(Key(task), out var s) && s.Loaded; }

    /// <summary>Reads the newest page (or the next older one). A refusal keeps what is shown and says why.</summary>
    public async Task RefreshAsync(JsonObject task, AudioCommentTarget target, bool earlier = false, CancellationToken ct = default)
    {
        var key = Key(task); AudioCommentPageCursor? after = null;
        if (earlier) lock (_gate) { if (!_scopes.TryGetValue(key, out var s) || s.Next is null) return; after = s.Next; }
        try
        {
            var reader = Reader() ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.");
            var page = await reader.PageAsync(target, after, ct).ConfigureAwait(false);
            lock (_gate)
            {
                var scope = _scopes.TryGetValue(key, out var s) ? s : _scopes[key] = new Scope();
                var first = !scope.Loaded;
                scope.Target = target; scope.Loaded = true;
                foreach (var item in page.Items) { scope.Items.RemoveAll(r => r.Id == item.Id); scope.Items.Add(item); }
                scope.Items = scope.Items.OrderBy(r => r.PublishedAt, StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
                if (earlier || first) scope.Next = page.Next;
                Message = "";
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is BackendException or AudioCommentException) { Message = e.Message; }
        Raise();
    }

    /// <summary>Downloads (and verifies) a clip, caching the verified copy for this session.</summary>
    public async Task<AudioCommentClip?> ClipAsync(AudioCommentRemote comment, CancellationToken ct = default)
    {
        lock (_gate) if (_clips.TryGetValue(comment.Id, out var hit) && hit.Verifies(comment.Publication.Descriptor)) return hit;
        try
        {
            var reader = Reader() ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.");
            var clip = await reader.DownloadAsync(comment, ct).ConfigureAwait(false);
            lock (_gate) _clips[comment.Id] = clip;
            return clip;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is BackendException or AudioCommentException) { Message = e.Message; Raise(); return null; }
    }

    /// <summary>Plays a comment (stopping any other). Returns false when it could not be fetched or played.</summary>
    public async Task<bool> PlayAsync(AudioCommentRemote comment, CancellationToken ct = default)
    {
        var player = Player();
        if (!ReferenceEquals(_hooked, player)) { _hooked = player; player.Changed += Raise; }
        if (!player.IsAvailable) { Message = "This device can’t play audio comments."; Raise(); return false; }
        if (player.PlayingId == comment.Id) { player.Stop(); return true; }
        Message = ""; Raise();
        if (await ClipAsync(comment, ct).ConfigureAwait(false) is not { } clip) return false;
        await player.PlayAsync(comment.Id, clip, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Removes a comment for everyone; the row leaves the list only when the server confirms.</summary>
    public async Task<bool> RemoveAsync(JsonObject task, AudioCommentRemote comment, CancellationToken ct = default)
    {
        try
        {
            var reader = Reader() ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.");
            await reader.RemoveAsync(comment, ct).ConfigureAwait(false);
            lock (_gate) { if (_scopes.TryGetValue(Key(task), out var s)) s.Items.RemoveAll(r => r.Id == comment.Id); _clips.Remove(comment.Id); }
            if (Player().PlayingId == comment.Id) Player().Stop();
            Message = ""; Raise(); return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is BackendException or AudioCommentException) { Message = e.Message; Raise(); return false; }
    }

    /// <summary>Adds a freshly published comment's record to the list without waiting for a refresh.</summary>
    public void Note(JsonObject task, AudioCommentTarget target, AudioCommentPublishedReceipt receipt)
    {
        try
        {
            var remote = new AudioCommentRemote(receipt.Record, receipt.Publication.Account, target);
            lock (_gate)
            {
                var scope = _scopes.TryGetValue(Key(task), out var s) ? s : _scopes[Key(task)] = new Scope();
                scope.Target = target;
                scope.Items.RemoveAll(r => r.Id == remote.Id); scope.Items.Add(remote);
                scope.Items = scope.Items.OrderBy(r => r.PublishedAt, StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();
            }
            Raise();
        }
        catch (AudioCommentException) { }
    }

    /// <summary>One shared publisher per account, origin and target, over the encrypted journal under <c>Backups</c>.</summary>
    static readonly Dictionary<string, AudioCommentPublisher> Publishers = [];

    public static AudioCommentPublisher? DefaultPublisher(AudioCommentTarget target)
    {
        var host = AppHost.Current;
        if (host is null || host.Mode != AccountMode.Cloud || !CloudServices.Available || CloudServices.Backend is not { } backend) return null;
        try
        {
            var account = host.UserId.ToLowerInvariant(); var origin = TeamOrigin.Canonical(CloudServices.Origin);
            var key = account + "|" + origin + "|" + target.TaskId + "|" + target.Generation;
            if (Publishers.TryGetValue(key, out var cached)) return cached;
            var store = new FileAudioJournalStore(Path.Combine(host.Paths.Backups, "Audio publications"), PlatformServices.CreateSecretVault(host.Paths), account, origin);
            var publisher = new AudioCommentPublisher(store, new AudioCommentClientTransport(new AudioCommentClient(backend, CloudServices.Transport)), account, origin,
                allowsPublishing: TeamFeatureFlags.Current.AudioPublishingEnabled);
            return Publishers[key] = publisher;
        }
        catch (Exception e) when (e is BackendException or AudioCommentException or IOException) { return null; }
    }
}
