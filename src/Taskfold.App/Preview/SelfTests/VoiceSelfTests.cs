using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views.Rituals;
using Taskfold.App.Views.Voice;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Voice capture: the "Talk it out" sheet and dictation, driven by a scripted speech engine (no microphone, no network).</summary>
internal static class VoiceSelfTests
{
    public static void Run()
    {
        Group("voice", LiveSheet);
        Group("voice", Blocked);
        Group("voice", Dictation);
        Group("voice", EntryPoints);
        RitualData.Clock = null;
    }

    static AppHost Host()
    {
        var host = Filled(Fixtures.AddRitualData);
        var at = host.Today.ToDateTime(new TimeOnly(8, 0));
        RitualData.Clock = () => new DateTimeOffset(at, host.Zone.GetUtcOffset(at));
        return host;
    }

    static Window Open(Control view) { var w = Show(view, 520, 700); view.Focus(); Pump(); return w; }


    static void LiveSheet()
    {
        var host = Host();
        var before = host.Rows("tasks").Count;
        var speech = FakeSpeechSession.Sample(withLevels: false);
        var view = new LiveCaptureView("", speech);
        var window = Open(view);
        Check(speech.Starts == 1, "the sheet starts listening when it opens");
        Check(view.Session.Phase == LiveCapturePhase.Listening && HasText(view, "Listening"), "it shows Listening");
        Check(view.Session.Cards.Count == 1 && view.Session.FormingText == "send the invoice to the Acme team on friday p1 oh and book the dentist", "the first phrase closes at \"and also\" and the rest is still forming: " + view.Session.Cards.Count + " / " + view.Session.FormingText);
        Check(HasText(view, "1 task so far"), "the running count shows");
        Check(ButtonNamed(view, "Stop") is not null, "Stop is offered while listening");
        Click(ButtonNamed(view, "Stop")!); Pump();
        Check(speech.Finished && view.Session.Phase == LiveCapturePhase.Review, "Stop finishes the engine and moves to review");
        var add = ButtonStarting(view, "Add ");
        Check(add is not null && add.IsEnabled && FirstText(add) == "Add 3 tasks", "review offers Add 3 tasks: " + (add is null ? "" : FirstText(add)));
        var firstId = view.Session.Cards[0].Id;
        view.Session.Edit(firstId, "Call Bob tomorrow p2");
        Click(add!); Pump();
        Check(Until(() => host.Rows("tasks").Count == before + 3, 3000), "Add creates three tasks (" + (host.Rows("tasks").Count - before) + ")");
        var bob = host.Rows("tasks").FirstOrDefault(t => t.StrOr("title") == "Call Bob");
        Check(bob is not null && bob.Int("priority") == 2 && bob.Str("due_date") == Civil.Key(host.Today.AddDays(1)), "a phrase keeps its priority and date, read by Quick Add: " + bob?.StrOr("title"));
        var invoice = host.Rows("tasks").FirstOrDefault(t => t.StrOr("title").StartsWith("send the invoice"));
        Check(invoice is not null && invoice.Int("priority") == 1, "'p1' in a later phrase sets priority one");
        Check(host.Rows("tasks").Any(t => t.StrOr("title") == "book the dentist"), "the last phrase was closed by stopping");
        Wait(TaskActions.Current.UndoAsync()); Pump();
        Check(host.Rows("tasks").Count == before, "one Undo removes all three");
        Close(window);

        // Cancel leaves nothing behind and stops the engine.
        var quiet = FakeSpeechSession.Sample(withLevels: false);
        var cancel = new LiveCaptureView("", quiet);
        window = Open(cancel);
        Click(ButtonNamed(cancel, "Cancel")!); Pump();
        Check(quiet.Cancelled && host.Rows("tasks").Count == before, "Cancel stops listening and adds nothing");
        Close(window);

        // Nothing heard.
        var silent = FakeSpeechSession.Silent();
        var empty = new LiveCaptureView("", silent);
        window = Open(empty);
        Click(ButtonNamed(empty, "Stop")!); Pump();
        Check(HasText(empty, "Nothing heard") && HasText(empty, "Nothing was heard"), "an empty capture says so");
        Click(ButtonNamed(empty, "Listen again")!); Pump();
        Check(silent.Starts == 2 && empty.Session.Phase == LiveCapturePhase.Listening, "Listen again starts over");
        Close(window);

        // Type instead hands the words to Brain dump.
        string? handed = null;
        var saved = LiveCaptureView.OpenBrainDump;
        LiveCaptureView.OpenBrainDump = (text, _) => handed = text;
        try
        {
            var typed = new LiveCaptureView("", FakeSpeechSession.Sample(withLevels: false));
            window = Open(typed);
            Click(ButtonNamed(typed, "Type")!); Pump();
            Check(handed is not null && handed.Contains("Call Anna tomorrow at 9"), "Type moves the words to Brain dump: " + handed);
        }
        finally { LiveCaptureView.OpenBrainDump = saved; }
        Close(window);
    }

