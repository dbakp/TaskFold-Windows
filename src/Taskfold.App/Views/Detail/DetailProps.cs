using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

using Weight = Avalonia.Media.FontWeight;
using AvCalendar = Avalonia.Controls.Calendar;

namespace Taskfold.App.Views.Detail;

public sealed partial class TaskDetailView
{
    const double LabelColumn = 96;
    /// <summary>The one inset under the title (the ring and the gap beside it): notes, properties and the lists below share the title's text edge.</summary>
    const double PaneIndent = 32;
    static readonly string[] PropertyKeys = ["when", "deadline", "priority", "labels", "reminders", "estimate", "repeat"];

    DateOnly Today => Host.Today;

    // ---- Signature and rows ----

    string PropsSignature(JsonObject task)
    {
        var core = task.Clone();
        foreach (var key in new[] { "title", "description", "comments", "subtasks", "attachments", "waiting_on" }) core.Remove(key);
        var related = string.Join(",", Host.Rows("projects").Select(p => p.Id() + p.StrOr("name"))) + "/" + string.Join(",", Host.Rows("sections").Select(p => p.Id() + p.StrOr("name") + p.Str("project_id")))
            + "/" + string.Join(",", Host.Rows("labels").Select(p => p.Id() + p.StrOr("name"))) + "/" + Spent(task) + "/" + SharedSignature(task) + "/" + TeamSignature(task);
        related += "/delivery" + Host.Settings.Bool(AppSettings.RemindersEnabled, true); // the Reminder row's "Delivery off" badge
        return string.Join(",", _revealed.Order()) + "|" + Host.Today + "|" + core.ToJsonString() + "|" + related;
    }

    int Spent(JsonObject task)
        => Host.Rows("view_orders").FirstOrDefault(r => r.Id() == ActualTime.Key(task.Id())) is { } row ? ActualTime.Seconds(ActualTime.Entries(row, Host.UserId)) : 0;

    // ---- Pickers: every property row opens its own flyout beside the row; the card stays where it is ----

    Section _props = null!;
    Control _propsHost = null!;
    readonly Dictionary<string, Button> _rowButtons = new();
    Flyout? _picker;
    string? _pickerKey, _pickerRequest;
    Func<Control>? _pickerBuild;
    Border? _pickerBody;

    /// <summary>The key of the property whose picker is open ("when", "priority", ...), or null.</summary>
    internal string? OpenPicker => _picker is { IsOpen: true } ? _pickerKey : null;

    /// <summary>True while a property picker is showing.</summary>
    public bool PickerOpen => _picker is { IsOpen: true };

    /// <summary>The picker flyout's content, for the self test.</summary>
    internal Control? PickerContent => _pickerBody;

    /// <summary>The property row of a key (null when it is not shown).</summary>
    internal Button? RowButton(string key) => _rowButtons.TryGetValue(key, out var b) && b.IsVisible ? b : null;

    /// <summary>Closes the open picker (a pick that settles the choice).</summary>
    void ClosePicker() { if (_picker is { IsOpen: true } p) p.Hide(); }

    /// <summary>Esc with a picker open: closes it and says so. A picker opened from the + Add menu does not hold the keyboard, so its own light dismiss never sees the key.</summary>
    internal bool CloseOpenPicker() { if (!PickerOpen) return false; ClosePicker(); return true; }

    /// <summary>Shows the picker that was asked for (a row just revealed by Add, OpenEditor) once its row exists.</summary>
    void ShowRequestedPicker()
    {
        if (_pickerRequest is not { } key) return;
        _pickerRequest = null;
        Dispatcher.UIThread.Post(() => { if (RowButton(key) is { Flyout: { } f } row) { if (PickerOpen) ClosePicker(); f.ShowAt(row); } }, DispatcherPriority.Loaded);
    }

    /// <summary>Rebuilds the open picker's content from the task as it is now (a pick elsewhere in it, a change from another device).</summary>
    void RefreshPicker()
    {
        if (_picker is not { IsOpen: true } || _pickerBuild is null || _pickerBody is null) return;
        if (IsTypingIn(_pickerBody) || _pickerBody.IsKeyboardFocusWithin && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox or NumericUpDown) return;
        _pickerBody.Child = _pickerBuild();
    }

    void OnPickerClosed(Flyout flyout)
    {
        if (!ReferenceEquals(_picker, flyout)) return;
        _picker = null; _pickerKey = null; _pickerBuild = null; _pickerBody = null; _open = null;
        // The rows catch up with what was picked.
        if (_props.Dirty) Dispatcher.UIThread.Post(Refresh, DispatcherPriority.Loaded);
    }

