namespace Taskfold.Core.Tests;

/// <summary>The recording session and the fake devices (the Mac's AudioCommentCapture checks that do not need AVFoundation).</summary>
public class AudioRecordingTests
{
    const string Account = "ac300000-0000-4000-8000-000000000001";
    static AudioCommentTarget Target => new("ac300000-0000-4000-8000-000000000002", "ac300000-0000-4000-8000-000000000003", null);

    sealed class Rig
    {
        public AudioWorkspaceBinding Workspace = new(Account, 1);
        public AudioCommentTarget Where = Target;
        public readonly FakeAudioRecorder Recorder = new(M4aBuilder.Valid());
        public readonly AudioRecordingSession Session;
        public Rig(IAudioDecoder? decoder = null)
            => Session = new AudioRecordingSession(new AudioCommentDraft(Workspace, Where), Recorder, decoder ?? IAudioDecoder.ContainerOnly, () => Workspace, () => Where);
    }

    [Fact]
    public async Task RecordStopAndReviewReachesAVerifiedClip()
    {
        var rig = new Rig(); var changes = 0; rig.Session.Changed += () => changes++;
        await rig.Session.StartAsync();
        Assert.Equal(AudioDraftPhase.Recording, rig.Session.Draft.Phase); Assert.True(rig.Session.IsRecording); Assert.Equal(1, rig.Recorder.Starts);
        await rig.Session.StopAsync();
        Assert.Equal(AudioDraftPhase.Review, rig.Session.Draft.Phase); Assert.Equal(1069, rig.Session.Draft.Clip!.Descriptor.Milliseconds); Assert.Equal("", rig.Session.Notice);
        Assert.True(changes >= 3);
    }

    [Fact]
    public async Task DeniedAccessKeepsTheDraftReadyAndSaysWhy()
    {
        var rig = new Rig(); rig.Recorder.Granted = false;
        await rig.Session.StartAsync();
        Assert.Equal(AudioDraftPhase.Ready, rig.Session.Draft.Phase); Assert.Equal(AudioRecordingSession.Denied, rig.Session.Notice); Assert.Equal(0, rig.Recorder.Starts);
        rig.Recorder.Granted = true;
        await rig.Session.StartAsync();
        Assert.True(rig.Session.IsRecording); Assert.Equal("", rig.Session.Notice);
    }

    [Fact]
    public async Task UnavailableRecorderNeverTouchesTheDraft()
    {
        var rig = new Rig(); rig.Recorder.IsAvailable = false; rig.Recorder.UnavailableReason = "No microphone was found.";
        await rig.Session.StartAsync();
        Assert.Equal("No microphone was found.", rig.Session.Notice); Assert.Equal(AudioDraftPhase.Ready, rig.Session.Draft.Phase); Assert.Null(rig.Session.Draft.Token);
        rig.Recorder.UnavailableReason = null; await rig.Session.StartAsync();
        Assert.Equal(AudioRecordingSession.Unavailable, rig.Session.Notice);
    }

    [Fact]
    public async Task ReplacementKeepsTheReviewedClipWhenTheNewAttemptFailsOrIsDenied()
    {
        var rig = new Rig();
        await rig.Session.StartAsync(); await rig.Session.StopAsync();
        var kept = rig.Session.Draft.Clip;
        rig.Recorder.Granted = false; await rig.Session.StartAsync();
        Assert.Equal(AudioDraftPhase.Review, rig.Session.Draft.Phase); Assert.Same(kept, rig.Session.Draft.Clip);
        rig.Recorder.Granted = true; rig.Recorder.File = [1, 2, 3];
        await rig.Session.StartAsync(); await rig.Session.StopAsync();
        Assert.Equal(AudioDraftPhase.Review, rig.Session.Draft.Phase); Assert.Same(kept, rig.Session.Draft.Clip); Assert.Equal(AudioCommentException.Invalid.Message, rig.Session.Notice);
    }

