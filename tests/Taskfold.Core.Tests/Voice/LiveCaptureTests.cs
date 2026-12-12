using System.Text.Json.Nodes;
using Xunit;

namespace Taskfold.Core.Tests;

public class LiveCaptureTests
{
    // Stand-in for Quick Add: "tomorrow" and "p1" are recognised and removed from the title.
    static BrainDumpParsed Parse(string text)
    {
        var tokens = new List<BrainDumpToken>(); var title = text;
        foreach (var word in new[] { "tomorrow", "p1" })
        {
            var at = title.IndexOf(word, StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;
            tokens.Add(new BrainDumpToken(word == "p1" ? "priority" : "due_date", word == "p1" ? "P1" : "Tomorrow", text.IndexOf(word, StringComparison.OrdinalIgnoreCase), word.Length));
            title = (title[..at] + title[(at + word.Length)..]).Trim();
        }
        var task = new JsonObject { ["title"] = title };
        return new BrainDumpParsed(task, [], [], null, tokens);
    }

    static LiveUpdate.Final Final(string text, double start, double end) => new(text, start, end);
    static string[] Titles(LiveCapture c) => c.Proposals.Select(p => p.RawText).ToArray();

    [Fact]
    public void VolatileTextNeverMakesATask()
    {
        var c = new LiveCapture(Parse);
        c.Receive(new LiveUpdate.Volatile("call anna tomorrow"));
        Assert.Empty(c.Proposals);
        Assert.Equal("call anna tomorrow", c.Forming);
        c.Receive(Final("call anna tomorrow", 0, 2));
        Assert.Equal("", c.Forming);
        Assert.Empty(c.Proposals);
        Assert.Equal("call anna tomorrow", c.Pending);
        c.Finish();
        Assert.Equal(["call anna tomorrow"], Titles(c));
    }

    [Fact]
    public void ASilenceOfAtLeastTheGapClosesAPhrase()
    {
        var c = new LiveCapture(Parse);
        c.Receive(Final("book the dentist", 0, 2));
        c.Receive(Final("buy milk", 3.2, 4));       // exactly 1.2 s after the last end
        c.Receive(Final("and eggs", 4.5, 5));        // 0.5 s: same phrase
        c.Finish();
        Assert.Equal(["book the dentist", "buy milk and eggs"], Titles(c));
    }

    [Fact]
    public void CuesCloseAPhraseAndAreDropped()
    {
        var c = new LiveCapture(Parse);
        c.Receive(Final("call anna and also book the dentist oh and buy milk next send the invoice", 0, 6));
        c.Finish();
        Assert.Equal(["call anna", "book the dentist", "buy milk", "send the invoice"], Titles(c));
    }

    [Fact]
    public void NextBeforeADateWordIsNotACue()
    {
        var c = new LiveCapture(Parse);
        c.Receive(Final("plan the offsite next week and also pay rent next monday", 0, 5));
        c.Finish();
        Assert.Equal(["plan the offsite next week", "pay rent next monday"], Titles(c));
    }

    [Fact]
    public void ThenInsideAnIfPhraseIsNotACue()
    {
        var c = new LiveCapture(Parse);
        c.Receive(Final("if it rains then take the umbrella and also call mum", 0, 5));
        c.Finish();
        Assert.Equal(["if it rains then take the umbrella", "call mum"], Titles(c));
    }

    [Fact]
    public void ACueAtTheEndOfASegmentStillCounts()
    {
        var c = new LiveCapture(Parse);
        c.Receive(Final("call anna and also", 0, 2));
        c.Receive(Final("book the dentist", 2.5, 4));
        c.Finish();
        Assert.Equal(["call anna", "book the dentist"], Titles(c));
    }

    [Fact]
    public void EdgeConnectorsAndPunctuationAreRemoved()
    {
        Assert.Equal("call anna", LiveCapture.Clean("and, um, call anna, then."));
        Assert.Equal("", LiveCapture.Clean("and also then"));
        Assert.Equal("Book it", LiveCapture.Clean("Book it…"));
    }

    [Fact]
    public void SpokenTimesBecomeDigitsOnlyDirectlyAfterAt()
    {
        Assert.Equal("meet sam at 9", LiveCapture.SpokenTimes("meet sam at nine"));
        Assert.Equal("meet sam at nine thirty", LiveCapture.SpokenTimes("meet sam at nine thirty"));
        Assert.Equal("meet sam At 12 tomorrow", LiveCapture.SpokenTimes("meet sam At twelve tomorrow"));
        Assert.Equal("one of two", LiveCapture.SpokenTimes("one of two"));
    }

    [Fact]
    public void EveryClosedPhraseGoesThroughQuickAdd()
    {
        var c = new LiveCapture(Parse);
        c.Receive(Final("call anna tomorrow p1", 0, 3));
        c.Finish();
        var p = c.Proposals.Single();
        Assert.Equal("call anna", p.Parsed.Task["title"]!.GetValue<string>());
        Assert.Equal(["Tomorrow", "P1"], p.Spans.Select(s => s.Label));
        Assert.Equal("tomorrow", p.RawText.Substring(p.Spans[0].Start, p.Spans[0].Length));
    }

    [Fact]
    public void EditDropAndRestoreChangeWhatIsCommitted()
    {
        var c = new LiveCapture(Parse);
        c.Receive(Final("call anna and also buy milk", 0, 3));
        c.Finish();
        Assert.Equal("2 tasks so far", c.Summary);
        Assert.True(c.Drop(c.Proposals[0].Id));
        Assert.Equal("1 task so far", c.Summary);
        Assert.True(c.Restore(c.Proposals[0].Id));
        Assert.True(c.Edit(c.Proposals[1].Id, "  buy oat milk tomorrow  "));
        Assert.Equal("buy oat milk tomorrow", c.Proposals[1].RawText);
        Assert.Single(c.Proposals[1].Spans);
        Assert.True(c.Edit(c.Proposals[1].Id, "tomorrow"));   // title is empty: not included
        Assert.Equal(1, c.Count);
        Assert.False(c.Edit(999, "x"));
    }

    [Fact]
    public void UpdatesAfterFinishAreIgnored()
    {
        var c = new LiveCapture(Parse);
        c.Receive(Final("call anna", 0, 1));
        c.Finish();
        c.Receive(Final("late words", 2, 3));
        Assert.Equal(["call anna"], Titles(c));
        Assert.True(c.IsFinished);
    }

    [Fact]
    public void ThePhraseLimitCountsWhatWasLeftOut()
    {
        var c = new LiveCapture(Parse);
        var t = 0.0;
        for (var i = 0; i < BrainDump.MaximumTasks + 3; i++) { c.Receive(Final("task number " + new string('x', i + 1), t, t + 1)); t += 3; }
        c.Finish();
        Assert.Equal(BrainDump.MaximumTasks, c.Proposals.Count);
        Assert.Equal(3, c.Omitted);
    }

    [Fact]
    public void TheFormingPhraseShowsOpenWordsWithoutClosingThem()
    {
        var c = new LiveCapture(Parse);
        c.Receive(Final("call anna", 0, 1));
        c.Receive(new LiveUpdate.Volatile("and book"));
        Assert.Equal("call anna and book", c.FormingPhrase);
        Assert.Empty(c.Proposals);
    }
}

public class LiveCaptureSessionTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
    static BrainDumpParsed Parse(string text) => new(new JsonObject { ["title"] = text }, [], [], null, []);
    static LiveSpeechEvent Final(string text, double start, double end) => new LiveSpeechEvent.Update(new LiveUpdate.Final(text, start, end));
    static LiveSpeechEvent Part(string text) => new LiveSpeechEvent.Update(new LiveUpdate.Volatile(text));