    /// <summary>Property rows run under the title's text edge; in the expanded view they fill their own column.</summary>
    Thickness RowMargin => _expanded ? new Thickness(-8, 0) : new Thickness(PaneIndent - 8, 0, -8, 0);

    static IBrush Tone(DueTone tone) => tone switch
    {
        DueTone.Overdue => K.Brush("Crimson"),
        DueTone.Today => K.Brush("Accent"),
        _ => K.Brush("TextPrimary"),
    };

    /// <param name="editor">Builds the picker shown in a flyout beside the row, each time it opens.</param>
    /// <param name="open">When set, the row opens its own dialog (a shared task's labels, reminders, repeat and assignee) instead of a flyout.</param>
    Control PropRow(string key, string label, Control value, Func<Control>? editor = null, Action? open = null)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions($"{(_expanded ? 84 : LabelColumn)},*,Auto") };
        var name = K.Text(label, "note", wrap: false); name.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(name);
        value.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(value, 1); grid.Children.Add(value);
        var chevron = new SymbolIcon { Symbol = Symbol.ChevronRight, FontSize = 12, Foreground = K.Brush("TextTertiary"), VerticalAlignment = VerticalAlignment.Center };
        chevron.Classes.Add("chev");
        Grid.SetColumn(chevron, 2); grid.Children.Add(chevron);
        var button = new Button { Content = grid, Margin = RowMargin };
        button.Classes.Add("row");
        var spoken = string.Join(", ", value.GetLogicalDescendants().Prepend(value).OfType<TextBlock>().Select(t => t.Text).Where(t => !string.IsNullOrEmpty(t)));
        AutomationProperties.SetName(button, spoken.Length > 0 ? label + ", " + spoken : label);
        _rowButtons[key] = button;
        if (open is not null) button.Click += (_, _) => open();
        else if (editor is not null)
        {
            var flyout = new Flyout { Placement = PlacementMode.RightEdgeAlignedTop, ShowMode = FlyoutShowMode.Standard };
            flyout.HorizontalOffset = 10;
            flyout.Opening += (_, _) =>
            {
                _picker = flyout; _pickerKey = key; _pickerBuild = editor; _open = key;
                _pickerBody = new Border { Padding = new Thickness(4), Width = key is "when" or "deadline" ? 316 : 280, Child = editor() };
                // A tall picker (the calendar) scrolls instead of running off the window.
                var room = TopLevel.GetTopLevel(button) is { } top ? top.Bounds.Height - (button.TranslatePoint(default, top)?.Y ?? 0) - 12 : 700;
                flyout.Content = new ScrollViewer { Content = _pickerBody, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, MaxHeight = Math.Max(280, room) };
            };
            flyout.Closed += (_, _) => OnPickerClosed(flyout);
            button.Flyout = flyout;
        }
        return button;
    }

    static TextBlock Value(string text, bool placeholder = false) => K.Text(text, null, placeholder ? "TextTertiary" : "TextPrimary", wrap: false);

    void BuildProps(StackPanel panel, JsonObject task)
    {
        var today = Today;
        var due = Row.Due(task);
        var completed = task.Bool("completed");

        if (due is not null || task.Bool("is_recurring") || _revealed.Contains("when"))
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (due is { } day)
            {
                var d = DueDateDisplay.Describe(day, today, completed);
                var text = ShellModel.ShortDay(day, today);
                var clock = task.StrOr("due_time");
                if (clock.Length > 0) text += " " + Clock(clock);
                var block = Value(text); block.Foreground = Tone(d.Tone);
                line.Children.Add(block);
            }
            else line.Children.Add(Value("None", true));
            if (task.Bool("is_recurring")) { line.Children.Add(new SymbolIcon { Symbol = Symbol.ArrowRepeatAll, FontSize = 13, Foreground = K.Brush("TextSecondary") }); ToolTip.SetTip(line, Recurrence.Summary(Recurrence.Effective(task))); }
            panel.Children.Add(PropRow("when", "When", line, () => DateEditor(Task ?? task)));
        }
        if (Civil.Parse(task.Str("deadline_date")) is { } deadline || _revealed.Contains("deadline"))
        {
            var deadlineDay = Civil.Parse(task.Str("deadline_date"));
            var block = deadlineDay is { } dd ? Value(ShellModel.ShortDay(dd, today)) : Value("None", true);
            if (deadlineDay is { } dl && dl < today && !completed) block.Foreground = K.Brush("Crimson");
            panel.Children.Add(PropRow("deadline", "Deadline", block, () => DeadlineEditor(Task ?? task)));
        }
        if (task.Int("priority", 4) < 4 || _revealed.Contains("priority"))
        {
            var p = task.Int("priority", 4);
            var block = Value(p < 4 ? PriorityLabel.Long(p) : "None", p == 4);
            if (p == 1) { block.Foreground = K.Brush("Crimson"); block.FontWeight = Weight.SemiBold; }
            panel.Children.Add(PropRow("priority", "Priority", block, () => PriorityEditor(Task ?? task)));
        }

        // Project is always shown.
        var project = Host.Find("projects", task.StrOr("project_id"));
        var section = Host.Find("sections", task.StrOr("section_id"));
        var dest = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        if (project is not null) dest.Children.Add(new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = ShellModel.ProjectBrush(project), VerticalAlignment = VerticalAlignment.Center });
        dest.Children.Add(Value(project is null ? "Inbox" : project.StrOr("name") + (section is not null && project is not null ? " / " + section.StrOr("name") : "")));
        panel.Children.Add(PropRow("project", "Project", dest, () => ProjectEditor(Task ?? task)));
        AddAssigneeRow(panel, task);

        var labelIds = Team.IsTeam ? new List<string>() : TaskLabels.Normalized(Row.ListOf(task["labels"]), Host.Rows("labels").ToList()).Select(Row.TextOf).ToList();
        if (Team.IsTeam) TeamLabelsRow(panel, task); // shared labels are portable text with their own editor
        else if (labelIds.Count > 0 || _revealed.Contains("labels"))
        {
            var names = labelIds.Select(id => Host.Find("labels", id)?.StrOr("name") ?? "").Where(n => n.Length > 0).ToList();
            panel.Children.Add(PropRow("labels", "Labels", names.Count == 0 ? Value("None", true) : Value(string.Join(", ", names)), () => LabelsEditor(Task ?? task, CurrentLabelIds(Task ?? task))));
        }

        var specs = ReminderSpec.Rows(task).Select(ReminderSpec.FromRow).Where(s => s is not null).Select(s => s!).ToList();
        var active = specs.Count(s => s.Enabled);
        if (active > 0 || _revealed.Contains("reminders"))
            panel.Children.Add(PropRow("reminders", "Reminder", ReminderValue(active), Team.IsTeam ? null : () => ReminderEditor(Task ?? task, CurrentReminderSpecs(Task ?? task)), Team.IsTeam ? OpenTeamReminders : null));

        if (task.Int("duration_minutes", 0) > 0 || _revealed.Contains("estimate"))
        {
            var minutes = task.Int("duration_minutes", 0);
            panel.Children.Add(PropRow("estimate", "Estimate", Value(minutes == 0 ? "None" : K.Minutes(minutes), minutes == 0), () => EstimateEditor(Task ?? task)));
        }
        if (task.Bool("is_recurring") || _revealed.Contains("repeat"))
            panel.Children.Add(PropRow("repeat", "Repeat", Value(task.Bool("is_recurring") ? Recurrence.Summary(Recurrence.Effective(task)) : "Never", !task.Bool("is_recurring")), Team.IsTeam ? null : () => RepeatEditor(Task ?? task), Team.IsTeam ? OpenTeamRepeat : null));

        if (ActualTime.SpentText(Spent(task)) is { } spent)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions($"{(_expanded ? 84 : LabelColumn)},*"), Margin = _expanded ? new Thickness(0) : new Thickness(PaneIndent, 0, 0, 0), Height = 36 };
            row.Children.Add(K.Text("Spent", "note", wrap: false)); row.Children[0].VerticalAlignment = VerticalAlignment.Center;
            var v = Value(spent.Replace("Spent ", "")); v.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(v, 1); row.Children.Add(v);
            panel.Children.Add(row);
        }

        var add = AddMenu(task, specs);
        add.Margin = RowMargin;
        panel.Children.Add(add);
    }

    /// <summary>"2 reminders", plus a "Delivery off" badge when Settings > Reminders is off (the Mac's bell.slash label).</summary>
    Control ReminderValue(int active)
    {
        var text = Value(active == 0 ? "None" : active == 1 ? "1 reminder" : active + " reminders", active == 0);
        if (active == 0 || Host.Settings.Bool(AppSettings.RemindersEnabled, true)) return text;
        var badge = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        badge.Children.Add(new SymbolIcon { Symbol = Symbol.AlertOff, FontSize = 13, Foreground = K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
        badge.Children.Add(K.Text("Delivery off", "note", wrap: false));
        ToolTip.SetTip(badge, "Reminders are off on this PC. Turn on delivery in Settings > Reminders.");
        AutomationProperties.SetName(badge, "Reminder delivery is off on this PC");
        return new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { text, badge } };
    }

    static string Clock(string value)
    {
        var parts = value.Split(':');
        return parts.Length >= 2 && int.TryParse(parts[0], out var h) && int.TryParse(parts[1], out var m)
            ? DateTime.Today.AddHours(h).AddMinutes(m).ToString("t", CultureInfo.CurrentCulture) : value;
    }

    Control AddMenu(JsonObject task, List<ReminderSpec> specs)
    {
        var menu = new MenuFlyout();
        MenuItem Item(string header, Symbol symbol, Action run)
        {
            var item = new MenuItem { Header = header, Icon = new SymbolIcon { Symbol = symbol, FontSize = 14 } };
            item.Click += (_, _) => run();
            return item;
        }
        void Reveal(string key) { _revealed.Add(key); _pickerRequest = key; Refresh(); }
        if (Row.Due(task) is null && !_revealed.Contains("when")) menu.Items.Add(Item("Date", Symbol.Calendar, () => Reveal("when")));
        if (task.Int("priority", 4) == 4 && !_revealed.Contains("priority")) menu.Items.Add(Item("Priority", Symbol.Flag, () => Reveal("priority")));
        if (Row.ListOf(task["labels"]).Count == 0 && !_revealed.Contains("labels")) menu.Items.Add(Item("Labels", Symbol.Tag, () => { if (Team.IsTeam) OpenTeamLabels(); else Reveal("labels"); }));
        if (!specs.Any(s => s.Enabled) && !_revealed.Contains("reminders")) menu.Items.Add(Item("Reminder", Symbol.Alert, () => { if (Team.IsTeam) OpenTeamReminders(); else Reveal("reminders"); }));
        if (Civil.Parse(task.Str("deadline_date")) is null && !_revealed.Contains("deadline"))
            menu.Items.Add(Item("Deadline", Symbol.Flag, () => { _revealed.Add("deadline"); _pickerRequest = "deadline"; _ = Actions.PatchAsync(task, new JsonObject { ["deadline_date"] = Wire.Day(Today) }, "Set deadline"); Refresh(); }));
        if (task.Int("duration_minutes", 0) == 0 && !_revealed.Contains("estimate"))
            menu.Items.Add(Item("Estimate", Symbol.Hourglass, () => { _revealed.Add("estimate"); _pickerRequest = "estimate"; _ = Actions.PatchAsync(task, new JsonObject { ["duration_minutes"] = 30 }, "Set estimate"); Refresh(); }));
        if (!task.Bool("is_recurring") && !_revealed.Contains("repeat")) menu.Items.Add(Item("Repeat", Symbol.ArrowRepeatAll, () => { if (Team.IsTeam) OpenTeamRepeat(); else Reveal("repeat"); }));
        AddAssigneeMenuItem(menu, Item);
        if (menu.Items.Count > 0) menu.Items.Add(new Separator());
        menu.Items.Add(Item("Subtask", Symbol.TextBulletList, () => FocusSubtaskField()));
        if (!task.Bool("is_heading") && !Team.IsTeam) // blockers, waiting-on and comments stay personal (the Mac hides them for shared tasks)
        {
            menu.Items.Add(Item("Blocker", Symbol.LockClosed, () => { _dependenciesOpen = true; RefreshSections(); FocusBlockerField(); }));
            menu.Items.Add(Item("Waiting on", Symbol.Hourglass, () => { _dependenciesOpen = true; RefreshSections(); FocusWaitingField(); }));
        }
        if (!Team.IsTeam && TaskFilesView.TargetOf(task, Host) is null) menu.Items.Add(Item("Attachment…", Symbol.Attach, () => _ = ChooseAttachmentAsync()));
        if (!Team.IsTeam && (Host.Mode == AccountMode.Cloud || SharedTask)) menu.Items.Add(Item("Comment", Symbol.Comment, () => FocusCommentField()));

        menu.Placement = PlacementMode.BottomEdgeAlignedLeft;
        var plus = new SymbolIcon { Symbol = Symbol.Add, FontSize = 14, Foreground = K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center };
        var button = new Button { Content = K.Wrap(10, plus, K.Text("Add", "note", wrap: false)), Flyout = menu };
        ((StackPanel)button.Content).VerticalAlignment = VerticalAlignment.Center;
        button.Classes.Add("row");
        AutomationProperties.SetName(button, "Add a property, subtask, blocker or comment");
        ToolTip.SetTip(button, "Add a property, subtask, blocker or comment");
        _rowButtons["add"] = button;
        return button;
    }

    List<string> CurrentLabelIds(JsonObject task) => Team.IsTeam ? new List<string>() : TaskLabels.Normalized(Row.ListOf(task["labels"]), Host.Rows("labels").ToList()).Select(Row.TextOf).ToList();

    List<ReminderSpec> CurrentReminderSpecs(JsonObject task) => ReminderSpec.Rows(task).Select(ReminderSpec.FromRow).Where(s => s is not null).Select(s => s!).ToList();

    // ---- Date ----

    static Control Fit(Control c) => new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Child = c };

    static string Weekday(DateOnly d) => d.ToString("ddd", CultureInfo.CurrentCulture);
    static DateTime Dt(DateOnly d) => d.ToDateTime(TimeOnly.MinValue);

    Control Pick(Symbol icon, string text, string trailing, Action click, bool enabled = true)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("26,*,Auto") };
        grid.Children.Add(new SymbolIcon { Symbol = icon, FontSize = 15, Foreground = K.Brush("TextSecondary"), HorizontalAlignment = HorizontalAlignment.Left });
        var t = K.Text(text, null, wrap: false); Grid.SetColumn(t, 1); grid.Children.Add(t);
        var r = K.Text(trailing, "note", wrap: false); Grid.SetColumn(r, 2); grid.Children.Add(r);
        var button = new Button { Content = grid, IsEnabled = enabled };
        button.Classes.Add("pick");
        button.Click += (_, _) => click();
        return button;
    }

    Control DateEditor(JsonObject task)
    {
        var today = Today;
        var tomorrow = today.AddDays(1);
        var weekend = Actions.DateWordDay("this weekend");
        var nextWeek = Actions.DateWordDay("next week");
        var panel = K.Stack(4);
        void Day(Symbol icon, string name, DateOnly? day)
        {
            if (day is not { } d) { panel.Children.Add(Pick(icon, name, "", () => { }, false)); return; }
            panel.Children.Add(Pick(icon, name, Weekday(d), () => { ClosePicker(); _ = Actions.ScheduleAsync([Task!], d); }));
        }
        Day(Symbol.Calendar, "Today", today);
        Day(Symbol.WeatherSunny, "Tomorrow", tomorrow);
        Day(Symbol.HomeEmpty, "This weekend", weekend);
        Day(Symbol.ArrowRedo, "Next week", nextWeek);
        panel.Children.Add(Pick(Symbol.Prohibited, "No date", "", () => { ClosePicker(); _ = Actions.ScheduleAsync([Task!], null); }, Row.Due(task) is not null));

        // Natural language through the same parser as quick entry.
        var preview = K.Text("", "meta", "TextSecondary");
        var entry = new TextBox { Watermark = "Type a date, like next Friday 3pm", Margin = new Thickness(0, 6, 0, 0) };
        var completion = Controls.QuickCompletionPopup.Attach(entry, () => task.Str("project_id"), planning: false, task: task);
        entry.TextChanged += (_, _) =>
        {
            var fields = NaturalFields(Task ?? task, entry.Text ?? "");
            preview.Text = fields.Count == 0 ? (string.IsNullOrWhiteSpace(entry.Text) ? "" : "No date found") : Describe(fields);
        };
        entry.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || completion.Handles(e)) return;
            var fields = NaturalFields(Task ?? task, entry.Text ?? "");
            e.Handled = true;
            if (fields.Count == 0) { preview.Text = "No date found"; return; }
            ClosePicker();
            _ = Actions.PatchAsync(Task ?? task, fields, "Updated date");
        };
        panel.Children.Add(entry);
        panel.Children.Add(preview);
        panel.Children.Add(K.Divider());

        var calendar = new AvCalendar { HorizontalAlignment = HorizontalAlignment.Center };
        if (Row.Due(task) is { } selected) { calendar.SelectedDate = Dt(selected); calendar.DisplayDate = Dt(selected); }
        calendar.SelectedDatesChanged += (_, _) =>
        {
            if (calendar.SelectedDate is { } picked && DateOnly.FromDateTime(picked) is var day && Row.Due(Task ?? task) != day) { _ = Actions.ScheduleAsync([Task ?? task], day); ClosePicker(); }
        };
        panel.Children.Add(Fit(calendar));
        panel.Children.Add(K.Divider());

        // Time and time zone.
        var hasTime = task.StrOr("due_time").Length > 0;
        var time = new ToggleSwitch { IsChecked = hasTime, OnContent = null, OffContent = null };
        var timeRow = K.Split(K.Text("Time", null), time);
        panel.Children.Add(timeRow);
        time.IsCheckedChanged += (_, _) =>
        {
            var current = Task ?? task;
            if (time.IsChecked == true == (current.StrOr("due_time").Length > 0)) return;
            var fields = new JsonObject();
            if (time.IsChecked == true) { fields["due_time"] = "09:00"; if (Row.Due(current) is null) fields["due_date"] = Wire.Day(Today); }
            else { fields["due_time"] = null; fields["time_zone"] = null; }
            _ = Actions.PatchAsync(current, fields, "Updated time");
        };
        if (hasTime)
        {
            var parts = task.StrOr("due_time").Split(':');
            var picker = new TimePicker { SelectedTime = new TimeSpan(int.TryParse(parts[0], out var h) ? h : 9, parts.Length > 1 && int.TryParse(parts[1], out var m) ? m : 0, 0), MinuteIncrement = 5 };
            picker.SelectedTimeChanged += (_, e) =>
            {
                if (e.NewTime is not { } chosen) return;
                var text = $"{chosen.Hours:00}:{chosen.Minutes:00}";
                if ((Task ?? task).StrOr("due_time") != text) _ = Actions.PatchAsync(Task ?? task, new JsonObject { ["due_time"] = text }, "Updated time");
            };
            panel.Children.Add(picker);
            var zone = task.StrOr("time_zone");
            var items = new List<string> { "Local time · wherever I am", "Fixed · " + Host.ZoneId };
            var index = zone.Length == 0 ? 0 : zone == Host.ZoneId ? 1 : 2;
            if (index == 2) items.Add("Fixed · " + zone);
            panel.Children.Add(K.Text("Time zone", "meta", "TextSecondary"));
            panel.Children.Add(K.Combo(items, index, i =>
            {
                var chosen = i == 0 ? null : i == 1 ? Host.ZoneId : zone;
                var current = Task ?? task;
                _ = Actions.PatchAsync(current, new JsonObject { ["time_zone"] = chosen, ["due_time"] = current.StrOr("due_time") }, "Updated time zone");
            }));
            if (zone.Length > 0) panel.Children.Add(K.Text("Date and time are shown in " + zone + ".", "meta", "TextSecondary"));
        }
        return panel;
    }

    static readonly string[] NaturalKeys = ["due_date", "due_time", "duration_minutes", "deadline_date", "is_recurring", "recurrence_pattern", "recurrence_end_date", "time_zone"];

    JsonObject NaturalFields(JsonObject task, string text)
    {
        var fields = new JsonObject();
        if (string.IsNullOrWhiteSpace(text)) return fields;
        var entry = Actions.Parse(text, task.Str("project_id"));
        foreach (var key in NaturalKeys)
            if (entry.Updates.ContainsKey(key) && !(Team.IsTeam && TeamTaskRecurrence.Fields.Contains(key))) fields[key] = entry.Updates[key]?.DeepClone(); // a shared task repeats only through its own review
        return fields;
    }

    string Describe(JsonObject fields)
    {
        var parts = new List<string>();
        if (Row.Due(fields) is { } day) parts.Add(ShellModel.ShortDay(day, Today));
        if (fields.StrOr("due_time") is { Length: > 0 } clock) parts.Add(Clock(clock));
        if (fields["recurrence_pattern"] is JsonObject rule) parts.Add("repeats: " + Recurrence.Summary(rule).ToLowerInvariant());
        if (fields.Int("duration_minutes", 0) > 0) parts.Add(K.Minutes(fields.Int("duration_minutes", 0)));
        if (Civil.Parse(fields.Str("deadline_date")) is { } dl) parts.Add("deadline " + ShellModel.ShortDay(dl, Today));
        return "→ " + string.Join(" · ", parts);
    }

    // ---- Deadline, priority, estimate ----

    Control DeadlineEditor(JsonObject task)
    {
        var panel = K.Stack(6, K.Text("Must be done by", null, weight: Weight.SemiBold));
        var calendar = new AvCalendar { HorizontalAlignment = HorizontalAlignment.Center };
        if (Civil.Parse(task.Str("deadline_date")) is { } d) { calendar.SelectedDate = Dt(d); calendar.DisplayDate = Dt(d); }
        calendar.SelectedDatesChanged += (_, _) =>
        {
            if (calendar.SelectedDate is { } picked) { _ = Actions.PatchAsync(Task ?? task, new JsonObject { ["deadline_date"] = Wire.Day(DateOnly.FromDateTime(picked)) }, "Set deadline"); ClosePicker(); }
        };
        panel.Children.Add(Fit(calendar));
        panel.Children.Add(K.Text("Rescheduling the plan leaves this deadline in place.", "meta", "TextSecondary"));
        var remove = K.Btn("Remove deadline", () => { ClosePicker(); _revealed.Remove("deadline"); _ = Actions.PatchAsync(Task ?? task, new JsonObject { ["deadline_date"] = null }, "Removed deadline"); Refresh(); });
        remove.Foreground = K.Brush("Crimson");
        remove.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(remove);
        return panel;
    }

    Control PriorityEditor(JsonObject task)
    {
        var panel = K.Stack(2);
        var current = task.Int("priority", 4);
        for (var n = 1; n <= 4; n++)
        {
            var level = n;
            var icon = new SymbolIcon { Symbol = Symbol.Flag, FontSize = 15, IconVariant = level == 4 ? IconVariant.Regular : IconVariant.Filled, Foreground = level == 4 ? K.Brush("TextSecondary") : K.Brush("Priority" + level) };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("26,*,Auto") };
            grid.Children.Add(icon);
            var text = K.Text(level == 4 ? "No priority" : "Priority " + level, null, wrap: false); Grid.SetColumn(text, 1); grid.Children.Add(text);
            if (current == level) { var tick = new SymbolIcon { Symbol = Symbol.Checkmark, FontSize = 14, Foreground = K.Brush("Accent") }; Grid.SetColumn(tick, 2); grid.Children.Add(tick); }
            var button = new Button { Content = grid }; button.Classes.Add("pick");
            button.Click += (_, _) => { ClosePicker(); _ = Actions.PriorityAsync([Task ?? task], level); };
            panel.Children.Add(button);
        }
        return panel;
    }

    Control EstimateEditor(JsonObject task)
    {
        var panel = K.Stack(8, K.Text("Time estimate", null, weight: Weight.SemiBold));
        var quick = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var m in new[] { 15, 30, 60, 120 })
        {
            var b = K.Btn(K.Minutes(m), () => _ = Actions.PatchAsync(Task ?? task, new JsonObject { ["duration_minutes"] = m }, "Set estimate"));
            b.Margin = new Thickness(0, 0, 6, 6); quick.Children.Add(b);
        }
        panel.Children.Add(quick);
        var box = new NumericUpDown { Minimum = 1, Maximum = 10080, Increment = 5, FormatString = "0", Value = Math.Max(1, task.Int("duration_minutes", 30)), HorizontalAlignment = HorizontalAlignment.Left, Width = 140 };
        box.ValueChanged += (_, e) =>
        {
            if (e.NewValue is { } v && (int)v != (Task ?? task).Int("duration_minutes", 0)) _ = Actions.PatchAsync(Task ?? task, new JsonObject { ["duration_minutes"] = (int)v }, "Set estimate");
        };
        panel.Children.Add(K.Split(K.Text("Minutes", "note"), box));
        var remove = K.Btn("Remove estimate", () => { ClosePicker(); _revealed.Remove("estimate"); _ = Actions.PatchAsync(Task ?? task, new JsonObject { ["duration_minutes"] = null }, "Removed estimate"); Refresh(); });
        remove.Foreground = K.Brush("Crimson"); remove.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(remove);
        return panel;
    }

    // ---- Project and labels ----

    /// <summary>One line of a picker list: an icon, the text, and a tick when it is the current choice.</summary>
    Control Option(Control icon, string text, bool selected, Action click, bool enabled = true)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*,Auto") };
        icon.VerticalAlignment = VerticalAlignment.Center; icon.HorizontalAlignment = HorizontalAlignment.Left;
        grid.Children.Add(icon);
        var t = K.Text(text, null, wrap: false); t.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(t, 1); grid.Children.Add(t);
        if (selected) { var tick = new SymbolIcon { Symbol = Symbol.Checkmark, FontSize = 14, Foreground = K.Brush("Accent"), VerticalAlignment = VerticalAlignment.Center }; Grid.SetColumn(tick, 2); grid.Children.Add(tick); }
        var button = new Button { Content = grid, IsEnabled = enabled };
        button.Classes.Add("pick");
        AutomationProperties.SetName(button, selected ? text + ", selected" : text);
        button.Click += (_, _) => click();
        return button;
    }

    static Control Dot(IBrush brush) => new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Background = brush };

    Control ProjectEditor(JsonObject task)
    {
        var projects = Host.Rows("projects").OrderBy(p => p.Double("order_index") ?? 0).ToList();
        var current = task.StrOr("project_id");
        var panel = K.Stack(2);
        var heading = K.Text("Move to project", "meta", "TextSecondary"); heading.Margin = new Thickness(8, 2, 8, 4);
        panel.Children.Add(heading);
        var list = K.Stack(2);
        list.Children.Add(Option(new SymbolIcon { Symbol = Symbol.Mail, FontSize = 14, Foreground = K.Brush("TextSecondary") }, "Inbox", current.Length == 0, () => Move(null), !Team.IsTeam));
        foreach (var p in projects)
        {
            var id = p.Id();
            list.Children.Add(Option(Dot(ShellModel.ProjectBrush(p)), p.StrOr("name"), string.Equals(id, current, StringComparison.OrdinalIgnoreCase), () => Move(id), !Team.IsTeam));
        }
        panel.Children.Add(new ScrollViewer { MaxHeight = 280, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Content = list });
        if (Team.IsTeam) { var note = K.Text(ProjectLockedNote, "meta", "TextSecondary"); note.Margin = new Thickness(8, 4); panel.Children.Add(note); }
        if (current.Length > 0)
        {
            var sections = Host.Rows("sections").Where(s => string.Equals(s.StrOr("project_id"), current, StringComparison.OrdinalIgnoreCase)).OrderBy(s => s.Double("order_index") ?? 0).ToList();
            if (sections.Count > 0)
            {
                panel.Children.Add(K.Divider());
                var head = K.Text("Section", "meta", "TextSecondary"); head.Margin = new Thickness(8, 0, 8, 4);
                panel.Children.Add(head);
                var currentSection = task.StrOr("section_id");
                panel.Children.Add(Option(new SymbolIcon { Symbol = Symbol.Prohibited, FontSize = 14, Foreground = K.Brush("TextSecondary") }, "No section", currentSection.Length == 0, () => MoveSection(current, null)));
                foreach (var s in sections)
                {
                    var sid = s.Id();
                    panel.Children.Add(Option(new SymbolIcon { Symbol = Symbol.TextBulletList, FontSize = 14, Foreground = K.Brush("TextSecondary") }, s.StrOr("name"), string.Equals(sid, currentSection, StringComparison.OrdinalIgnoreCase), () => MoveSection(current, sid)));
                }
            }
        }
        return panel;

        void Move(string? id)
        {
            if (string.Equals(id ?? "", current, StringComparison.OrdinalIgnoreCase)) { ClosePicker(); return; }
            _ = Actions.MoveAsync([Task ?? task], id);
            // A project with sections keeps the picker open so the section can be chosen too.
            if (id is null || !Host.Rows("sections").Any(s => string.Equals(s.StrOr("project_id"), id, StringComparison.OrdinalIgnoreCase))) ClosePicker();
        }
        void MoveSection(string projectId, string? sectionId) { _ = Actions.MoveAsync([Task ?? task], projectId, sectionId); ClosePicker(); }
    }

    Control LabelsEditor(JsonObject task, List<string> selected)
    {
        var panel = K.Stack(4);
        var labels = Host.Rows("labels").OrderBy(l => l.StrOr("name"), StringComparer.CurrentCultureIgnoreCase).ToList();
        if (labels.Count == 0) panel.Children.Add(K.Text("No labels yet. Create one below.", "note"));
        foreach (var label in labels)
        {
            var id = label.Id();
            var box = new CheckBox { IsChecked = selected.Contains(id, StringComparer.OrdinalIgnoreCase), Content = K.Wrap(6, new SymbolIcon { Symbol = Symbol.Tag, FontSize = 14, Foreground = K.Brush("TextSecondary") }, K.Text(label.StrOr("name"), null, wrap: false)) };
            box.IsCheckedChanged += (_, _) => SetLabel(Task ?? task, id, box.IsChecked == true);
            panel.Children.Add(box);
        }
        var field = new TextBox { Watermark = "New label" };
        void Create()
        {
            var name = (field.Text ?? "").Trim();
            if (name.Length == 0) return;
            var existing = labels.FirstOrDefault(l => string.Equals(l.StrOr("name"), name, StringComparison.CurrentCultureIgnoreCase));
            field.Text = "";
            if (existing is not null) { SetLabel(Task ?? task, existing.Id(), true); return; }
            _ = CreateLabelAsync(name);
        }
        field.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Create(); e.Handled = true; } };
        panel.Children.Add(K.Divider());
        panel.Children.Add(K.Split(field, K.Btn("Create", Create)));
        if (selected.Count > 0)
        {
            var clear = K.Btn("Remove all labels", () => _ = Actions.PatchAsync(Task ?? task, new JsonObject { ["labels"] = new JsonArray() }, "Removed labels"));
            clear.Foreground = K.Brush("Crimson"); clear.HorizontalAlignment = HorizontalAlignment.Left;
            panel.Children.Add(clear);
        }
        return panel;
    }

    void SetLabel(JsonObject task, string id, bool on)
    {
        var ids = TaskLabels.Normalized(Row.ListOf(task["labels"]), Host.Rows("labels").ToList()).Select(Row.TextOf).Where(i => !string.Equals(i, id, StringComparison.OrdinalIgnoreCase)).ToList();
        if (on) ids.Add(id);
        var array = new JsonArray();
        foreach (var i in ids) array.Add(i);
        _ = Actions.PatchAsync(task, new JsonObject { ["labels"] = array }, "Updated labels");
    }

    async System.Threading.Tasks.Task CreateLabelAsync(string name)
    {
        var row = new JsonObject { ["id"] = Rec.NewId(), ["user_id"] = Host.UserId, ["name"] = name, ["color"] = "#8b5cf6", ["created_at"] = Wire.Instant(DateTimeOffset.UtcNow) };
        if (await Actions.SaveRowAsync("labels", row, "Created label") && Task is { } task) SetLabel(task, row.Id(), true);
    }
}