    [Fact]
    public async Task AWorkspaceOrTaskChangeDuringRecordingDropsTheResult()
    {
        var rig = new Rig();
        await rig.Session.StartAsync();
        rig.Workspace = new AudioWorkspaceBinding(Account, 2);
        await rig.Session.StopAsync();
        Assert.Null(rig.Session.Draft.Clip); Assert.Equal(AudioCommentException.Changed.Message, rig.Session.Notice); Assert.False(rig.Session.IsBusy);
        var second = new Rig(); await second.Session.StartAsync();
        second.Where = new AudioCommentTarget(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), null);
        await second.Session.StopAsync();
        Assert.Null(second.Session.Draft.Clip);
    }

    [Fact]
    public async Task ChangeWhileWaitingForPermissionNeverStartsTheMicrophone()
    {
        var rig = new Rig(); rig.Recorder.HoldAccess = new TaskCompletionSource();
        var start = rig.Session.StartAsync();
        Assert.Equal(AudioDraftPhase.Authorizing, rig.Session.Draft.Phase);
        rig.Workspace = new AudioWorkspaceBinding(Account, 9);
        rig.Recorder.HoldAccess.SetResult();
        await start;
        Assert.Equal(0, rig.Recorder.Starts); Assert.Equal(1, rig.Recorder.Cancels); Assert.Equal(AudioDraftPhase.Ready, rig.Session.Draft.Phase);
    }

    [Fact]
    public async Task CancellingTheRequestReturnsToReady()
    {
        var rig = new Rig(); rig.Recorder.HoldAccess = new TaskCompletionSource();
        var start = rig.Session.StartAsync();
        await rig.Session.StopAsync();
        await start;
        Assert.Equal(AudioDraftPhase.Ready, rig.Session.Draft.Phase); Assert.Equal(0, rig.Recorder.Starts);
    }

    [Fact]
    public async Task CancelWhileRecordingDiscardsTheCapture()
    {
        var rig = new Rig(); await rig.Session.StartAsync();
        await rig.Session.CancelAsync();
        Assert.Equal(1, rig.Recorder.Cancels); Assert.Equal(AudioDraftPhase.Ready, rig.Session.Draft.Phase); Assert.Null(rig.Session.Draft.Clip);
    }

    [Fact]
    public async Task RecorderFailureOnStopSaysSoAndKeepsWhatWasReviewed()
    {
        var rig = new Rig(); await rig.Session.StartAsync(); rig.Recorder.FailStop = new IOException("device lost");
        await rig.Session.StopAsync();
        Assert.Equal(AudioRecordingSession.Failed, rig.Session.Notice); Assert.Equal(AudioDraftPhase.Ready, rig.Session.Draft.Phase);
    }

    [Fact]
    public async Task TwoMinuteLimitIsReportedWhileRecording()
    {
        var rig = new Rig(); Assert.False(rig.Session.ReachedLimit);
        await rig.Session.StartAsync();
        rig.Recorder.Elapsed = TimeSpan.FromSeconds(119); Assert.False(rig.Session.ReachedLimit);
        rig.Recorder.Elapsed = TimeSpan.FromSeconds(120); Assert.True(rig.Session.ReachedLimit);
        Assert.Equal(TimeSpan.FromMinutes(2), AudioRecordingSession.Maximum);
    }

    [Fact]
    public async Task FakePlayerPlaysOneClipAtATimeAndStops()
    {
        using var player = new FakeAudioPlayer(); var clip = AudioCommentClip.FromData(M4aBuilder.Valid()); var changes = 0; player.Changed += () => changes++;
        var first = player.PlayAsync("a", clip);
        Assert.Equal("a", player.PlayingId);
        var second = player.PlayAsync("b", clip);
        await first.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("b", player.PlayingId);
        player.Stop(); await second.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Null(player.PlayingId); Assert.Equal(new[] { "a", "b" }, player.Played); Assert.True(changes >= 4);
        player.CompleteImmediately = true; await player.PlayAsync("c", clip); Assert.Null(player.PlayingId);
        using var cts = new CancellationTokenSource(); player.CompleteImmediately = false;
        var third = player.PlayAsync("d", clip, cts.Token); cts.Cancel(); await third.WaitAsync(TimeSpan.FromSeconds(2));
    }
}
