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
    bool _confirmDelete;

    readonly CheckRing _ring = new() { Diameter = 22, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
    readonly TextBox _title = new() { AcceptsReturn = false, Watermark = "What needs doing?" };
    readonly TextBox _notes = new() { AcceptsReturn = true, Watermark = "Notes", MinHeight = 44 };
    readonly NoteView _noteRead = new() { Background = Avalonia.Media.Brushes.Transparent, Focusable = true, Cursor = new Cursor(StandardCursorType.Ibeam), Margin = new Thickness(0, 3) };
    readonly Grid _notesHost = new();
    bool _editNotes;
    readonly StackPanel _page = new() { Spacing = 16, Margin = new Thickness(20, 6, 20, 28) };
    readonly StackPanel _crumbs = new() { Spacing = 2 };
    readonly TextBlock _gone = K.Text("This task is no longer here.", "note");

    AppHost Host => AppHost.Current;
    TaskActions Actions => TaskActions.Current;
    JsonObject? Task => Host.Find("tasks", _id);
    public string TaskId => _id;
    internal TextBox TitleBox => _title;
    internal TextBox NotesBox => _notes;

    /// <summary>One block of the editor that is rebuilt only when its data changes.</summary>
    sealed class Section(Control host, Func<JsonObject, string> signature, Action<JsonObject> update, bool guardTyping = false, Func<bool>? show = null)
    {
        public Control Host = host;
        public Func<JsonObject, string> Signature = signature;
        public Action<JsonObject> Update = update;
        public bool GuardTyping = guardTyping;
        public string Last = "";
        public bool Dirty;
        public Func<bool>? Show = show;
    }

    public TaskDetailView(string id)
    {
        InitializeComponent();
        _id = id;
        _title.Classes.Add("bare"); _title.Classes.Add("title");
        _notes.Classes.Add("bare");
        _notes.Padding = new Thickness(0, 3);
        _title.TabIndex = 0; _notes.TabIndex = 1;
        BuildSkeleton();
        Content = new ScrollViewer { VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Content = _page };

        _ring.Toggled += (_, _) => { if (Task is { } t) _ = Actions.ToggleAsync(t); };
        _title.TextChanged += (_, _) => { if (!_syncing) _saveTimer.Stop(); if (!_syncing) _saveTimer.Start(); };
        _notes.TextChanged += (_, _) => { if (!_syncing) { _saveTimer.Stop(); _saveTimer.Start(); } };
        _title.LostFocus += (_, _) => Flush();
        _notes.LostFocus += (_, _) => { Flush(); _editNotes = false; UpdateNoteMode(); };
        _notes.KeyDown += OnNotesKey;
        _noteRead.Activated += (_, _) => BeginEditingNotes();
        _noteRead.MayAutoFetchTitles = () => Services.LinkService.MayAutoFetch(Task);
        _noteRead.GotFocus += (_, _) => BeginEditingNotes();
        _notesHost.Children.Add(_notes); _notesHost.Children.Add(_noteRead);
        _title.KeyDown += (_, e) => { if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None) { Flush(); _notes.Focus(); e.Handled = true; } };
        // A shared task's title and notes commit when the field is left, on Enter, on switching and on closing (the Mac's InspectorTextSave), not on the debounce.
        _saveTimer.Tick += (_, _) => { if (DefersTeamSave()) { _saveTimer.Stop(); return; } Flush(); };

        AttachedToVisualTree += (_, _) => { Current = this; Host.DataChanged += OnData; Refresh(); };
        DetachedFromVisualTree += (_, _) => { Flush(); if (Current == this) Current = null; Host.DataChanged -= OnData; };
        ActualThemeVariantChanged += (_, _) => { foreach (var s in _sections) s.Last = "\u0000"; Refresh(); };
        if (Host is not null) Refresh();
    }

    void OnData() => Refresh();

    // ---- Skeleton ----

    void BuildSkeleton()
    {
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        head.Children.Add(_ring);
        head.Children.Add(_headingIcon);
        Grid.SetColumn(_title, 1);
        head.Children.Add(_title);
        var buttons = BuildHeaderButtons();
        Grid.SetColumn(buttons, 2);
        head.Children.Add(buttons);

        _page.Children.Add(_crumbs);
        BuildTeamBanner();
        _page.Children.Add(_teamBanner);
        _kindStatus.Margin = new Thickness(PaneIndent, 0, 0, 0); _kindStatus.IsVisible = false;
        _page.Children.Add(K.Stack(2, head, Indented(_kindStatus), Indented(_importReview), Indented(_notesHost)));
        _page.Children.Add(_gone);
        _gone.IsVisible = false;

        AddPanel(PropsSignature, BuildProps, guardTyping: true);
        AddPanel(LinksSignature, BuildLinks);
        BuildSubtasksSection();
        BuildDependenciesSection();
        AddPanel(AttachmentsSignature, BuildAttachments);
        BuildCommentsSection();
        BuildSharedConversation();
        BuildAudioComments();
        AddPanel(FooterSignature, BuildFooter);
    }

    static Control Indented(Control control) { control.Margin = new Thickness(PaneIndent, 0, 0, 0); return control; }

    void AddPanel(Func<JsonObject, string> signature, Action<StackPanel, JsonObject> build, bool guardTyping = false)
    {
        var panel = new StackPanel { Spacing = 2 };
        AddSection(panel, signature, task => { panel.Children.Clear(); build(panel, task); }, guardTyping);
    }

    void AddSection(Control host, Func<JsonObject, string> signature, Action<JsonObject> update, bool guardTyping = false, Func<bool>? show = null)
    {
        _sections.Add(new Section(host, signature, update, guardTyping, show));
        _page.Children.Add(host);
    }

    /// <summary>Re-reads the task and updates whatever changed, leaving a field that is being typed in alone.</summary>
    public void Refresh()
    {
        if (Host is null) return;
        _team = null;
        var task = Task;
        _gone.IsVisible = task is null;
        foreach (var s in _sections) s.Host.IsVisible = task is not null && (s.Show?.Invoke() ?? true);
        _ring.IsVisible = _title.IsVisible = _notesHost.IsVisible = task is not null;
        if (task is null) { _headingIcon.IsVisible = false; _kindStatus.IsVisible = false; return; }
        RefreshKind(task);

        _ring.Priority = task.Int("priority", 4);
        _ring.IsChecked = task.Bool("completed");
        _ring.IsHeading = false;
        _title.Opacity = task.Bool("completed") ? 0.55 : 1;
        Sync(_title, task.StrOr("title"));
        Sync(_notes, task.StrOr("description"));
        UpdateNoteMode();
        BuildCrumbs(task);

        foreach (var s in _sections)
        {
            var sig = s.Signature(task);
            if (sig == s.Last && !s.Dirty) continue;
            if (s.GuardTyping && IsTypingIn(s.Host)) { s.Dirty = true; continue; }
            s.Last = sig; s.Dirty = false;
            s.Update(task);
        }
        ApplyTeamState();
    }

    bool IsTypingIn(Control host)
        => TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Visual v && v is TextBox or NumericUpDown or TimePicker or CalendarDatePicker && host.IsVisualAncestorOf(v);

    void Sync(TextBox box, string value)
    {
        if ((box.IsFocused || box.IsKeyboardFocusWithin) && box.Text != value) return; // the user's text wins while typing
        if (box.Text == value) return;
        _syncing = true;
        box.Text = value;
        _syncing = false;
    }

    /// <summary>Writes pending title and notes now.</summary>
    public void Flush()
    {
        _saveTimer.Stop();
        if (Task is not { } task || TeamReadOnly) return;
        var fields = new JsonObject();
        var title = _title.Text ?? "";
        var notes = _notes.Text ?? "";
        if (title != task.StrOr("title") && title.Trim().Length > 0) fields["title"] = title;
        if (notes != task.StrOr("description")) fields["description"] = notes;
        if (fields.Count == 0) return;
        _ = Actions.RunAsync([RowEdit.Patch(task, fields)]);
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

    string FooterSignature(JsonObject t) => string.Join("|", t.StrOr("created_at"), t.StrOr("completed_at"), t.Bool("completed"), IsSomeday(), _confirmDelete,
        Settings.AgentViews.AddedByKey(Platform.AgentServer.Runtime, _id));

    bool IsSomeday()
    {
        var orders = Host.Rows("view_orders");
        var row = orders.FirstOrDefault(r => r.Id() == ViewOrderKeys.Someday || r.Str("view_key") == ViewOrderKeys.Someday);
        return ViewOrderKeys.ReadIds(row).Contains(_id, StringComparer.OrdinalIgnoreCase);
    }

    static string Stamp(string? iso)
        => Wire.ParseInstant(iso) is { } at ? at.ToLocalTime().ToString("d MMM yyyy, h:mm tt", CultureInfo.CurrentCulture) : "";

    void BuildFooter(StackPanel panel, JsonObject task)
    {
        panel.Spacing = 8;
        panel.Children.Add(K.Divider());
        if (Stamp(task.Str("created_at")) is { Length: > 0 } created) panel.Children.Add(K.Text("Created " + created, "meta", "TextSecondary"));
        if (task.Bool("completed") && Stamp(task.Str("completed_at")) is { Length: > 0 } done) panel.Children.Add(K.Text("Completed " + done, "meta", "TextSecondary"));
        if (Settings.AgentViews.AddedByLine(Platform.AgentServer.Runtime, _id) is { } addedBy) panel.Children.Add(addedBy); // "Added by Claude · 10:41 · Undo"

        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        void Add(Control c) { c.Margin = new Thickness(0, 0, 8, 6); row.Children.Add(c); }
        if (!Team.IsTeam) Add(K.Btn("Duplicate", () => _ = Actions.DuplicateAsync(Task!))); // a shared task is not copied or parked personally
        var someday = IsSomeday();
        if (!Team.IsTeam) Add(K.Btn(someday ? "Bring back from Someday" : "Move to Someday", () => _ = Actions.SomedayAsync([Task!], !someday)));
        if (_confirmDelete)
        {
            Add(K.Btn("Delete task", () => { _confirmDelete = false; _ = Actions.DeleteOrReviewAsync([Task!]); }, "primary small"));
            Add(K.Btn("Cancel", () => { _confirmDelete = false; Refresh(); }));
        }
        else
        {
            var delete = K.Btn(Team.IsTeam ? "Delete shared task…" : "Delete…", () => { _confirmDelete = true; Refresh(); });
            delete.Foreground = K.Brush("Crimson");
            Add(delete);
        }
        panel.Children.Add(row);
        if (_confirmDelete) panel.Children.Add(K.Text("You can undo this from the Edit menu.", "meta", "TextSecondary"));
    }

    // ---- Commands (Task menu) ----

    public void Complete() { if (Task is { } t && t.Bool("is_heading") == false) _ = Actions.ToggleAsync(t); }
    public void Duplicate() { if (Task is { } t) _ = Actions.DuplicateAsync(t); }
    public void ToggleSomeday() { if (Task is { } t) _ = Actions.SomedayAsync([t], !IsSomeday()); }
    public void RequestDelete() { _confirmDelete = true; Refresh(); }
    /// <summary>Opens one inline editor ("when", "deadline", "priority", "project", "labels", "reminders", "estimate", "repeat").</summary>
    public void OpenEditor(string key)
    {
        if (key != "project") _revealed.Add(key);
        _open = key;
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
