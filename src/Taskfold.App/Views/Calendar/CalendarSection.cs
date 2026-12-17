using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using CalendarMode = Taskfold.Core.CalendarMode;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views.Rituals;
using Taskfold.App.Views.Rows;
using Taskfold.Core;

namespace Taskfold.App.Views.Calendar;

/// <summary>
/// The calendar: period navigation, the mode switcher and the body for day / 3 days / 5 days / week (hour grid), month and
/// year, with the selected day's panel on the right. Used as the Calendar section and, with a task source and a title, as the
/// calendar layout of a list scope.
/// </summary>
public sealed class CalendarSection : UserControl
{
    // The place in time and the selected day outlive the control (it is rebuilt on navigation).
    static DateOnly? s_anchor, s_selected;
    static double s_scroll = -1;
    // The open quick-add field (a month cell, a day column, the day panel) outlives a rebuild, so adding one task after another keeps it open.
    static DateOnly? s_quickDay;
    static bool s_quickPanel;
    // What is typed in that field, kept over a rebuild (an unrelated data change rebuilds the calendar and would otherwise empty it).
    static string s_draft = "";
    static int s_draftCaret;
    static string[] s_draftDeclined = [];
    static CalendarSection? s_active;
    static Action? s_fallbackNew;
    // Schedule my day's open proposal on the Day grid (dashed ghost blocks) and what it keeps between rebuilds.
    static SchedulePlan? s_plan;
    static DateOnly s_planDay;
    static bool s_planEvening, s_planApplying;
    static readonly HashSet<string> s_planDismissed = new();

    public const string DefaultMode = "week";
    readonly AppHost _host;
    readonly Func<IReadOnlyList<JsonObject>> _tasks;
    readonly string? _title;
    readonly JsonObject? _defaults;
    readonly Control _content = new Border();
    readonly Panel _root = new();
    ScrollViewer? _gridScroll;
    DayPanel? _panel;
    bool _queued;
    int _monthVisible = 4;
    bool _scrollReady, _refocusGrid;
    WorkspaceView? _hostedIn;
    int _layoutClass = 1;

    /// <param name="tasks">The tasks to show (default: every task).</param>
    /// <param name="title">A heading for the calendar layout of a list scope; null for the Calendar section.</param>
    /// <param name="defaults">Fields a task added here inherits (a project).</param>
    public CalendarSection(AppHost? host = null, Func<IReadOnlyList<JsonObject>>? tasks = null, string? title = null, JsonObject? defaults = null)
    {
        _host = host ?? AppHost.Current;
        _tasks = tasks ?? (() => CompletionLinger.Overlay(_host.Rows("tasks")));
        _title = title; _defaults = defaults;
        Focusable = true;
        Content = _root;
        s_anchor ??= _host.Today; s_selected ??= _host.Today;
        AttachedToVisualTree += (_, _) => { Views.Detail.DetailHooks.ClaimOrder(this, VisibleOrder); HookNewTask(); _host.DataChanged += Queue; CalendarServices.Changed += Queue; CompletionLinger.Ended += Queue; Rebuild(); ViewOptions.ViewOptionCommands.Sync(); };
        DetachedFromVisualTree += (_, _) => { TimeGridCanvas.Draft = null; Views.Detail.DetailHooks.ReleaseOrder(this); _hostedIn?.SetToolbarHeader(null); _hostedIn = null; _host.DataChanged -= Queue; CalendarServices.Changed -= Queue; CompletionLinger.Ended -= Queue; UnhookNewTask(); };
        ActualThemeVariantChanged += (_, _) => Rebuild();
        SizeChanged += OnSize;
        KeyDown += OnKey;
    }

    /// <summary>Selects a day and opens its quick-add on the next build. For previews.</summary>
    internal static void PreviewQuick(DateOnly day, bool panel) { s_selected = day; s_quickDay = day; s_quickPanel = panel; }

    /// <summary>Called after every build, for previews that stage a state (hover, typed text).</summary>
    internal static Action<CalendarSection>? PreviewAfterBuild;

    public static void Reset() { s_anchor = null; s_selected = null; s_scroll = -1; s_quickDay = null; s_quickPanel = false; s_draft = ""; s_draftCaret = 0; TimeGridCanvas.Draft = null; PreviewAfterBuild = null; s_plan = null; s_planEvening = false; s_planApplying = false; s_planDismissed.Clear(); TimeGridCanvas.ResetSelection(); DayColumnsView.Reset(); }

    // ---- New task (Ctrl+N, N) ----

    // Ctrl+N is the app's "New task"; while a calendar is showing it adds to the selected day instead of the generic capture.
    void HookNewTask()
    {
        if (Shell.FocusCapture != (Action)NewOnSelectedDay) s_fallbackNew = Shell.FocusCapture;
        Shell.FocusCapture = NewOnSelectedDay;
        s_active = this;
    }

    void UnhookNewTask()
    {
        if (s_active != this) return;
        s_active = null;
        if (Shell.FocusCapture == (Action)NewOnSelectedDay) Shell.FocusCapture = s_fallbackNew;
    }

    static void NewOnSelectedDay()
    {
        if (s_active is { } calendar) calendar.BeginQuickAdd(); else s_fallbackNew?.Invoke();
    }

    /// <summary>Opens the inline quick-add for a day (default: the selected day): in its month cell or day column, under the day's header in Day, in the day panel in Year.</summary>
    public void BeginQuickAdd(DateOnly? day = null, bool inPanel = false)
    {
        s_selected = day ?? Selected;
        if (inPanel || Mode == CalendarMode.Year)
        {
            if (!(Bounds.Width == 0 || Bounds.Width >= 1000)) { Views.QuickAddWindow.Open(); return; }
            s_quickPanel = true; s_quickDay = s_selected;
            if (!ShowDayPanel) ShowDayPanel = true; else Rebuild();
            return;
        }
        s_quickPanel = false; s_quickDay = s_selected;
        Rebuild();
    }

    void CloseQuickAdd() { if (s_quickDay is null) return; s_quickDay = null; s_draft = ""; Rebuild(); }

    /// <summary>Takes the open field's text and caret before the controls are replaced.</summary>
    void KeepDraft()
    {
        if (_root.GetVisualDescendants().OfType<DayQuickAdd>().FirstOrDefault() is not { } field) return;
        // Only the field that is about to be rebuilt keeps its text; opening another day's (or the panel's) field starts empty.
        if (field.Day == s_quickDay && (field.FindAncestorOfType<DayPanel>() is not null) == s_quickPanel) { s_draft = field.Box.Text ?? ""; s_draftCaret = field.Box.CaretIndex; s_draftDeclined = field.Declines.Declined.ToArray(); }
        else { s_draft = ""; s_draftDeclined = []; }
    }