    static LiveCaptureSession Listening(out DateTimeOffset now)
    {
        now = T0;
        var s = new LiveCaptureSession(Parse, now);
        s.Handle(new LiveSpeechEvent.Listening(), now);
        return s;
    }

    [Fact]
    public void ListeningThenStopReachesReview()
    {
        var s = Listening(out var now);
        Assert.Equal(LiveCapturePhase.Listening, s.Phase);
        s.Handle(Part("call"), now);
        s.Handle(Final("call anna and also buy milk", 0, 3), now);
        Assert.Equal("call anna and also buy milk", s.Transcript);
        s.Stop(now);
        Assert.Equal(LiveCapturePhase.Stopping, s.Phase);
        s.Handle(new LiveSpeechEvent.Ended(), now);
        Assert.Equal(LiveCapturePhase.Review, s.Phase);
        Assert.Equal(2, s.IncludedCount);
        Assert.Equal("Add 2 tasks", s.AddLabel);
        Assert.Equal(["call anna", "buy milk"], s.Committable().Select(l => l.Task["title"]!.GetValue<string>()));
    }

    [Fact]
    public void AnEngineThatNeverEndsDoesNotHoldTheSheet()
    {
        var s = Listening(out var now);
        s.Handle(Final("call anna", 0, 1), now);
        s.Stop(now);
        Assert.False(s.Tick(now.AddSeconds(2.4)));
        Assert.Equal(LiveCapturePhase.Stopping, s.Phase);
        s.Tick(now.AddSeconds(2.5));
        Assert.Equal(LiveCapturePhase.Review, s.Phase);
    }

