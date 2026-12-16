using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Controls;
using Taskfold.App.Services;
using Taskfold.Core;

using Weight = Avalonia.Media.FontWeight;
using AvCalendar = Avalonia.Controls.Calendar;

namespace Taskfold.App.Views.Detail;

/// <summary>
/// The task editor shown in the inspector column. Every change is written through <see cref="TaskActions"/>
/// (text is debounced); the view re-reads the task on <see cref="AppHost.DataChanged"/> and never rewrites a field
/// the user is typing in.
/// </summary>
public sealed partial class TaskDetailView : UserControl
{
    /// <summary>The editor that is on screen right now (target of the Task-menu commands).</summary>
    public static TaskDetailView? Current { get; private set; }

    readonly string _id;
    readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };
    readonly List<Section> _sections = new();
    readonly HashSet<string> _revealed = new();
    string? _open;
    bool _syncing;
    // The stored title/notes as last synced into the boxes, and whether the user has typed since: only typed text is ever committed or parsed.
    string _titleBaseline = "";
    string _notesBaseline = "";
    bool _titleDirty, _notesDirty;
    bool _confirmDelete;

    readonly CheckRing _ring = new() { Diameter = 22, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 3, 0, 0) };
    readonly TextBox _title = new() { AcceptsReturn = false, Watermark = "What needs doing?", FontSize = 20, LineHeight = 26 };
    readonly TextBox _notes = new() { AcceptsReturn = true, Watermark = "Add notes", MinHeight = 28 };
    readonly NoteView _noteRead = new() { Background = Avalonia.Media.Brushes.Transparent, Focusable = true, Cursor = new Cursor(StandardCursorType.Ibeam), Margin = new Thickness(0, 4) };
    readonly Grid _notesHost = new();
    bool _editNotes;
    readonly StackPanel _page = new() { Spacing = 0, Margin = new Thickness(20, 0, 20, 24) };
    readonly StackPanel _crumbs = new() { Spacing = 2, Margin = new Thickness(0, 0, 0, 4) };
    readonly TextBlock _gone = K.Text("This task is no longer here.", "note");
    readonly Grid _head = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10, Margin = new Thickness(20, 16, 12, 8) };
    readonly Border _headerLine = new() { Height = 1, VerticalAlignment = VerticalAlignment.Bottom, Opacity = 0, IsHitTestVisible = false };
    readonly Border _deleteBar = new() { IsVisible = false, Margin = new Thickness(20, 0, 20, 8), Padding = new Thickness(12, 8), CornerRadius = new CornerRadius(8) };
    ScrollViewer _scroll = null!;
    bool _scrolled, _expanded, _headerScrolls, _fitQueued;
    readonly Grid _headBlock = new() { Background = Avalonia.Media.Brushes.Transparent };
    readonly Grid _pinSlot = new();
    readonly Grid _headSlot = new();
    Grid _root = null!;

    /// <summary>True while a very long title makes the header scroll with the body instead of staying pinned (it would take over the card).</summary>
    internal bool HeaderScrolls => _headerScrolls;
    internal Grid HeaderBlock => _headBlock;

    /// <summary>The scrolling body under the pinned header (the self test scrolls it).</summary>
    internal ScrollViewer Scroller => _scroll;

    /// <summary>True in the roomier layout of the expanded task view (larger margins; the notes and the properties side by side, the lists below at full width).</summary>
    public bool Expanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value) return;
            _expanded = value;
            _page.Margin = value ? new Thickness(36, 0, 36, 36) : new Thickness(20, 0, 20, 24);
            _head.Margin = value ? new Thickness(36, 24, 24, 12) : new Thickness(20, 16, 12, 8);
            _deleteBar.Margin = value ? new Thickness(36, 0, 36, 8) : new Thickness(20, 0, 20, 8);
            _title.FontSize = value ? 28 : 20; _title.LineHeight = value ? 36 : 26;
            _notes.MinHeight = value ? 120 : 28;
            _noteRead.MinHeight = value ? 120 : 0;
            _commentBox.MinHeight = value ? 56 : 36;
            ArrangeExpanded(value);
            RefreshExpandButton();
        }
    }

    /// <summary>The expanded layout: notes on the left and the properties on the right as one block, everything else under them.</summary>
    void ArrangeExpanded(bool on)
    {
        if (!on || _propsHost.Parent != _page) return;
        var at = _page.Children.IndexOf(_notesHost);
        _page.Children.Remove(_notesHost); _page.Children.Remove(_propsHost);
        var rule = new Border { Width = 1, Background = K.Brush("Separator"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4) };
        _notesHost.Margin = new Thickness(PaneIndent, 0, 16, 0);
        _propsHost.Margin = new Thickness(16, 0, 0, 0);
        _propsHost.VerticalAlignment = VerticalAlignment.Top;
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,296"), Margin = new Thickness(0, 4, 0, 0) };
        top.Children.Add(_notesHost);
        Grid.SetColumn(_propsHost, 1); top.Children.Add(rule); top.Children.Add(_propsHost);
        Grid.SetColumn(rule, 1);
        _page.Children.Insert(at, top);
    }

    AppHost Host => AppHost.Current;
    TaskActions Actions => TaskActions.Current;
    JsonObject? Task => Host.Find("tasks", _id);
    public string TaskId => _id;
    internal TextBox TitleBox => _title;
    /// <summary>Words of the title typed since it was loaded that were kept as text (Esc on a suggestion, a click on a marked word); forgotten once the title is saved or another task opens.</summary>
    readonly QuickComposer _titleDeclines = new();
    internal TextBox NotesBox => _notes;
    internal TextBox CommentBox => _commentBox;
    internal Button CommentSendButton => _commentSend;
    internal Button? MicButton => _mics.FirstOrDefault();

    /// <summary>One block of the editor that is rebuilt only when its data changes.</summary>
    sealed class Section(Control host, Func<JsonObject, string> signature, Action<JsonObject> update, bool guardTyping = false, Func<bool>? show = null, Func<bool>? hasContent = null)
    {
        public Control Host = host;
        public Func<JsonObject, string> Signature = signature;
        public Action<JsonObject> Update = update;
        public bool GuardTyping = guardTyping;
        public string Last = "";
        public bool Dirty;
        public Func<bool>? Show = show;
        /// <summary>False while the section has nothing to show, so its gap above it goes away too.</summary>
        public Func<bool>? HasContent = hasContent;
    }

    public TaskDetailView(string id)
    {
        InitializeComponent();
        _id = id;
        _title.Classes.Add("bare"); _title.Classes.Add("title");
        _notes.Classes.Add("bare");
        _notes.Padding = new Thickness(0, 4);

        _headerLine.Background = K.Brush("Separator");
        _deleteBar.Background = K.Brush("CrimsonTint");
        BuildSkeleton();
        var scrollHost = new StackPanel { Spacing = 0 };
        scrollHost.Children.Add(_headSlot); scrollHost.Children.Add(_page);
        _scroll = new ScrollViewer { VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Content = scrollHost };
        Grid.SetRow(_scroll, 2);
        // The line under the pinned header shows only while the content is scrolled under it; this changes an opacity, never the layout.
        _scroll.ScrollChanged += (_, e) =>
        {
            var on = _scroll.Offset.Y > 0.5;
            if (on != _scrolled) { _scrolled = on; _headerLine.Opacity = on && !_headerScrolls ? 1 : 0; }
            if (e.ExtentDelta != default || e.ViewportDelta != default) QueueFitHeader();
        };
        _headBlock.Children.Add(_head);
        _headBlock.Children.Add(_headerLine);
        _headBlock.PointerPressed += OnHeadPressed;
        _pinSlot.Children.Add(_headBlock);
        Grid.SetRow(_deleteBar, 1);
        _root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") };
        _root.Children.Add(_pinSlot);
        _root.Children.Add(_deleteBar);
        _root.Children.Add(_scroll);
        _root.SizeChanged += (_, _) => QueueFitHeader();
        _headBlock.SizeChanged += (_, _) => QueueFitHeader();
        Content = _root;

        _ring.Toggled += (_, _) => { if (Task is { } t) _ = Actions.ToggleAsync(t); };
        // TextChanged can arrive after a programmatic set, so "typed" means the text differs from what was last synced, not merely that the event fired outside _syncing.
        _title.TextChanged += (_, _) => { if (!_syncing) { _titleDirty = (_title.Text ?? "") != _titleBaseline; _saveTimer.Stop(); if (_titleDirty || _notesDirty) _saveTimer.Start(); } };
        _notes.TextChanged += (_, _) => { if (!_syncing) { _notesDirty = (_notes.Text ?? "") != _notesBaseline; _saveTimer.Stop(); if (_titleDirty || _notesDirty) _saveTimer.Start(); } };
        _title.LostFocus += (_, _) => Flush();
        _notes.LostFocus += (_, _) => { Flush(); _editNotes = false; UpdateNoteMode(); };
        _notes.KeyDown += OnNotesKey;
        _noteRead.Activated += (_, _) => BeginEditingNotes();
        _noteRead.MayAutoFetchTitles = () => Services.LinkService.MayAutoFetch(Task);
        _noteRead.GotFocus += (_, _) => BeginEditingNotes();
        _notesHost.Children.Add(_notes); _notesHost.Children.Add(_noteRead);
        _title.KeyDown += (_, e) => { if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None) { Flush(); _notes.Focus(); e.Handled = true; } };
        // A shared task's title and notes commit when the field is left, on Enter, on switching and on closing (the Mac's InspectorTextSave), not on the debounce.
        _saveTimer.Tick += (_, _) => { if (DefersTeamSave()) { _saveTimer.Stop(); return; } Flush(false); };
        // Smart words in the title: completion while typing (#project, @label), the words marked live, applied on Enter or leaving the field.
        Controls.QuickCompletionPopup.Attach(_title, () => Task?.Str("project_id"), planning: false, task: null, declines: _titleDeclines, extraDisabled: () => QuickEntryTitle.Disabled(Team.IsTeam));
        Controls.QuickHighlight.Attach(_title, (Func<string, QuickEntry?>)(text =>
            Task is { } open && text.Trim() != _titleBaseline.Trim() ? ParseTitleEdit(open, text) : null), _titleDeclines);

        StartUnsentKeeping();
        WireAttachmentDrop();
        AttachedToVisualTree += (_, _) => { Current = this; Host.DataChanged += OnData; Host.Settings.Changed += OnSetting; Refresh(); };
        DetachedFromVisualTree += (_, _) => { Flush(); if (Current == this) Current = null; Host.DataChanged -= OnData; Host.Settings.Changed -= OnSetting; };
        ActualThemeVariantChanged += (_, _) =>
        {
            foreach (var s in _sections) s.Last = "\u0000";
            _headerLine.Background = K.Brush("Separator"); _deleteBar.Background = K.Brush("CrimsonTint");
            Refresh();
        };
        if (Host is not null) Refresh();
    }

    void OnData() => Refresh();

    /// <summary>The Reminder row's "Delivery off" badge follows Settings > Reminders.</summary>
    void OnSetting(string key) { if (key == AppSettings.RemindersEnabled) Dispatcher.UIThread.Post(Refresh); }

    // ---- Header: pinned, unless a very long title would take over the card ----

    void QueueFitHeader()
    {
        if (_fitQueued) return;
        _fitQueued = true;
        Dispatcher.UIThread.Post(() => { _fitQueued = false; FitHeader(); }, DispatcherPriority.Loaded);
    }

    /// <summary>The header stays pinned while the body scrolls under it; when it would take more than 40% of the card (a very long title) and the body needs scrolling, it scrolls with the body so the rows stay reachable.</summary>
    void FitHeader()
    {
        var card = _root.Bounds.Height;
        if (card <= 0 || _headBlock.Bounds.Height <= 0) return;
        var scrollable = _scroll.Extent.Height > _scroll.Viewport.Height + 0.5;
        var want = _headBlock.Bounds.Height > card * 0.4 && scrollable;
        if (want == _headerScrolls) return;
        _headerScrolls = want;
        (_headBlock.Parent as Panel)?.Children.Remove(_headBlock);
        (want ? _headSlot : _pinSlot).Children.Add(_headBlock);
        _headerLine.Opacity = !want && _scrolled ? 1 : 0;
    }

    /// <summary>In its own window the empty part of the header drags the window (there is no title bar).</summary>
    void OnHeadPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsDetached || e.Handled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        for (var v = e.Source as Visual; v is not null && !ReferenceEquals(v, _headBlock); v = v.GetVisualParent())
            if (v is Button or TextBox or CheckRing) return;
        if (TopLevel.GetTopLevel(this) is Window window) window.BeginMoveDrag(e);
    }

    // ---- Skeleton ----

    void BuildSkeleton()
    {
        _head.Children.Add(_ring);
        _head.Children.Add(_headingIcon);
        Grid.SetColumn(_title, 1);
        _head.Children.Add(_title);
        var buttons = BuildHeaderButtons();
        Grid.SetColumn(buttons, 2);
        _head.Children.Add(buttons);
        BuildDeleteBar();

        _page.Children.Add(_crumbs);
        BuildTeamBanner();
        _page.Children.Add(_teamBanner);
        _kindStatus.Margin = new Thickness(PaneIndent, 0, 0, 4); _kindStatus.IsVisible = false;
        _page.Children.Add(_kindStatus);
        _importReview.Margin = new Thickness(PaneIndent, 0, 0, 4);
        _page.Children.Add(_importReview);
        _notesHost.Margin = new Thickness(PaneIndent, 0, 0, 0);
        _page.Children.Add(_notesHost);
        _page.Children.Add(_gone);
        _gone.IsVisible = false;

        AddPanel(PropsSignature, BuildProps, guardTyping: false, gap: 8);
        _props = _sections[^1]; _propsHost = _props.Host;
        AddPanel(LinksSignature, BuildLinks, gap: 20);
        BuildSubtasksSection();
        BuildDependenciesSection();
        AddPanel(AttachmentsSignature, BuildAttachments, gap: 20);
        BuildCommentsSection();
        BuildSharedConversation();
        BuildAudioComments();
        AddPanel(FooterSignature, BuildFooter, gap: 24);
    }

    void AddPanel(Func<JsonObject, string> signature, Action<StackPanel, JsonObject> build, bool guardTyping = false, double gap = 24)
    {
        var panel = new StackPanel { Spacing = 0 };
        AddSection(panel, signature, task => { panel.Children.Clear(); build(panel, task); }, guardTyping, gap: gap, hasContent: () => panel.Children.Count > 0);
    }

    void AddSection(Control host, Func<JsonObject, string> signature, Action<JsonObject> update, bool guardTyping = false, Func<bool>? show = null, double gap = 24, Func<bool>? hasContent = null)
    {
        host.Margin = new Thickness(0, gap, 0, 0);
        _sections.Add(new Section(host, signature, update, guardTyping, show, hasContent));
        _page.Children.Add(host);
    }

    /// <summary>Re-reads the task and updates whatever changed, leaving a field that is being typed in alone.</summary>
    public void Refresh()
    {
        if (Host is null) return;
        _team = null;
        var task = Task;
        _gone.IsVisible = task is null;
        foreach (var s in _sections) s.Host.IsVisible = task is not null && (s.Show?.Invoke() ?? true) && (s.HasContent?.Invoke() ?? true);
        _ring.IsVisible = _title.IsVisible = _notesHost.IsVisible = task is not null;
        if (task is null) { _headingIcon.IsVisible = false; _kindStatus.IsVisible = false; _deleteBar.IsVisible = false; return; }
        RefreshKind(task);

        _ring.Priority = task.Int("priority", 4);
        _ring.IsChecked = task.Bool("completed");
        _ring.IsHeading = false;
        _title.Opacity = task.Bool("completed") ? 0.55 : 1;
        var baselineWas = _titleBaseline;
        Sync(_title, task.StrOr("title"), ref _titleDirty, ref _titleBaseline, trimEnds: true);
        if (_titleBaseline != baselineWas) _titleDeclines.ClearDeclined();
        Sync(_notes, task.StrOr("description"), ref _notesDirty, ref _notesBaseline);
        UpdateNoteMode();
        BuildCrumbs(task);
        RefreshDeleteBar();

        foreach (var s in _sections)
        {
            var sig = s.Signature(task);
            if (sig == s.Last && !s.Dirty) continue;
            if (s.GuardTyping && IsTypingIn(s.Host)) { s.Dirty = true; continue; }
            // While a property's picker is open the rows stay as they are (rebuilding them would close it); the picker is refreshed, the rows follow when it closes.
            if (ReferenceEquals(s.Host, _propsHost) && PickerOpen) { s.Dirty = true; RefreshPicker(); continue; }
            s.Last = sig; s.Dirty = false;
            s.Update(task);
            s.Host.IsVisible = (s.Show?.Invoke() ?? true) && (s.HasContent?.Invoke() ?? true);
        }
        ApplyTeamState();
        ShowRequestedPicker();
    }


    bool IsTypingIn(Control host)
        => TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Visual v && v is TextBox or NumericUpDown or TimePicker or CalendarDatePicker && host.IsVisualAncestorOf(v);

    /// <summary>
    /// Puts the stored text into a box. A box the user has typed in keeps its text (the user's text wins); otherwise the stored text wins even while the
    /// box is focused, so a change from another window or a sync is never overwritten by a stale copy on the next save.
    /// </summary>
    void Sync(TextBox box, string value, ref bool dirty, ref string baseline, bool trimEnds = false)
    {
        // "Typed in" means different from what was last loaded (spaces at the ends do not count for a title, which is saved trimmed).
        string N(string s) => trimEnds ? s.Trim() : s;
        var text = box.Text ?? "";
        if (N(text) != N(baseline) && N(text) != N(value)) return;
        dirty = false;
        baseline = value;
        if (N(text) == N(value)) return;
        _syncing = true;
        box.Text = value;
        _syncing = false;
    }

    /// <summary>Writes pending title and notes now.</summary>
    public void Flush() => Flush(true);

    /// <summary>What the typing-pause timer does (self tests): saves plain edits, never a title that still holds smart words.</summary>
    internal void FlushPause() => Flush(false);

    /// <summary>
    /// <paramref name="commit"/> is false for the typing pause: smart words in the title (p1, tomorrow, @label, #project) wait for Enter or leaving the
    /// field, when they move into the task's fields and out of the title, like the Mac inspector. Nothing is written for a box the user has not typed in,
    /// and only words typed since the title was loaded are read as smart words. Title, words and notes go in one patch, so it is one undo step.
    /// </summary>
    void Flush(bool commit)
    {
        _saveTimer.Stop();
        if (Task is not { } task || TeamReadOnly) return;
        var fields = new JsonObject();
        var stored = task.StrOr("title");
        var typedTitle = _titleDirty || (_title.Text ?? "") != _titleBaseline;
        if (typedTitle)
        {
            var title = _title.Text ?? "";
            if (title.Trim() == stored.Trim()) { _titleDirty = false; _titleBaseline = title; } // typed and undone, or only spaces: nothing changed
            else if (title.Trim().Length > 0)
            {
                var words = TitleWords(task, title);
                if (words.Count == 0) { fields["title"] = title.Trim(); _titleBaseline = title.Trim(); _titleDirty = false; _titleDeclines.ClearDeclined(); }
                else if (commit)
                {
                    foreach (var (key, value) in words) fields[key] = value?.DeepClone();
                    var stripped = words.Str("title") ?? title.Trim();
                    _titleBaseline = stripped; _titleDirty = false; _titleDeclines.ClearDeclined();
                    _syncing = true; _title.Text = stripped; _syncing = false;
                }
            }
        }
        if (_notesDirty || (_notes.Text ?? "") != _notesBaseline)
        {
            var notes = _notes.Text ?? "";
            if (notes == task.StrOr("description")) { _notesDirty = false; _notesBaseline = notes; }
            else { fields["description"] = notes; _notesBaseline = notes; _notesDirty = false; }
        }
        if (fields.Count == 0) return;
        _ = SaveTypedAsync(task, fields);
    }

    /// <summary>The fields the words typed into the title since it was loaded set (empty when none), parsed with the groups an edit of an existing title may change.</summary>
    JsonObject TitleWords(JsonObject task, string title)
    {
        try { return QuickEntryTitle.EditFields(_titleBaseline, title, task, QuickEntryTitle.Disabled(Team.IsTeam, _titleDeclines.Declined), (text, disabled) => Actions.Parse(text, task.Str("project_id"), disabled, task)); }
        catch (Exception) { return new JsonObject(); }
    }

    QuickEntry? ParseTitleEdit(JsonObject task, string title)
    {
        try { return QuickEntryTitle.ParseEdit(_titleBaseline.Trim(), title, QuickEntryTitle.Disabled(Team.IsTeam, _titleDeclines.Declined), (text, disabled) => Actions.Parse(text, task.Str("project_id"), disabled, task)); }
        catch (Exception) { return null; }
    }

    // ---- Breadcrumb ----

    void BuildCrumbs(JsonObject task)
    {
        var chain = new TaskTree(Host.Rows("tasks")).Breadcrumb(_id);
        var key = string.Join("|", chain.Select(c => c.Id() + c.StrOr("title")));
        if (_crumbs.Tag as string == key) return;
        _crumbs.Tag = key;
        _crumbs.Children.Clear();
        if (chain.Count == 0) return;
        var parent = chain[^1];
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        line.Children.Add(new SymbolIcon { Symbol = Symbol.ArrowUp, FontSize = 12, Foreground = K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
        line.Children.Add(K.Text("Subtask of ", "note", wrap: false));
        var names = chain.Select(c => c.StrOr("title").Length == 0 ? "Untitled task" : c.StrOr("title")).ToList();
        var link = new Button { Content = K.Text(string.Join("  ›  ", names), "meta", "TextPrimary", Weight.SemiBold, wrap: false) };
        link.Classes.Add("link"); link.Foreground = K.Brush("TextPrimary");
        ToolTip.SetTip(link, "Open the parent task");
        link.Click += (_, _) => Shell.OpenTask?.Invoke(parent.Id());
        line.Children.Add(link);
        _crumbs.Children.Add(line);
    }

    // ---- Footer ----

    string FooterSignature(JsonObject t) => string.Join("|", t.StrOr("created_at"), t.StrOr("completed_at"), t.Bool("completed"),
        Settings.AgentViews.AddedByKey(Platform.AgentServer.Runtime, _id));

    bool IsSomeday()
    {
        var orders = Host.Rows("view_orders");
        var row = orders.FirstOrDefault(r => r.Id() == ViewOrderKeys.Someday || r.Str("view_key") == ViewOrderKeys.Someday);
        return ViewOrderKeys.ReadIds(row).Contains(_id, StringComparer.OrdinalIgnoreCase);
    }

    static string Stamp(string? iso)
        => Wire.ParseInstant(iso) is { } at ? K.Stamp(at, true) : "";

    void BuildFooter(StackPanel panel, JsonObject task)
    {
        panel.Spacing = 2;
        if (Stamp(task.Str("created_at")) is { Length: > 0 } created) panel.Children.Add(K.Text("Created " + created, "meta", "TextSecondary"));
        if (task.Bool("completed") && Stamp(task.Str("completed_at")) is { Length: > 0 } done) panel.Children.Add(K.Text("Completed " + done, "meta", "TextSecondary"));
        if (Settings.AgentViews.AddedByLine(Platform.AgentServer.Runtime, _id) is { } addedBy) panel.Children.Add(addedBy); // "Added by Claude · 10:41 · Undo"
    }

    // ---- Delete confirmation: a strip under the pinned header, so it is seen wherever the content is scrolled to ----

    readonly TextBlock _deleteText = K.Text("Delete this task?", null, weight: Weight.SemiBold, wrap: true);

    void BuildDeleteBar()
    {
        var yes = K.Btn("Delete task", () => { _confirmDelete = false; RefreshDeleteBar(); _ = Actions.DeleteOrReviewAsync([Task!]); }, "primary small");
        var no = K.Btn("Cancel", () => { _confirmDelete = false; RefreshDeleteBar(); });
        Avalonia.Automation.AutomationProperties.SetName(yes, "Delete task");
        var buttons = K.Wrap(8, yes, no);
        var caption = K.Text("You can undo this from the Edit menu.", "meta", "TextSecondary");
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        grid.Children.Add(K.Stack(0, _deleteText, caption));
        Grid.SetColumn(buttons, 1); buttons.VerticalAlignment = VerticalAlignment.Center; grid.Children.Add(buttons);
        _deleteBar.Child = grid;
        Avalonia.Automation.AutomationProperties.SetName(_deleteBar, "Confirm delete");
    }

    internal bool DeleteBarShown => _deleteBar.IsVisible;
    internal Button? DeleteConfirmButton => All(_deleteBar).OfType<Button>().FirstOrDefault(b => b.Content as string == "Delete task");

    static IEnumerable<Control> All(Control root)
    {
        yield return root;
        foreach (var child in root.GetVisualDescendants().OfType<Control>()) yield return child;
    }

    void RefreshDeleteBar()
    {
        _deleteBar.IsVisible = _confirmDelete && Task is not null;
        _deleteText.Text = Team.IsTeam ? "Delete this shared task?" : "Delete this task?";
    }

    // ---- Commands (Task menu) ----

    /// <summary>Ctrl+Enter completes the task, except in a comment box, where it sends the comment (as Enter does).</summary>
    public void Complete()
    {
        if (_commentBox.IsKeyboardFocusWithin && _commentSend.IsEnabled) { _commentSend.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); return; }
        if (_convBox.IsKeyboardFocusWithin) { if (_convSend.IsEnabled) _convSend.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); return; }
        if (Task is { } t && t.Bool("is_heading") == false) _ = Actions.ToggleAsync(t);
    }
    public void Duplicate() { if (Task is { } t) _ = Actions.DuplicateAsync(t); }
    public void ToggleSomeday() { if (Task is { } t) _ = Actions.SomedayAsync([t], !IsSomeday()); }
    public void RequestDelete() { _confirmDelete = true; Refresh(); }
    /// <summary>Opens one property's picker ("when", "deadline", "priority", "project", "labels", "reminders", "estimate", "repeat"), revealing the row when it was not shown.</summary>
    public void OpenEditor(string key)
    {
        if (key != "project") _revealed.Add(key);
        _pickerRequest = key;
        _props.Last = "\u0000";
        Refresh();
    }

    /// <summary>Puts the keyboard in the title with the caret at its end and nothing selected.</summary>
    public void FocusTitle()
    {
        _title.Focus();
        var end = (_title.Text ?? "").Length;
        _title.SelectionStart = end; _title.SelectionEnd = end; _title.CaretIndex = end;
    }

    // ---- Notes: written as typed, shown formatted while not being edited ----

    /// <summary>True while the notes are shown rendered (formatted text, not being edited).</summary>
    internal bool NotesRendered => _noteRead.IsVisible;
    internal NoteView NoteReader => _noteRead;

    void UpdateNoteMode()
    {
        var text = _notes.Text ?? "";
        var editing = _editNotes || _notes.IsKeyboardFocusWithin || _notes.IsFocused;
        if (editing || text.Length == 0) { _noteRead.IsVisible = false; _notes.IsVisible = true; return; }
        _noteRead.Text = text;
        var show = _noteRead.Formatted;
        _noteRead.IsVisible = show; _notes.IsVisible = !show;
    }

    /// <summary>Switches a rendered note to its text so it can be edited.</summary>
    public void BeginEditingNotes()
    {
        _editNotes = true;
        _noteRead.IsVisible = false; _notes.IsVisible = true;
        Dispatcher.UIThread.Post(() => { _notes.Focus(); _notes.CaretIndex = (_notes.Text ?? "").Length; }, DispatcherPriority.Input);
    }

    void OnNotesKey(object? sender, KeyEventArgs e)
    {
        // Ctrl+Alt+0..3 set the paragraph style of the selected lines (Mac: Option+Command+0..3 "Text style").
        if (NoteEditing.ParagraphKey(e) is not { } style) return;
        if (NoteEditing.Paragraph(_notes, style) is { } error) Shell.Toast?.Invoke(error);
        e.Handled = true;
    }

    /// <summary>Applies a paragraph style to the selected lines of the notes (the Task-menu "Text style" commands).</summary>
    public void ApplyNoteStyle(NoteParagraphStyle style)
    {
        if (!(_notes.IsVisible)) BeginEditingNotes();
        if (NoteEditing.Paragraph(_notes, style) is { } error) Shell.Toast?.Invoke(error);
    }

    /// <summary>True while the notes box has the caret.</summary>
    public bool EditingNotes => _notes.IsKeyboardFocusWithin || _notes.IsFocused;
}
