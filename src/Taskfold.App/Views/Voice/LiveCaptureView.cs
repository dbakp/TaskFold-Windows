using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Common;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views.Rituals;
using Taskfold.Core;

namespace Taskfold.App.Views.Voice;

/// <summary>
/// "Talk it out": say your tasks and they appear as cards. The speech engine (<see cref="ISpeechSession"/>) feeds a
/// <see cref="LiveCaptureSession"/>, which splits the transcript at pauses and cue words ("and also"); every phrase is read by the ordinary
/// Quick Add parser. Nothing is saved until "Add N tasks", which is one undo group. When listening cannot start (microphone access off,
/// online speech recognition off, no microphone) the sheet says so and offers the Windows settings page or typing instead.
/// </summary>
public sealed class LiveCaptureView : RitualView
{
    /// <summary>Opens Brain dump with the spoken text ("Type instead"). Tests replace it.</summary>
    public static Action<string, string> OpenBrainDump { get; set; } = (text, project) =>
        Dispatcher.UIThread.Post(() => _ = Shell.ShowDialogAsync(new BrainDumpView(text, project: project), "Brain dump", 880, 680));

    readonly string _project;
    readonly ISpeechSession? _provided;
    readonly Func<DateTimeOffset> _now;
    readonly LiveCaptureSession _s;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    ISpeechSession? _speech;
    bool _started, _closed, _saving;
    string? _error;

    /// <param name="project">Where the tasks go when a phrase names no project (Inbox when empty).</param>
    /// <param name="speech">The speech engine; the Windows one when null (previews and tests pass a fake).</param>
    /// <param name="clock">Time source (tests).</param>
    public LiveCaptureView(string project = "", ISpeechSession? speech = null, Func<DateTimeOffset>? clock = null)
    {
        _project = project; _provided = speech; _now = clock ?? (() => DateTimeOffset.UtcNow);
        _s = new LiveCaptureSession(text => VoiceSupport.Parse(text, _project), _now());
        _timer.Tick += (_, _) => OnTick();
        AttachedToVisualTree += (_, _) => Begin();
        DetachedFromVisualTree += (_, _) => Shutdown();
        Start();
    }

    /// <summary>Presses Stop (previews).</summary>
    internal void StopNow() => StopListening();

    /// <summary>The state behind the sheet (tests).</summary>
    internal LiveCaptureSession Session => _s;

    string Destination => RitualData.Project(_project)?.StrOr("name") ?? "Inbox";

    // ---- Listening

    void Begin()
    {
        if (_started || _closed) return;
        _started = true;
        _speech = _provided ?? SpeechDevices.New();
        _timer.Start();
        _ = _speech.StartAsync(null, OnSpeech);
    }

    void OnSpeech(LiveSpeechEvent e) => Dispatcher.UIThread.Post(() =>
    {
        if (_closed) return;
        _s.Handle(e, _now());
        if (_s.Phase is LiveCapturePhase.Review or LiveCapturePhase.Blocked) _timer.Stop();
        Rebuild();
    });

    void OnTick()
    {
        var before = (_s.Phase, _s.SilenceHint);
        if (_s.Tick(_now())) StopListening();
        else if (before != (_s.Phase, _s.SilenceHint)) Rebuild();
        if (_s.Phase is LiveCapturePhase.Review or LiveCapturePhase.Blocked) _timer.Stop();
    }

    void StopListening()
    {
        if (_s.Phase != LiveCapturePhase.Listening) return;
        _s.Stop(_now());
        _ = _speech?.FinishAsync();
        Rebuild();
    }

    void Retry()
    {
        _speech?.Dispose(); _speech = null; _started = false; _error = null;
        _s.Restart(_now());
        Rebuild();
        Begin();
    }

    void Shutdown()
    {
        _closed = true; _timer.Stop();
        try { _speech?.Cancel(); _speech?.Dispose(); } catch (Exception) { }
    }

    void CloseSheet() { Shutdown(); Close(); }

    void TypeInstead() { var text = _s.TypedText(); var project = _project; CloseSheet(); OpenBrainDump(text, project); }

    void Add()
    {
        if (_saving) return;
        var lines = _s.Committable();
        if (lines.Count == 0) return;
        _saving = true;
        Do(async () =>
        {
            if (!await VoiceSupport.AddAsync(lines, "Add tasks")) { _saving = false; _error = "Your tasks could not be saved. Try again."; return; }
            Toast(BrainDump.Summary(lines.Count).Replace("Add", "Added"));
            CloseSheet();
        });
    }