    [Fact]
    public void SilenceShowsTheHintThenStopsByItself()
    {
        var s = Listening(out var now);
        Assert.False(s.Tick(now.AddSeconds(7.9)));
        Assert.False(s.SilenceHint);
        Assert.False(s.Tick(now.AddSeconds(8)));
        Assert.True(s.SilenceHint);
        s.Handle(Part("hello"), now.AddSeconds(9));
        Assert.False(s.SilenceHint);
        Assert.True(s.Tick(now.AddSeconds(9 + 60)));
    }

    [Fact]
    public void AClearedTailIsNotSpeech()
    {
        var s = Listening(out var now);
        s.Handle(Part(""), now.AddSeconds(7));
        Assert.False(s.Tick(now.AddSeconds(8)));  // still counts from the start: hint on
        Assert.True(s.SilenceHint);
    }

    [Theory]
    [InlineData(typeof(LiveSpeechEvent.PermissionDenied), LiveCaptureBlock.Denied)]
    [InlineData(typeof(LiveSpeechEvent.OnlineSpeechOff), LiveCaptureBlock.OnlineSpeechOff)]
    [InlineData(typeof(LiveSpeechEvent.NoMicrophone), LiveCaptureBlock.NoMicrophone)]
    public void ProblemsBlockTheSheet(Type kind, LiveCaptureBlock expected)
    {
        var s = new LiveCaptureSession(Parse, T0);
        s.Handle((LiveSpeechEvent)Activator.CreateInstance(kind)!, T0);
        Assert.Equal(LiveCapturePhase.Blocked, s.Phase);
        Assert.Equal(expected, s.Block);
        s.Restart(T0);
        Assert.Equal(LiveCapturePhase.Starting, s.Phase);
        Assert.Null(s.Block);
    }

    [Fact]
    public void AFailureBeforeSpeechBlocksButAfterSpeechKeepsTheWords()
    {
        var early = new LiveCaptureSession(Parse, T0);
        early.Handle(new LiveSpeechEvent.Failed("Listening couldn’t start."), T0);
        Assert.Equal(LiveCapturePhase.Blocked, early.Phase);
        Assert.Equal("Listening couldn’t start.", early.BlockMessage);

        var s = Listening(out var now);
        s.Handle(Final("call anna", 0, 1), now);
        s.Handle(new LiveSpeechEvent.Failed("lost it"), now);
        Assert.Equal(LiveCapturePhase.Review, s.Phase);
        Assert.Equal(1, s.IncludedCount);
    }

    [Fact]
    public void TypeInsteadHandsOverOneLinePerTask()
    {
        var s = Listening(out var now);
        s.Handle(Final("call anna and also buy milk", 0, 3), now);
        s.CompleteStop();
        Assert.Equal("call anna\nbuy milk", s.TypedText());
    }

    [Fact]
    public void WaveformKeepsTheLatestLevels()
    {
        var s = Listening(out var now);
        for (var i = 0; i < 100; i++) s.Handle(new LiveSpeechEvent.Level(i / 100f), now);
        Assert.Equal(LiveCaptureSession.WaveformBars, s.Levels.Count);
        Assert.Equal(0.99f, s.Levels[^1]);
    }

    [Fact]
    public void FormingTextOnlyShowsWhileLive()
    {
        var s = Listening(out var now);
        s.Handle(Part("call anna at nine"), now);
        Assert.Equal("call anna at 9", s.FormingText);
        s.CompleteStop();
        Assert.Null(s.FormingText);
    }
}

public class SpeechErrorsTests
{
    [Theory]
    [InlineData(unchecked((int)0x80045509), false, SpeechProblem.OnlineSpeechOff)]
    [InlineData(unchecked((int)0x80070005), false, SpeechProblem.PermissionDenied)]
    [InlineData(0, true, SpeechProblem.PermissionDenied)]
    [InlineData(unchecked((int)0xC00D3704), false, SpeechProblem.NoMicrophone)]
    [InlineData(unchecked((int)0x80070490), false, SpeechProblem.NoMicrophone)]
    [InlineData(unchecked((int)0x80004005), false, SpeechProblem.Other)]
    public void ErrorCodesMapToProblems(int hresult, bool unauthorized, SpeechProblem expected)
        => Assert.Equal(expected, SpeechErrors.Classify(hresult, unauthorized));