    static void Blocked()
    {
        Host();
        var opened = new List<string>();
        var saved = SpeechDevices.OpenSettings;
        SpeechDevices.OpenSettings = opened.Add;
        try
        {
            var denied = new LiveCaptureView("", FakeSpeechSession.Blocked(new LiveSpeechEvent.PermissionDenied()));
            var window = Open(denied);
            Check(HasText(denied, "Microphone access is off for Taskfold."), "denied microphone access is explained");
            Click(ButtonNamed(denied, "Open microphone settings")!);
            Check(opened.SequenceEqual(["ms-settings:privacy-microphone"]), "the button opens the Windows microphone privacy page: " + string.Join(",", opened));
            Close(window);

            var online = new LiveCaptureView("", FakeSpeechSession.Blocked(new LiveSpeechEvent.OnlineSpeechOff()));
            window = Open(online);
            Check(HasText(online, "Online speech recognition is off."), "online speech recognition being off is explained");
            Click(ButtonNamed(online, "Open speech settings")!);
            Check(opened.Count == 2 && opened[1] == "ms-settings:privacy-speech", "the button opens the speech privacy page");
            Close(window);

            var none = new LiveCaptureView("", FakeSpeechSession.Blocked(new LiveSpeechEvent.NoMicrophone()));
            window = Open(none);
            Check(HasText(none, "No microphone found.") && ButtonNamed(none, "Try again") is not null && ButtonNamed(none, "Type") is not null, "no microphone is explained, with Try again and Type");
            Close(window);

            var failed = new LiveCaptureView("", new UnavailableSpeechSession("Speech recognition is only available in the Windows app. You can type instead."));
            window = Open(failed);
            Check(HasText(failed, "only available in the Windows app"), "an engine that cannot run shows its reason");
            Close(window);

            // Try again after the person fixed the setting.
            var retry = FakeSpeechSession.Blocked(new LiveSpeechEvent.PermissionDenied());
            var again = new LiveCaptureView("", retry);
            window = Open(again);
            Click(ButtonNamed(again, "Try again")!); Pump();
            Check(retry.Starts == 2, "Try again starts the engine again");
            Close(window);
        }
        finally { SpeechDevices.OpenSettings = saved; }
    }

    static void Dictation()
    {
        Host();
        string? applied = null;
        var speech = new FakeSpeechSession(
            [new LiveSpeechEvent.Listening(), new LiveSpeechEvent.Update(new LiveUpdate.Volatile("call")), new LiveSpeechEvent.Update(new LiveUpdate.Final("call anna", 0, 1))]);
        var view = new VoiceDraftView("Existing line", text => applied = text, speech);
        var window = Open(view);
        Check(HasText(view, "Ready to dictate") && ButtonNamed(view, "Start recording") is not null, "dictation starts ready");
        Check(ButtonNamed(view, "Apply")?.IsEnabled == false, "Apply waits for a transcript");
        Click(ButtonNamed(view, "Start recording")!); Pump();
        Check(view.Session.Phase == VoicePhase.Recording && view.Session.Text == "call anna", "recording fills the transcript: " + view.Session.Text);
        Click(ButtonNamed(view, "Stop recording")!); Pump();
        Check(view.Session.Phase == VoicePhase.Review && ButtonNamed(view, "Apply")?.IsEnabled == true, "stopping moves to review");
        Click(ButtonNamed(view, "Apply")!); Pump();
        Check(applied == "Existing line\ncall anna", "Apply adds the transcript on its own line: " + applied);
        Close(window);

        var cancelled = new VoiceDraftView("Keep me", t => applied = t, new FakeSpeechSession([new LiveSpeechEvent.PermissionDenied()]));
        window = Open(cancelled);
        applied = null;
        Click(ButtonNamed(cancelled, "Start recording")!); Pump();
        Check(HasText(cancelled, "Microphone access is off") && ButtonNamed(cancelled, "Open settings") is not null, "dictation explains denied microphone access and offers the settings page");
        Click(ButtonNamed(cancelled, "Cancel")!); Pump();
        Check(applied is null, "Cancel leaves the original text alone");
        Close(window);
    }

    static void EntryPoints()
    {
        var host = Host();
        var command = Shell.Commands.Find(c => c.Id == "voice.talk");
        Check(command is { Menu: "Task", Title: "Talk It Out…" } && command.Gesture?.ToString() == "Ctrl+Alt+M", "'Talk It Out…' is a Task menu command with Ctrl+Alt+M: " + command?.Gesture);
        var main = Main(host);
        Check(All<Button>(main).Any(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Talk it out"), "the quick-add composer has the microphone button");
        Close(main);
    }
}
