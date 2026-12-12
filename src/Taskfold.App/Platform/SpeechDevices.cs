using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Taskfold.Core;
#if WINDOWS
using Windows.Devices.Enumeration;
using Windows.Globalization;
using Windows.Media.SpeechRecognition;
#endif

namespace Taskfold.App.Platform;

/// <summary>
/// The speech engine of the voice screens ("Talk it out" and dictation). Tests and previews replace the factory with a fake; nothing
/// else does. The default is Windows dictation (<c>Windows.Media.SpeechRecognition</c>) on Windows and a recogniser that says it is
/// unavailable everywhere else.
/// </summary>
public static class SpeechDevices
{
    static Func<ISpeechSession>? _factory;

    /// <summary>A fresh session for one listening.</summary>
    public static ISpeechSession New() => _factory?.Invoke() ?? Create();

    /// <summary>Swaps the engine (previews and self tests); pass null to restore the default.</summary>
    public static void Use(Func<ISpeechSession>? factory) => _factory = factory;

    /// <summary>Opens a Windows settings page (<c>ms-settings:</c> address). Tests replace it.</summary>
    public static Action<string> OpenSettings { get; set; } = DefaultOpen;

    static ISpeechSession Create()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows()) return new WinRtSpeechSession();
#endif
        return new UnavailableSpeechSession("Speech recognition is only available in the Windows app. You can type instead.");
    }

    static void DefaultOpen(string uri)
    {
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { Debug.WriteLine("Could not open " + uri + ": " + e.Message); }
    }
}

/// <summary>A speech session that says why it cannot listen.</summary>
public sealed class UnavailableSpeechSession(string reason) : ISpeechSession
{
    /// <inheritdoc />
    public Task StartAsync(string? language, Action<LiveSpeechEvent> send) { send(new LiveSpeechEvent.Failed(reason)); return Task.CompletedTask; }
    /// <inheritdoc />
    public Task FinishAsync() => Task.CompletedTask;
    /// <inheritdoc />
    public void Cancel() { }
    /// <inheritdoc />
    public void Dispose() { }
}

#if WINDOWS
/// <summary>
/// Continuous dictation with <c>SpeechRecognizer</c> and a dictation topic constraint. That topic is recognised online, so Windows must have
/// "Online speech recognition" turned on; when it is off the engine fails with 0x80045509, which the sheet explains. Microphone access
/// that is off shows as UnauthorizedAccessException or a MicrophoneUnavailable status. Not run on a Windows machine with a microphone yet.
/// </summary>
internal sealed class WinRtSpeechSession : ISpeechSession
{
    const string Unavailable = "Listening couldn’t start. You can type instead.";
    readonly object _gate = new();
    SpeechRecognizer? _recognizer;
    Action<LiveSpeechEvent>? _send;
    DateTimeOffset _origin;
    double _lastEnd;
    bool _stopped;

    public async Task StartAsync(string? language, Action<LiveSpeechEvent> send)
    {
        if (!OperatingSystem.IsWindows()) { send(new LiveSpeechEvent.Failed(Unavailable)); return; }
        _send = send;
        try
        {
            if (!await HasMicrophoneAsync()) { send(new LiveSpeechEvent.NoMicrophone()); return; }
            var recognizer = new SpeechRecognizer(string.IsNullOrEmpty(language) ? SpeechRecognizer.SystemSpeechLanguage : new Language(language));
            lock (_gate) _recognizer = recognizer;
            recognizer.Constraints.Add(new SpeechRecognitionTopicConstraint(SpeechRecognitionScenario.Dictation, "dictation"));
            var compiled = await recognizer.CompileConstraintsAsync();
            if (compiled.Status != SpeechRecognitionResultStatus.Success) { Report(compiled.Status); return; }
            recognizer.HypothesisGenerated += (_, e) => Send(new LiveSpeechEvent.Update(new LiveUpdate.Volatile(e.Hypothesis.Text ?? "")));
            var session = recognizer.ContinuousRecognitionSession;
            // Our own silence limit (60 s) must win over the engine's.
            session.AutoStopSilenceTimeout = TimeSpan.FromSeconds(90);
            session.ResultGenerated += (_, e) => OnResult(e.Result);
            session.Completed += (_, e) =>
            {
                if (e.Status is not (SpeechRecognitionResultStatus.Success or SpeechRecognitionResultStatus.UserCanceled or SpeechRecognitionResultStatus.TimeoutExceeded or SpeechRecognitionResultStatus.PauseLimitExceeded)) Report(e.Status);
                Send(new LiveSpeechEvent.Ended());
            };
            _origin = DateTimeOffset.UtcNow;
            await session.StartAsync();
            Send(new LiveSpeechEvent.Listening());
        }
        catch (Exception e) { send(Classify(e)); Dispose(); }
    }

