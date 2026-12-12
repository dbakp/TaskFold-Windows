namespace Taskfold.Core;

/// <summary>Where the "Talk it out" sheet is.</summary>
public enum LiveCapturePhase
{
    /// <summary>Waiting for the microphone to open.</summary>
    Starting,
    /// <summary>Listening.</summary>
    Listening,
    /// <summary>Stop was pressed; waiting for the engine's last words.</summary>
    Stopping,
    /// <summary>Reviewing the proposed tasks.</summary>
    Review,
    /// <summary>Listening could not start; the sheet explains why.</summary>
    Blocked
}

/// <summary>Why the sheet is blocked.</summary>
public enum LiveCaptureBlock
{
    /// <summary>Microphone access is off for the app.</summary>
    Denied,
    /// <summary>Online speech recognition is off.</summary>
    OnlineSpeechOff,
    /// <summary>No microphone.</summary>
    NoMicrophone,
    /// <summary>Another failure; see <see cref="LiveCaptureSession.BlockMessage"/>.</summary>
    Failed
}

/// <summary>
/// The state machine of the live capture sheet: phases, the silence hint, the automatic stop, and the proposed tasks.
/// It never reads a clock; the caller passes the time to <see cref="Handle"/>, <see cref="Tick"/> and <see cref="Stop"/>,
/// so it is deterministic. Nothing is saved here: the caller commits <see cref="Committable"/> after the person confirms.
/// </summary>
public sealed class LiveCaptureSession
{
    /// <summary>Seconds of silence before the "Still listening" hint.</summary>
    public double HintAfter { get; init; } = 8;
    /// <summary>Seconds of silence before listening stops by itself.</summary>
    public double AutoStopAfter { get; init; } = 60;
    /// <summary>Seconds Stop waits for an engine that never says it has ended.</summary>
    public double StopTimeout { get; init; } = 2.5;

    readonly Func<string, BrainDumpParsed> _parse;
    DateTimeOffset _lastActivity, _stopRequested;

    /// <summary>Creates the session.</summary>
    /// <param name="parse">Reads one phrase the way Quick Add does.</param>
    public LiveCaptureSession(Func<string, BrainDumpParsed> parse, DateTimeOffset now, double gapThreshold = LiveCapture.DefaultGapThreshold)
    {
        _parse = parse; _lastActivity = now;
        Capture = new LiveCapture(parse, gapThreshold);
    }

    /// <summary>The splitter.</summary>
    public LiveCapture Capture { get; private set; }
    /// <summary>The phase.</summary>
    public LiveCapturePhase Phase { get; private set; } = LiveCapturePhase.Starting;
    /// <summary>Why the sheet is blocked, in the blocked phase.</summary>
    public LiveCaptureBlock? Block { get; private set; }
    /// <summary>The message of a <see cref="LiveCaptureBlock.Failed"/> block.</summary>
    public string BlockMessage { get; private set; } = "";
    /// <summary>Final words so far.</summary>
    public string FinalText { get; private set; } = "";
    /// <summary>Words still being recognised.</summary>
    public string VolatileText { get; private set; } = "";
    /// <summary>Recent microphone levels for the waveform.</summary>
    public IReadOnlyList<float> Levels => _levels;
    readonly List<float> _levels = [];
    /// <summary>Most levels kept.</summary>
    public const int WaveformBars = 74;
    /// <summary>"Still listening" is showing.</summary>
    public bool SilenceHint { get; private set; }
    /// <summary>The whole transcript so far.</summary>
    public string Transcript => string.Join(" ", new[] { FinalText, VolatileText }.Where(s => s.Length > 0));
    /// <summary>"N tasks so far".</summary>
    public string Summary => Capture.Summary;
    /// <summary>The proposals on screen.</summary>
    public IReadOnlyList<LiveProposal> Cards => Capture.Proposals;
    /// <summary>How many tasks would be added.</summary>
    public int IncludedCount => Capture.Count;
    /// <summary>The open phrase as a preview card text, or null when none (only while listening or stopping).</summary>
    public string? FormingText => Phase is LiveCapturePhase.Listening or LiveCapturePhase.Stopping && Capture.FormingPhrase.Length > 0
        ? LiveCapture.SpokenTimes(Capture.FormingPhrase) : null;
    /// <summary>True while listening or finishing.</summary>
    public bool IsLive => Phase is LiveCapturePhase.Listening or LiveCapturePhase.Stopping;

    /// <summary>Reads the forming phrase (for the preview card).</summary>
    public BrainDumpParsed Parse(string text) => _parse(text);