    /// <summary>Adds a task dated that day (natural language as in the composer: "call Sam 3pm" keeps its own time) with this calendar's defaults.</summary>
    public Task AddToDay(DateOnly day, string text, ISet<string>? declined = null)
    {
        var fields = _defaults?.Clone() ?? new JsonObject();
        fields["due_date"] = Wire.Day(day);
        return TaskActions.Current.AddAsync(text, fields, declined);
    }

    Control? QuickField(DateOnly day, bool panel)
    {
        if (s_quickDay != day || s_quickPanel != panel) return null;
        return new DayQuickAdd(day, _host.Today, panel ? "Add task" : "New task", (text, declined) => AddToDay(day, text, declined), CloseQuickAdd, _defaults?.Str("project_id"), s_draft, s_draftCaret, s_draftDeclined);
    }

    Control PanelAddRow(DateOnly day)
        => QuickField(day, true) ?? DayQuickAdd.GhostRow("Add task", "Add a task to " + Models.ShellModel.ShortDay(day, _host.Today) + " (N)", () => BeginQuickAdd(day, true));

    // ---- State ----

    public CalendarMode Mode
    {
        get => _host.Settings.String(AppSettings.CalendarMode, DefaultMode) switch
        {
            "day" => CalendarMode.Day, "3day" => CalendarMode.ThreeDay, "5day" => CalendarMode.FiveDay, "month" => CalendarMode.Month, "year" => CalendarMode.Year, _ => CalendarMode.Week,
        };
        set
        {
            _host.Settings.Set(AppSettings.CalendarMode, ModeKey(value));
            s_scroll = -1;
            Rebuild();
        }
    }

    public static string ModeKey(CalendarMode m) => m switch { CalendarMode.Day => "day", CalendarMode.ThreeDay => "3day", CalendarMode.FiveDay => "5day", CalendarMode.Month => "month", CalendarMode.Year => "year", _ => "week" };

    /// <summary>The dated tasks in the order the calendar shows them (day by day, timed ones first): what Ctrl+Down / Ctrl+Up in an open card follow.</summary>
    internal IReadOnlyList<string> VisibleOrder()
        => _tasks().Where(t => !t.Bool("is_heading") && t.StrOr("due_date").Length > 0)
            .OrderBy(t => t.StrOr("due_date"), StringComparer.Ordinal)
            .ThenBy(t => t.StrOr("due_time").Length == 0 ? "99" : t.StrOr("due_time"), StringComparer.Ordinal)
            .Select(t => t.Id()).ToList();

    public DateOnly Anchor { get => s_anchor ?? _host.Today; set { s_anchor = value; Rebuild(); } }
    public DateOnly Selected { get => s_selected ?? _host.Today; set { s_selected = value; } }
    public bool ShowDayPanel { get => _host.Settings.Bool("calendarDayPanel", true); set { _host.Settings.Set("calendarDayPanel", value); Rebuild(); } }

    public void Shift(int pages) { s_anchor = CalendarPeriods.Shift(Mode, Anchor, pages); Rebuild(); }

    public void GoToToday() { s_anchor = _host.Today; s_selected = _host.Today; Rebuild(); }

    public void Select(DateOnly day) { s_selected = day; Rebuild(); }

    void Queue()
    {
        if (_queued) return;
        _queued = true;
        Dispatcher.UIThread.Post(() => { _queued = false; Rebuild(); }, DispatcherPriority.Background);
    }

    void OnSize(object? sender, SizeChangedEventArgs e)
    {
        // Crossing the width where the day panel appears or the header turns compact rebuilds (the build reads Bounds.Width).
        var layoutClass = LayoutClass(e.NewSize.Width);
        if (layoutClass != _layoutClass) { _layoutClass = layoutClass; Rebuild(); return; }
        if (Mode != CalendarMode.Month) return;
        var visible = MonthVisibleFor(e.NewSize.Height);
        if (visible != _monthVisible) { _monthVisible = visible; Rebuild(); }
    }

    static int LayoutClass(double width) => width <= 0 ? 1 : (width >= 1000 ? 1 : 0) + (width < CompactBelow ? 2 : 0);

    int MonthVisibleFor(double height)
    {
        if (height <= 0) return 4;
        var first = new DateOnly(Anchor.Year, Anchor.Month, 1);
        var weeks = (((int)first.DayOfWeek - (int)Ui.FirstWeekday + 7) % 7 + DateTime.DaysInMonth(first.Year, first.Month) + 6) / 7;
        var cell = (height - (_title is null ? (Hosted ? 68 : 124) : 164)) / weeks; // the 28 px period title in its own header row; hosted in the toolbar row the section has no header of its own, a list's page title row adds about 40
        return Math.Clamp((int)((cell - 34) / 22), 1, 8); // chips are at least 20 px tall with a 2 px gap
    }

