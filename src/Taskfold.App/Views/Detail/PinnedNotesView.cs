using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;

using Weight = Avalonia.Media.FontWeight;

namespace Taskfold.App.Views.Detail;

/// <summary>
/// The "Pinned notes" window: a searchable library of the notes pinned from the task inspector, a reading page for one note
/// (rendered formatting, "Show original text", Edit note, Edit details, Unpin) and a small form for a new pinned note, which is
/// an Inbox task with its pin. Print note opens the print review for the shown note.
/// </summary>
public sealed class PinnedNotesView : UserControl
{
    readonly Grid _root = new() { RowDefinitions = new RowDefinitions("Auto,*") };
    readonly StackPanel _body = new() { Spacing = 10, Margin = new Thickness(20, 4, 20, 20) };
    readonly TextBox _search = new() { Watermark = "Search pinned notes" };
    readonly TextBlock _message = K.Text("", "meta", "TextSecondary");
    string? _selected;
    bool _original, _creating;
    int _limit = PinnedNoteCatalog.PageSize;
    NoteView? _view;

    AppHost Host => AppHost.Current;
    TaskActions Actions => TaskActions.Current;

    public PinnedNotesView(string? open = null, bool creating = false)
    {
        _selected = open; _creating = creating;
        var scroll = new ScrollViewer { Content = _body, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 1);
        _root.Children.Add(scroll);
        Content = _root;
        _search.TextChanged += (_, _) => { _limit = PinnedNoteCatalog.PageSize; if (_selected is null && !_creating) Build(); };
        Build();
    }

    /// <summary>The note id shown on the reading page (null in the library).</summary>
    public string? Selected => _selected;
    internal NoteView? Reader => _view;
    internal TextBox SearchBox => _search;
    public string? Message => _message.Text is { Length: > 0 } m ? m : null;

    PinnedNoteCatalog Catalog() => new(Host.Rows("tasks"), Host.Rows("view_orders"), Host.Rows("projects"), Host.Rows("sections"), Host.UserId);

    /// <summary>Rebuilds the visible page from current data (call after any change).</summary>
    public void Rebuild() => Build();

    static void Free(Control c) { if (c.Parent is Panel p) p.Children.Remove(c); else if (c.Parent is ContentControl cc) cc.Content = null; }

    void Build()
    {
        foreach (var kept in new Control[] { _search, _newTitle, _newText, _message }) Free(kept);
        _body.Children.Clear();
        _view = null;
        foreach (var existing in _root.Children.Where(c => Grid.GetRow(c) == 0).ToList()) _root.Children.Remove(existing);
        if (_creating) { BuildCreate(); return; }
        if (_selected is not null) { BuildDetail(_selected); return; }
        BuildLibrary();
    }

    void Header(Control content)
    {
        var host = new Border { Padding = new Thickness(20, 16, 20, 8), Child = content };
        Grid.SetRow(host, 0);
        _root.Children.Add(host);
    }

    // ---- Library ----

    void BuildLibrary()
    {
        var title = K.Text("Pinned notes", "title", weight: Weight.SemiBold, size: 22);
        var add = K.Btn("New pinned note", () => { _creating = true; Build(); }, "accent small");
        var top = K.Stack(10, K.Split(title, add), _search);
        Header(top);

        var catalog = Catalog();
        var page = catalog.Search(_search.Text ?? "", _limit);
        if (catalog.Options.Count == 0)
        {
            _body.Children.Add(K.Text("No pinned notes yet", null, weight: Weight.SemiBold));
            _body.Children.Add(K.Text("Open a task, choose ⋯ then Pin note, and it appears here for quick reading. Pinned notes are listed on this device and synced with your account.", "meta", "TextSecondary"));
            return;
        }
        if (page.Total == 0) { _body.Children.Add(K.Text("No pinned notes match your search.", "meta", "TextSecondary")); return; }
        _body.Children.Add(K.Text(page.Total == 1 ? "1 pinned note" : $"{page.Total} pinned notes", "meta", "TextSecondary"));
        foreach (var option in page.Options) _body.Children.Add(Row(option));
        if (page.Total > page.Options.Count)
            _body.Children.Add(K.Btn($"Show more ({page.Total - page.Options.Count} left)", () => { _limit += PinnedNoteCatalog.PageSize; Build(); }, "quiet small"));
    }