    /// <summary>Applies one speech event.</summary>
    public void Handle(LiveSpeechEvent e, DateTimeOffset now)
    {
        switch (e)
        {
            case LiveSpeechEvent.Listening when Phase == LiveCapturePhase.Starting:
                Phase = LiveCapturePhase.Listening; _lastActivity = now; break;
            case LiveSpeechEvent.Level l when IsLive:
                _levels.Add(l.Value);
                if (_levels.Count > WaveformBars) _levels.RemoveRange(0, _levels.Count - WaveformBars);
                break;
            case LiveSpeechEvent.Update u when IsLive:
                switch (u.Value)
                {
                    case LiveUpdate.Volatile v: VolatileText = v.Text; break;
                    case LiveUpdate.Final f:
                        VolatileText = "";
                        FinalText = FinalText.Length == 0 ? f.Text : FinalText + " " + f.Text;
                        break;
                }
                // A cleared tail is not speech.
                if (u.Value is not LiveUpdate.Volatile { Text.Length: 0 }) { _lastActivity = now; SilenceHint = false; }
                Capture.Receive(u.Value);
                break;
            case LiveSpeechEvent.PermissionDenied: Blocked(LiveCaptureBlock.Denied, ""); break;
            case LiveSpeechEvent.OnlineSpeechOff: Blocked(LiveCaptureBlock.OnlineSpeechOff, ""); break;
            case LiveSpeechEvent.NoMicrophone: Blocked(LiveCaptureBlock.NoMicrophone, ""); break;
            case LiveSpeechEvent.Failed f:
                // After some speech was heard a failure just ends the capture; the words are kept.
                if (IsLive && (Capture.Proposals.Count > 0 || Capture.Pending.Length > 0 || Capture.Forming.Length > 0)) CompleteStop();
                else Blocked(LiveCaptureBlock.Failed, f.Message);
                break;
            case LiveSpeechEvent.Ended when IsLive:   // also when the engine ended by itself (its own timeout)
                CompleteStop(); break;
        }
    }

    void Blocked(LiveCaptureBlock block, string message) { Phase = LiveCapturePhase.Blocked; Block = block; BlockMessage = message; SilenceHint = false; }

    /// <summary>Called every quarter second or so: the silence hint, the automatic stop, and the stop timeout.</summary>
    /// <returns>True when listening should stop now (the caller then asks the engine to finish and calls <see cref="Stop"/>).</returns>
    public bool Tick(DateTimeOffset now)
    {
        if (Phase == LiveCapturePhase.Stopping && (now - _stopRequested).TotalSeconds >= StopTimeout) { CompleteStop(); return false; }
        if (Phase != LiveCapturePhase.Listening) return false;
        var idle = (now - _lastActivity).TotalSeconds;
        if (idle >= AutoStopAfter) return true;
        SilenceHint = idle >= HintAfter;
        return false;
    }

    /// <summary>Stop was pressed (or the silence limit passed): wait for the engine's last words.</summary>
    public void Stop(DateTimeOffset now)
    {
        if (Phase != LiveCapturePhase.Listening) return;
        Phase = LiveCapturePhase.Stopping; SilenceHint = false; _stopRequested = now;
    }

    /// <summary>The trailing phrase closes and the cards are fixed.</summary>
    public void CompleteStop()
    {
        if (Phase is not (LiveCapturePhase.Stopping or LiveCapturePhase.Listening)) return;
        Capture.Finish();
        VolatileText = ""; SilenceHint = false;
        Phase = LiveCapturePhase.Review;
    }

    /// <summary>Starts again after a block was cleared (the person fixed a setting).</summary>
    public void Restart(DateTimeOffset now)
    {
        Capture = new LiveCapture(_parse, Capture.GapThreshold);
        FinalText = VolatileText = ""; _levels.Clear(); SilenceHint = false; Block = null; BlockMessage = "";
        Phase = LiveCapturePhase.Starting; _lastActivity = now;
    }

    /// <summary>Replaces a card's text and reads it again.</summary>
    public bool Edit(int id, string text) => Capture.Edit(id, text);
    /// <summary>Leaves a card out, or puts it back.</summary>
    public void ToggleDropped(int id)
    {
        var card = Capture.Proposals.FirstOrDefault(p => p.Id == id);
        if (card is null) return;
        if (card.Dropped) Capture.Restore(id); else Capture.Drop(id);
    }

    /// <summary>Lines for the ordinary Quick Add commit path: not dropped, with a title, read again so dates match the moment of saving.</summary>
    public List<BrainDumpLine> Committable()
    {
        var result = new List<BrainDumpLine>();
        foreach (var card in Capture.Proposals.Where(p => p.IsIncluded))
        {
            var item = _parse(card.RawText);
            if (item.IsValid) result.Add(new BrainDumpLine(result.Count + 1, item.Task, item.Warnings, item.Planning));
        }
        return result;
    }

    /// <summary>The transcript as lines (one per proposed task), for "Type instead", which hands the text to Brain dump.</summary>
    public string TypedText()
    {
        var lines = Capture.Proposals.Select(p => p.RawText).ToList();
        if (Capture.Pending.Length > 0) lines.Add(LiveCapture.Clean(Capture.Pending));
        return lines.Count > 0 ? string.Join("\n", lines.Where(l => l.Length > 0)) : Transcript;
    }

    /// <summary>"Add 1 task" or "Add N tasks".</summary>
    public string AddLabel => BrainDump.Summary(IncludedCount);
}
