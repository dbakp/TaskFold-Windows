using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Threading;
using Taskfold.App.Platform;
using Taskfold.App.Views.Rituals;
using Taskfold.App.Views.Voice;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>Preview screens of voice capture: the "Talk it out" sheet while listening (with partial text), reviewing, and blocked, and the dictation draft.</summary>
public static class VoicePreviews
{
    static Window Frame(Func<Control> make, double width, double height, Action<Control>? after = null)
    {
        var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
        Fixtures.AddRitualData(host);
        Features.VoiceFeature.Register();
        var zone = host.Zone;
        var at = new DateTimeOffset(host.Today.ToDateTime(new TimeOnly(8, 0)), zone.GetUtcOffset(host.Today.ToDateTime(new TimeOnly(8, 0))));
        RitualData.Clock = () => at;
        var content = make();
        var frame = new Border { Child = content };
        frame.Bind(Border.BackgroundProperty, frame.GetResourceObservable("Ground"));
        var window = new Window { Width = width, Height = height, Content = frame };
        if (after is not null)
        {
            window.Show();
            for (var i = 0; i < 4; i++) Dispatcher.UIThread.RunJobs();
            after(content);
            for (var i = 0; i < 4; i++) Dispatcher.UIThread.RunJobs();
        }
        return window;
    }

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("voice-live-listening", () => Frame(() => new LiveCaptureView("", FakeSpeechSession.Sample(), () => DateTimeOffset.UtcNow), 520, 760));
        yield return ("voice-live-silent", () => Frame(() => new LiveCaptureView("", FakeSpeechSession.Silent(), () => DateTimeOffset.UtcNow), 520, 480));
        yield return ("voice-live-review", () => Frame(() => new LiveCaptureView("", FakeSpeechSession.Sample(), () => DateTimeOffset.UtcNow), 520, 760, c => ((LiveCaptureView)c).StopNow()));
        yield return ("voice-live-denied", () => Frame(() => new LiveCaptureView("", FakeSpeechSession.Blocked(new LiveSpeechEvent.PermissionDenied())), 520, 420));
        yield return ("voice-live-online-off", () => Frame(() => new LiveCaptureView("", FakeSpeechSession.Blocked(new LiveSpeechEvent.OnlineSpeechOff())), 520, 420));
        yield return ("voice-live-no-microphone", () => Frame(() => new LiveCaptureView("", FakeSpeechSession.Blocked(new LiveSpeechEvent.NoMicrophone())), 520, 420));
        yield return ("voice-draft", () => Frame(() => new VoiceDraftView("Pick up the parcel", _ => { }, review: "Call Anna tomorrow p1\nSend the invoice to the Acme team friday"), 640, 620));
        yield return ("voice-draft-ready", () => Frame(() => new VoiceDraftView("", _ => { }), 640, 620));
    }
}
