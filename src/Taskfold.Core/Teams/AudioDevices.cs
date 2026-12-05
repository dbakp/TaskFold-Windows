namespace Taskfold.Core;

/// <summary>Plays verified clips (the Mac's <c>AudioCommentPlaying</c>). The app supplies a platform implementation; tests use <see cref="FakeAudioPlayer"/>.</summary>
public interface IAudioPlayer : IDisposable
{
    /// <summary>False when this machine has no way to play audio; the play controls then say so instead of failing silently.</summary>
    bool IsAvailable { get; }

    /// <summary>The id of the clip playing now, or null.</summary>
    string? PlayingId { get; }

    /// <summary>Raised when playback starts or ends.</summary>
    event Action? Changed;

    /// <summary>Plays <paramref name="clip"/> (bytes already verified against their descriptor); completes when it ends, is stopped or fails. Starting another clip stops this one.</summary>
    Task PlayAsync(string id, AudioCommentClip clip, CancellationToken ct = default);

    /// <summary>Stops whatever is playing.</summary>
    void Stop();
}

/// <summary>Captures one AAC M4A recording (the Mac's <c>AudioCommentRecording</c>). Windows implementations are guarded by <c>OperatingSystem.IsWindows()</c>.</summary>
public interface IAudioRecorder : IDisposable
{
    /// <summary>False when recording cannot work here at all.</summary>
    bool IsAvailable { get; }

    /// <summary>Why <see cref="IsAvailable"/> is false.</summary>
    string? UnavailableReason { get; }

    /// <summary>Asks for the microphone; false when access is off.</summary>
    Task<bool> RequestAccessAsync(CancellationToken ct = default);

    /// <summary>Starts capturing.</summary>
    Task StartAsync(CancellationToken ct = default);

    /// <summary>Stops capturing and returns the finished file (AAC in an M4A container).</summary>
    Task<byte[]> StopAsync(CancellationToken ct = default);

    /// <summary>Stops and discards whatever was captured.</summary>
    Task CancelAsync();

    /// <summary>Time captured so far.</summary>
    TimeSpan Elapsed { get; }
}

/// <summary>A scripted player: records what was played, never makes a sound.</summary>
public sealed class FakeAudioPlayer : IAudioPlayer
{
    TaskCompletionSource? _playing;
    public bool IsAvailable { get; set; } = true;
    public string? PlayingId { get; private set; }
    public readonly List<string> Played = [];
    /// <summary>When true a play call completes at once, as a very short clip would.</summary>
    public bool CompleteImmediately { get; set; }
    public event Action? Changed;

    public Task PlayAsync(string id, AudioCommentClip clip, CancellationToken ct = default)
    {
        Stop();
        Played.Add(id);
        if (CompleteImmediately) return Task.CompletedTask;
        PlayingId = id; _playing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); Changed?.Invoke();
        var mine = _playing;
        ct.Register(() => mine.TrySetResult());
        return mine.Task.ContinueWith(_ => { if (ReferenceEquals(_playing, mine)) { PlayingId = null; _playing = null; Changed?.Invoke(); } }, TaskScheduler.Default);
    }

    public void Stop() { var p = _playing; if (p is null) return; _playing = null; PlayingId = null; p.TrySetResult(); Changed?.Invoke(); }
    public void Dispose() => Stop();
}

/// <summary>A scripted recorder that returns a prepared file.</summary>
public sealed class FakeAudioRecorder(byte[]? file = null) : IAudioRecorder
{
    public bool IsAvailable { get; set; } = true;
    public string? UnavailableReason { get; set; }
    public bool Granted { get; set; } = true;
    public bool Recording { get; private set; }
    public TimeSpan Elapsed { get; set; }
    public byte[] File { get; set; } = file ?? [];
    public int Starts, Cancels;
    public TaskCompletionSource? HoldAccess;
    public Exception? FailStop;

    public async Task<bool> RequestAccessAsync(CancellationToken ct = default)
    {
        if (HoldAccess is { } hold) await hold.Task.WaitAsync(ct).ConfigureAwait(false);
        return Granted;
    }

    public Task StartAsync(CancellationToken ct = default) { Starts++; Recording = true; return Task.CompletedTask; }

    public Task<byte[]> StopAsync(CancellationToken ct = default)
    {
        Recording = false;
        return FailStop is { } e ? Task.FromException<byte[]>(e) : Task.FromResult(File);
    }

    public Task CancelAsync() { Cancels++; Recording = false; return Task.CompletedTask; }
    public void Dispose() { }
}