    void OnResult(SpeechRecognitionResult result)
    {
        var text = (result.Text ?? "").Trim();
        if (result.Status != SpeechRecognitionResultStatus.Success || text.Length == 0) return;
        var duration = Math.Max(0, result.PhraseDuration.TotalSeconds);
        var start = (result.PhraseStartTime - _origin).TotalSeconds;
        // A start time that is not on this session's clock falls back to arrival time, so silences still close phrases.
        var now = (DateTimeOffset.UtcNow - _origin).TotalSeconds;
        if (start < 0 || start > now + 5) start = Math.Max(_lastEnd, now - duration);
        var end = start + duration;
        _lastEnd = Math.Max(_lastEnd, end);
        Send(new LiveSpeechEvent.Update(new LiveUpdate.Final(text, start, end)));
    }

    void Report(SpeechRecognitionResultStatus status)
    {
        Send(status switch
        {
            SpeechRecognitionResultStatus.MicrophoneUnavailable => new LiveSpeechEvent.PermissionDenied(),
            SpeechRecognitionResultStatus.NetworkFailure => new LiveSpeechEvent.Failed("Windows couldn’t reach online speech recognition. Check your connection, or type instead."),
            SpeechRecognitionResultStatus.TopicLanguageNotSupported or SpeechRecognitionResultStatus.GrammarLanguageMismatch =>
                new LiveSpeechEvent.Failed("Speech recognition isn’t available for your Windows speech language. You can type instead."),
            _ => new LiveSpeechEvent.Failed(Unavailable)
        });
    }

    static LiveSpeechEvent Classify(Exception e)
    {
        var problem = SpeechErrors.Classify(e.HResult, e is UnauthorizedAccessException);
        if (problem == SpeechProblem.Other && e.HResult == unchecked((int)0x8004503A))
            return new LiveSpeechEvent.Failed("Speech recognition isn’t installed for your Windows speech language. You can type instead.");
        return SpeechErrors.ToEvent(problem, Unavailable);
    }

    static async Task<bool> HasMicrophoneAsync()
    {
        try { return (await DeviceInformation.FindAllAsync(DeviceClass.AudioCapture)).Count > 0; }
        catch (Exception) { return true; }
    }

    void Send(LiveSpeechEvent e)
    {
        bool stopped; lock (_gate) stopped = _stopped;
        if (!stopped) _send?.Invoke(e);
    }

    public async Task FinishAsync()
    {
        SpeechRecognizer? recognizer; lock (_gate) recognizer = _recognizer;
        if (recognizer is null) { Send(new LiveSpeechEvent.Ended()); return; }
        try { await recognizer.ContinuousRecognitionSession.StopAsync(); }
        catch (Exception) { Send(new LiveSpeechEvent.Ended()); }
    }

    public void Cancel()
    {
        SpeechRecognizer? recognizer;
        lock (_gate) { _stopped = true; recognizer = _recognizer; }
        try { _ = recognizer?.ContinuousRecognitionSession.CancelAsync(); } catch (Exception) { }
    }

    public void Dispose()
    {
        SpeechRecognizer? recognizer;
        lock (_gate) { _stopped = true; recognizer = _recognizer; _recognizer = null; }
        try { recognizer?.Dispose(); } catch (Exception) { }
    }
}
#endif