    protected override void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.Source is not TextBox) { CloseSheet(); e.Handled = true; }
        else if (e.Key == Key.Enter && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            if (_s.Phase == LiveCapturePhase.Listening) StopListening(); else if (_s.Phase == LiveCapturePhase.Review) Add();
            e.Handled = true;
        }
    }

    // ---- Drawing

    protected override Control Build()
    {
        var blocked = _s.Phase == LiveCapturePhase.Blocked;
        var body = blocked ? Blocked() : _s.Phase == LiveCapturePhase.Review ? Review() : Listening();
        return Kit.Frame(Header(), body, Footer(), 520);
    }

    Control Header()
    {
        Control title = _s.Phase switch
        {
            LiveCapturePhase.Review => Kit.Text(_s.Cards.Count == 0 ? "Nothing heard" : $"{_s.IncludedCount} of {_s.Cards.Count} {(_s.Cards.Count == 1 ? "task" : "tasks")}", "contentTitle"),
            LiveCapturePhase.Blocked => Kit.Text("Talk it out", "contentTitle"),
            LiveCapturePhase.Starting => Kit.Text("Starting…", "contentTitle"),
            LiveCapturePhase.Stopping => Kit.Text("Finishing…", "contentTitle"),
            _ => Kit.Row(10, new Avalonia.Controls.Shapes.Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center }.Dyn(Avalonia.Controls.Shapes.Shape.FillProperty, "Crimson"), Kit.Text("Listening", "contentTitle")),
        };
        return title;
    }

    Control Listening()
    {
        var stack = Kit.Stack(12);
        if (_s.Levels.Count > 0) stack.Children.Add(Waveform());
        stack.Children.Add(Kit.Card(Transcript(), 14, "Cell", 14));
        if (_s.SilenceHint) stack.Children.Add(Kit.Text("Still listening… press Stop when you’re done.", "note"));
        stack.Children.Add(Kit.Text("Windows turns your speech into text with its online speech recognition.", "meta").Ink("TextSecondary"));
        stack.Children.Add(Kit.Section(_s.Summary));
        foreach (var (card, i) in _s.Cards.Select((c, i) => (c, i))) stack.Children.Add(CardView(card, i + 1, editable: false));
        if (_s.FormingText is { } forming)
        {
            var view = CardFor(forming, _s.Parse(forming), _s.Cards.Count + 1, false, null, false);
            stack.Children.Add(view);
        }
        return stack;
    }

    Control Transcript()
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 17, MinHeight = 48 };
        if (_s.Transcript.Length == 0)
        {
            text.Text = "Say what you need to do. Pause, or say “and also”, to start the next task.";
            text.Dyn(TextBlock.ForegroundProperty, "TextSecondary");
            return text;
        }
        var final = new Run(_s.FinalText); final.Bind(TextElement.ForegroundProperty, this.GetResourceObservable("TextPrimary"));
        text.Inlines = new InlineCollection { final };
        if (_s.VolatileText.Length > 0)
        {
            var tail = new Run((_s.FinalText.Length > 0 ? " " : "") + _s.VolatileText); tail.Bind(TextElement.ForegroundProperty, this.GetResourceObservable("TextSecondary"));
            text.Inlines.Add(tail);
        }
        return text;
    }

    Control Waveform()
    {
        var bars = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Height = 30, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var level in _s.Levels)
            bars.Children.Add(new Border { Width = 3, Height = Math.Max(3, 28 * Math.Clamp(level, 0, 1)), VerticalAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(2) }.Fill("Accent"));
        return bars;
    }

    Control Review()
    {
        var stack = Kit.Stack(12);
        if (_s.Cards.Count == 0)
        {
            stack.Children.Add(Kit.Text("Nothing was heard. Try again, or type instead.", "note"));
            stack.Children.Add(Kit.Btn("Listen again", Retry, "primary", Symbol.Mic));
        }
        else
        {
            stack.Children.Add(Kit.Text("Split at your pauses and at words like “and also”. Edit any line, or select a circle to leave it out.", "note"));
            foreach (var (card, i) in _s.Cards.Select((c, i) => (c, i))) stack.Children.Add(CardView(card, i + 1, editable: true));
            if (_s.Capture.Omitted > 0) stack.Children.Add(Kit.Text($"{_s.Capture.Omitted} more {(_s.Capture.Omitted == 1 ? "phrase was" : "phrases were")} left out to keep the list to {BrainDump.MaximumTasks}.", "meta").Ink("TextSecondary"));
        }
        return stack;
    }

    Control CardView(LiveProposal card, int position, bool editable)
        => CardFor(card.RawText, card.Parsed, position, card.Dropped, card, editable, card.Spans);

    Control CardFor(string text, BrainDumpParsed parsed, int position, bool dropped, LiveProposal? proposal, bool editable, IReadOnlyList<LiveSpan>? spans = null)
    {
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var forming = proposal is null;
        Control lead = forming ? new Border { Width = 32, Height = 32 } : Kit.RoundCheck(!dropped, () => { _s.ToggleDropped(proposal!.Id); Rebuild(); });
        lead.VerticalAlignment = VerticalAlignment.Top;
        Control content;
        if (editable)
        {
            var edit = new TextBox { Text = text, AcceptsReturn = false, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(4, 6), FontSize = 15, VerticalAlignment = VerticalAlignment.Top, Opacity = dropped ? 0.5 : 1 };
            AutomationProperties(edit, $"Task {position}");
            edit.LostFocus += (_, _) => { if ((edit.Text ?? "") != text) { _s.Edit(proposal!.Id, edit.Text ?? ""); Rebuild(); } };
            edit.KeyDown += (_, e) => { if (e.Key == Key.Enter) { _s.Edit(proposal!.Id, edit.Text ?? ""); Rebuild(); e.Handled = true; } };
            content = edit;
        }
        else content = Highlighted(text, spans ?? [], dropped);
        Grid.SetColumn(content, 1); top.Children.Add(lead); top.Children.Add(content);
        var stack = Kit.Stack(6, top);
        if (!dropped) stack.Children.Add(Chips(parsed, forming));
        else stack.Children.Add(Kit.Text("Won’t be added", "meta").Ink("TextSecondary").Margin34());
        var card = Kit.Card(stack, 10, "Cell", 12);
        if (forming) card.Opacity = 0.6;
        AutomationProperties(card, BrainDump.AccessibilityLabel(position, Math.Max(position, _s.Cards.Count), parsed.Task.StrOr("title"), parsed.Chips) + (dropped ? ", left out" : ""));
        return card;
    }

    static void AutomationProperties(Control control, string name) => Avalonia.Automation.AutomationProperties.SetName(control, name);

    TextBlock Highlighted(string text, IReadOnlyList<LiveSpan> spans, bool dropped)
    {
        var block = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 15, Margin = new Thickness(4, 7), VerticalAlignment = VerticalAlignment.Top };
        var inlines = new InlineCollection(); var at = 0;
        void Plain(string s)
        {
            if (s.Length == 0) return;
            var run = new Run(s) { TextDecorations = dropped ? TextDecorations.Strikethrough : null };
            run.Bind(TextElement.ForegroundProperty, this.GetResourceObservable(dropped ? "TextSecondary" : "TextPrimary"));
            inlines.Add(run);
        }
        foreach (var span in spans.Where(s => s.Start >= at && s.Start + s.Length <= text.Length))
        {
            Plain(text[at..span.Start]);
            var run = new Run(text.Substring(span.Start, span.Length)) { TextDecorations = TextDecorations.Underline };
            run.Bind(TextElement.ForegroundProperty, this.GetResourceObservable("Accent"));
            inlines.Add(run);
            at = span.Start + span.Length;
        }
        Plain(text[at..]);
        block.Inlines = inlines;
        return block;
    }

    /// <summary>A date and its time are one chip ("Tomorrow 9:00"); the destination closes the row.</summary>
    Control Chips(BrainDumpParsed parsed, bool forming)
    {
        var row = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(34, 0, 0, 0) };
        var chips = parsed.Chips;
        var date = chips.FirstOrDefault(c => c.Group == "due_date"); var time = chips.FirstOrDefault(c => c.Group == "due_time");
        if (date is not null) row.Children.Add(Pill(Symbol.Calendar, string.Join(" ", new[] { date.Label, time?.Label }.Where(s => !string.IsNullOrEmpty(s))), "Accent", "AccentTint"));
        foreach (var chip in chips.Where(c => c.Group is not ("due_date" or "due_time" or "project_id")))
        {
            var (symbol, ink, tint) = chip.Group switch
            {
                "priority" => (Symbol.Flag, "Crimson", "CrimsonTint"),
                "recurrence" => (Symbol.ArrowRepeatAll, "Accent", "AccentTint"),
                "planning" => (Symbol.WeatherMoon, "TextPrimary", "ChipFill"),
                "labels" => (Symbol.Tag, "TextSecondary", "ChipFill"),
                "duration_minutes" => (Symbol.Hourglass, "TextSecondary", "ChipFill"),
                _ => (Symbol.Flag, "TextSecondary", "ChipFill"),
            };
            row.Children.Add(Pill(symbol, chip.Label, ink, tint));
        }
        var project = chips.FirstOrDefault(c => c.Group == "project_id");
        row.Children.Add(Pill(Symbol.Folder, project?.Label ?? Destination, "TextPrimary", "ChipFill"));
        foreach (var warning in parsed.Warnings.Take(forming ? 0 : 2)) row.Children.Add(Kit.Text(warning, "meta").Ink("TextSecondary").Margin34());
        return row;
    }

    static Control Pill(Symbol symbol, string label, string ink, string tint)
    {
        var pill = Kit.Pill(Kit.Row(5, Kit.Icon(symbol, 12, ink), Kit.Text(label, "chip").Ink(ink)), tint);
        pill.Margin = new Thickness(0, 0, 6, 4);
        return pill;
    }

    // ---- Blocked

    Control Blocked()
    {
        var stack = Kit.Stack(14);
        void Action(string text, Action run, string kind = "quiet") => stack.Children.Add(Kit.Btn(text, run, kind));
        switch (_s.Block)
        {
            case LiveCaptureBlock.Denied:
                stack.Children.Add(Kit.Text("Microphone access is off for Taskfold.", "inspectorTitle"));
                stack.Children.Add(Kit.Text("Turn on “Let desktop apps access your microphone” in Windows privacy settings, then try again.", "note"));
                stack.Children.Add(Kit.Row(8, Kit.Btn("Open microphone settings", () => SpeechDevices.OpenSettings(SpeechErrors.MicrophoneSettingsUri), "primary"), Kit.Btn("Try again", Retry)));
                break;
            case LiveCaptureBlock.OnlineSpeechOff:
                stack.Children.Add(Kit.Text("Online speech recognition is off.", "inspectorTitle"));
                stack.Children.Add(Kit.Text("Windows needs it to turn dictation into text, and sends what you say to Microsoft to do so. Turn on “Online speech recognition” in privacy settings, then try again.", "note"));
                stack.Children.Add(Kit.Row(8, Kit.Btn("Open speech settings", () => SpeechDevices.OpenSettings(SpeechErrors.OnlineSpeechSettingsUri), "primary"), Kit.Btn("Try again", Retry)));
                break;
            case LiveCaptureBlock.NoMicrophone:
                stack.Children.Add(Kit.Text("No microphone found.", "inspectorTitle"));
                stack.Children.Add(Kit.Text("Connect a microphone, or check that it’s turned on in Windows sound settings, then try again.", "note"));
                stack.Children.Add(Kit.Row(8, Kit.Btn("Try again", Retry, "primary")));
                break;
            default:
                stack.Children.Add(Kit.Text(_s.BlockMessage.Length > 0 ? _s.BlockMessage : "Listening couldn’t start. You can type instead.", "inspectorTitle"));
                stack.Children.Add(Kit.Row(8, Kit.Btn("Try again", Retry, "primary")));
                break;
        }
        return stack;
    }

    // ---- Footer

    Control Footer()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), ColumnSpacing = 8 };
        var cancel = Kit.Btn("Cancel", CloseSheet);
        var type = Kit.Btn("Type", TypeInstead, "quiet", Symbol.Keyboard);
        ToolTip.SetTip(type, "Type instead: the words so far move to the Brain dump text box");
        grid.Children.Add(cancel); Grid.SetColumn(type, 1); grid.Children.Add(type);
        if (_error is not null) { var err = Kit.Text(_error, "meta").Ink("Danger"); err.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(err, 2); grid.Children.Add(err); }
        Control? primary = _s.Phase switch
        {
            LiveCapturePhase.Listening => Kit.Btn("Stop", StopListening, "primary", Symbol.Stop),
            LiveCapturePhase.Starting or LiveCapturePhase.Stopping => Kit.Btn(_s.Phase == LiveCapturePhase.Starting ? "Starting…" : "Finishing…", () => { }, "primary", null, enabled: false),
            LiveCapturePhase.Review => Kit.Btn(_s.AddLabel, Add, "primary", null, enabled: !_saving && _s.IncludedCount > 0),
            _ => null,
        };
        if (primary is not null) { Grid.SetColumn(primary, 3); grid.Children.Add(primary); }
        return grid;
    }
}

static class VoiceControlExtensions
{
    /// <summary>Indents a line to sit under the text of a card (past the circle).</summary>
    public static T Margin34<T>(this T control) where T : Control { control.Margin = new Thickness(34, 0, 0, 0); return control; }
}
