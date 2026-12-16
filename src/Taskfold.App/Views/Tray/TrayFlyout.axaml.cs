using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views;

/// <summary>One task line in the tray flyout.</summary>
public sealed record TrayRow(JsonObject Task, string Title, string Project, IBrush Dot, string When, IBrush WhenBrush, int Priority, bool Done)
{
    /// <summary>A task checked a moment ago stays, struck through and dimmed, until its linger ends.</summary>
    public double TitleOpacity => Done ? 0.45 : 1;
    public TextDecorationCollection? TitleDecorations => Done ? TextDecorations.Strikethrough : null;
}

/// <summary>
/// The small window the tray icon opens, like the Mac's menu bar item: today's tasks with check-off, a one-line add field and
/// shortcuts to the app. It closes when it loses focus.
/// </summary>
public partial class TrayFlyout : Window
{
    static TrayFlyout? _open;
    static DateTime _closedAt = DateTime.MinValue;

    bool _activatedOnce;
    readonly Taskfold.Core.QuickComposer _declines = new();
    readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(5) };

    public TrayFlyout()
    {
        InitializeComponent();
        Controls.QuickHighlight.Mark(AddBox, declines: _declines);
        Deactivated += (_, _) => { if (_activatedOnce && IsVisible && _menu is null) Platform.FlyoutClose.Defer(this); };
        Activated += (_, _) => _activatedOnce = true;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        // A Window is its own visual root, so AttachedToVisualTree never fires for it: subscribe here and let go when it closes.
        var host = AppHost.Current;
        host.DataChanged += Reload;
        // A completed row lingers like it does in the list: it folds away when its time is up, and Undo stays one click away.
        CompletionLinger.Ended += Reload;
        CompletionLinger.FoldStarted += FoldRow;
        TaskActions.Current.Performed += OnPerformed;
        Notice.PointerEntered += (_, _) => _noticeTimer.Stop();
        Notice.PointerExited += (_, _) => RestartNotice();
        _noticeTimer.Tick += (_, _) => { _noticeTimer.Stop(); if (!Notice.IsPointerOver) Notice.IsVisible = false; };
        Closed += (_, _) =>
        {
            CompletionLinger.Ended -= Reload; CompletionLinger.FoldStarted -= FoldRow; TaskActions.Current.Performed -= OnPerformed; _noticeTimer.Stop();
        };
        Closed += (_, _) => { host.DataChanged -= Reload; if (ReferenceEquals(_open, this)) _open = null; _closedAt = DateTime.UtcNow; };
        Opened += (_, _) => WindowChrome.RoundCorners(this);
        // The focus time left ticks while the flyout is open.
        var clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        clock.Tick += (_, _) => ShowNow(host);
        clock.Start();
        Closed += (_, _) => clock.Stop();
        Reload();
    }

    /// <summary>"Focusing on Write report, 18m left" / "Next: Call Sam at 15:00" under the date, or nothing when nothing is due.</summary>
    void ShowNow(AppHost host)
    {
        var item = host.Mode == AccountMode.SignedOut ? NowNextItem.Clear : TrayData.Now(host, DateTimeOffset.Now);
        var line = TrayTitle.Header(item);
        NowLine.Text = line ?? "";
        NowLine.IsVisible = line is not null;
        // The same three quick actions as the Mac's menu bar card, rebuilt only when the task or its state changes.
        var id = NowNext.TaskId(item);
        var signature = item.Kind + "|" + id;
        if (signature == _actionsFor) return;
        _actionsFor = signature;
        NowActions.Children.Clear();
        NowActions.IsVisible = id is not null;
        if (id is null) return;
        NowActions.Children.Add(QuickAction("Done", () => { if (host.Find("tasks", id) is { } task) _ = TaskActions.Current.ToggleAsync(task); }));
        if (item.Kind == NowNextItem.ItemKind.Focus) NowActions.Children.Add(QuickAction("Open focus", () => { Close(); Daily.FocusWindow.Ensure(); }));
        else NowActions.Children.Add(QuickAction("Focus", () => { Close(); Features.DailyFeature.FocusOn(id); }));
        NowActions.Children.Add(QuickAction("Tomorrow", () => { if (host.Find("tasks", id) is { } task) _ = TaskActions.Current.ScheduleAsync([task], host.Today.AddDays(1)); }));
    }

    string _actionsFor = "";

    static Button QuickAction(string text, Action click)
    {
        var button = new Button { Content = text, Padding = new Thickness(10, 0), MinHeight = 28, Height = 28, VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center };
        button.Classes.Add("quiet");
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>Opens the flyout next to the pointer (the tray icon), or closes it if it is open.</summary>
    public static void Toggle()
    {
        if (_open is { } existing) { existing.Close(); return; }
        // Clicking the tray icon takes focus away, which closes an open flyout just before this click arrives: do not reopen it.
        if (DateTime.UtcNow - _closedAt < TimeSpan.FromMilliseconds(300)) return;
        var flyout = new TrayFlyout();
        _open = flyout;
        flyout.Show();
        flyout.Opened += (_, _) => flyout.Place();
        WindowChrome.BringToForeground(flyout);
    }

    void Place()
    {
        try
        {
            var cursor = Win32Cursor.TryGet();
            var screen = (cursor is { } c ? Screens.ScreenFromPoint(new PixelPoint(c.X, c.Y)) : null) ?? Screens.Primary;
            if (screen is null) return;
            var work = screen.WorkingArea;
            var widthPx = (int)Math.Round(Bounds.Width * RenderScaling);
            var heightPx = (int)Math.Round(Bounds.Height * RenderScaling);
            // Without a pointer position (not Windows) the flyout goes to the bottom right, where the tray is.
            var ax = cursor?.X ?? work.Right - widthPx / 2;
            var ay = cursor?.Y ?? work.Bottom;
            var (x, y) = FlyoutPlacement.Place(ax, ay, widthPx, heightPx, new PixelBox(work.X, work.Y, work.Width, work.Height));
            Position = new PixelPoint(x, y);
        }
        catch (Exception) { /* leave it where Windows put it */ }
    }

    // ---- Content ----

    void Reload()
    {
        var host = AppHost.Current;
        DateLine.Text = DateTime.Now.ToString("dddd, d MMMM", CultureInfo.CurrentCulture);
        ShortcutHint.Text = AppLifecycle.ConfiguredShortcut(host.Settings) is { } s ? s.DisplayString + " to add from anywhere" : "";
        ShowNow(host);

        if (host.Mode == AccountMode.SignedOut)
        {
            List.ItemsSource = null; More.IsVisible = false; AddBox.IsEnabled = false;
            ShowEmpty("Not signed in", "Open Taskfold to sign in.");
            return;
        }
        AddBox.IsEnabled = true;
        var state = TrayData.Load(host);
        var digest = state.Digest;
        var open = Math.Max(0, digest.Total - state.Lingering);
        CountBadge.Text = open.ToString(CultureInfo.CurrentCulture);
        CountPill.IsVisible = open > 0;
        List.ItemsSource = digest.Shown.Select(t => Row(host, t)).ToList();
        More.Text = digest.More > 0 ? $"{digest.More} more" : "";
        More.IsVisible = digest.More > 0;
        if (digest.Total == 0) ShowEmpty(state.FinishedSomething ? "You did it" : "All clear for today", state.FinishedSomething ? "Everything planned for today is done." : "Nothing planned for today.");
        else Empty.IsVisible = false;
    }

    void ShowEmpty(string title, string note)
    {
        EmptyTitle.Text = title; EmptyNote.Text = note; Empty.IsVisible = true;
    }

    static TrayRow Row(AppHost host, JsonObject task)
    {
        var project = task.Str("project_id") is { Length: > 0 } id ? host.Find("projects", id) : null;
        var today = Wire.Day(host.Today);
        var day = CivilDay.PlannedDay(task, host.ZoneId);
        var overdue = day.Length > 0 && string.CompareOrdinal(day, today) < 0;
        var when = overdue ? "Overdue" : task.Str("due_time") is { Length: > 0 } time ? Short(time) : "";
        var brush = Brushes(overdue);
        return new TrayRow(task, task.StrOr("title"), project?.StrOr("name") ?? "Inbox", ShellModel.ProjectBrush(project), when, brush,
            (int)(task.Double("priority") ?? 4), CompletionLinger.IsLingering(task.Id()));
    }

    /// <summary>The same clock text as the task list rows: "9:30 AM" in 12-hour cultures, "9:30" in 24-hour ones.</summary>
    static string Short(string time) => TimeFormat.Short(time) ?? time;

    static IBrush Brushes(bool overdue)
    {
        var key = overdue ? "Crimson" : "TextSecondary";
        return Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value) && value is IBrush brush ? brush : Avalonia.Media.Brushes.Gray;
    }

    // ---- Actions ----

    async void OnRowToggled(object? sender, EventArgs e)
    {
        if ((sender as Control)?.DataContext is not TrayRow row) return;
        await TaskActions.Current.ToggleAsync(row.Task);
    }

    ContextMenu? _menu;

    /// <summary>Right-click (or the Menu key) on a row: the shared task menu, the same items as in the main window.</summary>
    void OnRowContext(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control row || row.DataContext is not TrayRow data) return;
        e.Handled = true;
        ShowMenu(row, data, PlacementMode.Pointer);
    }

    /// <summary>The "…" button of a row: the same menu, under the button.</summary>
    void OnRowMore(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Control button && button.DataContext is TrayRow data && !MenuToggle.Swallow(button)) ShowMenu(button, data, PlacementMode.BottomEdgeAlignedRight);
    }

    /// <summary>The menu of the row now open (the self test reads it); null when none.</summary>
    internal ContextMenu? OpenMenu => _menu;

    internal ContextMenu ShowMenu(Control anchor, TrayRow row, PlacementMode placement)
    {
        _menu?.Close();
        var host = AppHost.Current;
        // Open and "Open in a window" lead to the main window or their own: the flyout steps aside first.
        var menu = TaskMenu.Build(host, [row.Task], row.Task, anchor, new TaskMenuOptions
        {
            Open = id => { Close(); AppLifecycle.ShowMainWindow(); Dispatcher.UIThread.Post(() => Shell.OpenTask?.Invoke(id)); },
            Before = () => { },
        });
        menu.Placement = placement;
        // While the menu is up the flyout stays open (it would otherwise close when the menu takes the focus), and closes once a menu action took it elsewhere.
        _menu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_menu, menu)) _menu = null;
            Dispatcher.UIThread.Post(() => { if (_activatedOnce && IsVisible && !IsActive && _menu is null) Platform.FlyoutClose.Defer(this); }, DispatcherPriority.Background);
        };
        MenuToggle.Open(anchor, menu);
        return menu;
    }

    void OnRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is CheckRing || e.Source is Visual v && v.FindAncestorOfType<Button>() is not null || e.GetCurrentPoint(null).Properties.IsRightButtonPressed || (sender as Control)?.DataContext is not TrayRow row) return;
        var id = row.Task.Id();
        Close();
        AppLifecycle.ShowMainWindow();
        Dispatcher.UIThread.Post(() => Shell.OpenTask?.Invoke(id));
    }

    void OnMorePressed(object? sender, PointerPressedEventArgs e)
    {
        Close();
        AppLifecycle.ShowMainWindow();
        Shell.Go(ShellSection.Of(TaskScope.Today));
    }

    void OnOpen(object? sender, RoutedEventArgs e) { Close(); AppLifecycle.ShowMainWindow(); }
    void OnQuit(object? sender, RoutedEventArgs e) { Close(); AppLifecycle.Quit(); }

    async void OnAddKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        var text = AddBox.Text ?? "";
        if (text.Trim().Length == 0) return;
        var kept = _declines.Disabled(); // words kept as text (a click on a marked word) stay in the title
        AddBox.Text = "";
        JsonObject? added = null;
        try { added = await TaskActions.Current.AddAsync(text, new JsonObject { ["due_date"] = Wire.Day(AppHost.Current.Today) }, kept); }
        catch (Exception ex) { Platform.CrashHandler.Record(ex, "TrayAdd", fatal: false); }
        if (added is not null) { ShowNotice(ConfirmationText.AddedTo(Destination(AppHost.Current, added)), true); return; }
        // Not saved: the text goes back in the box (after anything typed meanwhile) instead of being lost.
        var typed = AddBox.Text ?? "";
        AddBox.Text = typed.Trim().Length == 0 ? text : typed + " " + text;
        AddBox.CaretIndex = AddBox.Text.Length;
        _declines.Decline(kept);
    }

    /// <summary>Where a task added from here went, in words: its project, else Today, else the Inbox (the Mac's "Added to Inbox").</summary>
    static string Destination(AppHost host, JsonObject task)
        => task.Str("project_id") is { Length: > 0 } id && host.Find("projects", id)?.StrOr("name") is { Length: > 0 } name ? name
            : task.Str("due_date") == Wire.Day(host.Today) ? "Today" : "Inbox";

    // ---- Notice (what just happened, with Undo) ----

    void OnPerformed(string label) => ShowNotice(label, TaskActions.Current.CanUndo && !label.StartsWith("Undid", StringComparison.Ordinal));

    void ShowNotice(string text, bool undo)
    {
        NoticeText.Text = text;
        NoticeUndo.IsVisible = undo; NoticeHint.IsVisible = undo;
        var wasUp = Notice.IsVisible;
        Notice.IsVisible = true;
        if (!wasUp) Motion.FadeIn(Notice);
        RestartNotice();
    }

    void RestartNotice() { _noticeTimer.Stop(); if (Notice.IsVisible && !Notice.IsPointerOver) _noticeTimer.Start(); }

    async void OnNoticeUndo(object? sender, RoutedEventArgs e) => await Platform.UiGuard.Run(() => TaskActions.Current.UndoAsync(), "TrayUndo");

    /// <summary>The completed row fades and collapses (reduced motion: it just goes when the linger ends).</summary>
    void FoldRow(string id)
    {
        if (Motion.Reduced) return;
        var item = List.ItemsPanelRoot?.Children.OfType<Control>().FirstOrDefault(c => c.DataContext is TrayRow r && string.Equals(r.Task.Id(), id, StringComparison.OrdinalIgnoreCase));
        if (item is null || item.Bounds.Height <= 0) return;
        item.ClipToBounds = true;
        item.Height = item.Bounds.Height;
        item.Transitions = Motion.FoldTransitions();
        Dispatcher.UIThread.Post(() => { item.Opacity = 0; item.Height = 0; }, DispatcherPriority.Render);
    }

    /// <summary>Preview only: the flyout without being positioned or closing when it loses focus.</summary>
    internal static TrayFlyout ForPreview()
    {
        var flyout = new TrayFlyout { _activatedOnce = false };
        return flyout;
    }
}