    [Fact]
    public void ProblemsBecomeEvents()
    {
        Assert.IsType<LiveSpeechEvent.PermissionDenied>(SpeechErrors.ToEvent(SpeechProblem.PermissionDenied, "x"));
        Assert.IsType<LiveSpeechEvent.OnlineSpeechOff>(SpeechErrors.ToEvent(SpeechProblem.OnlineSpeechOff, "x"));
        Assert.IsType<LiveSpeechEvent.NoMicrophone>(SpeechErrors.ToEvent(SpeechProblem.NoMicrophone, "x"));
        Assert.Equal("x", Assert.IsType<LiveSpeechEvent.Failed>(SpeechErrors.ToEvent(SpeechProblem.Other, "x")).Message);
    }
}

public class VoiceDraftTests
{
    static readonly BrainDumpWorkspace W = new("owner", Guid.NewGuid());

    static VoiceDraftSession Make(string original = "Existing line") => new(new VoiceDraftRequest(W, original));

    [Fact]
    public void PartialResultsReplaceTheCurrentSegmentAndNeverDuplicate()
    {
        var s = Make(); var token = s.Begin(W)!.Value;
        Assert.Equal(VoicePhase.Authorizing, s.Phase);
        Assert.False(s.Receive("early", token, W));          // nothing is taken before the microphone is open
        s.Started(token, W);
        Assert.True(s.Receive("call", token, W));
        Assert.True(s.Receive("call anna", token, W));
        Assert.Equal("call anna", s.Text);
        s.Stop();
        Assert.Equal(VoicePhase.Review, s.Phase);
        // A second recording adds a line.
        var again = s.Begin(W)!.Value; s.Started(again, W);
        s.Receive("buy milk", again, W);
        Assert.Equal("call anna\nbuy milk", s.Text);
    }

    [Fact]
    public void AStaleTokenOrWorkspaceCannotWrite()
    {
        var s = Make(); var token = s.Begin(W)!.Value; s.Started(token, W);
        Assert.False(s.Receive("x", Guid.NewGuid(), W));
        Assert.False(s.Receive("x", token, new BrainDumpWorkspace("owner", Guid.NewGuid())));
        Assert.Null(Make().Begin(new BrainDumpWorkspace("other", Guid.NewGuid())));
        s.Stop();
        Assert.False(s.Receive("x", token, W));
        s.Close();
        Assert.Null(s.Begin(W));
    }

    [Fact]
    public void ApplyAppendsToTheOriginalOnANewLine()
    {
        var s = Make("Existing line"); var token = s.Begin(W)!.Value; s.Started(token, W);
        s.Receive("call anna", token, W); s.Stop();
        Assert.Equal("Existing line\ncall anna", s.Applying("Existing line", s.Request, W));
        Assert.Equal("call anna", VoiceDraftSession.Appending("call anna", ""));
        Assert.Equal("a\nb", VoiceDraftSession.Appending("b", "a\n"));
    }

    [Fact]
    public void ApplyRefusesWhenTheDraftChangedOrIsBusyOrEmpty()
    {
        var s = Make("Existing line"); var token = s.Begin(W)!.Value; s.Started(token, W);
        s.Receive("call anna", token, W);
        Assert.Throws<VoiceDraftFailure>(() => s.Applying("Existing line", s.Request, W));   // still recording
        s.Stop();
        Assert.Throws<VoiceDraftFailure>(() => s.Applying("Existing line edited", s.Request, W));
        Assert.Throws<VoiceDraftFailure>(() => s.Applying("Existing line", new VoiceDraftRequest(W, "Existing line"), W));
        Assert.Throws<VoiceDraftFailure>(() => VoiceDraftSession.Appending("   ", "x"));
    }

    [Fact]
    public void TheDraftIsBounded()
    {
        var s = Make();
        Assert.Throws<VoiceDraftFailure>(() => s.Edit(new string('a', VoiceDraftSession.MaximumBytes + 1)));
        Assert.Throws<VoiceDraftFailure>(() => s.Edit("bad\0text"));
        s.Edit("fine"); Assert.Equal("fine", s.Text);
    }

    [Fact]
    public void OriginalEqualityIsOrdinal()
    {
        var request = new VoiceDraftRequest(W, "café");
        Assert.True(request.MatchesOriginal("café"));
        Assert.False(request.MatchesOriginal("café"));
    }
}