/// <summary>
/// One recording attempt driven through the draft state machine (the Mac's <c>AudioCommentCapture</c> without the screen): permission, capture, a
/// stop that checks the file completely, and a review state. A result that arrives for another token, workspace or task is dropped, so a late
/// recorder callback can never reach a changed conversation.
/// </summary>
public sealed class AudioRecordingSession
{
    public static readonly TimeSpan Maximum = TimeSpan.FromMilliseconds(AudioCommentDescriptor.MaximumMilliseconds);
    public const string Denied = "Microphone access is off. Allow it in Windows Settings under Privacy & security, then try again.";
    public const string Unavailable = "Recording isn’t available on this device.";
    public const string Failed = "The recording couldn’t be finished. Try again.";

    readonly IAudioRecorder _recorder;
    readonly IAudioDecoder _decoder;
    readonly Func<AudioWorkspaceBinding> _workspace;
    readonly Func<AudioCommentTarget> _target;
    CancellationTokenSource? _attempt;

    public AudioRecordingSession(AudioCommentDraft draft, IAudioRecorder recorder, IAudioDecoder decoder, Func<AudioWorkspaceBinding> workspace, Func<AudioCommentTarget> target)
    {
        Draft = draft; _recorder = recorder; _decoder = decoder; _workspace = workspace; _target = target;
    }

    public AudioCommentDraft Draft { get; private set; }
    /// <summary>The line under the controls (a refusal, or empty).</summary>
    public string Notice { get; private set; } = "";
    public TimeSpan Elapsed => _recorder.Elapsed;
    /// <summary>Raised after every state change.</summary>
    public event Action? Changed;

    public bool IsRecording => Draft.Phase == AudioDraftPhase.Recording;
    public bool IsBusy => Draft.Phase is AudioDraftPhase.Authorizing or AudioDraftPhase.Recording or AudioDraftPhase.Finishing;

    void Raise() => Changed?.Invoke();

    /// <summary>Asks for the microphone and starts capturing. A refusal leaves any reviewed clip untouched.</summary>
    public async Task StartAsync()
    {
        if (!_recorder.IsAvailable) { Notice = _recorder.UnavailableReason ?? Unavailable; Raise(); return; }
        Guid token;
        try { token = Draft.Begin(_workspace(), _target()); } catch (AudioCommentException e) { Notice = e.Message; Raise(); return; }
        Notice = ""; _attempt = new CancellationTokenSource(); var ct = _attempt.Token; Raise();
        try
        {
            if (!await _recorder.RequestAccessAsync(ct).ConfigureAwait(false)) { Draft.Failed(token); Notice = Denied; Raise(); return; }
            if (!Draft.Accepts(token, _workspace(), _target())) { await _recorder.CancelAsync().ConfigureAwait(false); Draft.Failed(token); Raise(); return; }
            await _recorder.StartAsync(ct).ConfigureAwait(false);
            Draft.Started(token, _workspace(), _target());
            if (Draft.Phase != AudioDraftPhase.Recording) { await _recorder.CancelAsync().ConfigureAwait(false); Draft.Failed(token); }
            Raise();
        }
        catch (OperationCanceledException) { Draft.Failed(token); Raise(); }
        catch (Exception e) when (e is not OutOfMemoryException) { Draft.Failed(token); Notice = _recorder.UnavailableReason ?? Failed; Raise(); }
    }

    /// <summary>Stops capturing, checks the file completely and moves to review. A cancelled request (before recording started) just returns to where it was.</summary>
    public async Task StopAsync()
    {
        if (Draft.Phase == AudioDraftPhase.Authorizing) { _attempt?.Cancel(); return; }
        if (Draft.Phase != AudioDraftPhase.Recording || Draft.Token is not { } token) return;
        Draft.Finishing(); Raise();
        try
        {
            var bytes = await _recorder.StopAsync().ConfigureAwait(false);
            var clip = await _decoder.ValidateAsync(bytes, _attempt?.Token ?? default).ConfigureAwait(false);
            if (!Draft.Receive(clip, token, _workspace(), _target())) { Draft.Failed(token); Notice = AudioCommentException.Changed.Message; }
        }
        catch (OperationCanceledException) { Draft.Failed(token); }
        catch (AudioCommentException e) { Draft.Failed(token); Notice = e.Message; }
        catch (Exception e) when (e is not OutOfMemoryException) { Draft.Failed(token); Notice = Failed; }
        Raise();
    }

    /// <summary>Gives up a recording in progress and discards what it captured.</summary>
    public async Task CancelAsync()
    {
        _attempt?.Cancel();
        if (Draft.Token is { } token) { await _recorder.CancelAsync().ConfigureAwait(false); Draft.Failed(token); }
        Raise();
    }

    /// <summary>The Mac's two-minute limit: true when the capture reached it and should be stopped.</summary>
    public bool ReachedLimit => IsRecording && _recorder.Elapsed >= Maximum;

    /// <summary>Starts over with a clean draft (after a publication, or when a reviewed recording is discarded).</summary>
    public void Replace(AudioCommentDraft draft) { _attempt?.Cancel(); Draft = draft; Notice = ""; Raise(); }

    public void Say(string notice) { Notice = notice; Raise(); }
}
