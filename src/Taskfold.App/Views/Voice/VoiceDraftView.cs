using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using FluentIcons.Common;
using Taskfold.App.Platform;
using Taskfold.App.Views.Rituals;
using Taskfold.Core;

namespace Taskfold.App.Views.Voice;

/// <summary>
/// "Dictate tasks": dictate, correct the transcript, then apply it. Apply adds the transcript to the text you came from (Brain dump or
/// the quick add field) on its own line; saving tasks is a separate step there. Cancel keeps your original text.
/// </summary>
public sealed class VoiceDraftView : RitualView
{
    readonly string _original;
    readonly Action<string> _onApply;
    readonly ISpeechSession? _provided;
    readonly VoiceDraftSession _s;
    ISpeechSession? _speech;
    string _final = "", _volatile = "", _notice = "";
    Guid? _token;
    bool _applied;
    TextBox? _box;
    Button? _apply;

    /// <param name="original">The text dictation will be added to.</param>
    /// <param name="onApply">Receives the combined text.</param>
    /// <param name="speech">The speech engine (a fake in previews and tests); the Windows one when null.</param>
    /// <param name="review">Start in review with this transcript (previews).</param>
    public VoiceDraftView(string original, Action<string> onApply, ISpeechSession? speech = null, string? review = null)
    {
        _original = original; _onApply = onApply; _provided = speech;
        _s = new VoiceDraftSession(new VoiceDraftRequest(VoiceSupport.Workspace, original));
        if (review is not null) { _s.Edit(review); _s.Stop(); }
        DetachedFromVisualTree += (_, _) => Shutdown();
        Start();
    }

    /// <summary>The state behind the screen (tests).</summary>
    internal VoiceDraftSession Session => _s;

    // ---- Recording

    void StartRecording()
    {
        var workspace = VoiceSupport.Workspace;
        if (_s.Begin(workspace) is not { } token) return;
        _token = token; _final = _volatile = ""; _notice = "";
        _speech?.Dispose();
        _speech = _provided ?? SpeechDevices.New();
        Rebuild();
        _ = _speech.StartAsync(null, e => Dispatcher.UIThread.Post(() => OnSpeech(token, e)));
    }

    void OnSpeech(Guid token, LiveSpeechEvent e)
    {
        var workspace = VoiceSupport.Workspace;
        if (!_s.Accepts(token, workspace)) return;
        switch (e)
        {
            case LiveSpeechEvent.Listening: _s.Started(token, workspace); break;
            case LiveSpeechEvent.Update { Value: LiveUpdate.Volatile v }: _volatile = v.Text; Receive(token); break;
            case LiveSpeechEvent.Update { Value: LiveUpdate.Final f }:
                _volatile = ""; _final = _final.Length == 0 ? f.Text : _final + " " + f.Text; Receive(token); break;
            case LiveSpeechEvent.PermissionDenied: Problem("Microphone access is off for Taskfold. Turn on “Let desktop apps access your microphone” in Windows privacy settings.", SpeechErrors.MicrophoneSettingsUri); break;
            case LiveSpeechEvent.OnlineSpeechOff: Problem("Online speech recognition is off. Windows needs it to turn dictation into text. Turn it on in privacy settings.", SpeechErrors.OnlineSpeechSettingsUri); break;
            case LiveSpeechEvent.NoMicrophone: Problem("No microphone found. Connect one, or check that it’s turned on in Windows sound settings.", null); break;
            case LiveSpeechEvent.Failed failed: Problem(failed.Message, null); break;
            case LiveSpeechEvent.Ended: _s.Stop(); break;
        }
        Rebuild();
    }

    void Receive(Guid token) => _s.Receive(string.Join(" ", new[] { _final, _volatile }.Where(s => s.Length > 0)), token, VoiceSupport.Workspace);

    string? _settingsUri;
    void Problem(string message, string? settingsUri)
    {
        _notice = message; _settingsUri = settingsUri;
        _s.Stop();
    }

    void StopRecording()
    {
        if (!_s.Busy) return;
        if (_s.Phase == VoicePhase.Authorizing) { _speech?.Cancel(); _s.Stop(); }
        else { _s.Finishing(); _ = _speech?.FinishAsync(); }
        Rebuild();
    }

