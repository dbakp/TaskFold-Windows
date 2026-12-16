using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;
using Taskfold.Core;

using AvCalendar = Avalonia.Controls.Calendar;

namespace Taskfold.App.Controls;

/// <summary>
/// The chip bar of a quick-add composer (the Mac's TaskCapturePanel token row). Each recognised word is a tinted chip whose "x" declines it
/// (the words stay in the title as plain text); date, priority, labels and reminder chips open a picker, and a value picked by hand wins over a
/// parsed one. The bar owns the decisions (<see cref="QuickComposer"/>), the parse of the typed text and the live highlight in the title field,
/// so a surface only reads <see cref="Effective"/>, <see cref="Disabled"/> and <see cref="Task"/> when it adds.
/// </summary>
public sealed class ComposerChips : UserControl
{
    readonly TextBox _box;
    readonly Func<JsonObject?> _defaults;
    readonly Func<IEnumerable<string>>? _extraDisabled;
    readonly WrapPanel _wrap = new() { Orientation = Orientation.Horizontal };
    int _picking;
    bool _stale;
    readonly Dictionary<string, Control> _anchors = new();
    Button? _more;

    /// <summary>What the person declined and picked by hand.</summary>
    public QuickComposer State { get; } = new();
    /// <summary>The completion popup of the title field (a host leaves Up/Down/Enter/Esc to it while it shows).</summary>
    public QuickCompletionPopup Completion { get; }
    /// <summary>The live highlight in the title field.</summary>
    public QuickHighlight Highlight { get; }
    /// <summary>The parse of the typed text now (null when there is nothing to parse).</summary>
    public QuickEntry? Entry { get; private set; }
    /// <summary>The task as it will be saved: the surface's defaults, the hand-picked values and the parsed words.</summary>
    public JsonObject Effective { get; private set; } = new();
    /// <summary>The chips as last built (tests read them).</summary>
    public IReadOnlyList<ComposerChip> Chips { get; private set; } = [];
    /// <summary>True while a picker is open (a window that closes when it loses focus must wait).</summary>
    public bool IsPicking => _picking > 0;
    /// <summary>Raised after every refresh (the footer reads the destination).</summary>
    public event Action? Updated;
    /// <summary>Raised by "Brain dump" (the menu item or Ctrl+Shift+B) with the draft text and the project it would go to ("" for Inbox); the host closes itself and opens the Brain dump.</summary>
    public event Action<string, string>? BrainDumpRequested;

    /// <summary>The more button (tests click it).</summary>
    public Button? MoreButton => _more;
    /// <summary>The "more" menu while open, and the picker body of the last flyout opened (tests read them).</summary>
    internal MenuFlyout? MoreMenu { get; private set; }
    internal Control? PickerBody { get; private set; }
    internal bool PickerIsOpen { get; private set; }