    Control Row(PinnedNoteCatalog.Option option)
    {
        var stack = K.Stack(2);
        stack.Name = option.Title;
        stack.Children.Add(K.Text(option.Title, option.Completed ? "tertiary" : null, weight: Weight.SemiBold));
        stack.Children.Add(K.Text(option.Preview, "meta", "TextSecondary"));
        stack.Children.Add(K.Text(option.Completed ? option.Location + " · Completed" : option.Location, "meta", "TextSecondary", size: 11));
        var button = new Button { Content = stack, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Tag = "note" };
        button.Classes.Add("pick");
        Avalonia.Automation.AutomationProperties.SetName(button, "Open pinned note " + option.Title);
        var id = option.Id;
        button.Click += (_, _) => { _selected = id; _original = false; Build(); };
        return button;
    }

    // ---- One note ----

    void BuildDetail(string id)
    {
        var task = PinnedNoteCatalog.Current(id, Host.Rows("tasks"), Host.Rows("view_orders"), Host.UserId);
        var back = K.Btn("Pinned notes", () => { _selected = null; Build(); }, "quiet small");
        if (task is null)
        {
            Header(back);
            _body.Children.Add(K.Text("This note is no longer pinned", null, weight: Weight.SemiBold));
            _body.Children.Add(K.Text("The task was unpinned, deleted or is no longer shared with you.", "meta", "TextSecondary"));
            return;
        }
        Header(back);
        var option = Catalog().Options.FirstOrDefault(o => o.Id == id);
        _body.Children.Add(K.Text("PINNED NOTE", "meta", "TextSecondary", Weight.SemiBold, 11));
        _body.Children.Add(K.Text(task.StrOr("title").Length == 0 ? "Untitled task" : task.StrOr("title"), "title", weight: Weight.SemiBold, size: 22));
        if (option is not null) _body.Children.Add(K.Text(option.Completed ? option.Location + " · Completed" : option.Location, "meta", "TextSecondary"));

        var text = task.StrOr("description");
        if (text.Length == 0) _body.Children.Add(K.Text(PinnedNoteCatalog.EmptyPreview, null, "TextSecondary"));
        else
        {
            var view = _view = new NoteView { Text = text };
            if (_original || !view.Formatted && view.Prepared is { Document.OriginalOnly: true })
                _body.Children.Add(new TextBox { Text = text, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap });
            else _body.Children.Add(view);
            if (view.Formatted || view.Prepared is { Document.OriginalOnly: true })
                _body.Children.Add(K.Btn(_original ? "Show formatted note" : "Show original text", () => { _original = !_original; Build(); }, "quiet small"));
        }

        var actions = K.Wrap(8,
            K.Btn("Edit note", () => _ = EditAsync(id), "accent small"),
            K.Btn("Edit details", OpenDetails(id), "quiet small"),
            K.Btn("Print note…", () => _ = PrintAsync(id), "quiet small"),
            K.Btn("Unpin note", () => Unpin(id), "quiet small"));
        _body.Children.Add(actions);
        _body.Children.Add(_message);
    }

    /// <summary>Opens the print review for this note (formatted text only; the review blocks output if the note changes meanwhile).</summary>
    public System.Threading.Tasks.Task PrintAsync(string id)
    {
        var live = PinnedNoteCatalog.Current(id, Host.Rows("tasks"), Host.Rows("view_orders"), Host.UserId);
        if (live is null) { _message.Text = "This note is no longer pinned."; return System.Threading.Tasks.Task.CompletedTask; }
        try
        {
            var captured = (JsonObject)live.DeepClone();
            var document = PrintReview.NoteDocument(captured);
            var view = new Taskfold.App.Views.Data.PrintReviewView(document, () => PrintReview.IsCurrent(Host.Find("tasks", id), captured));
            return Shell.ShowDialogAsync(view, "Print and export", 900, 760);
        }
        catch (FeatureFailure failure) { _message.Text = failure.Message; return System.Threading.Tasks.Task.CompletedTask; }
    }

