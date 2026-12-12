namespace Taskfold.Core;

/// <summary>What a speech engine tells the live capture sheet.</summary>
public abstract record LiveSpeechEvent
{
    /// <summary>The microphone is open and the engine is listening.</summary>
    public sealed record Listening : LiveSpeechEvent;
    /// <summary>New recognised words.</summary>
    public sealed record Update(LiveUpdate Value) : LiveSpeechEvent;
    /// <summary>Microphone level, 0 to 1 (engines that cannot measure it send none).</summary>
    public sealed record Level(float Value) : LiveSpeechEvent;
    /// <summary>Windows privacy settings do not let this app use the microphone.</summary>
    public sealed record PermissionDenied : LiveSpeechEvent;
    /// <summary>"Online speech recognition" is off in Windows privacy settings, and dictation needs it.</summary>
    public sealed record OnlineSpeechOff : LiveSpeechEvent;
    /// <summary>No microphone is connected or enabled.</summary>
    public sealed record NoMicrophone : LiveSpeechEvent;
    /// <summary>Listening failed for another reason; the message is safe to show.</summary>
    public sealed record Failed(string Message) : LiveSpeechEvent;
    /// <summary>The engine has stopped and delivered everything it had.</summary>
    public sealed record Ended : LiveSpeechEvent;
}

/// <summary>
/// One listening session of a speech engine. The Windows engine uses <c>Windows.Media.SpeechRecognition</c> dictation;
/// tests and previews use a scripted fake. Events may arrive on any thread; the receiver marshals them.
/// </summary>
public interface ISpeechSession : IDisposable
{
    /// <summary>Starts listening. Problems are reported as events, not exceptions.</summary>
    Task StartAsync(string? language, Action<LiveSpeechEvent> send);
    /// <summary>Stops listening and lets the engine deliver what it has, ending with <see cref="LiveSpeechEvent.Ended"/>.</summary>
    Task FinishAsync();
    /// <summary>Stops at once and delivers nothing more.</summary>
    void Cancel();
}

/// <summary>The kind of problem starting speech recognition hit.</summary>
public enum SpeechProblem
{
    /// <summary>Some other failure.</summary>
    Other,
    /// <summary>Microphone access is turned off for the app.</summary>
    PermissionDenied,
    /// <summary>"Online speech recognition" is off.</summary>
    OnlineSpeechOff,
    /// <summary>No microphone.</summary>
    NoMicrophone
}

/// <summary>Maps Windows speech and capture error codes to something the sheet can explain.</summary>
public static class SpeechErrors
{
    /// <summary>SPERR_SPEECH_PRIVACY_POLICY_NOT_ACCEPTED: the online speech recognition setting is off.</summary>
    public const int PrivacyPolicyNotAccepted = unchecked((int)0x80045509);
    /// <summary>E_ACCESSDENIED.</summary>
    public const int AccessDenied = unchecked((int)0x80070005);

    static readonly HashSet<int> NoDevice =
    [
        unchecked((int)0xC00D3704), // MF_E_NO_CAPTURE_DEVICES_AVAILABLE
        unchecked((int)0x80070490), // ERROR_NOT_FOUND (no audio capture endpoint)
        unchecked((int)0x8007048F), // ERROR_DEVICE_NOT_CONNECTED
        unchecked((int)0xC00D36D5), // MF_E_NO_AUDIO_RECORDING_DEVICE
    ];

    /// <summary>The problem an error code means. <paramref name="unauthorized"/> is true for an UnauthorizedAccessException.</summary>
    public static SpeechProblem Classify(int hresult, bool unauthorized = false)
    {
        if (unauthorized || hresult == AccessDenied) return SpeechProblem.PermissionDenied;
        if (hresult == PrivacyPolicyNotAccepted) return SpeechProblem.OnlineSpeechOff;
        if (NoDevice.Contains(hresult)) return SpeechProblem.NoMicrophone;
        return SpeechProblem.Other;
    }

    /// <summary>The event for a problem.</summary>
    public static LiveSpeechEvent ToEvent(SpeechProblem problem, string otherMessage) => problem switch
    {
        SpeechProblem.PermissionDenied => new LiveSpeechEvent.PermissionDenied(),
        SpeechProblem.OnlineSpeechOff => new LiveSpeechEvent.OnlineSpeechOff(),
        SpeechProblem.NoMicrophone => new LiveSpeechEvent.NoMicrophone(),
        _ => new LiveSpeechEvent.Failed(otherMessage)
    };

    /// <summary>The Windows settings page for microphone access.</summary>
    public const string MicrophoneSettingsUri = "ms-settings:privacy-microphone";
    /// <summary>The Windows settings page with the online speech recognition switch.</summary>
    public const string OnlineSpeechSettingsUri = "ms-settings:privacy-speech";
}