    void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None || TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox) return;
        if (s_plan is not null && e.Key == Key.Enter) { _ = ApplyProposalAsync(); e.Handled = true; return; }
        if (s_plan is not null && e.Key == Key.Escape) { DiscardProposal(); e.Handled = true; return; }
        if (e.Key == Key.N) { BeginQuickAdd(); e.Handled = true; }
        else if (e.Key == Key.Left) { Shift(-1); e.Handled = true; }
        else if (e.Key == Key.Right) { Shift(1); e.Handled = true; }
    }

    // ---- Build ----

    string PeriodTitle()
    {
        var first = Ui.FirstWeekday;
        return Mode == CalendarMode.Day ? Ui.LongDay(Anchor) : CalendarPeriods.Title(Mode, Anchor, first);
    }

    void Rebuild()
    {
        if (_gridScroll is not null && _scrollReady) s_scroll = _gridScroll.Offset.Y;
        if (s_plan is not null && (Mode != CalendarMode.Day || Anchor != s_planDay || s_planDay != _host.Today)) s_plan = null; // a proposal is for the day grid, today only
        // A rebuild after a nudge or a drop replaces the grid: the keyboard stays on the new one.
        var refocus = _refocusGrid || _root.GetVisualDescendants().OfType<TimeGridCanvas>().Any(c => c.IsFocused);
        _refocusGrid = refocus; // stays set until the new grid has the keyboard, so a second rebuild right behind the first does not lose it
        KeepDraft();
        _scrollReady = false;
        _gridScroll = null;
        _layoutClass = LayoutClass(Bounds.Width);
        var mode = Mode;
        if (mode == CalendarMode.Month && Bounds.Height > 0) _monthVisible = MonthVisibleFor(Bounds.Height);

        if (s_quickDay is { } quick && quick != Selected) { s_quickDay = null; s_draft = ""; } // the field belongs to the selected day
        var tasks = _tasks();
        Control body = mode switch
        {
            CalendarMode.Month => BuildMonth(tasks),
            CalendarMode.Year => BuildYear(tasks),
            CalendarMode.Day => BuildGrid(tasks, mode),
            _ => BuildColumns(tasks, mode),
        };

        var main = new DockPanel();
        var header = Header();
        if (Hosted) HostHeader(header);
        else
        {
            DockPanel.SetDock(header, Dock.Top);
            main.Children.Add(header);
        }
        main.Children.Add(body);

        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        layout.Children.Add(main);
        var wide = Bounds.Width == 0 || Bounds.Width >= 1000;
        _panel = null;
        if (wide && ShowDayPanel)
        {
            _panel = new DayPanel(Selected, tasks, _host, _defaults, id => Shell.OpenTask?.Invoke(id.Id()), PanelAddRow(Selected)) { Width = 300 };
            Grid.SetColumn(_panel, 1); layout.Children.Add(_panel);
        }
        _root.Children.Clear();
        _root.Children.Add(layout);
        PreviewAfterBuild?.Invoke(this);
        if (refocus) Dispatcher.UIThread.Post(() => { if (_root.GetVisualDescendants().OfType<TimeGridCanvas>().FirstOrDefault() is { } grid) { grid.Focus(); _refocusGrid = false; } }, DispatcherPriority.Input);
        if (_gridScroll is { } scroll)
        {
            var y = s_scroll;
            EventHandler? once = null;
            once = (_, _) => { if (scroll.Viewport.Height <= 0 || scroll.Extent.Height <= 0) return; scroll.LayoutUpdated -= once; scroll.Offset = new Vector(0, y); _scrollReady = true; };
            scroll.LayoutUpdated += once;
        }
    }

    /// <summary>Content width below which the header trades the Day / Week / Month / Year pills for a ComboBox and shortens the period title.</summary>
    internal const double CompactBelow = 1100;

    /// <summary>Whether the header lives in the workspace's toolbar row (the Calendar section) instead of in a row of its own.</summary>
    bool Hosted => _title is null && this.FindAncestorOfType<WorkspaceView>() is not null;

    bool Compact => Bounds.Width > 0 && Bounds.Width < CompactBelow;

    /// <summary>The header title: long where there is room, short ("Dec 2026", "Dec 12, 2026") where there is not.</summary>
    string HeaderTitle(bool compact)
    {
        if (!compact) return PeriodTitle();
        return Mode == CalendarMode.Month
            ? $"{DayNames.ShortMonths[Anchor.Month - 1]} {Anchor.Year}"
            : CalendarPeriods.Title(Mode, Anchor, Ui.FirstWeekday);
    }

    /// <summary>Puts the header in the workspace's toolbar row (null takes it out again).</summary>
    void HostHeader(Control? header)
    {
        _hostedIn = this.FindAncestorOfType<WorkspaceView>();
        _hostedIn?.SetToolbarHeader(header);
    }

    Control Header()
    {
        var mode = Mode;
        var hosted = Hosted;
        var compact = Compact;
        var wide = Bounds.Width == 0 || Bounds.Width >= 1000;
        // One row: navigation, the period title (it shrinks first), then the view switcher and the day-panel toggle. Hosted in the workspace's toolbar row
        // the search box and the actions follow on the same line; every control is 32 px and centred.
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), VerticalAlignment = VerticalAlignment.Center };
        bar.Margin = hosted ? new Thickness(0, 3, 0, 3) : new Thickness(18, 8, 18, 6);
        var nav = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        nav.Children.Add(Icon(Symbol.ChevronLeft, "Previous period", "Previous period (←)", () => Shift(-1)));
        nav.Children.Add(Icon(Symbol.ChevronRight, "Next period", "Next period (→)", () => Shift(1)));
        var today = Ui.Pill("Today", false, GoToToday);
        today.Height = 32; today.VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(today, "Jump to today (Ctrl+Alt+T)");
        AutomationProperties.SetName(today, "Today");
        nav.Children.Add(today);
        // On the Calendar page the period is the page title, so it takes the app's page-title style (28, Fraunces); under a list's own title it stays a quiet label.
        var title = _title is null
            ? new TextBlock { Text = HeaderTitle(compact), Classes = { "screenTitle" }, VerticalAlignment = VerticalAlignment.Center }
            : new TextBlock { Text = HeaderTitle(compact), FontSize = 14, Foreground = Ui.B("TextSecondary"), VerticalAlignment = VerticalAlignment.Center };
        if (_title is null && compact) title.FontSize = 22;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.Margin = new Thickness(14, 0, 12, 0);

        var shown = mode is CalendarMode.ThreeDay or CalendarMode.FiveDay ? CalendarMode.Week : mode;
        var modes = new[] { (CalendarMode.Day, "Day"), (CalendarMode.Week, "Week"), (CalendarMode.Month, "Month"), (CalendarMode.Year, "Year") };
        Control switcher;
        if (compact)
        {
            var combo = new ComboBox { ItemsSource = modes.Select(m => m.Item2).ToList(), SelectedIndex = Array.FindIndex(modes, m => m.Item1 == shown), Width = 104, Height = 32, MinHeight = 32, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(combo, "Calendar view");
            ToolTip.SetTip(combo, "Calendar view");
            // Switching rebuilds the header, so it waits until the drop-down has finished closing.
            combo.SelectionChanged += (_, _) => { if (combo.SelectedIndex is >= 0 and var i && modes[i].Item1 != shown) Dispatcher.UIThread.Post(() => Mode = modes[i].Item1); };
            switcher = combo;
        }
        else
        {
            var pills = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            foreach (var (m, text) in modes)
            {
                var target = m;
                var pill = Ui.Pill(text, shown == m, () => Mode = target, 56);
                pill.Height = 28; pill.CornerRadius = new CornerRadius(6); pill.VerticalAlignment = VerticalAlignment.Center;
                AutomationProperties.SetName(pill, text);
                pills.Children.Add(pill);
            }
            switcher = new Border { Child = pills, Background = Ui.B("Tray"), CornerRadius = new CornerRadius(8), Padding = new Thickness(2), Height = 32, VerticalAlignment = VerticalAlignment.Center };
        }
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(switcher);
        // The day panel only exists in a wide window, so the toggle only shows there.
        if (wide)
        {
            var panelToggle = Icon(Symbol.PanelRight, ShowDayPanel ? "Hide the day panel" : "Show the day panel", ShowDayPanel ? "Hide the day panel" : "Show the day panel", () => ShowDayPanel = !ShowDayPanel);
            panelToggle.Foreground = Ui.B(ShowDayPanel ? "TextPrimary" : "TextSecondary");
            right.Children.Add(panelToggle);
        }
        if (hosted) right.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(title, 1); Grid.SetColumn(right, 2);
        bar.Children.Add(nav); bar.Children.Add(title); bar.Children.Add(right);
        if (hosted) return bar;
        Control head = bar;
        if (_title is not null)
        {
            // Calendar layout of a list scope: the page title takes its own first row, on the bar's left edge (as on the Mac, where it follows the content's inset).
            var page = new TextBlock { Text = _title, Classes = { "screenTitle" }, Margin = new Thickness(18, 12, 18, 0) };
            var stack = new StackPanel();
            stack.Children.Add(page); stack.Children.Add(bar);
            head = stack;
        }
        return new Border { Child = head, BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(0, 0, 0, 1) };
    }

    /// <summary>A 32 x 32 icon button with a tooltip and a Narrator name.</summary>
    static Button Icon(Symbol symbol, string name, string tip, Action click)
    {
        var button = new Button
        {
            Content = new SymbolIcon { Symbol = symbol, FontSize = 16 }, Background = Brushes.Transparent, Width = 32, Height = 32, Padding = new Thickness(0), CornerRadius = new CornerRadius(8),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(button, tip);
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    // ---- Month and year ----

    Control BuildMonth(IReadOnlyList<JsonObject> tasks)
    {
        var grid = MonthGrid.Build(Anchor, tasks.Where(t => !t.Bool("is_heading")), _host.Today, Ui.FirstWeekday, _host.ZoneId, _monthVisible);
        var view = new MonthView(grid, Selected, _host, _monthVisible, Select, AddOn, id => Shell.OpenTask?.Invoke(id.Id()), DropOnDay, day => QuickField(day, false));
        var dock = new DockPanel();
        if (grid.UndatedFooter is { } footer)
        {
            var text = Ui.Text(footer, 12, "TextSecondary"); text.Margin = new Thickness(18, 8);
            DockPanel.SetDock(text, Dock.Bottom); dock.Children.Add(text);
        }
        dock.Children.Add(view);
        return dock;
    }

    /// <summary>The "+" on a day (and a double click on a month day or a day column): quick add for that day.</summary>
    void AddOn(DateOnly day) => BeginQuickAdd(day);

    internal async Task DropOnDay(JsonObject task, DateOnly day)
    {
        // As on the Mac: the day changes (keeping the clock), the task goes to the end of its band in that day's order, and it leaves This Evening.
        var changes = CalendarColumns.Drop(task, day, _host.Rows("tasks"), _host.Rows("view_orders"), _host.UserId, _host.Today, _host.Zone);
        if (changes.Count == 0) return;
        await TaskActions.Current.RunAsync(changes, "Moved to " + Models.ShellModel.ShortDay(day, _host.Today), Ui.InverseOf(changes));
    }

    Control BuildYear(IReadOnlyList<JsonObject> tasks)
        => new YearView(Anchor.Year, tasks, _host.Today, Ui.FirstWeekday, _host.ZoneId, day =>
        {
            s_anchor = day; s_selected = day;
            Mode = CalendarMode.Month;
        });

    // ---- Card columns (3 days, 5 days, week) ----

    Control BuildColumns(IReadOnlyList<JsonObject> tasks, CalendarMode mode)
    {
        var days = CalendarPeriods.Days(mode, Anchor, Ui.FirstWeekday);
        return new DayColumnsView(_host, days, tasks, _host.Rows("view_orders"), Selected,
            day => { if (day != Selected) { s_selected = day; Rebuild(); } }, t => Shell.OpenTask?.Invoke(t.Id()), DropOnDay, AddOn, day => QuickField(day, false));
    }

    // ---- Hour grid (Day) ----

    WorkingHours? WorkingHoursPref()
    {
        var rows = _host.Rows("view_preferences");
        var row = rows.FirstOrDefault(r => r.Id() == "planner" && r["working_hours"] is not null) ?? rows.FirstOrDefault(r => r["working_hours"] is JsonObject);
        if (row?["working_hours"] is { } doc) { try { return WorkingHours.FromDocument(doc); } catch (PlannerFailure) { } }
        return new WorkingHours();
    }

    Control BuildGrid(IReadOnlyList<JsonObject> source, CalendarMode mode)
    {
        var zone = _host.Zone;
        var days = CalendarPeriods.Days(mode, Anchor, Ui.FirstWeekday);
        var work = new PlannerProductiveWork(source);
        var hours = WorkingHoursPref();
        var readings = days.Select(d => new PlannerDayReading(work, CalendarServices.Hub.PlannerEventsOn(d, zone), d, hours, zone)).ToList();
        var gridDays = new List<GridDay>();
        for (var i = 0; i < days.Count; i++)
        {
            (int, int)? working = null;
            if (hours?.Interval(days[i], zone) is { } w)
                working = ((int)TaskPlanner.WallMinute(w.Start, days[i], zone), (int)TaskPlanner.WallMinute(w.End, days[i], zone));
            gridDays.Add(new GridDay(days[i], readings[i].Timeline, working));
        }

        var canvas = new TimeGridCanvas();
        canvas.Set(gridDays, zone, _host.Today);
        canvas.ReopenDraft();
        canvas.Opened += t => Shell.OpenTask?.Invoke(t.Id());
        canvas.EventOpened += ev => _ = EventSheet.ShowAsync(ev);
        canvas.DaySelected += d => { if (d != Selected) { s_selected = d; Dispatcher.UIThread.Post(Rebuild); } };
        canvas.Moved += async (task, day, minute) => await Plan(task, TimeGridGeometry.InstantOf(day, minute, zone), null, "Moved task");
        canvas.Resized += async (task, minutes) =>
        {
            if (TaskPlanning.Start(task, zone) is not { } start) { Shell.Toast?.Invoke("Give this task a time before changing its length."); return; }
            await Plan(task, start, minutes, "Changed length");
        };
        canvas.Created += async (day, start, minutes, text) =>
        {
            var fields = _defaults?.Clone() ?? new JsonObject();
            try { foreach (var (k, v) in TaskPlanner.Fields(new JsonObject(), TimeGridGeometry.InstantOf(day, start, zone), zone, minutes)) fields[k] = v?.DeepClone(); }
            catch (PlannerFailure f) { Shell.Toast?.Invoke(f.Message); return; }
            await TaskActions.Current.AddAsync(text, fields);
        };
        // A click on an empty slot opens "Schedule a task" at that time (the Mac's planner slot).
        canvas.SlotClicked += (day, minute) => _ = OpenScheduleAsync(null, TimeGridGeometry.InstantOf(day, minute, zone));
        canvas.BlockAction += async (task, action) => await OnBlockAction(task, action);
        canvas.Dropped += async (task, day, minute) => await DropOnGrid(task, day, minute);
        if (s_plan is { } proposal)
        {
            canvas.GhostMoved += (id, start) => { if (s_plan is { } p) { s_plan = p.Moving(id, start); Rebuild(); } };
            canvas.GhostNudged += (id, delta) => { if (s_plan is { } p) { s_plan = p.Moving(id, delta); Rebuild(); } };
            canvas.GhostRemoved += id =>
            {
                if (s_plan is not { } p) return;
                var index = p.Blocks.FindIndex(b => b.TaskId == id);
                s_plan = p.Removing(id);
                var next = s_plan.Blocks.Count == 0 ? null : s_plan.Blocks[Math.Min(Math.Max(0, index), s_plan.Blocks.Count - 1)].TaskId;
                canvas.SelectGhost(next);
                Rebuild();
            };
            if (canvas.SelectedGhostId is not { } chosen || proposal.Blocks.All(b => b.TaskId != chosen)) canvas.SelectGhost(proposal.Blocks.FirstOrDefault()?.TaskId);
            canvas.SetGhosts(Ghosts(proposal, source));
        }

        _gridScroll = new ScrollViewer { Content = canvas, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        if (s_scroll < 0) s_scroll = Math.Max(0, readings.Min(r => r.InitialHourIndex) * TimeGridCanvas.HourHeight - TimeGridCanvas.LabelLead);

        var column = new DockPanel();
        var heads = new Grid { Margin = new Thickness(0, 6, 0, 2) };
        heads.ColumnDefinitions.Add(new ColumnDefinition(TimeGridCanvas.Gutter, GridUnitType.Pixel));
        for (var i = 0; i < days.Count; i++) heads.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        for (var i = 0; i < days.Count; i++)
        {
            var head = DayHead(days[i], mode != CalendarMode.Day);
            Grid.SetColumn(head, i + 1); heads.Children.Add(head);
        }
        if (mode != CalendarMode.Day) { DockPanel.SetDock(heads, Dock.Top); column.Children.Add(heads); }

        if (mode == CalendarMode.Day)
        {
            var cap = readings[0].Capacity;
            var line = $"{Fmt(cap.EstimatedMinutes)} planned · {Fmt(Math.Max(0, cap.AfterKnownWork))} free";
            // The day's header: its capacity line and a "+ Add task" that adds an untimed task to the day (a timed one is a double click or a drag on the grid).
            var addDay = new Button
            {
                Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new SymbolIcon { Symbol = Symbol.Add, FontSize = 12, Foreground = Ui.B("Crimson") }, Ui.Text("Add task", 12, "TextPrimary", FontWeight.Medium, false) } },
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(8, 3), MinHeight = 26, CornerRadius = new CornerRadius(6), Tag = "addday",
            };
            ToolTip.SetTip(addDay, "Add a task to " + Models.ShellModel.ShortDay(days[0], _host.Today) + " (N)");
            addDay.Click += (_, _) => BeginQuickAdd(days[0]);
            var stripRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            stripRow.Children.Add(Ui.Text(cap.WorkingMinutes == 0 ? $"{Fmt(cap.EstimatedMinutes)} planned" : line, 12, "TextSecondary"));
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            actions.Children.Add(ScheduleMyDayButton(days[0]));
            actions.Children.Add(ScheduleMenuButton(days[0]));
            actions.Children.Add(addDay);
            Grid.SetColumn(actions, 1); stripRow.Children.Add(actions);
            var strip = new Border { Background = Ui.B("Tray"), Padding = new Thickness(18, 4, 12, 4), Child = stripRow };
            DockPanel.SetDock(strip, Dock.Top); column.Children.Add(strip);
            if (s_plan is { } open) { var proposalStrip = ProposalStrip(open, source); DockPanel.SetDock(proposalStrip, Dock.Top); column.Children.Add(proposalStrip); }
            if (QuickField(days[0], false) is { } quick)
            {
                var wrapQuick = new Border { Padding = new Thickness(18, 8, 18, 4), Child = quick };
                DockPanel.SetDock(wrapQuick, Dock.Top); column.Children.Add(wrapQuick);
            }
        }

        if (readings.Any(r => r.AllDay.Count > 0 || r.AllDayEvents.Count > 0))
        {
            var allDay = new Grid { Margin = new Thickness(0, 2, 0, 6) };
            allDay.ColumnDefinitions.Add(new ColumnDefinition(TimeGridCanvas.Gutter, GridUnitType.Pixel));
            for (var i = 0; i < days.Count; i++) allDay.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            var label = Ui.Text("all-day", 12, "TextSecondary"); label.HorizontalAlignment = HorizontalAlignment.Right; label.Margin = new Thickness(0, 4, 8, 0); label.VerticalAlignment = VerticalAlignment.Top;
            allDay.Children.Add(label);
            for (var i = 0; i < days.Count; i++)
            {
                var stack = new StackPanel { Spacing = 2, Margin = new Thickness(3, 0) };
                var lane = readings[i].AllDayEvents.Count + readings[i].AllDay.Count;
                foreach (var ev in readings[i].AllDayEvents.Take(3)) stack.Children.Add(AllDayEventChip(ev));
                foreach (var task in readings[i].AllDay.Take(Math.Max(0, 3 - readings[i].AllDayEvents.Count))) stack.Children.Add(AllDayChip(task));
                if (lane > 3) stack.Children.Add(Ui.Text($"+{lane - 3} more", 12, "TextSecondary").WithMargin(6, 0, 0, 0));
                Grid.SetColumn(stack, i + 1); allDay.Children.Add(stack);
            }
            var wrap = new Border { Child = allDay, BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(0, 0, 0, 1) };
            DockPanel.SetDock(wrap, Dock.Top); column.Children.Add(wrap);
        }
        column.Children.Add(_gridScroll);
        return column;
    }

    static string Fmt(int minutes) => minutes == 0 ? "0m" : Models.ShellModel.FormatMinutes(minutes);

    // ---- Time blocking from the Day view: Schedule a task, drops, block actions ----

    /// <summary>Opens "Schedule a task…" (the chooser when <paramref name="task"/> is null, else that task's form) at a time.</summary>
    internal Task OpenScheduleAsync(JsonObject? task, DateTimeOffset start)
        => ScheduleTaskSheet.ShowAsync(_host, task, start, SaveSchedule);

    /// <summary>Opens the schedule form for a task at its own time (or 9:00 of the shown day). For the menus of blocks and all-day chips.</summary>
    internal Task OpenScheduleAsync(JsonObject task)
        => OpenScheduleAsync(task, TimeGridGeometry.InstantOf(Mode == CalendarMode.Day ? Anchor : Selected, 9 * 60, _host.Zone));

    /// <summary>The sheet's Save: one undoable edit, with the overlaps named after it.</summary>
    async Task<string?> SaveSchedule(JsonObject task, JsonObject fields)
    {
        var applied = new JsonObject();
        foreach (var (k, v) in fields) applied[k] = v?.DeepClone();
        try
        {
            if (!await TaskActions.Current.PatchAsync(task, fields, "Scheduled")) return "The task could not be scheduled. Your choices are still here; try again.";
            var after = _host.Find("tasks", task.Id()) ?? task;
            if (TaskPlanning.Start(after, _host.Zone) is { } start)
            {
                var clashes = TaskPlanner.Conflicts(after, start, Row.DurationMinutes(after), _host.Rows("tasks"), CalendarServices.Hub.PlannerEventsOn(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, _host.Zone).DateTime), _host.Zone), _host.Zone);
                Shell.Toast?.Invoke(clashes.Count == 0 ? "Scheduled" : "Scheduled · overlaps " + string.Join(", ", clashes.Take(3)));
            }
            return null;
        }
        catch (PlannerFailure failure) { return failure.Message; }
    }

    /// <summary>A chip or a day-panel row was dropped on the grid at a day and minute: it gets that start (its estimate stays), as one undoable edit.</summary>
    async Task DropOnGrid(JsonObject task, DateOnly day, int minute)
    {
        var live = _host.Find("tasks", task.Id()) ?? task;
        if (live.Bool("completed")) return;
        var start = TimeGridGeometry.InstantOf(day, minute, _host.Zone);
        await Plan(live, start, null, "Scheduled for " + TimeFormat.Short(start, _host.Zone));
    }

    /// <summary>A block's menu items and keys: 15 minutes earlier / later, add / remove 15 minutes, move to all day, schedule, complete.</summary>
    async Task OnBlockAction(JsonObject task, GridBlockAction action)
    {
        var live = _host.Find("tasks", task.Id()) ?? task;
        var zone = _host.Zone;
        switch (action)
        {
            case GridBlockAction.Schedule: await OpenScheduleAsync(live); break;
            case GridBlockAction.Complete: await TaskActions.Current.CompleteSelectionAsync([live]); break;
            case GridBlockAction.Earlier or GridBlockAction.Later:
                if (PlannerBlockActions.Nudged(live, action == GridBlockAction.Earlier ? -PlannerBlockActions.Step : PlannerBlockActions.Step, zone) is not { } to) { Shell.Toast?.Invoke("Give this task a time first."); break; }
                await Plan(live, to, null, "Moved to " + TimeFormat.Short(to, zone));
                break;
            case GridBlockAction.Longer or GridBlockAction.Shorter:
                if (PlannerBlockActions.ResizeFields(live, action == GridBlockAction.Longer ? PlannerBlockActions.Step : -PlannerBlockActions.Step) is not { } fields) break;
                await TaskActions.Current.PatchAsync(live, fields, "Estimate: " + TimeFormat.Duration((int)(Row.NumberOf(fields["duration_minutes"]) ?? 0)));
                break;
            case GridBlockAction.AllDay:
                await TaskActions.Current.PatchAsync(live, PlannerBlockActions.RemoveTimeFields(live, Anchor), "Moved to all day");
                break;
        }
    }

    TaskMenuOptions ChipMenu(JsonObject task) => new()
    {
        Planning = () =>
        {
            var schedule = new MenuItem { Header = "Schedule…" };
            schedule.Click += (_, _) => _ = OpenScheduleAsync(_host.Find("tasks", task.Id()) ?? task);
            return new object[] { new Separator(), schedule };
        },
    };

    Control ScheduleMenuButton(DateOnly day)
    {
        var schedule = new MenuItem { Header = "Schedule a task…", Icon = new SymbolIcon { Symbol = Symbol.ClockAlarm, FontSize = 14 }, Tag = "plannerSchedule" };
        schedule.Click += (_, _) => _ = OpenScheduleAsync(null, TimeGridGeometry.InstantOf(day, 9 * 60, _host.Zone));
        var button = new Button
        {
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { Ui.Text("Schedule", 12, "TextPrimary", FontWeight.Medium, false), new SymbolIcon { Symbol = Symbol.ChevronDown, FontSize = 10, Foreground = Ui.B("TextSecondary") } } },
            Background = Brushes.Transparent, BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(1), Padding = new Thickness(9, 3), MinHeight = 26, CornerRadius = new CornerRadius(6),
            Tag = "plannerScheduleMenu", Flyout = new MenuFlyout { Items = { schedule } },
        };
        AutomationProperties.SetName(button, "Schedule");
        ToolTip.SetTip(button, "Give a task a time on this day");
        return button;
    }

    Control ScheduleMyDayButton(DateOnly day)
    {
        if (s_plan is not null) return new Border();
        var today = day == _host.Today;
        var button = new Button
        {
            Content = Ui.Text("Schedule my day", 12, "TextPrimary", FontWeight.Medium, false), Background = Brushes.Transparent, BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 3), MinHeight = 26, CornerRadius = new CornerRadius(6), Tag = "scheduleMyDay", IsEnabled = today,
        };
        ToolTip.SetTip(button, today ? "Propose a time for each task you estimated today (Ctrl+Alt+S)" : "Schedule my day plans today. Go to today first.");
        button.Click += (_, _) => StartProposal();
        return button;
    }

    // ---- Schedule my day on the Day grid ----

    /// <summary>
    /// Starts Schedule my day on the grid when a Day view of today is showing (the Plan menu's Ctrl+Alt+S uses it); false when the dialog should open instead.
    /// </summary>
    public static bool TryStartProposal() => s_active is { Mode: CalendarMode.Day, IsEffectivelyVisible: true } calendar && calendar.Anchor == calendar._host.Today && calendar.StartProposal();

    /// <summary>The open proposal's blocks (for the self test).</summary>
    internal static IReadOnlyList<SchedulePlan.Block> ProposalBlocks => s_plan?.Blocks ?? [];

    SchedulePlan MakePlan(IEnumerable<string> removed)
    {
        var plan = SchedulePlan.Make(RitualData.Tasks, RitualData.Events, RitualData.Today, RitualData.Hours, RitualData.Zone, RitualData.EveningIds, s_planEvening, RitualData.Instant);
        foreach (var id in removed) plan = plan.Removing(id);
        return plan;
    }

    /// <summary>Proposes a start for every estimated task of today as dashed ghost blocks on the grid. Nothing is written until Apply.</summary>
    internal bool StartProposal()
    {
        if (Mode != CalendarMode.Day) return false;
        if (Anchor != _host.Today) { Shell.Toast?.Invoke("Schedule my day plans today. Go to today first."); return true; }
        s_planDismissed.Clear();
        var plan = MakePlan([]);
        if (plan.State == SchedulePlan.PlanState.NeedsEstimates) { Shell.Run("plan.day"); return true; }
        if (plan.State != SchedulePlan.PlanState.Proposal)
        {
            Shell.Toast?.Invoke(plan.State == SchedulePlan.PlanState.NothingToPlan ? "Nothing to schedule today. Give tasks today's date and an estimate, then try again." : "Nothing fits in the hours that are left.");
            return true;
        }
        s_plan = plan; s_planDay = _host.Today;
        // The first ghost comes into view, an hour above it.
        var first = TaskPlanner.WallMinute(plan.Blocks[0].Start, s_planDay, _host.Zone);
        _scrollReady = false; s_scroll = Math.Max(0, (Math.Floor(first / 60) - 1) * TimeGridCanvas.HourHeight - TimeGridCanvas.LabelLead);
        TimeGridCanvas.Current?.SelectGhost(plan.Blocks[0].TaskId);
        Rebuild();
        // The keys (arrows, Delete, Enter, Esc) act on the grid.
        Dispatcher.UIThread.Post(() => _root.GetVisualDescendants().OfType<TimeGridCanvas>().FirstOrDefault()?.Focus(), DispatcherPriority.Input);
        return true;
    }

    internal void DiscardProposal() { if (s_plan is null) return; s_plan = null; s_planDismissed.Clear(); Rebuild(); }

    internal async Task ApplyProposalAsync()
    {
        if (s_plan is not { } plan || plan.State != SchedulePlan.PlanState.Proposal || s_planApplying) return;
        s_planApplying = true;
        try
        {
            var changes = plan.Changes(SchedulePlan.TodayTasks(RitualData.Tasks, RitualData.TodayKey, RitualData.Zone));
            if (changes.Count == 0) { DiscardProposal(); return; }
            // One undo group for the whole day.
            if (!await RitualData.RunAsync(changes.Select(c => RitualData.PatchEdit(c.Task, c.Fields)), "Schedule my day")) { Shell.Toast?.Invoke("That could not be saved. Try again."); return; }
            s_plan = null; s_planDismissed.Clear();
            Shell.Toast?.Invoke(changes.Count == 1 ? "Scheduled 1 task" : $"Scheduled {changes.Count} tasks");
            Rebuild();
        }
        finally { s_planApplying = false; }
    }

    IReadOnlyList<GridGhost> Ghosts(SchedulePlan plan, IReadOnlyList<JsonObject> source)
    {
        var byId = source.GroupBy(t => t.Id()).ToDictionary(g => g.Key, g => g.First());
        return plan.Blocks.Select(b =>
        {
            byId.TryGetValue(b.TaskId, out var task);
            var project = task is null ? null : Ui.ProjectOf(task, _host);
            var meta = $"{plan.Clock(b.Start)}–{plan.Clock(b.End)} · {SchedulePlan.Duration(b.Minutes)}" + (task is null ? "" : " · " + (project?.StrOr("name") is { Length: > 0 } name ? name : "Inbox"));
            return new GridGhost(b.TaskId, task?.StrOr("title") ?? "Task", meta, task is null ? Ui.B("TextTertiary") : Ui.ProjectBrush(task, _host), b.Start, b.Minutes, plan.IsFlagged(b.TaskId));
        }).ToList();
    }

    /// <summary>The proposal's strip under the day's header: the headline with Discard and Apply, an overlap notice with Re-fit, the This Evening option and the tasks that did not fit (each with Tomorrow and Someday).</summary>
    Control ProposalStrip(SchedulePlan plan, IReadOnlyList<JsonObject> source)
    {
        var byId = source.GroupBy(t => t.Id()).ToDictionary(g => g.Key, g => g.First());
        var panel = new StackPanel { Spacing = 6, Tag = "scheduleProposal" };
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6 };
        var headline = Ui.Text(plan.Headline, 12.5, "TextPrimary", FontWeight.SemiBold); headline.Tag = "scheduleHeadline";
        head.Children.Add(headline);
        var discard = new Button { Content = "Discard", Tag = "scheduleDiscard", Padding = new Thickness(12, 3), MinHeight = 28 };
        ToolTip.SetTip(discard, "Discard the proposal (Esc)");
        discard.Click += (_, _) => DiscardProposal();
        var apply = new Button { Content = "Apply", Tag = "scheduleApply", Padding = new Thickness(14, 3), MinHeight = 28, IsEnabled = plan.State == SchedulePlan.PlanState.Proposal };
        apply.Classes.Add("primary");
        ToolTip.SetTip(apply, "Give these tasks their times (Enter). One Undo takes them all back.");
        apply.Click += async (_, _) => await Taskfold.App.Platform.UiGuard.Run(ApplyProposalAsync, "ScheduleMyDay");
        Grid.SetColumn(discard, 1); Grid.SetColumn(apply, 2); head.Children.Add(discard); head.Children.Add(apply);
        panel.Children.Add(head);
        if (plan.State == SchedulePlan.PlanState.Proposal)
            panel.Children.Add(Ui.Text("Drag a block to move it. Up and Down move it 15 minutes, Delete takes it out.", 12, "TextSecondary", null, false));
        if (plan.OverlapNotice is { } notice && plan.State == SchedulePlan.PlanState.Proposal)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            row.Children.Add(new SymbolIcon { Symbol = Symbol.Warning, FontSize = 14, Foreground = Ui.B("Caution"), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(Ui.Text(notice.Replace(" · Re-fit", ""), 12, "Caution", FontWeight.SemiBold, false));
            var refit = new Button { Content = "Re-fit", Tag = "scheduleRefit" }; refit.Classes.Add("link");
            refit.Click += (_, _) => { s_plan = plan.Refitted(RitualData.Instant, RitualData.Tasks.ToList(), RitualData.Events, RitualData.EveningIds, s_planEvening); _refocusGrid = true; Rebuild(); };
            row.Children.Add(refit);
            panel.Children.Add(row);
        }
        var held = SchedulePlan.TodayTasks(RitualData.Tasks, RitualData.TodayKey, RitualData.Zone).Count(t => RitualData.EveningIds.Contains(t.Id()));
        if (held > 0 || s_planEvening)
        {
            var toggle = new CheckBox { Content = Ui.Text($"Also place This Evening tasks · {(held == 1 ? "1 task" : $"{held} tasks")}", 12, "TextPrimary", null, false), IsChecked = s_planEvening, Tag = "scheduleEvening" };
            toggle.IsCheckedChanged += (_, _) => { s_planEvening = toggle.IsChecked == true; s_plan = MakePlan(plan.Removed); _refocusGrid = true; Rebuild(); };
            panel.Children.Add(toggle);
        }
        var items = plan.DidntFit.Where(d => !s_planDismissed.Contains(d.TaskId) && (d.Reason != DayPlanSkip.NoEstimate || plan.State != SchedulePlan.PlanState.Proposal) && byId.ContainsKey(d.TaskId)).ToList();
        if (items.Count > 0)
        {
            panel.Children.Add(Ui.Text($"Didn't fit · {items.Count}", 12, "TextSecondary", FontWeight.SemiBold, false).WithMargin(0, 4, 0, 0));
            var list = new StackPanel { Spacing = 3 };
            foreach (var item in items)
            {
                var task = byId[item.TaskId];
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Tag = "scheduleDidntFit-" + item.TaskId };
                line.Children.Add(Ui.Text(task.StrOr("title"), 12.5, "TextPrimary"));
                line.Children.Add(Ui.Text(Row.DurationMinutes(task) is { } m ? TimeFormat.Duration(m) : "No estimate", 12, "TextSecondary", null, false));
                line.Children.Add(Link("Tomorrow", "scheduleTomorrow-" + item.TaskId, true, () => MoveUnplaced(task, tomorrow: true)));
                line.Children.Add(Ui.Text("·", 12, "TextSecondary", null, false));
                line.Children.Add(Link("Someday", "scheduleSomeday-" + item.TaskId, RitualData.CanSomeday(task), () => MoveUnplaced(task, tomorrow: false)));
                ToolTip.SetTip(line, item.Reason.Message());
                list.Children.Add(line);
            }
            panel.Children.Add(new ScrollViewer { Content = list, MaxHeight = 96, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        }
        return new Border { Background = Ui.B("Ground"), BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(18, 8, 14, 8), Child = panel };

        static Button Link(string text, string tag, bool enabled, Action click)
        {
            var b = new Button { Content = text, Tag = tag, IsEnabled = enabled, Padding = new Thickness(2, 0), MinHeight = 0, FontSize = 12 };
            b.Classes.Add("link");
            b.Click += (_, _) => click();
            return b;
        }
    }

    /// <summary>A task that did not fit goes to tomorrow or to Someday, and leaves the list (the Mac's per-item links).</summary>
    void MoveUnplaced(JsonObject task, bool tomorrow)
    {
        s_planDismissed.Add(task.Id());
        _ = Taskfold.App.Platform.UiGuard.Run(async () =>
        {
            var live = _host.Find("tasks", task.Id()) ?? task;
            if (tomorrow) await RitualData.ToDay([live], RitualData.Today.AddDays(1), "Move to tomorrow"); else await RitualData.ToSomeday([live]);
            _refocusGrid = true; // the link that was clicked is gone; Enter and Esc keep working on the grid
            Rebuild();
        }, "ScheduleMyDay");
    }

    Control DayHead(DateOnly day, bool compact)
    {
        var today = day == _host.Today;
        var selected = day == Selected;
        var name = Ui.Text(DayNames.ShortWeekdays[(int)day.DayOfWeek].ToUpperInvariant(), 12, today ? "Crimson" : "TextSecondary", FontWeight.SemiBold, false);
        name.LetterSpacing = 0.6;
        var number = Ui.Text(day.Day.ToString(), 18, today ? "OnCrimsonFill" : "TextPrimary", FontWeight.Medium, false);
        number.HorizontalAlignment = HorizontalAlignment.Center;
        var badge = new Border { Child = number, MinWidth = 32, Height = 32, CornerRadius = new CornerRadius(16), Background = today ? Ui.B("CrimsonFill") : selected && compact ? Ui.B("SelectionFill") : Brushes.Transparent, Padding = new Thickness(5, 0) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(10, 0, 0, 0), Background = Brushes.Transparent };
        row.Children.Add(name); row.Children.Add(badge);
        row.PointerPressed += (_, _) => { s_selected = day; Rebuild(); };
        return row;
    }

    Control AllDayChip(JsonObject task)
    {
        var brush = Ui.ProjectBrush(task, _host);
        var done = TaskCardParts.DrawnDone(task);
        var chip = new Border { Background = Ui.Tint(brush, 0.16), CornerRadius = new CornerRadius(5), Cursor = new Cursor(StandardCursorType.Hand), ClipToBounds = true, Tag = task };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0) };
        row.Classes.Add("hoverRow");
        row.Children.Add(new TextBlock { Text = task.StrOr("title"), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Ui.B(done ? "TextTertiary" : "TextPrimary"), TextDecorations = done ? TextDecorations.Strikethrough : null, Margin = new Thickness(7, 2), VerticalAlignment = VerticalAlignment.Center });
        chip.Child = row;
        // A click opens the task; dragged onto the hour grid it gets the time it is dropped on.
        GridDrag.Attach(chip, () => _host.Find("tasks", task.Id()) ?? task, () => Shell.OpenTask?.Invoke(task.Id()));
        TaskMenu.Attach(chip, _host, task, () => ChipMenu(task));
        var actions = TaskCardParts.MoreOnly(() => TaskCardParts.MenuOf(_host, task, chip, ChipMenu(task)));
        Grid.SetColumn(actions, 1); row.Children.Add(actions);
        return chip;
    }

    /// <summary>An all-day calendar event in the all-day lane: "Title · All day · Calendar", a neutral chip with the calendar's colour bar.</summary>
    Control AllDayEventChip(PlannerEvent ev)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("3,*") };
        grid.Children.Add(new Border { Background = TimeGridCanvas.EventBrush(ev.Color), CornerRadius = new CornerRadius(5, 0, 0, 5) });
        var text = new TextBlock { Text = CalendarEventText.AllDayLine(ev), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Ui.B("TextPrimary"), Margin = new Thickness(7, 2) };
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        var chip = new Border { Background = Ui.B("Tray"), CornerRadius = new CornerRadius(5), Child = grid, ClipToBounds = true, Cursor = new Cursor(StandardCursorType.Hand) };
        ToolTip.SetTip(chip, CalendarEventText.AllDayLine(ev));
        chip.PointerPressed += (_, e) => { if (e.GetCurrentPoint(chip).Properties.IsLeftButtonPressed) _ = EventSheet.ShowAsync(ev); };
        return chip;
    }

    /// <summary>Schedules a task at an instant (and optionally an estimate); a refusal is shown as a message.</summary>
    async Task Plan(JsonObject task, DateTimeOffset start, int? minutes, string label)
    {
        try
        {
            var fields = TaskPlanner.Fields(task, start, _host.Zone, minutes);
            if (!await TaskActions.Current.PatchAsync(task, fields, label)) return;
            var length = minutes ?? Row.DurationMinutes(task);
            var clashes = TaskPlanner.Conflicts(task, start, length, _host.Rows("tasks"), CalendarServices.Hub.PlannerEventsOn(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, _host.Zone).DateTime), _host.Zone), _host.Zone);
            if (clashes.Count > 0) Shell.Toast?.Invoke("Overlaps: " + string.Join(", ", clashes.Take(3)));
        }
        catch (PlannerFailure failure) { Shell.Toast?.Invoke(failure.Message); }
    }
}