    void Shutdown()
    {
        _s.Close();
        try { _speech?.Cancel(); _speech?.Dispose(); } catch (Exception) { }
    }

    void Cancel() { Shutdown(); Close(); }

    void Apply()
    {
        try
        {
            _onApply(_s.Applying(_original, _s.Request, VoiceSupport.Workspace));
            _applied = true; Shutdown(); Close();
        }
        catch (VoiceDraftFailure e) { _notice = e.Message; Rebuild(); }
    }

    protected override void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Cancel(); e.Handled = true; }
    }

    // ---- Drawing

    string Status => _s.Phase switch
    {
        VoicePhase.Ready => "Ready to dictate",
        VoicePhase.Authorizing => "Waiting for the microphone…",
        VoicePhase.Recording => "Listening",
        VoicePhase.Finishing => "Microphone off",
        VoicePhase.Review => "Review your transcript",
        _ => "Draft closed",
    };

    protected override Control Build()
    {
        var header = Kit.Header("Dictate tasks", null, null);
        var stack = Kit.Stack(14);
        stack.Children.Add(Kit.Row(8, Kit.Icon(_s.Phase == VoicePhase.Recording ? Symbol.Mic : Symbol.MicOff, 18, _s.Phase == VoicePhase.Recording ? "Crimson" : "TextSecondary"), Kit.Text(Status, "inspectorTitle")));
        stack.Children.Add(Kit.Text("Dictate, correct the transcript, then review the tasks before saving. Windows turns your speech into text with its online speech recognition.", "note"));
        if (_s.Phase == VoicePhase.Finishing) stack.Children.Add(Kit.Text("Finishing transcription…", "meta").Ink("TextSecondary"));
        else if (_s.Busy) stack.Children.Add(Kit.Btn(_s.Phase == VoicePhase.Authorizing ? "Cancel request" : "Stop recording", StopRecording, "quiet", Symbol.Stop));
        else stack.Children.Add(Kit.Btn(_s.Text.Length == 0 ? "Start recording" : "Record another line", StartRecording, "primary", Symbol.Mic, enabled: !_applied && _s.Phase != VoicePhase.Closed));
        if (_notice.Length > 0)
        {
            stack.Children.Add(Kit.Text(_notice, "meta").Ink("TextSecondary"));
            if (_settingsUri is { } uri) stack.Children.Add(Kit.Btn("Open settings", () => SpeechDevices.OpenSettings(uri), "quiet"));
        }
        stack.Children.Add(Kit.Text("Each recording adds a line; you can also split the text below.", "meta").Ink("TextSecondary"));
        stack.Children.Add(Kit.Section("Transcript"));
        _box = new TextBox
        {
            Text = _s.Text, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, MinHeight = 160, IsEnabled = !_s.Busy && !_applied,
            Watermark = "Your words appear here",
        };
        Avalonia.Automation.AutomationProperties.SetName(_box, "Transcript");
        _box.TextChanged += (_, _) =>
        {
            try { _s.Edit(_box.Text ?? ""); if (_apply is not null) _apply.IsEnabled = !_applied && !_s.Busy && _s.Text.Trim().Length > 0; _notice = _notice.StartsWith("Keep the draft", StringComparison.Ordinal) ? "" : _notice; }
            catch (VoiceDraftFailure e) { _notice = e.Message; }
        };
        stack.Children.Add(_box);
        stack.Children.Add(Kit.Text("Apply adds this text to your draft. Cancel keeps your original text.", "meta").Ink("TextSecondary"));

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        footer.Children.Add(Kit.Btn("Cancel", Cancel));
        var apply = _apply = Kit.Btn("Apply", Apply, "primary", null, enabled: !_applied && !_s.Busy && _s.Phase != VoicePhase.Closed && _s.Text.Trim().Length > 0);
        Avalonia.Automation.AutomationProperties.SetName(apply, "Apply transcript to draft");
        Grid.SetColumn(apply, 2); footer.Children.Add(apply);
        return Kit.Frame(header, stack, footer, 560);
    }
}
