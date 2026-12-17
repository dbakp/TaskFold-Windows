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
    readonly Controls.ComposerChips _captureChips;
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
        // The composer chip bar also owns the completion popup and the live highlight of the capture field.
        _captureChips = new Controls.ComposerChips(CaptureBox, () => _captureDefaults, () => _captureDefaults?.Str("parent_id") is { Length: > 0 } ? ["project_id", "section_id"] : []);
        CaptureChipsHost.Content = _captureChips;
        _captureChips.Updated += UpdateCaptureDestination;
        _captureChips.BrainDumpRequested += (text, project) =>
        {
            if (_host.Mode == AccountMode.SignedOut) return;
            HideCapture();   // the draft is kept for next time, as on the Mac
            Dispatcher.UIThread.Post(() => Features.RitualsFeature.OpenBrainDump(text, project), DispatcherPriority.Background);
        };
        DataContext = _model;
        var profile = new ProfileRow(_model);
        profile.Changed += () => DescribeAccount(profile);
        ProfileHost.Content = profile;
        DescribeAccount(profile);

        _model.Rebuilt += OnRebuilt;
        _model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ShellModel.Section)) OnSectionChanged(); };
        // The message strip waits while the pointer or the keyboard is on it (the Undo button), and gets its full time again once they leave.
        _stripTimer.Tick += (_, _) => { _stripTimer.Stop(); if (!StripHeld) HideStrip(); };
        Strip.PointerEntered += (_, _) => _stripTimer.Stop();
        Strip.PointerExited += (_, _) => RestartStripTimer();
        Strip.GotFocus += (_, _) => _stripTimer.Stop();
        Strip.LostFocus += (_, _) => RestartStripTimer();
        // Header, "New task" and empty-state rows are not tasks: the arrow keys skip them, and they are never selected.
        TaskList.ContainerPrepared += OnListContainerPrepared;
        TaskList.ContainerClearing += (_, e) => { if (e.Container is ListBoxItem item) { item.Classes.Set("inert", false); item.Focusable = true; } };
        TaskList.SelectionChanged += OnListSelectionPrune;
        SizeChanged += (_, _) => ApplyWidthRules();

        // What other screens call (a Calendar chip, a Board card, a search result, a reminder) is a click: the popover opens, the keyboard stays where it was.
        Shell.OpenTask = id => OpenTask(id, false);
        Views.Detail.DetailHooks.VisibleTaskIds = () => Views.Detail.DetailHooks.LayoutOrder?.Order() ?? _model.Rows.OfType<TaskLine>().Select(r => r.Id).ToList();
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
            Board.BoardView.HoldEnded += OnBoardHoldEnded;
            _host.SyncStateChanged += _model.RefreshAccount;
            MentionState.Changed += OnMentionsChanged;
            UpdateTools();
            _host.Notice += OnNotice;
            _actions.Performed += OnPerformed;
            AttachMotion();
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
            Board.BoardView.HoldEnded -= OnBoardHoldEnded;
            _host.SyncStateChanged -= _model.RefreshAccount;
            MentionState.Changed -= OnMentionsChanged;
            _host.Notice -= OnNotice;
            _actions.Performed -= OnPerformed;
            DetachMotion();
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

    bool _refreshHeld;

    /// <summary>The board's card in hand is let go: catch up with the data changes that arrived meanwhile.</summary>
    void OnBoardHoldEnded() { if (_refreshHeld) { _refreshHeld = false; QueueRefresh(); } }

    void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            // A rebuild of the board would pull the card out of the user's hand (and stutter the drag): wait until it is let go.
            if (Board.BoardView.Holding) { _refreshHeld = true; return; }
            var at = _openTask is { } o ? _model.Rows.OfType<TaskLine>().ToList().FindIndex(r => r.Id == o) : -1;
            _model.Refresh(); RefreshSectionHost();
            if (_openTask is { } open && _host.Find("tasks", open) is null) CloseVanishedPopover(at);
        }, DispatcherPriority.Background);
    }

    List<string> _keepSelection = new();

    void OnRebuilt()
    {
        if (_flashId is not null) Dispatcher.UIThread.Post(TryFlash, DispatcherPriority.Loaded);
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
        var wasUp = Strip.IsVisible && !StripLeaving;
        Strip.IsVisible = true;
        if (!wasUp) SlideStripIn();
        RestartStripTimer();
    }

    /// <summary>The timer that hides the message strip (the self test checks that it waits while the pointer is on the strip).</summary>
    internal DispatcherTimer StripTimer => _stripTimer;

    bool StripHeld => Strip.IsPointerOver || Strip.IsKeyboardFocusWithin;

    void RestartStripTimer() { _stripTimer.Stop(); if (Strip.IsVisible && !StripHeld) _stripTimer.Start(); }

    void OnListContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is not ListBoxItem item) return;
        var inert = item.DataContext is not TaskLine;
        item.Classes.Set("inert", inert);
        item.Focusable = !inert;
    }

    bool _pruning;

    /// <summary>A range selection (Shift+click, Shift+arrow, Ctrl+A) sweeps over header rows; only tasks stay selected.</summary>
    void OnListSelectionPrune(object? sender, SelectionChangedEventArgs e)
    {
        if (_pruning || TaskList.SelectedItems is not { } selected || !selected.OfType<object>().Any(i => i is not TaskLine)) return;
        _pruning = true;
        try { foreach (var item in selected.OfType<object>().Where(i => i is not TaskLine).ToList()) selected.Remove(item); }
        finally { _pruning = false; }
    }

    async void OnUndo(object? sender, RoutedEventArgs e) => await Platform.UiGuard.Run(() => _actions.UndoAsync(), "Undo", Notify);

    void Notify(string text) => ShowStrip(text, false);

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

    void OnAccount(object? sender, RoutedEventArgs e) { if (!MenuToggle.Swallow(AccountButton)) MenuToggle.Open(AccountButton, ProfileMenu.Account(_model)); }
    void OnTools(object? sender, RoutedEventArgs e) { if (!MenuToggle.Swallow(ToolsButton)) MenuToggle.Open(ToolsButton, ProfileMenu.Tools(_model)); }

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
        if (MenuToggle.Swallow(anchor)) return;
        if (BuildMenu(menus) is { } menu) MenuToggle.Open(anchor, menu);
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
        if (!CaptureCard.IsVisible) _captureChips.State.Reset();
        CaptureHint.Text = CaptureHintText;
        _captureKey = _model.Section.Key;
        var restored = (CaptureBox.Text ?? "").Length == 0 && _captureDrafts.TryGetValue(_captureKey, out var draft) && draft.Trim().Length > 0;
        if (restored) { CaptureBox.Text = _captureDrafts[_captureKey]; CaptureBox.CaretIndex = CaptureBox.Text!.Length; CaptureHint.Text = "Draft restored · " + CaptureHintText; }
        CaptureClear.IsVisible = restored;
        CaptureCard.IsVisible = true;
        _captureChips.Refresh();
        // The list keeps its place; the card scrolls into view only when it is out of it.
        Dispatcher.UIThread.Post(() => { CaptureCard.BringIntoView(); CaptureBox.Focus(); }, DispatcherPriority.Input);
    }

    // The unsent text of each list's capture, kept (until it is added or cleared) so Esc, another section or an empty-state button never throws it away.
    readonly Dictionary<string, string> _captureDrafts = new();
    string _captureKey = "";
    bool _committing;

    void OnCaptureClear(object? sender, RoutedEventArgs e)
    {
        _captureDrafts.Remove(_captureKey);
        CaptureBox.Text = ""; CaptureClear.IsVisible = false;
        _captureChips.State.Reset();
        CaptureHint.Text = CaptureHintText;
        CaptureBox.Focus();
    }

    /// <summary>Enter adds and closes the card (and selects the new task); Ctrl+Enter or Shift+Enter adds and keeps it open for the next one, as on the Mac.</summary>
    const string CaptureHintText = "Enter to add · Ctrl+Enter to add another · Esc to close";

    /// <summary>"Adds to Inbox · Today": where the task goes, from the list's defaults, what was typed and what was picked.</summary>
    void UpdateCaptureDestination()
        => CaptureDestination.Text = _model.Section.Kind == SectionKind.Someday ? "Adds to Someday" : QuickComposerChips.Footer(_captureChips.Effective, _host.Rows("projects"), _host.Rows("sections"), _host.Today);

    /// <summary>The chip bar of the capture card (the self test clicks it).</summary>
    internal Controls.ComposerChips CaptureComposer => _captureChips;

    /// <summary>The unsent capture text of a list (null when there is none); the self test reads it.</summary>
    internal string? CaptureDraft(string key) => _captureDrafts.TryGetValue(key, out var text) ? text : null;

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

    /// <summary>Closes the capture card. What was typed is kept as the draft of the list it was opened in (restored the next time it opens there) unless <paramref name="discard"/>.</summary>
    void HideCapture(bool discard = false)
    {
        var text = CaptureBox.Text ?? "";
        if (discard || text.Trim().Length == 0) _captureDrafts.Remove(_captureKey);
        else _captureDrafts[_captureKey] = text;
        CaptureCard.IsVisible = false; CaptureBox.Text = ""; _captureChips.State.Reset(); CaptureClear.IsVisible = false;
    }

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

    async void OnCaptureKey(object? sender, KeyEventArgs e)
    {
        try
        {
            if (_captureChips.Completion.Handles(e)) return;
            if (e.Key == Key.Enter) { e.Handled = true; await CommitCapture(keepOpen: e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Shift)); }
            else if (e.Key == Key.Escape) { e.Handled = true; HideCapture(); TaskList.Focus(); }
        }
        catch (Exception ex) { Platform.CrashHandler.Record(ex, "Capture", fatal: false); }
    }

    async void OnCaptureAdd(object? sender, RoutedEventArgs e)
    {
        try { await CommitCapture(keepOpen: false); }
        catch (Exception ex) { Platform.CrashHandler.Record(ex, "Capture", fatal: false); }
    }
    // Cancel is a decision to drop the text; Esc and leaving the list keep it as a draft.
    void OnCaptureCancel(object? sender, RoutedEventArgs e) => HideCapture(discard: true);

    /// <summary>The microphone in the composer: with an empty field it opens "Talk it out"; with text it dictates a line into the field.</summary>
    void OnCaptureMic(object? sender, RoutedEventArgs e)
    {
        var text = CaptureBox.Text ?? "";
        if (text.Trim().Length == 0) { var project = _captureDefaults?.Str("project_id") ?? ""; HideCapture(); Features.VoiceFeature.OpenLiveCapture(project); }
        else Features.VoiceFeature.OpenDictation(text, combined => { CaptureBox.Text = combined; CaptureBox.CaretIndex = combined.Length; CaptureBox.Focus(); });
    }

    internal async System.Threading.Tasks.Task CommitCapture(bool keepOpen)
    {
        // One add at a time: a quick second Enter while the first is still being saved does nothing (the box keeps what was typed since).
        if (_committing) return;
        var text = CaptureBox.Text ?? "";
        if (text.Trim().Length == 0) { HideCapture(); return; }
        _committing = true;
        // What was picked by hand is part of the defaults and wins over the words; what was declined is left alone by the parser.
        // Read before the box is cleared (clearing it refreshes the chips).
        var key = _captureKey;
        var someday = key == "someday";   // a list of ideas: whatever is typed is parked, never dated
        var defaults = _captureChips.Task;
        var disabled = _captureChips.Disabled;
        // The text is taken and the box cleared first, so nothing can add it a second time.
        CaptureBox.Text = ""; _captureDrafts.Remove(key); CaptureClear.IsVisible = false;
        var failed = new List<string>();
        var added = new List<JsonObject>();
        try
        {
            // Several pasted lines become several tasks; a line that throws counts as failed and keeps its text.
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var line in lines)
            {
                try { if (await _actions.AddAsync(line, defaults, disabled, someday) is { } row) added.Add(row); else failed.Add(line); }
                catch (Exception ex) { Platform.CrashHandler.Record(ex, "CaptureAdd", fatal: false); failed.Add(line); }
            }
        }
        finally { _committing = false; }
        if (added.Count > 0) ConfirmAdded(added, select: !keepOpen, someday);
        // What could not be saved is never dropped: it goes back after whatever was typed meanwhile, and its picked and declined values stay.
        if (failed.Count > 0)
        {
            var typed = CaptureBox.Text ?? "";
            var back = string.Join("\n", failed);
            // The card may have been closed (Esc) or moved to another list while the add was in flight: then the text goes to the draft of the
            // list it was typed in, after any draft already waiting there, instead of into a box that the next close would empty.
            if (!CaptureCard.IsVisible || _captureKey != key)
            {
                _captureDrafts[key] = _captureDrafts.TryGetValue(key, out var waiting) && waiting.Trim().Length > 0 ? waiting.TrimEnd('\n') + "\n" + back : back;
                return;
            }
            CaptureBox.Text = typed.Trim().Length == 0 ? back : typed.TrimEnd('\n') + "\n" + back;
            CaptureBox.CaretIndex = CaptureBox.Text.Length;
            return;   // the card stays open with the text
        }
        if ((CaptureBox.Text ?? "").Trim().Length == 0) _captureChips.State.Reset();
        if (!keepOpen) HideCapture();
    }

    /// <summary>"Added to Inbox" on the message strip, then the new row is scrolled into view and flashed when it is in the list on screen.</summary>
    void ConfirmAdded(List<JsonObject> added, bool select, bool someday = false)
    {
        var last = added[^1];
        var place = someday ? "Someday" : QuickComposerChips.Place(last, _host.Rows("projects"), _host.Rows("sections"));
        var subtask = last.Str("parent_id") is { Length: > 0 };
        ShowStrip(added.Count > 1 ? $"Added {added.Count} tasks to {place}" : subtask ? "Added as a subtask" : "Added to " + place, _actions.CanUndo);
        _flashId = last.Id(); _flashSelect = select; _flashUntil = DateTime.UtcNow.AddSeconds(3);
        _flashSelectionBefore = SelectionIds();
        Dispatcher.UIThread.Post(TryFlash, DispatcherPriority.Loaded);
    }

    string? _flashId;
    bool _flashSelect;
    DateTime _flashUntil;
    string _flashSelectionBefore = "";

    /// <summary>The selected rows' ids, to tell whether the user picked something else while a new task was waiting to be selected.</summary>
    string SelectionIds() => string.Join("\n", TaskList.SelectedItems?.OfType<TaskLine>().Select(r => r.Id) ?? []);

    /// <summary>Finds the row just added (the list rebuilds after the add); once it is there, scrolls to it, selects it when asked and flashes it.</summary>
    void TryFlash()
    {
        if (_flashId is not { } id) return;
        if (DateTime.UtcNow > _flashUntil) { _flashId = null; return; }
        var line = _model.Rows.OfType<TaskLine>().FirstOrDefault(r => r.Id == id);
        // Not in this list yet: a rebuild tries again, and so does this short retry (the rebuild may already have run).
        if (line is null) { DispatcherTimer.RunOnce(TryFlash, TimeSpan.FromMilliseconds(50)); return; }
        // Selecting and scrolling need no on-screen row. A row added below the visible part of the list has none until it is
        // scrolled to, and waiting for one first meant it was never selected or shown.
        // The user picked something else since the add: their choice stands, and the list does not jump to the new task.
        if (SelectionIds() != _flashSelectionBefore) { _flashId = null; return; }
        if (_flashSelect && TaskList.SelectedItems is { } selected) { selected.Clear(); selected.Add(line); _flashSelectionBefore = SelectionIds(); }
        _flashSelect = false;
        if (TaskList.ContainerFromItem(line) is not ListBoxItem item)
        {
            TaskList.ScrollIntoView(line);
            DispatcherTimer.RunOnce(TryFlash, TimeSpan.FromMilliseconds(50));
            return;
        }
        _flashId = null;
        item.BringIntoView();
        Flash(item);
    }

    /// <summary>A soft accent wash that fades out over a moment (nothing moves when animations are off).</summary>
    static void Flash(ListBoxItem item)
    {
        if (Services.AppTheme.ReducedMotion) return;
        var tint = Application.Current is { } app && app.TryGetResource("Accent", app.ActualThemeVariant, out var v) && v is Avalonia.Media.ISolidColorBrush accent ? accent.Color : Avalonia.Media.Colors.Gray;
        var from = Avalonia.Media.Color.FromArgb(70, tint.R, tint.G, tint.B);
        var animation = new Avalonia.Animation.Animation
        {
            Duration = TimeSpan.FromMilliseconds(1100), FillMode = Avalonia.Animation.FillMode.None,
            Children =
            {
                new Avalonia.Animation.KeyFrame { Cue = new Avalonia.Animation.Cue(0), Setters = { new Avalonia.Styling.Setter(ListBoxItem.BackgroundProperty, new Avalonia.Media.SolidColorBrush(from)) } },
                new Avalonia.Animation.KeyFrame { Cue = new Avalonia.Animation.Cue(1), Setters = { new Avalonia.Styling.Setter(ListBoxItem.BackgroundProperty, new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromArgb(0, from.R, from.G, from.B))) } },
            },
        };
        _ = animation.RunAsync(item);
    }

    /// <summary>The empty state's primary action: "Plan tomorrow" captures for tomorrow, "Add task" opens capture.</summary>
    void OnEmptyPrimary(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not EmptyRow row) return;
        if (row.PrimaryEditsFilter) { Shell.Run("filter.edit"); return; }
        if (!row.PrimaryTomorrow) { ShowCapture(null); return; }
        var defaults = ScopeDefaults();
        defaults["due_date"] = Wire.Day(_host.Today.AddDays(1));
        ShowCapture(defaults);
    }

    void OnEmptySecondary(object? sender, RoutedEventArgs e) => ShowCapture(null);

    void OnSomedayReview(object? sender, RoutedEventArgs e) => _model.StartSomedayReview();
    void OnSomedayNotNow(object? sender, RoutedEventArgs e) => _model.SnoozeSomedayReview();

    void OnAddRowPressed(object? sender, PointerPressedEventArgs e) { e.Handled = true; ShowCapture(null); }

    void OnHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not HeaderRow header) return;
        // The day's "+" is a button inside the header; its press is not a collapse.
        if ((e.Source as Visual)?.GetSelfAndVisualAncestors().Any(v => v is Button) == true) return;
        PressHeader(header, e.ClickCount);
        e.Handled = true;
    }

    void ToggleHeader(HeaderRow header)
    {
        _model.ToggleGroup(header);
    }

    /// <summary>A press on a day or section header, as the header sees it (self test).</summary>
    internal void PressHeader(HeaderRow header, int clickCount)
    {
        // A double-click opens capture, not a collapse: the first click already toggled the header, so the second puts it back before it opens capture.
        if (clickCount == 2) { ToggleHeader(header); CaptureForHeader(header); } else if (clickCount == 1) ToggleHeader(header);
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
        if ((sender as Control)?.DataContext is TaskLine row) await Platform.UiGuard.Run(() => { Remember(); return _actions.ToggleAsync(row.Record); }, "RingToggle", Notify);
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
        else if (Selected.Count > 1) ShowBatchEditor();
    }

    async void OnListKey(object? sender, KeyEventArgs e)
    {
        // Typing in a box inside a row (an inline field) is never a list shortcut.
        if (e.Source is TextBox) return;
        await Platform.UiGuard.Run(async () =>
        {
            var rows = Selected;
            if (rows.Count == 0) return;
            var tasks = rows.Select(r => r.Record).ToList();
            var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            e.Handled = true;
            Remember();
            switch (e.Key)
            {
                case Key.Enter when rows.Count > 1: ShowBatchEditor(); break;
                case Key.Enter: OpenTask(rows[0].Id); break;
                case Key.Space: await _actions.CompleteSelectionAsync(tasks); break;
                // Delete only: Backspace is too easy to hit (the Mac asks for Cmd+Delete).
                case Key.Delete: if (!_actions.ReviewSharedDelete(tasks)) await _actions.DeleteAsync(tasks); break;
                case Key.T when ctrl: await _actions.ScheduleAsync(tasks, _host.Today); break;
                case Key.D1 or Key.D2 or Key.D3 or Key.D4 when ctrl: await _actions.PriorityAsync(tasks, e.Key - Key.D0); break;
                case Key.D when e.KeyModifiers == KeyModifiers.Control: await _actions.DuplicateAsync(tasks); break;
                case Key.Up when e.KeyModifiers.HasFlag(KeyModifiers.Alt): await MoveAsync(rows[0], -1); break;
                case Key.Down when e.KeyModifiers.HasFlag(KeyModifiers.Alt): await MoveAsync(rows[0], 1); break;
                // Ctrl+Alt+Right / Left do what Ctrl+] / Ctrl+[ do, for keyboards that cannot type the brackets (Mac: Opt+Cmd+arrows).
                case Key.Right when ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Alt): if (rows.Count == 1) await Features.DetailFeature.IndentSelection(); break;
                case Key.Left when ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Alt): if (rows.Count == 1) await Features.DetailFeature.OutdentSelection(); break;
                case Key.Right when rows[0].HasChildren && !rows[0].IsExpanded: _model.ExpandedTasks.Add(rows[0].Id); _model.RefreshList(); break;
                case Key.Left when rows[0].IsExpanded: _model.ExpandedTasks.Remove(rows[0].Id); _model.RefreshList(); break;
                default: e.Handled = false; break;
            }
        }, "ListKey", Notify);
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
        MenuItem Item(string title, Func<System.Threading.Tasks.Task> run)
            => new() { Header = title, Command = new Relay(async () => await Taskfold.App.Platform.UiGuard.Run(() => { Remember(); return run(); }, "ListMenu")) };
        // What only the list can do: the keyboard and menu way of dragging onto a section header or onto This Evening, and hand order.
        var ids = Selected.Where(r => !r.Completed).Select(r => r.Id).ToList();
        System.Threading.Tasks.Task DropAt(string key) => Drops.DropInListAsync(ids, new DropSlot(key, null), new Dictionary<string, IReadOnlyList<string>>());
        IEnumerable<object> Planning()
        {
            if (_model.Scope is { Kind: TaskScopeKind.Project } project && ids.Count > 0)
            {
                var sections = _host.Rows("sections").Where(x => x.Str("project_id") == project.Id && !x.Bool("is_archived")).OrderBy(x => x.Int("order_index")).ToList();
                if (sections.Count > 0)
                {
                    var items = new List<object> { Item("No section", () => DropAt(TaskScope.GroupOrderKey(project.Id, null))) };
                    items.AddRange(sections.Select(x => (object)Item(x.StrOr("name"), () => DropAt(TaskScope.GroupOrderKey(project.Id, x.Id())))));
                    yield return new MenuItem { Header = "Move to section", ItemsSource = items };
                }
            }
            if (_model.Scope is { Kind: TaskScopeKind.Today } && ids.Count > 0)
                yield return row.HeaderId == TaskLists.EveningKey
                    ? Item("Move out of This Evening", () => DropAt(Wire.Day(today)))
                    : Item("Move to This Evening", () => DropAt(TaskLists.EveningKey));
        }
        IEnumerable<object> Arrange()
        {
            yield return new MenuItem { Header = "Move up", InputGesture = Shell.ParseGesture("Alt+Up"), Command = new Relay(async () => await Taskfold.App.Platform.UiGuard.Run(() => { Remember(); return MoveAsync(row, -1); }, "ListMenu")) };
            yield return new MenuItem { Header = "Move down", InputGesture = Shell.ParseGesture("Alt+Down"), Command = new Relay(async () => await Taskfold.App.Platform.UiGuard.Run(() => { Remember(); return MoveAsync(row, 1); }, "ListMenu")) };
            yield return Item("Save as template…", () => Views.Templates.TemplateCommands.SaveAsync(Taskfold.Core.ProjectTemplateKind.Task, row.Id, row.Record.StrOr("title")));
            // The schedule, priority and move commands are the menu's own submenus above, and the open card's own commands (Complete task, Rename, text styles) act on that card, not this row, so they stay out; a command that cannot run now (Indent on the first row) shows dimmed.
            foreach (var command in Shell.Commands.Where(c => c.Menu == "Task" && !c.Id.StartsWith("bulk.", StringComparison.Ordinal) && !c.Id.StartsWith("task.schedule.", StringComparison.Ordinal) && !c.Id.StartsWith("task.priority.", StringComparison.Ordinal) && c.Id != "task.move"
                && (!c.Id.StartsWith("detail.", StringComparison.Ordinal) || c.Id is "detail.indent" or "detail.outdent" or "detail.maketask")))
                yield return new MenuItem { Header = command.DynamicTitle?.Invoke() ?? command.Title, InputGesture = command.Gesture, IsEnabled = command.Enabled?.Invoke() ?? true, Command = new Relay(command.Run) };
        }
        return TaskMenu.Build(_host, tasks, row.Record, TaskList, new TaskMenuOptions
        {
            Keys = "list", EditBatch = ShowBatchEditor, InSomeday = _model.Section.Kind == SectionKind.Someday, Before = Remember, Planning = Planning, Arrange = Arrange,
            AddSubtask = _ => { ShowCapture(new JsonObject { ["parent_id"] = row.Id, ["project_id"] = row.Record.Str("project_id") }); _model.ExpandedTasks.Add(row.Id); },
            Open = id => OpenTask(id),
        });
    }

    /// <summary>The tasks the user has selected in the list (for commands).</summary>
    public IReadOnlyList<JsonObject> SelectedTasks => SectionHost.Content is Board.BoardView board ? board.SelectedTasks : Selected.Select(r => r.Record).ToList();
    public string? OpenTaskId => _openTask;

    void OnWindowPressed(object? sender, PointerPressedEventArgs e) => OnPopoverPressed(e);

    // ---- Shortcuts ----

    void OnPreviewKey(object? sender, KeyEventArgs e)
    {
        // The finder is modal: Esc closes it, and only its own shortcut (Ctrl+K) still reaches the commands.
        if (FinderIsOpen && e.Key == Key.Escape) { CloseFinder(); e.Handled = true; return; }
        if (HandleExpandedKey(e)) { e.Handled = true; return; }
        if (e.Key == Key.Escape && _expandLayer is null && _detail is { PickerOpen: true } pickerOwner && pickerOwner.CloseOpenPicker()) { e.Handled = true; return; }
        // Esc on an open suggestion list (a word being completed in the card's title or subtask field) belongs to the list: it keeps the word as text.
        if (e.Key == Key.Escape && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox typing && Controls.QuickCompletionPopup.For(typing)?.IsOpen == true) return;
        if (e.Key == Key.Escape && PopoverIsOpen && _detail?.PickerOpen != true && (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not TextBox || FocusInPopover()))
        {
            CloseTaskPopover(); e.Handled = true; return;
        }
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        var inText = focused is TextBox;
        // Esc with nothing open: the selection is cleared (never while typing, and not over the finder, the expanded view or a popover, which took the key above).
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None && !inText && !PopoverIsOpen && _expandLayer is null && !FinderIsOpen && TaskList.IsEffectivelyVisible && Selected.Count > 0)
        {
            TaskList.SelectedItems?.Clear(); e.Handled = true; return;
        }
        // Keys without a modifier are shortcuts only for the function keys (F1 help, F2 rename).
        if (e.KeyModifiers == KeyModifiers.None && e.Key is >= Key.F1 and <= Key.F12)
        {
            // F2 with a task selected and no card open opens its card with the title focused, so "rename" works from the list too.
            if (e.Key == Key.F2 && !inText && !FinderIsOpen && !PopoverIsOpen && _expandLayer is null && Selected is [var one]) { OpenTask(one.Id); e.Handled = true; return; }
            RunCommand(e);
            return;
        }
        if (e.KeyModifiers == KeyModifiers.None || e.KeyModifiers == KeyModifiers.Shift) return;
        if (e.Key == Key.B && e.KeyModifiers == KeyModifiers.Control && !FinderIsOpen) { ToggleSidebar(); e.Handled = true; return; }
        // Typing wins: in a text box Ctrl+Z / Ctrl+Y / Ctrl+Shift+Z undo the text (the box does that itself), not the last task change.
        // A box that takes more than one line (comment, notes, a pasted list) keeps Ctrl+Enter for itself (send, new line) instead of "Complete task".
        if (inText && focused is TextBox box && (e.Key is Key.Z or Key.Y && !e.KeyModifiers.HasFlag(KeyModifiers.Alt) || e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Control && box.AcceptsReturn)) return;
        // The list handles its own Ctrl+D (duplicate the whole selection); a card's Ctrl+D must not duplicate a task the list was not showing.
        if (e.Key == Key.D && e.KeyModifiers == KeyModifiers.Control && focused is Visual fv && (fv == TaskList || TaskList.IsVisualAncestorOf(fv))) return;
        // Redo has a second shortcut, the Mac's Cmd+Shift+Z.
        if (e.Key == Key.Z && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && !FinderIsOpen && Shell.Commands.Find(c => c.Id == "edit.redo") is { } redo && (redo.Enabled?.Invoke() ?? true)) { e.Handled = true; redo.Run(); return; }
        RunCommand(e);
    }

    /// <summary>Runs the first enabled command whose gesture matches the key.</summary>
    void RunCommand(KeyEventArgs e)
    {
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
