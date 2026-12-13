using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views;

/// <summary>The main workspace: sidebar, task list, capture, inspector.</summary>
public partial class WorkspaceView : UserControl
{
    readonly ShellModel _model;
    readonly AppHost _host;
    readonly TaskActions _actions;
    readonly DispatcherTimer _stripTimer = new() { Interval = TimeSpan.FromSeconds(6) };
    JsonObject? _captureDefaults;
    TopLevel? _topLevel;
    bool _refocusList;
    bool _refreshQueued;

    public WorkspaceView() : this(AppHost.Current) { }

    public WorkspaceView(AppHost host)
    {
        _host = host;
        _actions = TaskActions.Current ?? (TaskActions.Current = new TaskActions(host));
        _model = new ShellModel(host);
        Shell.Model = _model;
        InitializeComponent();
        Controls.QuickCompletionPopup.Attach(CaptureBox, () => _captureDefaults?.Str("project_id"));
        DataContext = _model;
        var profile = new ProfileRow(_model);
        profile.Changed += () => DescribeAccount(profile);
        ProfileHost.Content = profile;
        DescribeAccount(profile);

        _model.Rebuilt += OnRebuilt;
        _model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ShellModel.Section)) OnSectionChanged(); };
        _stripTimer.Tick += (_, _) => { Strip.IsVisible = false; _stripTimer.Stop(); };
        SizeChanged += (_, _) => ApplyWidthRules();

        // What other screens call (a Calendar chip, a Board card, a search result, a reminder) is a click: the popover opens, the keyboard stays where it was.
        Shell.OpenTask = id => OpenTask(id, false);
        Views.Detail.DetailHooks.VisibleTaskIds = () => _model.Rows.OfType<TaskLine>().Select(r => r.Id).ToList();
        Views.Detail.DetailHooks.CloseInspector = () => CloseTaskPopover(false);
        Views.Detail.DetailHooks.ShowDetails = ShowDetails;
        AttachPopover();
        AttachSearch();
        Views.Detail.DetailHooks.OpenTaskId = () => _openTask;
        Shell.FocusCapture = NewTask;
        Shell.Toast = text => ShowStrip(text, false);

        AttachedToVisualTree += (_, _) =>
        {
            _host.DataChanged += QueueRefresh;
            _host.SyncStateChanged += _model.RefreshAccount;
            MentionState.Changed += OnMentionsChanged;
            UpdateTools();
            _host.Notice += OnNotice;
            _actions.Performed += OnPerformed;
            _actions.Failed += OnNotice;
            // On the window, so shortcuts still work when nothing has the focus (a focused row that was rebuilt or deleted).
            _topLevel = TopLevel.GetTopLevel(this);
            _topLevel?.AddHandler(KeyDownEvent, OnPreviewKey, RoutingStrategies.Tunnel);
            _topLevel?.AddHandler(PointerPressedEvent, OnWindowPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            _model.Refresh();
            OnSectionChanged();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _host.DataChanged -= QueueRefresh;
            _host.SyncStateChanged -= _model.RefreshAccount;
            MentionState.Changed -= OnMentionsChanged;
            _host.Notice -= OnNotice;
            _actions.Performed -= OnPerformed;
            _actions.Failed -= OnNotice;
            _topLevel?.RemoveHandler(KeyDownEvent, OnPreviewKey);
            _topLevel?.RemoveHandler(PointerPressedEvent, OnWindowPressed);
            CloseTaskPopover(false);
            CloseFinder(false);
            if (Shell.Finder == (Func<string?, bool>)ToggleFinder) Shell.Finder = null;
            if (Shell.FocusSearch == (Func<bool>)FocusSearch) Shell.FocusSearch = null;
            _topLevel = null;
        };
        Focusable = true;
        _model.Rebuilding += () => _refocusList = FocusIsInList();
        // Tunnelled: the list box itself would take Space, Enter and Alt+arrows (selection) before a bubbling handler ran.
        TaskList.AddHandler(KeyDownEvent, OnListKey, RoutingStrategies.Tunnel);
        Drag = new Drag.TaskDragController(this, _model, TaskList, ListScroll, SidebarList, DragLayer,
            () => TodayHeaderHost.Content as Daily.TodayHeaderView, Remember, () => new Drag.TaskDropActions(_host, _actions));
        Swipe = new Swipe.RowSwipeController(this, _model, TaskList, () => Drag.IsDragging, RunSwipeAsync);
    }

    /// <summary>Touchpad, touch and pen swipes on list rows.</summary>
    internal Swipe.RowSwipeController Swipe { get; }

    /// <summary>Runs what a swipe or a revealed button chose, through the same actions as the menus.</summary>
    internal async System.Threading.Tasks.Task RunSwipeAsync(string id, RowSwipeCommand command)
    {
        if (_model.Rows.OfType<TaskLine>().FirstOrDefault(r => r.Id == id) is not { } row) return;
        Remember();
        switch (command)
        {
            case RowSwipeCommand.Complete: await _actions.ToggleAsync(row.Record); break;
            case RowSwipeCommand.Tomorrow: await _actions.ScheduleAsync([row.Record], _host.Today.AddDays(1)); break;
            case RowSwipeCommand.Edit: OpenTask(row.Id); break;
            case RowSwipeCommand.Delete: await _actions.DeleteAsync([row.Record]); break;
        }
    }

    public ShellModel Model => _model;
    /// <summary>The pointer drag of rows, subtasks and sidebar items.</summary>
    internal Drag.TaskDragController Drag { get; }
    internal Drag.TaskDropActions Drops => new(_host, _actions);

    // ---- Refresh ----

    void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            var at = _openTask is { } o ? _model.Rows.OfType<TaskLine>().ToList().FindIndex(r => r.Id == o) : -1;
            _model.Refresh(); RefreshSectionHost();
            if (_openTask is { } open && _host.Find("tasks", open) is null) CloseVanishedPopover(at);
        }, DispatcherPriority.Background);
    }

    List<string> _keepSelection = new();

    void OnRebuilt()
    {
        var keep = _keepSelection;
        if (keep.Count > 0)
            foreach (var row in _model.Rows.OfType<TaskLine>().Where(r => keep.Contains(r.Id))) TaskList.SelectedItems?.Add(row);
        if (_refocusList) { _refocusList = false; Dispatcher.UIThread.Post(RestoreListFocus, DispatcherPriority.Loaded); }
    }

    bool FocusIsInList() => TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Visual focused && (focused == TaskList || TaskList.IsVisualAncestorOf(focused));

    /// <summary>A rebuilt list loses the focused row; put the focus back on the selected row (or the first) so the keys keep working.</summary>
    void RestoreListFocus()
    {
        if (!TaskList.IsEffectivelyVisible) return;
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox) return;
        var target = TaskList.SelectedItems?.OfType<object>().FirstOrDefault() ?? _model.Rows.OfType<TaskLine>().FirstOrDefault();
        if (target is not null && TaskList.ContainerFromItem(target) is { } container) container.Focus();
        else Focus();
    }

    List<TaskLine> Selected => TaskList.SelectedItems?.OfType<TaskLine>().ToList() ?? new();

    void Remember() => _keepSelection = Selected.Select(r => r.Id).ToList();

    void OnSectionChanged()
    {
        CloseTaskPopover(false);
        HideCapture();
        // The model refreshes its view settings right after the section changes; build the layout from those.
        Dispatcher.UIThread.Post(RefreshSectionHost, DispatcherPriority.Send);
        SubtitleText.IsVisible = _model.Subtitle.Length > 0;
    }

    // ---- Width rules: the sidebar rail and the list column ----

    /// <summary>The window width below which the sidebar becomes the 56 px icon rail; above <see cref="CenterAbove"/> the list column is centred, otherwise it hugs the left margin.</summary>
    const double RailBelow = 1000, CenterAbove = 1400, RailWidth = 56, SidebarWidth = 248, ListColumnWidth = 860;
    bool? _railOverride;

    bool UseRail => _railOverride ?? Bounds.Width is > 0 and < RailBelow;

    void OnToggleSidebar(object? sender, RoutedEventArgs e) => ToggleSidebar();

    /// <summary>Hamburger / Ctrl+B: flips between the full sidebar and the rail, whatever the window width suggests.</summary>
    /// <summary>The Calendar section puts its header (navigation, period title, view switcher) in the title slot of the toolbar row, so it shares the line with the search box and the actions; null empties the slot again.</summary>
    internal void SetToolbarHeader(Control? header)
    {
        ToolbarHeaderHost.Content = header;
        ToolbarHeaderHost.IsVisible = header is not null;
    }

    internal void ToggleSidebar() { _railOverride = !UseRail; ApplyWidthRules(); }

    internal void ApplyWidthRules()
    {
        var rail = UseRail;
        RootGrid.ColumnDefinitions[0].Width = new GridLength(rail ? RailWidth : SidebarWidth);
        SidebarHost.Classes.Set("rail", rail);
        if (_model.SidebarRail != rail) _model.SetSidebarRail(rail);
        // The footer stacks in the rail: the account avatar, then the tools button.
        SidebarFooter.ColumnDefinitions = rail ? new ColumnDefinitions("*") : new ColumnDefinitions("*,Auto");
        SidebarFooter.RowDefinitions = rail ? new RowDefinitions("Auto,Auto") : new RowDefinitions();
        SidebarFooter.Margin = rail ? new Thickness(8, 4, 8, 6) : new Thickness(12, 4, 8, 6);
        Grid.SetColumn(ToolsButton, rail ? 0 : 1);
        Grid.SetRow(ToolsButton, rail ? 1 : 0);
        AccountButton.HorizontalAlignment = rail ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Stretch;
        AccountButton.Width = rail ? 40 : double.NaN;
        ToolsButton.HorizontalAlignment = rail ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Stretch;
        SidebarToggle.Margin = rail ? new Thickness(12, 4, 0, 0) : new Thickness(8, 4, 0, 0);

        // The list hugs the left margin (title, rows and toolbar share one column); only a very wide window centres it.
        var listShown = ListScroll.IsVisible;
        var align = Bounds.Width > CenterAbove ? Avalonia.Layout.HorizontalAlignment.Center : Avalonia.Layout.HorizontalAlignment.Left;
        // An explicit width, not a MaxWidth: a left-aligned panel would otherwise shrink to its content.
        var column = Math.Clamp(Bounds.Width - (rail ? RailWidth : SidebarWidth) - 56, 0, ListColumnWidth);
        ListColumn.HorizontalAlignment = align;
        ListColumn.Width = column;
        ToolbarRow.Width = listShown && column > 0 ? column : double.NaN;
        ToolbarRow.HorizontalAlignment = listShown ? align : Avalonia.Layout.HorizontalAlignment.Stretch;
        // The board draws no title of its own; every other layout (the calendar) does.
        ToolbarTitle.IsVisible = _model.IsListSection && (listShown || SectionHost.Content is Board.BoardView);
    }

    void RefreshSectionHost()
    {
        Control? content = null;
        if (!_model.IsListSection)
        {
            if (SectionHost.Content is Control existing && Equals(existing.Tag, _model.Section.Key)) return;
            content = Shell.Sections.TryGetValue(_model.Section.Kind, out var make) ? make() : new TextBlock { Text = _model.Title, Classes = { "screenTitle" }, Margin = new Thickness(28) };
        }
        else
        {
            content = Shell.Layout?.Invoke(_model);
            TodayHeaderHost.Content = _model.ShowHero ? Shell.TodayHeader?.Invoke(_model) : Shell.SectionHeader?.Invoke(_model.Section);
            SubtitleText.IsVisible = _model.Subtitle.Length > 0;
        }
        if (content is not null) content.Tag ??= _model.Section.Key;
        SectionHost.Content = content;
        SectionHost.IsVisible = content is not null;
        ListScroll.IsVisible = content is null;
        ApplyWidthRules();
    }

    // ---- Strip ----

    void OnPerformed(string label) => ShowStrip(label, _actions.CanUndo && !label.StartsWith("Undid", StringComparison.Ordinal));
    void OnNotice(string text) { if (text.Length > 0) ShowStrip(text, false); }

    void ShowStrip(string text, bool undo)
    {
        StripText.Text = text;
        StripUndo.IsVisible = undo;
        Strip.IsVisible = true;
        _stripTimer.Stop(); _stripTimer.Start();
    }

    async void OnUndo(object? sender, RoutedEventArgs e) => await _actions.UndoAsync();

    // ---- Sidebar ----

    void OnSidebarItem(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is SidebarRow { Section: { } section }) _model.Navigate(section);
    }

    void OnSidebarHeader(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is SidebarRow row) _model.ToggleHeader(row);
    }

    void OnSidebarAdd(object? sender, RoutedEventArgs e) => Shell.Run("project.new");

    void OnSidebarContext(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control control || control.DataContext is not SidebarRow row || BuildSidebarMenu(row) is not { } menu) return;
        menu.Open(control);
        e.Handled = true;
    }

    /// <summary>The context menu of a sidebar item (null for items without one). Also used by the self test.</summary>
    internal ContextMenu? BuildSidebarMenu(SidebarRow row)
    {
        if (row.Section?.Scope is not { } scope) return null;
        var menu = new ContextMenu();
        void Item(string title, string command) => menu.Items.Add(new MenuItem { Header = title, Command = new Relay(() => { _model.Navigate(row.Section!); Shell.Run(command); }) });
        switch (scope.Kind)
        {
            case TaskScopeKind.Project: Item("Edit project…", "project.edit"); Item("Add section…", "section.new"); Item("Share…", "project.share"); Item("Save as template…", "template.save"); Item("Add to favorites", "favorite.toggle"); Item("Archive", "project.archive"); Item("Delete project…", "project.delete"); break;
            case TaskScopeKind.Label: Item("Edit label…", "label.edit"); Item("Add to favorites", "favorite.toggle"); Item("Delete label…", "label.delete"); break;
            case TaskScopeKind.Saved: Item("Edit filter…", "filter.edit"); Item("Add to favorites", "favorite.toggle"); Item("Delete filter…", "filter.delete"); break;
            default: return null;
        }
        return menu;
    }

    /// <summary>The account button is one control for assistive technology: one name, the photo state as help text, the inner avatar and text hidden.</summary>
    void DescribeAccount(ProfileRow profile)
    {
        Avalonia.Automation.AutomationProperties.SetName(AccountButton, profile.AccessibleName);
        Avalonia.Automation.AutomationProperties.SetHelpText(AccountButton, profile.AccessibleValue);
        ToolTip.SetTip(AccountButton, profile.Tooltip);
    }

    void OnAccount(object? sender, RoutedEventArgs e) => ProfileMenu.Account(_model).Open(AccountButton);
    void OnTools(object? sender, RoutedEventArgs e) => ProfileMenu.Tools(_model).Open(ToolsButton);

    void OnMentionsChanged() => Dispatcher.UIThread.Post(UpdateTools);

    void UpdateTools()
    {
        var unread = MentionState.Unread;
        ToolsDot.IsVisible = unread > 0;
        Avalonia.Automation.AutomationProperties.SetName(ToolsButton, unread > 0 ? $"Tools, {unread} unread mention{(unread == 1 ? "" : "s")}" : "Tools");
    }

    // ---- Toolbar ----

    // Through the hook, so a section that adds somewhere else (Calendar: the selected day) handles the button too.
    void OnNewTask(object? sender, RoutedEventArgs e) { if (Shell.FocusCapture is { } capture) capture(); else NewTask(); }

    /// <summary>The command menus behind the View button and behind the More button.</summary>
    internal static readonly string[] ViewMenus = ["View"], MoreMenus = ["File", "Edit", "Plan", "Go", "Help"];

    void OnViewMenu(object? sender, RoutedEventArgs e) => OpenMenu(ViewButton, ViewMenus);
    void OnMore(object? sender, RoutedEventArgs e) => OpenMenu(MoreButton, MoreMenus);

    void OpenMenu(Control anchor, params string[] menus)
    {
        if (BuildMenu(menus) is { } menu) menu.Open(anchor);
    }

    /// <summary>The toolbar menu made of the named command menus (null when none has a command). Also used by the self test.</summary>
    internal static ContextMenu? BuildMenu(params string[] menus)
    {
        var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var name in menus)
        {
            var commands = Shell.Commands.Where(c => c.Menu == name).ToList();
            if (commands.Count == 0) continue;
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            foreach (var command in commands)
            {
                if (command.SeparatorBefore) menu.Items.Add(new Separator());
                menu.Items.Add(new MenuItem { Header = command.DynamicTitle?.Invoke() ?? command.Title, InputGesture = command.Gesture, IsEnabled = command.Enabled?.Invoke() ?? true, Command = new Relay(command.Run) });
            }
        }
        return menu.Items.Count > 0 ? menu : null;
    }

    // ---- Capture ----

    /// <summary>Opens the inline capture card. Defaults are the fields the place implies (a day, a section).</summary>
    public void ShowCapture(JsonObject? defaults) => ShowCapture(defaults, false);

    /// <summary>New task (Ctrl+N, the toolbar "+"): the list's defaults, and in Upcoming the day of the one selected task (not when it is overdue or undated).</summary>
    public void NewTask() => ShowCapture(null, true);

    void ShowCapture(JsonObject? defaults, bool fromNewTask)
    {
        if (!_model.IsListSection || SectionHost.IsVisible) { _ = Shell.Commands.Find(c => c.Id == "task.quickadd") is { } quick ? Run(quick) : false; return; }
        _captureDefaults = defaults ?? ScopeDefaults();
        if (defaults is null && fromNewTask && SelectedUpcomingDay() is { } day) _captureDefaults["due_date"] = day;
        CaptureHint.Text = Wire.ParseDay(_captureDefaults.Str("due_date")) is { } due
            ? "Adding to " + ShellModel.ShortDay(due, _host.Today) + " · Enter to add · Esc to close"
            : "Enter to add · Esc to close";
        CaptureCard.IsVisible = true;
        ListScroll.Offset = new Vector(0, 0);
        Dispatcher.UIThread.Post(() => CaptureBox.Focus(), DispatcherPriority.Input);
    }

    static bool Run(AppCommand command) { command.Run(); return true; }

    /// <summary>
    /// The day of the one selected open task in Upcoming, when it is today or later (an overdue or undated task gives null, so the normal default applies).
    /// </summary>
    internal string? SelectedUpcomingDay()
    {
        if (_model.Scope is not { Kind: TaskScopeKind.Upcoming } || _model.Section.Kind != SectionKind.Scope) return null;
        if (Selected is not [{ Completed: false } row]) return null;
        var day = CivilDay.PlannedDay(row.Record, _host.ZoneId);
        return day.Length > 0 && string.CompareOrdinal(day, _model.Today) >= 0 ? day : null;
    }

    void HideCapture() { CaptureCard.IsVisible = false; CaptureBox.Text = ""; CaptureChips.ItemsSource = null; }

    /// <summary>What a new task inherits from the list on screen.</summary>
    public JsonObject ScopeDefaults()
    {
        var defaults = new JsonObject();
        if (_model.Scope is not { } scope) return defaults;
        switch (scope.Kind)
        {
            case TaskScopeKind.Today: defaults["due_date"] = _model.Today; break;
            case TaskScopeKind.Project: defaults["project_id"] = scope.Id; break;
            case TaskScopeKind.Label: defaults["labels"] = new JsonArray(scope.Id); break;
        }
        return defaults;
    }

    void OnCaptureChanged(object? sender, TextChangedEventArgs e)
    {
        var text = CaptureBox.Text ?? "";
        if (text.Trim().Length == 0) { CaptureChips.ItemsSource = null; return; }
        try
        {
            var entry = _actions.Parse(text, _captureDefaults?.Str("project_id"));
            CaptureChips.ItemsSource = entry.Tokens.Select(t => t.Label.Length > 0 ? t.Label : t.Text).Distinct().ToList();
        }
        catch { CaptureChips.ItemsSource = null; }
    }

    async void OnCaptureKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; await CommitCapture(keepOpen: true); }
        else if (e.Key == Key.Escape) { e.Handled = true; HideCapture(); TaskList.Focus(); }
    }

    async void OnCaptureAdd(object? sender, RoutedEventArgs e) => await CommitCapture(keepOpen: false);
    void OnCaptureCancel(object? sender, RoutedEventArgs e) => HideCapture();

    /// <summary>The microphone in the composer: with an empty field it opens "Talk it out"; with text it dictates a line into the field.</summary>
    void OnCaptureMic(object? sender, RoutedEventArgs e)
    {
        var text = CaptureBox.Text ?? "";
        if (text.Trim().Length == 0) { var project = _captureDefaults?.Str("project_id") ?? ""; HideCapture(); Features.VoiceFeature.OpenLiveCapture(project); }
        else Features.VoiceFeature.OpenDictation(text, combined => { CaptureBox.Text = combined; CaptureBox.CaretIndex = combined.Length; CaptureBox.Focus(); });
    }

    async System.Threading.Tasks.Task CommitCapture(bool keepOpen)
    {
        var text = CaptureBox.Text ?? "";
        if (text.Trim().Length == 0) { HideCapture(); return; }
        // Several pasted lines become several tasks.
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines) await _actions.AddAsync(line, _captureDefaults);
        CaptureBox.Text = "";
        if (!keepOpen) HideCapture();
    }

    /// <summary>The empty state's primary action: "Plan tomorrow" captures for tomorrow, "Add task" opens capture.</summary>
    void OnEmptyPrimary(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not EmptyRow row) return;
        if (!row.PrimaryTomorrow) { ShowCapture(null); return; }
        var defaults = ScopeDefaults();
        defaults["due_date"] = Wire.Day(_host.Today.AddDays(1));
        ShowCapture(defaults);
    }

    void OnEmptySecondary(object? sender, RoutedEventArgs e) => ShowCapture(null);

    void OnAddRowPressed(object? sender, PointerPressedEventArgs e) { e.Handled = true; ShowCapture(null); }

    void OnHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not HeaderRow header) return;
        // The day's "+" is a button inside the header; its press is not a collapse.
        if ((e.Source as Visual)?.GetSelfAndVisualAncestors().Any(v => v is Button) == true) return;
        if (e.ClickCount == 2) CaptureForHeader(header);
        else
        {
            var key = "list:" + header.Id;
            if (!_model.CollapsedHeaders.Remove(key)) _model.CollapsedHeaders.Add(key);
            _model.RefreshList();
        }
        e.Handled = true;
    }

    void CaptureForHeader(HeaderRow header)
    {
        var defaults = ScopeDefaults();
        if (header.Day is not null) defaults["due_date"] = header.Day;
        if (header.SectionId is not null) defaults["section_id"] = header.SectionId;
        ShowCapture(defaults);
    }

    /// <summary>The "+" on an Upcoming day header: capture with that day filled in.</summary>
    void OnHeaderAdd(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is HeaderRow { Day: not null } header) CaptureForHeader(header);
        e.Handled = true;
    }

    // ---- List ----

    async void OnRingToggled(object? sender, EventArgs e)
    {
        if ((sender as Control)?.DataContext is TaskLine row) { Remember(); await _actions.ToggleAsync(row.Record); }
    }

    void OnExpand(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not TaskLine row) return;
        if (!_model.ExpandedTasks.Remove(row.Id)) _model.ExpandedTasks.Add(row.Id);
        Remember();
        _model.RefreshList();
    }

    void OnListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (Selected.FirstOrDefault() is { } row && Selected.Count == 1) OpenTask(row.Id);
    }

    async void OnListKey(object? sender, KeyEventArgs e)
    {
        var rows = Selected;
        if (rows.Count == 0) return;
        var tasks = rows.Select(r => r.Record).ToList();
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        e.Handled = true;
        Remember();
        switch (e.Key)
        {
            case Key.Enter: OpenTask(rows[0].Id); break;
            case Key.Space: foreach (var t in tasks) await _actions.ToggleAsync(t); break;
            case Key.Delete: case Key.Back: if (!_actions.ReviewSharedDelete(tasks)) await _actions.DeleteAsync(tasks); break;
            case Key.T when ctrl: await _actions.ScheduleAsync(tasks, _host.Today); break;
            case Key.D1 or Key.D2 or Key.D3 or Key.D4 when ctrl: await _actions.PriorityAsync(tasks, e.Key - Key.D0); break;
            case Key.D when ctrl: await _actions.DuplicateAsync(tasks[0]); break;
            case Key.Up when e.KeyModifiers.HasFlag(KeyModifiers.Alt): await MoveAsync(rows[0], -1); break;
            case Key.Down when e.KeyModifiers.HasFlag(KeyModifiers.Alt): await MoveAsync(rows[0], 1); break;
            case Key.Right when rows[0].HasChildren && !rows[0].IsExpanded: _model.ExpandedTasks.Add(rows[0].Id); _model.RefreshList(); break;
            case Key.Left when rows[0].IsExpanded: _model.ExpandedTasks.Remove(rows[0].Id); _model.RefreshList(); break;
            default: e.Handled = false; break;
        }
    }

    /// <summary>Moves a row one place up or down among its siblings (hand order).</summary>
    async System.Threading.Tasks.Task MoveAsync(TaskLine row, int delta)
    {
        var siblings = _model.Rows.OfType<TaskLine>().Where(r => r.HeaderId == row.HeaderId && r.Depth == row.Depth && (row.Depth == 0 || r.ParentId == row.ParentId)).ToList();
        var index = siblings.IndexOf(row);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= siblings.Count) return;
        if (row.Depth > 0)
        {
            var all = _host.Rows("tasks");
            var edits = TaskTree.Edits(new TaskTree(all).Move(row.Id, row.ParentId, delta < 0 ? TreePosition.Before(siblings[target].Id) : TreePosition.After(siblings[target].Id)), all);
            await _actions.RunAsync(edits);
            return;
        }
        if (row.OrderKey.Length == 0) { ShowStrip("Switch sorting to Default Order to arrange tasks by hand.", false); return; }
        var ids = siblings.Select(r => r.Id).ToList();
        (ids[index], ids[target]) = (ids[target], ids[index]);
        await _actions.RunAsync([ViewOrderKeys.Upsert(row.OrderKey, ids, _host.Rows("view_orders"), _host.UserId)]);
    }

    void OnTaskContext(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control control || control.DataContext is not TaskLine row) return;
        if (!Selected.Contains(row)) { TaskList.SelectedItems?.Clear(); TaskList.SelectedItems?.Add(row); }
        BuildTaskMenu(row).Open(control);
        e.Handled = true;
    }

    /// <summary>The context menu for the selected rows (<paramref name="row"/> is the one clicked). Also used by the self test.</summary>
    internal ContextMenu BuildTaskMenu(TaskLine row)
    {
        var tasks = Selected.Select(r => r.Record).ToList();
        var today = _host.Today;
        var menu = new ContextMenu();
        MenuItem Item(string title, Func<System.Threading.Tasks.Task> run, string? gesture = null)
            => new() { Header = title, InputGesture = gesture is null ? null : Shell.ParseGesture(gesture), Command = new Relay(async () => { Remember(); await run(); }) };
        // "This weekend" / "Next week" follow Settings, Planning, Date words (disabled while those are unsupported, as on the Mac).
        MenuItem DateWordItem(string title, string phrase)
        {
            var day = _actions.DateWordDay(phrase);
            var item = Item(title, () => _actions.ScheduleAsync(tasks, day));
            item.IsEnabled = day is not null;
            return item;
        }

        menu.Items.Add(Item("Open", () => { OpenTask(row.Id); return System.Threading.Tasks.Task.CompletedTask; }, "Enter"));
        menu.Items.Add(Item(row.Completed ? "Mark as not done" : "Complete", async () => { foreach (var t in tasks) await _actions.ToggleAsync(t); }, "Space"));
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = "Schedule", ItemsSource = new object[]
            {
                Item("Today", () => _actions.ScheduleAsync(tasks, today), "Ctrl+T"),
                Item("Tomorrow", () => _actions.ScheduleAsync(tasks, today.AddDays(1))),
                DateWordItem("This weekend", "this weekend"),
                DateWordItem("Next week", "next week"),
                new Separator(),
                Item("No date", () => _actions.ScheduleAsync(tasks, null)),
                Item(_model.Section.Kind == SectionKind.Someday ? "Bring Back from Someday" : "Someday", () => _actions.SomedayAsync(tasks, _model.Section.Kind != SectionKind.Someday)),
            },
        });
        menu.Items.Add(new MenuItem { Header = "Priority", ItemsSource = Enumerable.Range(1, 4).Select(p => (object)Item(p == 4 ? "None" : "Priority " + p, () => _actions.PriorityAsync(tasks, p), "Ctrl+" + p)).ToArray() });
        var projects = OrganizationOrder.Sorted(_host.Rows("projects").Where(p => !p.Bool("is_archived")));
        var move = new List<object> { Item("Inbox", () => _actions.MoveAsync(tasks, null)) };
        move.AddRange(projects.Select(p => (object)Item(p.StrOr("name"), () => _actions.MoveAsync(tasks, p.Id()))));
        menu.Items.Add(new MenuItem { Header = "Move to", ItemsSource = move });
        menu.Items.Add(Item("Edit deadlines…", () => Features.PlanningFeature.EditAsync(BulkPlanningField.Deadline, tasks), "Ctrl+Alt+Shift+D"));
        menu.Items.Add(Item("Edit estimates…", () => Features.PlanningFeature.EditAsync(BulkPlanningField.Estimate, tasks)));
        // The keyboard and menu way of what dragging onto a section header or onto This Evening does.
        var ids = Selected.Where(r => !r.Completed).Select(r => r.Id).ToList();
        System.Threading.Tasks.Task DropAt(string key) => Drops.DropInListAsync(ids, new DropSlot(key, null), new Dictionary<string, IReadOnlyList<string>>());
        if (_model.Scope is { Kind: TaskScopeKind.Project } project && ids.Count > 0)
        {
            var sections = _host.Rows("sections").Where(x => x.Str("project_id") == project.Id && !x.Bool("is_archived")).OrderBy(x => x.Int("order_index")).ToList();
            if (sections.Count > 0)
            {
                var items = new List<object> { Item("No Section", () => DropAt(TaskScope.GroupOrderKey(project.Id, null))) };
                items.AddRange(sections.Select(x => (object)Item(x.StrOr("name"), () => DropAt(TaskScope.GroupOrderKey(project.Id, x.Id())))));
                menu.Items.Add(new MenuItem { Header = "Move to Section", ItemsSource = items });
            }
        }
        if (_model.Scope is { Kind: TaskScopeKind.Today } && ids.Count > 0)
            menu.Items.Add(row.HeaderId == TaskLists.EveningKey
                ? Item("Move Out of This Evening", () => DropAt(Wire.Day(today)))
                : Item("Move to This Evening", () => DropAt(TaskLists.EveningKey)));
        menu.Items.Add(new Separator());
        if (tasks.Count == 1)
        {
            menu.Items.Add(Item("Add subtask", () => { ShowCapture(new JsonObject { ["parent_id"] = row.Id, ["project_id"] = row.Record.Str("project_id") }); _model.ExpandedTasks.Add(row.Id); return System.Threading.Tasks.Task.CompletedTask; }));
            if (Views.Daily.DailyServices.HabitTracked(_host, row.Record) is { } tracked)
                menu.Items.Add(Item(tracked ? "Stop tracking as habit" : "Track as habit", () => Views.Daily.DailyServices.SetHabitAsync(_host, row.Record, !tracked)));
            menu.Items.Add(Item("Duplicate", () => _actions.DuplicateAsync(row.Record), "Ctrl+D"));
            menu.Items.Add(Item("Move up", () => MoveAsync(row, -1), "Alt+Up"));
            menu.Items.Add(Item("Move down", () => MoveAsync(row, 1), "Alt+Down"));
            menu.Items.Add(Item("Save as template…", () => Views.Templates.TemplateCommands.SaveAsync(Taskfold.Core.ProjectTemplateKind.Task, row.Id, row.Record.StrOr("title")), null));
            foreach (var command in Shell.Commands.Where(c => c.Menu == "Task" && !c.Id.StartsWith("bulk.", StringComparison.Ordinal)))
                menu.Items.Add(new MenuItem { Header = command.DynamicTitle?.Invoke() ?? command.Title, InputGesture = command.Gesture, Command = new Relay(command.Run) });
            menu.Items.Add(new Separator());
        }
        if (_actions.HasShared(tasks))
        {
            menu.Items.Add(Item(tasks.Count == 1 ? "Complete shared task…" : "Complete shared tasks…", () => { _actions.ReviewSharedCompletion(tasks); return System.Threading.Tasks.Task.CompletedTask; }));
            menu.Items.Add(Item(tasks.Count == 1 ? "Assign shared task…" : "Assign shared tasks…", () => { _actions.AssignShared(tasks); return System.Threading.Tasks.Task.CompletedTask; }));
            menu.Items.Add(Item(tasks.Count == 1 ? "Edit deadline…" : "Edit deadlines…", () => Features.PlanningFeature.EditAsync(BulkPlanningField.Deadline, tasks)));
            menu.Items.Add(Item(tasks.Count == 1 ? "Edit estimate…" : "Edit estimates…", () => Features.PlanningFeature.EditAsync(BulkPlanningField.Estimate, tasks)));
        }
        menu.Items.Add(Item(tasks.Count == 1 ? "Delete" : $"Delete {tasks.Count} Tasks", () => _actions.ReviewSharedDelete(tasks) ? System.Threading.Tasks.Task.CompletedTask : _actions.DeleteAsync(tasks), "Delete"));
        return menu;
    }

    /// <summary>The tasks the user has selected in the list (for commands).</summary>
    public IReadOnlyList<JsonObject> SelectedTasks => Selected.Select(r => r.Record).ToList();
    public string? OpenTaskId => _openTask;

    void OnWindowPressed(object? sender, PointerPressedEventArgs e) => OnPopoverPressed(e);

    // ---- Shortcuts ----

    void OnPreviewKey(object? sender, KeyEventArgs e)
    {
        // The finder is modal: Esc closes it, and only its own shortcut (Ctrl+K) still reaches the commands.
        if (FinderIsOpen && e.Key == Key.Escape) { CloseFinder(); e.Handled = true; return; }
        if (HandleExpandedKey(e)) { e.Handled = true; return; }
        if (e.Key == Key.Escape && _expandLayer is null && _detail is { PickerOpen: true } pickerOwner && pickerOwner.CloseOpenPicker()) { e.Handled = true; return; }
        if (e.Key == Key.Escape && PopoverIsOpen && _detail?.PickerOpen != true && (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox || FocusInPopover()))
        {
            CloseTaskPopover(); e.Handled = true; return;
        }
        if (e.KeyModifiers == KeyModifiers.None || e.KeyModifiers == KeyModifiers.Shift) return;
        if (e.Key == Key.B && e.KeyModifiers == KeyModifiers.Control && !FinderIsOpen) { ToggleSidebar(); e.Handled = true; return; }
        // Redo has a second shortcut, the Mac's Cmd+Shift+Z.
        if (e.Key == Key.Z && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && !FinderIsOpen && Shell.Commands.Find(c => c.Id == "edit.redo") is { } redo && (redo.Enabled?.Invoke() ?? true)) { e.Handled = true; redo.Run(); return; }
        foreach (var command in Shell.Commands)
            if ((!FinderIsOpen || command.Id == "app.palette") && command.Gesture is { } gesture && gesture.Matches(e) && (command.Enabled?.Invoke() ?? true))
            {
                e.Handled = true;
                command.Run();
                return;
            }
    }
}

sealed class Relay(Action run) : System.Windows.Input.ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => run();
}
