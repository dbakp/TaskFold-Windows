using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FluentIcons.Common;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views;

/// <summary>
/// The global quick-add pop-up: a small borderless window above everything else. Type a task, live chips show what
/// quick entry understood, Enter adds it (to Inbox, or the project named in the text) and closes, Esc closes.
/// </summary>
public partial class QuickAddWindow : Window
{
    static QuickAddWindow? _open;
    static string _draft = "";
    static DateTime _draftAt;
    /// <summary>An unsent draft is kept this long, as on the Mac.</summary>
    public static readonly TimeSpan DraftLifetime = TimeSpan.FromMinutes(10);

    bool _activatedOnce, _added;
    readonly Controls.QuickCompletionPopup? _completion;
    readonly DispatcherTimer _confirmTimer = new() { Interval = TimeSpan.FromSeconds(2.2) };
    string _confirmation = "", _destination = "Inbox";

    public QuickAddWindow()
    {
        InitializeComponent();
        _completion = Controls.QuickCompletionPopup.Attach(Box);
        _confirmTimer.Tick += (_, _) => { _confirmTimer.Stop(); _confirmation = ""; Refresh(); };
        AddHandler(KeyDownEvent, OnWindowKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Activated += (_, _) => _activatedOnce = true;
        Deactivated += (_, _) => { if (_activatedOnce && IsVisible) Platform.FlyoutClose.Defer(this); };
        Closed += (_, _) =>
        {
            _confirmTimer.Stop();
            if (ReferenceEquals(_open, this)) _open = null;
            _draft = _added ? "" : (Box.Text ?? "");
            _draftAt = DateTime.UtcNow;
        };
        Opened += (_, _) => { Place(); WindowChrome.MakeQuickAddWindow(this); WindowChrome.RoundCorners(this); };
    }

    /// <summary>Opens quick add (or brings the open one forward). <paramref name="title"/> prefills the field.</summary>
    public static void Open(string? title = null)
    {
        if (_open is { } existing)
        {
            if (!string.IsNullOrWhiteSpace(title)) existing.Box.Text = title;
            WindowChrome.BringToForeground(existing);
            existing.FocusBox();
            return;
        }
        var window = new QuickAddWindow();
        _open = window;
        var text = !string.IsNullOrWhiteSpace(title) ? title
            : DateTime.UtcNow - _draftAt < DraftLifetime ? _draft : "";
        window.Box.Text = text;
        window.Refresh();
        window.Show();
        WindowChrome.BringToForeground(window);
        window.FocusBox();
    }

    /// <summary>Whether the pop-up is currently open.</summary>
    public static bool IsOpen => _open is not null;

    /// <summary>Test seam: the open pop-up, if any.</summary>
    internal static QuickAddWindow? Current => _open;

    void FocusBox() => Dispatcher.UIThread.Post(() => { Box.Focus(); Box.SelectAll(); }, DispatcherPriority.Input);

    /// <summary>Top third of the screen under the pointer (or the main screen).</summary>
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
            var x = work.X + (work.Width - widthPx) / 2;
            var y = work.Y + Math.Max(24, work.Height / 3 - heightPx / 2);
            Position = new PixelPoint(x, y);
        }
        catch (Exception) { /* leave it where Windows put it */ }
    }

    // ---- Live parsing ----

    void OnChanged(object? sender, TextChangedEventArgs e) => Refresh();

    void Refresh()
    {
        var text = Box.Text ?? "";
        var host = AppHost.Current;
        var destination = "Inbox";
        var symbol = Symbol.MailInbox;
        string[]? chips = null;
        string? warning = null;
        if (host.Mode == AccountMode.SignedOut)
        {
            warning = "Sign in, or use Taskfold without an account, to add tasks.";
        }
        else if (text.Trim().Length > 0)
        {
            try
            {
                var entry = TaskActions.Current.Parse(text);
                chips = entry.Tokens.Select(t => t.Label.Length > 0 ? t.Label : t.Text).Distinct().ToArray();
                if (entry.Updates.Str("project_id") is { Length: > 0 } project && host.Find("projects", project) is { } row)
                {
                    destination = row.StrOr("name", "Project");
                    symbol = Symbol.Folder;
                }
                warning = entry.Warnings.FirstOrDefault();
            }
            catch (Exception) { chips = null; }
        }
        _destination = destination;
        Chips.ItemsSource = chips;
        Destination.Text = _confirmation.Length > 0 ? _confirmation : "Add to " + destination;
        DestinationIcon.Symbol = _confirmation.Length > 0 ? Symbol.Checkmark : symbol;
        Warning.Text = warning;
        Warning.IsVisible = !string.IsNullOrEmpty(warning);
        AddButton.IsEnabled = host.Mode != AccountMode.SignedOut && text.Trim().Length > 0;
    }

    // ---- Keys and commit ----

    void OnWindowKey(object? sender, KeyEventArgs e)
    {
        if (_completion?.Handles(e) == true) return;
        if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        else if (e.Key == Key.Enter && !e.Handled) { e.Handled = true; _ = Commit(e.KeyModifiers.HasFlag(KeyModifiers.Control)); }
    }

    void OnAddClick(object? sender, RoutedEventArgs e) => _ = Commit(false);

    async System.Threading.Tasks.Task Commit(bool keepOpen)
    {
        var text = (Box.Text ?? "").Trim();
        if (text.Length == 0 || AppHost.Current.Mode == AccountMode.SignedOut) return;
        var destination = _destination;
        var task = await TaskActions.Current.AddAsync(text);
        if (task is null) return;
        _added = true;
        if (!keepOpen) { Close(); return; }
        Box.Text = "";
        _confirmation = "Added to " + destination;
        _confirmTimer.Stop(); _confirmTimer.Start();
        Refresh();
        _added = false;
        FocusBox();
    }

    /// <summary>For previews: shows a confirmation state without adding anything.</summary>
    internal void PreviewConfirmation(string text) { _confirmation = text; Refresh(); }
    internal void PreviewText(string text) { Box.Text = text; Refresh(); }
}
