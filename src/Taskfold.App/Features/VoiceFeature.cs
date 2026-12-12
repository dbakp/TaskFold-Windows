using System;
using Taskfold.App.Services;
using Taskfold.App.Views.Voice;

namespace Taskfold.App.Features;

/// <summary>
/// Voice capture. "Talk it out" (live capture of several tasks) is a command in the Task menu and the command bar, and the microphone in
/// the quick-add composer; "Dictate tasks" fills a draft (Brain dump, the composer) from speech.
/// </summary>
public static class VoiceFeature
{
    public static void Register()
        => Shell.Add("voice.talk", "Talk it out…", "Task", "Ctrl+Alt+M", () => OpenLiveCapture(), separator: true);

    /// <summary>Opens the live capture sheet; tasks without a project of their own go to <paramref name="project"/> (Inbox when empty).</summary>
    public static void OpenLiveCapture(string project = "")
        => _ = Shell.ShowDialogAsync(new LiveCaptureView(project), "Talk it out", 520, 640);

    /// <summary>Opens dictation over <paramref name="original"/>; <paramref name="apply"/> receives the text with the transcript added.</summary>
    public static void OpenDictation(string original, Action<string> apply)
        => _ = Shell.ShowDialogAsync(new VoiceDraftView(original, apply), "Dictate tasks", 640, 620);
}
