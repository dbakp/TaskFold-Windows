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
    /// <summary>Unsent texts, newest last: the text of a closed window, and text a new prefill would have overwritten.</summary>
    static readonly System.Collections.Generic.List<(string Text, DateTime At)> _drafts = [];
    /// <summary>An unsent draft is kept this long, as on the Mac.</summary>
    public static readonly TimeSpan DraftLifetime = TimeSpan.FromMinutes(10);

    bool _activatedOnce, _added, _committing, _closed;
    readonly Controls.ComposerChips _chips;
    readonly DispatcherTimer _confirmTimer = new() { Interval = TimeSpan.FromSeconds(2.2) };
    string _confirmation = "", _destination = "Inbox";

    public QuickAddWindow()
    {
        InitializeComponent();
        _chips = new Controls.ComposerChips(Box, () => new System.Text.Json.Nodes.JsonObject());
        ChipsHost.Content = _chips;
        _chips.Updated += Refresh;
        // Brain dump: the composer closes (its draft is kept, like the Mac), then the Brain dump opens with the text and project.
        _chips.BrainDumpRequested += (text, project) =>
        {
            if (AppHost.Current.Mode == AccountMode.SignedOut) return;
            Close();
            Dispatcher.UIThread.Post(() => { Features.RitualsFeature.OpenBrainDump(text, project); }, DispatcherPriority.Background);
        };
        _confirmTimer.Tick += (_, _) => { _confirmTimer.Stop(); _confirmation = ""; Refresh(); };
        AddHandler(KeyDownEvent, OnWindowKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Activated += (_, _) => _activatedOnce = true;
        Deactivated += (_, _) => { if (_activatedOnce && IsVisible && !_chips.IsPicking) Platform.FlyoutClose.Defer(this); };
        Closed += (_, _) =>
        {
            _confirmTimer.Stop();
            if (ReferenceEquals(_open, this)) _open = null;
            _closed = true;
            // A close while an add is still in flight keeps the text as a draft; the add clears it again when it succeeds.
            if (!_added) Stash(Box.Text);
        };
        Opened += (_, _) => { Place(); WindowChrome.MakeQuickAddWindow(this); WindowChrome.RoundCorners(this); };
    }

    /// <summary>Opens quick add (or brings the open one forward). <paramref name="title"/> prefills the field.</summary>
    public static void Open(string? title = null)
    {
        if (_open is { } existing)
        {
            if (!string.IsNullOrWhiteSpace(title) && (existing.Box.Text ?? "").Trim() != title.Trim())
            {
                Stash(existing.Box.Text);   // what was typed is never overwritten without a trace: it comes back as the next draft
                existing.Box.Text = title;
            }
            WindowChrome.BringToForeground(existing);
            existing.FocusBox();
            return;
        }
        var window = new QuickAddWindow();
        _open = window;
        var text = !string.IsNullOrWhiteSpace(title) ? title
            : TakeDraft();
        window.Box.Text = text;
        window.Refresh();
        window.Show();
        WindowChrome.BringToForeground(window);
        window.FocusBox();
    }

    static void Stash(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _drafts.RemoveAll(d => d.Text == text);
        _drafts.Add((text, DateTime.UtcNow));
    }

    /// <summary>The newest draft that is still fresh (or empty).</summary>
    static string TakeDraft()
    {
        _drafts.RemoveAll(d => DateTime.UtcNow - d.At >= DraftLifetime);
        if (_drafts.Count == 0) return "";
        var text = _drafts[^1].Text;
        _drafts.RemoveAt(_drafts.Count - 1);
        return text;
    }

    /// <summary>Drops the draft an add just used (the window closed while the add was still being saved).</summary>
    static void Forget(string text) => _drafts.RemoveAll(d => d.Text.Trim() == text.Trim());

    /// <summary>Test seam: the unsent texts, oldest first.</summary>
    internal static System.Collections.Generic.IReadOnlyList<string> Drafts => _drafts.Select(d => d.Text).ToList();

    /// <summary>Test seam: forgets every draft.</summary>
    internal static void ResetDrafts() => _drafts.Clear();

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

    void OnChanged(object? sender, TextChangedEventArgs e) { /* the chip bar parses and calls Refresh */ }

    void Refresh()
    {
        var text = Box.Text ?? "";
        var host = AppHost.Current;
        string? warning = null;
        if (host.Mode == AccountMode.SignedOut) warning = "Sign in, or use Taskfold without an account, to add tasks.";
        else if (_chips.Entry is { } entry && text.Trim().Length > 0) warning = entry.Warnings.FirstOrDefault();
        var effective = _chips.Effective;
        var place = QuickComposerChips.Place(effective, host.Rows("projects"), host.Rows("sections"));
        _destination = place;
        var inbox = place == "Inbox";
        var day = Wire.ParseDay(effective.Str("due_date"));
        DestinationLead.IsVisible = _confirmation.Length == 0;
        Destination.Text = _confirmation.Length > 0 ? _confirmation : place;
        DestinationIcon.Symbol = _confirmation.Length > 0 ? Symbol.Checkmark : inbox ? Symbol.MailInbox : Symbol.Folder;
        DestinationDay.Text = day is { } d ? "\u00B7 " + QuickComposerChips.DayText(d, host.Today) : "";
        DestinationDay.IsVisible = _confirmation.Length == 0 && day is not null;
        Avalonia.Automation.AutomationProperties.SetName(ProjectButton, "Adds to " + place + (day is { } due ? ", " + QuickComposerChips.DayText(due, host.Today) : ""));
        Warning.Text = warning;
        Warning.IsVisible = !string.IsNullOrEmpty(warning);
        AddButton.IsEnabled = host.Mode != AccountMode.SignedOut && text.Trim().Length > 0;
    }

    // ---- Keys and commit ----

    void OnWindowKey(object? sender, KeyEventArgs e)
    {
        if (_chips.Completion.Handles(e)) return;
        if (e.Key == Key.Escape) { e.Handled = true; Close(); }
        // Enter adds and closes; Ctrl+Enter (or Shift+Enter) adds and keeps the window open for the next one, as on the Mac.
        else if (e.Key == Key.Enter && !e.Handled) { e.Handled = true; _ = CommitGuarded(e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Shift)); }
    }

    async void OnAddClick(object? sender, RoutedEventArgs e) => await CommitGuarded(false);

    async System.Threading.Tasks.Task CommitGuarded(bool keepOpen)
    {
        try { await Commit(keepOpen); }
        catch (Exception ex) { CrashHandler.Record(ex, "QuickAdd", fatal: false); }
    }

    async System.Threading.Tasks.Task Commit(bool keepOpen)
    {
        var text = (Box.Text ?? "").Trim();
        if (text.Length == 0 || AppHost.Current.Mode == AccountMode.SignedOut || _committing) return;
        _committing = true; // a second Enter while the first add is in flight must not add the task twice
        try { await CommitCoreAsync(text, keepOpen); } finally { _committing = false; }
    }

    async System.Threading.Tasks.Task CommitCoreAsync(string text, bool keepOpen)
    {
        var destination = _destination;
        var task = await TaskActions.Current.AddAsync(text, _chips.Task, _chips.Disabled);
        if (task is null) return;
        _added = true;
        // The text is now a task, so no draft of it may stay, whatever happened to the window meanwhile: it may have closed (its text was saved as
        // a draft) or been given a prefill (the typed text was stashed before being overwritten).
        Forget(text);
        if (_closed) return;
        _chips.State.Reset();
        if (!keepOpen) { Close(); return; }
        // Only the text that was submitted goes; anything typed while it was saving stays.
        if ((Box.Text ?? "").Trim() == text) Box.Text = "";
        _confirmation = "Added to " + destination;
        _confirmTimer.Stop(); _confirmTimer.Start();
        Refresh();
        _added = false;
        FocusBox();
    }

    void OnDrag(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Source is not TextBox) BeginMoveDrag(e);
    }

    /// <summary>The project picker: Inbox and every project that is not archived.</summary>
    void OnPickProject(object? sender, RoutedEventArgs e)
    {
        var host = AppHost.Current;
        var menu = new MenuFlyout();
        var inbox = new MenuItem { Header = "Inbox", Icon = new FluentIcons.Avalonia.SymbolIcon { Symbol = Symbol.MailInbox } };
        inbox.Click += (_, _) => { _chips.State.Set(new System.Text.Json.Nodes.JsonObject { ["project_id"] = null, ["section_id"] = null }); Box.Focus(); };
        menu.Items.Add(inbox);
        foreach (var p in host.Rows("projects").Where(p => !p.Bool("is_archived")).OrderBy(p => p.StrOr("name"), StringComparer.CurrentCultureIgnoreCase))
        {
            var id = p.Id();
            var item = new MenuItem { Header = p.StrOr("name", "Project"), Icon = new FluentIcons.Avalonia.SymbolIcon { Symbol = Symbol.Folder } };
            item.Click += (_, _) => { _chips.State.Set(new System.Text.Json.Nodes.JsonObject { ["project_id"] = id, ["section_id"] = null }); Box.Focus(); };
            menu.Items.Add(item);
        }
        menu.ShowAt(ProjectButton);
    }

    /// <summary>For previews: shows a confirmation state without adding anything.</summary>
    internal void PreviewConfirmation(string text) { _confirmation = text; Refresh(); }
    internal void PreviewText(string text) { Box.Text = text; Refresh(); }

    /// <summary>The chip bar (the self test and previews read and click it).</summary>
    internal Controls.ComposerChips Composer => _chips;
}