    Action OpenDetails(string id) => () =>
    {
        Shell.OpenTask?.Invoke(id);
        if (TopLevel.GetTopLevel(this) is Window w && w != Shell.Window) w.Close();
    };

    /// <summary>Opens the note sheet for the shown note (saving writes the task's notes, refusing if they changed meanwhile).</summary>
    public System.Threading.Tasks.Task EditAsync(string id)
    {
        var original = Host.Find("tasks", id)?.StrOr("description") ?? "";
        return NoteFormatSheet.ShowAsync(original, async text =>
        {
            var current = Host.Find("tasks", id);
            if (current is null) return "This task is no longer available. Your draft is still here.";
            if (current.StrOr("description") != original && current.StrOr("description") != text)
                return "The note changed while you were editing it. Copy your draft before reopening the current note.";
            if (current.StrOr("description") == text) return null;
            var ok = await Actions.PatchAsync(current, new JsonObject { ["description"] = text }, "Edited note");
            if (ok) Build();
            return ok ? null : "The note couldn’t be saved. Your draft is still here; please try again.";
        }, "Edit note", "Save");
    }

    /// <summary>Unpins the note and returns to the library.</summary>
    public void Unpin(string id)
    {
        if (PinnedNotes.Change(id, false, Host.Rows("view_orders"), Host.UserId) is { } change) _ = Actions.SendAsync([change]);
        _selected = null; _message.Text = "";
        Build();
    }

    // ---- New pinned note ----

    readonly TextBox _newTitle = new() { Watermark = "Title" };
    readonly TextBox _newText = new() { Watermark = "Instructions or an idea", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 160 };

    internal TextBox NewTitle => _newTitle;
    internal TextBox NewText => _newText;

    void BuildCreate()
    {
        Header(K.Split(K.Text("New pinned note", "title", weight: Weight.SemiBold, size: 22), K.Btn("Cancel", () => { _creating = false; Build(); }, "quiet small")));
        _body.Children.Add(K.Text("It is saved as a task in your Inbox and pinned, so it shows here and can be edited like any task.", "meta", "TextSecondary"));
        _body.Children.Add(_newTitle);
        _body.Children.Add(_newText);
        _body.Children.Add(_message);
        _body.Children.Add(K.Btn("Create and pin", () => _ = CreateAsync(), "accent small"));
    }

    /// <summary>Creates the task and its pin from the form. Returns the new task id, or null when the form is incomplete.</summary>
    public async System.Threading.Tasks.Task<string?> CreateAsync()
    {
        var title = (_newTitle.Text ?? "").Trim();
        if (title.Length == 0) { _message.Text = "Give the note a title."; return null; }
        var row = MutationCapture.NewTask(Host.UserId);
        row["title"] = title; row["description"] = _newText.Text ?? "";
        var insert = RowEdit.Insert(row);
        if (!await Actions.RunAsync([insert], "Added pinned note")) { _message.Text = "The note couldn’t be saved."; return null; }
        if (PinnedNotes.Change(row.Id(), true, Host.Rows("view_orders"), Host.UserId) is { } pin) await Actions.SendAsync([pin]);
        _newTitle.Text = ""; _newText.Text = ""; _message.Text = "";
        _creating = false; _selected = row.Id();
        Build();
        return row.Id();
    }

    /// <summary>Shows the window over the main window.</summary>
    public static System.Threading.Tasks.Task ShowAsync(string? open = null)
        => Shell.ShowDialogAsync(new PinnedNotesView(open), "Pinned notes", 560, 680);
}
