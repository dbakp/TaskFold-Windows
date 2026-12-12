using System.Text;

namespace Taskfold.Core;

/// <summary>A user-facing failure of dictation.</summary>
public sealed class VoiceDraftFailure(string message) : Exception(message);

/// <summary>The recording is a temporary proposal bound to the exact text it will be added to. Applying text and saving tasks are separate actions.</summary>
public sealed class VoiceDraftRequest(BrainDumpWorkspace workspace, string original)
{
    /// <summary>Request identity.</summary>
    public Guid Id { get; } = Guid.NewGuid();
    /// <summary>The workspace the draft belongs to.</summary>
    public BrainDumpWorkspace Workspace { get; } = workspace;
    /// <summary>The draft text when dictation was opened.</summary>
    public string Original { get; } = original;
    /// <summary>Ordinal equality: the proposal stays bound to the exact authored text, including canonically equivalent edits.</summary>
    public bool MatchesOriginal(string text) => string.Equals(Original, text, StringComparison.Ordinal);
}

/// <summary>Where dictation is.</summary>
public enum VoicePhase
{
    /// <summary>Ready to dictate.</summary>
    Ready,
    /// <summary>Waiting for the microphone.</summary>
    Authorizing,
    /// <summary>Recording.</summary>
    Recording,
    /// <summary>The microphone is off; the engine is finishing.</summary>
    Finishing,
    /// <summary>Reviewing the transcript.</summary>
    Review,
    /// <summary>Closed for good.</summary>
    Closed
}

/// <summary>
/// The dictation draft ("Dictate tasks"): a transcript that is dictated, corrected and then appended to the person's
/// text on Apply. A stale generation can never write into the transcript.
/// </summary>
public sealed class VoiceDraftSession
{
    /// <summary>Largest draft, in bytes.</summary>
    public const int MaximumBytes = 100_000;
    string _base = "";

    /// <summary>Creates the session.</summary>
    public VoiceDraftSession(VoiceDraftRequest request) { Request = request; }

    /// <summary>The request.</summary>
    public VoiceDraftRequest Request { get; }
    /// <summary>The phase.</summary>
    public VoicePhase Phase { get; private set; } = VoicePhase.Ready;
    /// <summary>The transcript.</summary>
    public string Text { get; private set; } = "";
    /// <summary>The live recording's token.</summary>
    public Guid? Token { get; private set; }
    /// <summary>Authorizing, recording or finishing.</summary>
    public bool Busy => Phase is VoicePhase.Authorizing or VoicePhase.Recording or VoicePhase.Finishing;

    /// <summary>Starts a recording; null when closed, busy or for another workspace.</summary>
    public Guid? Begin(BrainDumpWorkspace workspace)
    {
        if (Phase == VoicePhase.Closed || Busy || Request.Workspace != workspace) return null;
        var next = Guid.NewGuid(); Token = next; _base = Text; Phase = VoicePhase.Authorizing; return next;
    }

    /// <summary>Whether a recording's events still belong to this session.</summary>
    public bool Accepts(Guid token, BrainDumpWorkspace workspace) => Token == token && Busy && Request.Workspace == workspace;

    /// <summary>The microphone opened.</summary>
    public void Started(Guid token, BrainDumpWorkspace workspace)
    {
        if (Accepts(token, workspace) && Phase == VoicePhase.Authorizing) Phase = VoicePhase.Recording;
    }

    /// <summary>A recognised segment. Partial results replace the current segment; they never duplicate earlier words.</summary>
    public bool Receive(string segment, Guid token, BrainDumpWorkspace workspace)
    {
        if (!Accepts(token, workspace) || Phase == VoicePhase.Authorizing) return false;
        Text = Appending(segment, _base, allowEmpty: true);
        return true;
    }

    /// <summary>The microphone is off; waiting for the last words.</summary>
    public void Finishing() { if (Phase == VoicePhase.Recording) Phase = VoicePhase.Finishing; }
    /// <summary>Ends the recording and shows the transcript for review.</summary>
    public void Stop() { if (Phase == VoicePhase.Closed) return; Token = null; Phase = VoicePhase.Review; _base = Text; }
    /// <summary>Closes for good.</summary>
    public void Close() { Token = null; Phase = VoicePhase.Closed; }

    /// <summary>The person edited the transcript.</summary>
    public void Edit(string value)
    {
        if (Busy || Phase == VoicePhase.Closed) return;
        Validate(value); Text = value; _base = value;
    }

    /// <summary>Checks size and control characters.</summary>
    public static void Validate(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > MaximumBytes || text.Contains('\0'))
            throw new VoiceDraftFailure("Keep the draft below 100 KB and remove unsupported control characters. Nothing has been applied.");
    }

    /// <summary>The original with the transcript added on its own line.</summary>
    public static string Appending(string transcript, string original, bool allowEmpty = false)
    {
        Validate(original); Validate(transcript);
        var addition = transcript.Replace("\r\n", "\n").Trim();
        if (addition.Length == 0)
        {
            if (allowEmpty) return original;
            throw new VoiceDraftFailure("Add or dictate some text before applying it.");
        }
        var result = original + (original.Length == 0 || original.EndsWith('\n') || original.EndsWith('\r') ? "" : "\n") + addition;
        Validate(result);
        return result;
    }

    /// <summary>The text to put in the draft: the original with the transcript added. Refuses when the workspace or the original changed.</summary>
    public string Applying(string original, VoiceDraftRequest request, BrainDumpWorkspace workspace)
    {
        if (Busy || Phase == VoicePhase.Closed || request.Id != Request.Id || !Request.MatchesOriginal(request.Original)
            || request.Workspace != Request.Workspace || Request.Workspace != workspace || !Request.MatchesOriginal(original))
            throw new VoiceDraftFailure("The workspace or original draft changed. Reopen dictation from the intended draft.");
        return Appending(Text, original);
    }
}