    /// <param name="box">The title field the words are typed in.</param>
    /// <param name="defaults">What the surface implies for a new task (project, day, parent, labels).</param>
    /// <param name="extraDisabled">Parser groups the surface never reads (a subtask keeps its parent's project).</param>
    public ComposerChips(TextBox box, Func<JsonObject?> defaults, Func<IEnumerable<string>>? extraDisabled = null)
    {
        _box = box; _defaults = defaults; _extraDisabled = extraDisabled;
        Content = _wrap;
        Completion = QuickCompletionPopup.Attach(box, () => Task.Str("project_id"), declines: State, extraDisabled: _extraDisabled);
        Highlight = QuickHighlight.Attach(box, (Func<string, QuickEntry?>)ParseFor, State);
        box.TextChanged += (_, _) => Refresh();
        // The Mac's Shift+Cmd+B: hand the draft to a Brain dump.
        box.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.B && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && !e.Handled) { e.Handled = true; RequestBrainDump(); }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        State.Changed += () => { Highlight.Recompute(); Refresh(); };
        Refresh();
    }

    /// <summary>The surface's defaults with the hand-picked values over them.</summary>
    public JsonObject Task => State.Defaults(_defaults());

    /// <summary>The parser groups to leave alone: declined, replaced by a picked value, and the surface's own.</summary>
    public ISet<string> Disabled => State.Disabled(_extraDisabled?.Invoke());

    QuickEntry? ParseFor(string text)
    {
        if (AppHost.Current is null || TaskActions.Current is null) return null;
        var task = Task;
        return TaskActions.Current.Parse(text, task.Str("project_id"), Disabled, task);
    }

    /// <summary>Parses the text again and rebuilds the chips (held back while a picker is open, so the picker stays where it is).</summary>
    public void Refresh()
    {
        var text = _box.Text ?? "";
        if (text.Trim().Length == 0) State.ClearDeclined();
        QuickEntry? entry = null;
        try { entry = ParseFor(text); } catch (Exception) { /* no chips */ }
        Entry = entry;
        var task = Task;
        Effective = entry?.FieldPreview(task) ?? task;
        if (entry is null || AppHost.Current is not { } host) { Chips = []; _wrap.Children.Clear(); Updated?.Invoke(); return; }
        Chips = QuickComposerChips.Build(entry, Effective, State, host.Rows("labels").ToList(), host.Today, host.Rows("projects").ToList(), host.Rows("sections").ToList());
        if (_picking > 0) _stale = true; else Rebuild();
        Updated?.Invoke();
    }

    void Rebuild()
    {
        _stale = false;
        _wrap.Children.Clear();
        _anchors.Clear();
        foreach (var chip in Chips) _wrap.Children.Add(View(chip));
        _wrap.Children.Add(MoreChip());
    }

    /// <summary>Hands the draft to a Brain dump (the project it would go to travels along).</summary>
    public void RequestBrainDump() => BrainDumpRequested?.Invoke(_box.Text ?? "", Effective.Str("project_id") ?? "");

    // ---- Chip views ----

    static IBrush Tint(ComposerChip chip)
    {
        var key = chip.Role switch
        {
            "date" or "reminder" => "Info",
            "deadline" => "Warning", "deadline-late" => "Crimson",
            "project" => "Success",
            "label" => "Warning",
            "priority" => chip.Priority is >= 1 and <= 4 ? "Priority" + chip.Priority : "TextSecondary",
            _ => "TextSecondary",
        };
        return K.Brush(key);
    }

    static Symbol IconFor(ComposerChip chip) => chip.Kind switch
    {
        "date" => Symbol.Calendar, "priority" => Symbol.Flag, "label" => Symbol.Tag, "reminder" => Symbol.Alert, "project" => Symbol.Folder, "section" => Symbol.TextBulletListSquare, "person" => Symbol.Person,
        "deadline" => Symbol.CalendarClock, "estimate" => Symbol.Timer,
        _ => chip.Role == "date" ? Symbol.Clock : Symbol.Sparkle,
    };

    Control View(ComposerChip chip)
    {
        var tint = Tint(chip);
        var color = ((ISolidColorBrush)tint).Color;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new SymbolIcon { Symbol = IconFor(chip), FontSize = 13, Foreground = chip.IsSet ? tint : K.Brush("TextSecondary"), IconVariant = chip.IsSet && chip.Kind == "priority" ? IconVariant.Filled : IconVariant.Regular });
        row.Children.Add(new TextBlock { Text = chip.Text, FontSize = 12, Foreground = chip.IsSet ? K.Brush("TextPrimary") : K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
        var body = new Button { Content = row, Padding = new Thickness(8, 3, chip.CanRemove ? 4 : 8, 3), Cursor = new Cursor(StandardCursorType.Hand), MinHeight = 24 };
        body.Classes.Add("ghost");
        AutomationProperties.SetName(body, chip.IsSet ? Aria(chip) : "Add " + chip.Text.ToLowerInvariant());
        AutomationProperties.SetAutomationId(body, "chip-" + chip.Id);
        if (chip.Kind is "date" or "priority" or "label" or "reminder" or "project" or "section" or "deadline" or "estimate") body.Click += (_, _) => Open(chip.Kind, body);
        else body.IsHitTestVisible = false;
        _anchors[chip.Kind] = body;

        var inner = new StackPanel { Orientation = Orientation.Horizontal };
        inner.Children.Add(body);
        if (chip.CanRemove)
        {
            var x = new Button { Content = new SymbolIcon { Symbol = Symbol.Dismiss, FontSize = 9 }, Width = 18, Height = 18, Padding = new Thickness(0), CornerRadius = new CornerRadius(9), Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center, Cursor = new Cursor(StandardCursorType.Hand) };
            x.Classes.Add("ghost");
            ToolTip.SetTip(x, chip.RemoveHint);
            AutomationProperties.SetName(x, chip.RemoveHint);
            AutomationProperties.SetAutomationId(x, "decline-" + chip.Id);
            x.Click += (_, _) => Remove(chip);
            inner.Children.Add(x);
        }
        return new Border
        {
            Child = inner, CornerRadius = new CornerRadius(6), Margin = new Thickness(0, 0, 6, 6),
            Background = chip.IsSet ? new SolidColorBrush(color, 0.14) : Brushes.Transparent,
            BorderBrush = chip.IsSet ? null : K.Brush("Separator"), BorderThickness = chip.IsSet ? new Thickness(0) : new Thickness(1),
        };
    }

    static string Aria(ComposerChip chip) => chip.Kind switch
    {
        "date" => "Date, " + chip.Text, "priority" => "Priority, " + chip.Text, "label" => "Label, " + chip.Text, "reminder" => "Reminder, " + chip.Text,
        "project" => "Project, " + chip.Text, "section" => "Section, " + chip.Text, "person" => "Assigned to " + chip.Text,
        "deadline" => chip.Text, "estimate" => "Estimate, " + chip.Text, _ => chip.Text,
    };

    /// <summary>The "x": a typed word is declined (it stays in the title), a hand-picked value is taken back.</summary>
    public void Remove(ComposerChip chip)
    {
        if (chip.Parsed) State.Decline(chip.DeclineGroups);
        else if (chip.Kind == "label" && chip.Id.StartsWith("label:", StringComparison.Ordinal) && State.Manual["labels"] is JsonArray labels)
        {
            var id = chip.Id["label:".Length..];
            var left = new JsonArray();
            foreach (var l in labels) if (Row.TextOf(l) != id) left.Add(l?.DeepClone());
            if (left.Count == 0) State.Clear(["labels"]); else State.Set(new JsonObject { ["labels"] = left });
        }
        else State.Clear(chip.ClearFields);
        ReturnToText();
    }

    void ReturnToText()
    {
        _box.Focus();
        _box.CaretIndex = (_box.Text ?? "").Length;
    }

    // ---- Pickers ----

    // ---- The more menu: reminder, deadline, estimate, repeat (the Mac's ellipsis chip) ----

    Control MoreChip()
    {
        var button = new Button
        {
            Content = new SymbolIcon { Symbol = Symbol.MoreHorizontal, FontSize = 14, Foreground = K.Brush("TextSecondary") },
            Padding = new Thickness(8, 3), MinHeight = 24, Margin = new Thickness(0, 0, 6, 6), CornerRadius = new CornerRadius(6),
            BorderBrush = K.Brush("Separator"), BorderThickness = new Thickness(1), Cursor = new Cursor(StandardCursorType.Hand), Name = "ComposerMore",
        };
        button.Classes.Add("ghost");
        ToolTip.SetTip(button, "More: reminder, deadline, estimate, repeat");
        AutomationProperties.SetName(button, "Add property");
        AutomationProperties.SetAutomationId(button, "chip-more");
        button.Click += (_, _) => OpenMoreMenu(button);
        _more = button;
        return button;
    }

    /// <summary>The menu's entries as (name, action), for the current task: a property already set is not offered again (Repeat stays, to edit the rule).</summary>
    void OpenMoreMenu(Control anchor)
    {
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        MenuItem Item(string text, Symbol icon, Action run, string? gesture = null)
        {
            var item = new MenuItem { Header = text, Icon = new SymbolIcon { Symbol = icon } };
            if (gesture is not null) item.InputGesture = KeyGesture.Parse(gesture);
            item.Click += (_, _) => run();
            return item;
        }
        menu.Items.Add(Item("Reminder", Symbol.Alert, OpenReminder));
        if (string.IsNullOrEmpty(Effective.Str("deadline_date"))) menu.Items.Add(Item("Deadline", Symbol.CalendarClock, () => AddThenPick("deadline", new JsonObject { ["deadline_date"] = Wire.Day(AppHost.Current.Today) })));
        if (Effective.Int("duration_minutes", 0) <= 0) menu.Items.Add(Item("Estimate", Symbol.Timer, () => AddThenPick("estimate", new JsonObject { ["duration_minutes"] = 30 })));
        menu.Items.Add(Item(Effective.Bool("is_recurring") ? "Edit repeat" : "Repeat", Symbol.ArrowRepeatAll, () => Open("repeat", anchor)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Brain dump…", Symbol.Brain, RequestBrainDump, "Ctrl+Shift+B"));
        MoreMenu = menu;
        menu.Opened += (_, _) => { _picking++; Completion.Dismiss(); };
        menu.Closed += (_, _) => { MoreMenu = null; PickerClosed(); };
        menu.ShowAt(anchor);
    }

    /// <summary>Gives the new property a starting value, then opens its picker on the chip that appeared (the Mac does the same).</summary>
    void AddThenPick(string kind, JsonObject start)
    {
        State.Set(start);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => Open(kind, _anchors.TryGetValue(kind, out var chip) ? chip : (Control?)_more ?? this), Avalonia.Threading.DispatcherPriority.Input);
    }

    void Open(string kind, Control anchor)
    {
        if (kind == "reminder") { OpenReminder(); return; }
        var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedLeft, ShowMode = FlyoutShowMode.Standard };
        var body = new Border { Padding = new Thickness(4), Width = kind is "date" ? 316 : kind is "deadline" ? 316 : kind == "repeat" ? 340 : 260 };
        void Fill() => body.Child = kind switch
        {
            "date" => DatePicker(flyout), "priority" => PriorityPicker(flyout), "project" => ProjectPicker(flyout), "section" => SectionPicker(flyout),
            "deadline" => DeadlinePicker(flyout), "estimate" => EstimatePicker(flyout), "repeat" => RepeatPicker(Fill), _ => LabelPicker(Fill),
        };
        Fill();
        flyout.Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 560 };
        flyout.Opened += (_, _) => { _picking++; PickerIsOpen = true; Completion.Dismiss(); };
        flyout.Closed += (_, _) => { PickerIsOpen = false; PickerClosed(); };
        PickerBody = body;
        flyout.ShowAt(anchor);
    }

    void PickerClosed()
    {
        _picking = Math.Max(0, _picking - 1);
        if (_picking == 0 && _stale) Rebuild();
        ReturnToText();
    }

    static Button Option(Symbol icon, IBrush? tone, string text, string trailing, bool selected, Action click, bool enabled = true)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("26,*,Auto") };
        grid.Children.Add(new SymbolIcon { Symbol = icon, FontSize = 15, Foreground = tone ?? K.Brush("TextSecondary"), HorizontalAlignment = HorizontalAlignment.Left });
        var t = K.Text(text, null, wrap: false); Grid.SetColumn(t, 1); grid.Children.Add(t);
        if (selected) { var tick = new SymbolIcon { Symbol = Symbol.Checkmark, FontSize = 14, Foreground = K.Brush("Accent") }; Grid.SetColumn(tick, 2); grid.Children.Add(tick); }
        else if (trailing.Length > 0) { var r = K.Text(trailing, "note", wrap: false); Grid.SetColumn(r, 2); grid.Children.Add(r); }
        var button = new Button { Content = grid, IsEnabled = enabled };
        button.Classes.Add("pick");
        button.Click += (_, _) => click();
        return button;
    }

    Control DatePicker(Flyout flyout)
    {
        var host = AppHost.Current;
        var today = host.Today;
        var current = Wire.ParseDay(Effective.Str("due_date"));
        var panel = K.Stack(4);
        void Day(Symbol icon, string name, DateOnly? day)
        {
            if (day is not { } d) return;
            panel.Children.Add(Option(icon, null, name, d.ToString("ddd", System.Globalization.CultureInfo.CurrentCulture), false, () => { flyout.Hide(); State.Set(new JsonObject { ["due_date"] = Wire.Day(d) }); }));
        }
        Day(Symbol.Calendar, "Today", today);
        Day(Symbol.WeatherSunny, "Tomorrow", today.AddDays(1));
        Day(Symbol.HomeEmpty, "This weekend", TaskActions.Current.DateWordDay("this weekend"));
        Day(Symbol.ArrowRedo, "Next week", TaskActions.Current.DateWordDay("next week"));
        panel.Children.Add(Option(Symbol.Prohibited, null, "No date", "", false, () => { flyout.Hide(); State.Set(new JsonObject { ["due_date"] = null, ["due_time"] = null }); }, current is not null));
        panel.Children.Add(K.Divider());
        var calendar = new AvCalendar { HorizontalAlignment = HorizontalAlignment.Center };
        if (current is { } c) { calendar.SelectedDate = c.ToDateTime(TimeOnly.MinValue); calendar.DisplayDate = c.ToDateTime(TimeOnly.MinValue); }
        calendar.SelectedDatesChanged += (_, _) =>
        {
            if (calendar.SelectedDate is { } picked) { flyout.Hide(); State.Set(new JsonObject { ["due_date"] = Wire.Day(DateOnly.FromDateTime(picked)) }); }
        };
        panel.Children.Add(new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Child = calendar });
        return panel;
    }

    /// <summary>Inbox and every project that is not archived; picking one is a hand-picked project (the typed #words, if any, stay as text).</summary>
    Control ProjectPicker(Flyout flyout)
    {
        var panel = K.Stack(2);
        var current = Effective.Str("project_id") ?? "";
        void Pick(string? id) { flyout.Hide(); State.Set(new JsonObject { ["project_id"] = id, ["section_id"] = null }); }
        panel.Children.Add(Option(Symbol.MailInbox, null, "Inbox", "", current.Length == 0, () => Pick(null)));
        foreach (var p in AppHost.Current.Rows("projects").Where(p => !p.Bool("is_archived")).OrderBy(p => p.StrOr("name"), StringComparer.CurrentCultureIgnoreCase))
        {
            var id = p.Id();
            panel.Children.Add(Option(Symbol.Folder, K.Brush("Success"), p.StrOr("name", "Project"), "", id == current, () => Pick(id)));
        }
        return panel;
    }

    /// <summary>The sections of the project the task goes to, and "No section".</summary>
    Control SectionPicker(Flyout flyout)
    {
        var panel = K.Stack(2);
        var project = Effective.Str("project_id") ?? "";
        var current = Effective.Str("section_id") ?? "";
        panel.Children.Add(Option(Symbol.Prohibited, null, "No section", "", current.Length == 0, () => { flyout.Hide(); State.Set(new JsonObject { ["section_id"] = null }); }));
        foreach (var x in AppHost.Current.Rows("sections").Where(x => x.StrOr("project_id") == project).OrderBy(x => x.StrOr("name"), StringComparer.CurrentCultureIgnoreCase))
        {
            var id = x.Id();
            panel.Children.Add(Option(Symbol.TextBulletListSquare, K.Brush("Success"), x.StrOr("name", "Section"), "", id == current, () => { flyout.Hide(); State.Set(new JsonObject { ["section_id"] = id }); }));
        }
        return panel;
    }

    /// <summary>A calendar for "must be done by", and a way to take the deadline back.</summary>
    Control DeadlinePicker(Flyout flyout)
    {
        var panel = K.Stack(6, K.Text("Must be done by", null, weight: Avalonia.Media.FontWeight.SemiBold));
        var calendar = new AvCalendar { HorizontalAlignment = HorizontalAlignment.Center };
        if (Wire.ParseDay(Effective.Str("deadline_date")) is { } d) { calendar.SelectedDate = d.ToDateTime(TimeOnly.MinValue); calendar.DisplayDate = d.ToDateTime(TimeOnly.MinValue); }
        calendar.SelectedDatesChanged += (_, _) =>
        {
            if (calendar.SelectedDate is { } picked) { flyout.Hide(); State.Set(new JsonObject { ["deadline_date"] = Wire.Day(DateOnly.FromDateTime(picked)) }); }
        };
        panel.Children.Add(new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Child = calendar });
        var remove = K.Btn("Remove deadline", () => { flyout.Hide(); State.Clear(["deadline_date"]); });
        remove.Foreground = K.Brush("Crimson"); remove.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(remove);
        return panel;
    }

    /// <summary>Quick lengths, a minutes box, and a way to take the estimate back.</summary>
    Control EstimatePicker(Flyout flyout)
    {
        var panel = K.Stack(8, K.Text("Time estimate", null, weight: Avalonia.Media.FontWeight.SemiBold));
        var quick = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var m in new[] { 15, 30, 60, 120 })
        {
            var b = K.Btn(K.Minutes(m), () => { flyout.Hide(); State.Set(new JsonObject { ["duration_minutes"] = m }); });
            b.Margin = new Thickness(0, 0, 6, 6); quick.Children.Add(b);
        }
        panel.Children.Add(quick);
        var box = new NumericUpDown { Minimum = 1, Maximum = 10080, Increment = 5, FormatString = "0", Value = Math.Max(1, Effective.Int("duration_minutes", 30)), HorizontalAlignment = HorizontalAlignment.Left, Width = 140 };
        box.ValueChanged += (_, e) => { if (e.NewValue is { } v && (int)v != Effective.Int("duration_minutes", 0)) State.Set(new JsonObject { ["duration_minutes"] = (int)v }); };
        panel.Children.Add(K.Split(K.Text("Minutes", "note"), box));
        var remove = K.Btn("Remove estimate", () => { flyout.Hide(); State.Clear(["duration_minutes"]); });
        remove.Foreground = K.Brush("Crimson"); remove.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(remove);
        return panel;
    }

    /// <summary>The repeat editor the task card uses; what it changes is picked by hand for the new task.</summary>
    Control RepeatPicker(Action refill)
    {
        var host = AppHost.Current;
        return RepeatFields.Build(Effective.Clone(), () => Effective, (fields, _) => { State.Set(fields); refill(); }, host.Today, host.ZoneId);
    }

    Control PriorityPicker(Flyout flyout)
    {
        var panel = K.Stack(2);
        var current = Effective.Int("priority", 4);
        for (var n = 1; n <= 4; n++)
        {
            var level = n;
            panel.Children.Add(Option(Symbol.Flag, level == 4 ? null : K.Brush("Priority" + level), level == 4 ? "No priority" : "Priority " + level, "", current == level,
                () => { flyout.Hide(); State.Set(new JsonObject { ["priority"] = level }); }));
        }
        return panel;
    }

    Control LabelPicker(Action refill)
    {
        var host = AppHost.Current;
        var labels = host.Rows("labels").OrderBy(l => l.StrOr("name"), StringComparer.CurrentCultureIgnoreCase).ToList();
        var panel = K.Stack(2);
        if (labels.Count == 0) { panel.Children.Add(K.Text("No labels yet. Type @name to add one.", "note")); return panel; }
        var chosen = (State.Manual["labels"] as JsonArray ?? _defaults()?["labels"] as JsonArray ?? new JsonArray()).Select(Row.TextOf).ToHashSet();
        foreach (var label in labels)
        {
            var id = label.Id();
            var on = chosen.Contains(id);
            panel.Children.Add(Option(on ? Symbol.Tag : Symbol.Tag, on ? K.Brush("Warning") : null, label.StrOr("name"), "", on, () =>
            {
                var next = new JsonArray();
                foreach (var existing in chosen) if (existing != id) next.Add(existing);
                if (!on) next.Add(id);
                State.Set(new JsonObject { ["labels"] = next });
                refill();
            }));
        }
        return panel;
    }

    void OpenReminder()
    {
        var host = AppHost.Current;
        var temp = new JsonObject { ["reminder_specs"] = State.Manual["reminder_specs"]?.DeepClone() };
        Window? dialog = null;
        var sheet = new Views.Detail.ReminderSheet(ReminderDraft.New(host.Zone, DateTimeOffset.Now), host.Zone, saved =>
        {
            var copy = temp.Clone();
            if (ReminderDraft.Apply(saved, copy, null) is { } refused) return System.Threading.Tasks.Task.FromResult<string?>(refused);
            State.Set(new JsonObject { ["reminder_specs"] = copy["reminder_specs"]?.DeepClone() });
            dialog?.Close();
            return System.Threading.Tasks.Task.FromResult<string?>(null);
        });
        dialog = Shell.CreateDialog(sheet, "Add reminder", 520, 640);
        _picking++;
        Completion.Dismiss();
        void Done() { _picking = Math.Max(0, _picking - 1); if (_picking == 0 && _stale) Rebuild(); ReturnToText(); }
        if (TopLevel.GetTopLevel(this) is Window owner) _ = Show(dialog, owner, Done);
        else { dialog.Closed += (_, _) => Done(); dialog.Show(); }
    }

    static async System.Threading.Tasks.Task Show(Window dialog, Window owner, Action done)
    {
        try { await dialog.ShowDialog(owner); }
        finally { done(); }
    }
}
