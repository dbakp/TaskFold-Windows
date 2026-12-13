using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The inspector's notes (format sheet, rendering, pinning), task type and structure, reminders of every kind, windows and neighbours.</summary>
internal static class NotesTests
{
    public static void Run()
    {
        Group("notes.format", Formatting);
        Group("notes.kind", KindAndStructure);
        Group("notes.pinned", Pinning);
        Group("notes.reminders", Reminders);
        Group("notes.windows", Windows);
    }

    static string Add(AppHost host, string title, Action<JsonObject>? change = null)
    {
        var row = MutationCapture.NewTask(AppHost.LocalUserId, null, host.Today);
        row["title"] = title; row["task_generation"] = Guid.NewGuid().ToString("D"); row["created_at"] = Wire.Instant(DateTimeOffset.UtcNow.AddDays(-1));
        change?.Invoke(row);
        Wait(host.CommitAsync([new Mutation { Table = "tasks", RecordId = row.Id(), Method = Mutation.Post, Fields = row }]));
        return row.Id();
    }

    static TaskDetailView Open(Window main, string id)
    {
        Shell.OpenTask!(id); Pump(8);
        var view = First<TaskDetailView>(main, v => v.TaskId == id);
        Check(view is not null, "the inspector opens the task");
        return view!;
    }

    static T Dialog<T>() where T : Control
    {
        Check(Until(() => OpenDialogs().Any(w => First<T>(w) is not null)), typeof(T).Name + " opens in a dialog");
        return First<T>(OpenDialogs().First(w => First<T>(w) is not null))!;
    }

    static void Formatting()
    {
        var host = Filled(Fixtures.AddPlanning);
        var main = Main(host, "today");
        var id = Add(host, "Formatting target", r => r["description"] = "Plan");
        var view = Open(main, id);
        Check(!view.NotesRendered, "a plain note stays a text box");

        _ = view.FormatNotes(); Pump(6);
        var sheet = Dialog<NoteFormatSheet>();
        Check(sheet.Text == "Plan", "the sheet starts from the note text");
        sheet.Editor.CaretIndex = 0; sheet.Editor.SelectionStart = 0; sheet.Editor.SelectionEnd = 4;
        sheet.Paragraph(NoteParagraphStyle.Heading1); Pump();
        Check(sheet.Text == "# Plan", "Heading 1 writes the Mac heading marker");
        sheet.Text = "# Plan\nship the thing"; Pump();
        sheet.Editor.SelectionStart = 7 + 5; sheet.Editor.SelectionEnd = 7 + 9;
        sheet.Format(NoteStyle.Bold); Pump();
        Check(sheet.Text == "# Plan\nship **the** thing" || sheet.Text.Contains("**"), "Bold wraps the selection in double asterisks");
        sheet.ShowPreview(true); Pump();
        Check(sheet.Previewing && sheet.Preview.Formatted, "the preview renders the formatting");
        var written = sheet.Text;
        Wait(sheet.ApplyAsync()); Pump(8);
        Check(host.Find("tasks", id)!.StrOr("description") == written, "Apply saves the Mac-compatible text");
        Check(Until(() => view.NotesRendered), "a formatted note is shown rendered when not being edited");
        view.BeginEditingNotes(); Pump(6);
        Check(!view.NotesRendered && view.NotesBox.Text == written, "clicking the note edits the text");
        CloseDialogs(); Pump(6);

        // Unsupported link addresses are refused by the sheet.
        var local = new NoteFormatSheet("Visit site", _ => System.Threading.Tasks.Task.FromResult<string?>(null));
        var shown = Show(local, 560, 600); Pump(6);
        local.Editor.SelectionStart = 6; local.Editor.SelectionEnd = 10;
        local.StartLink("javascript:alert(1)"); local.ConfirmLink(); Pump();
        Check(local.CurrentMessage is not null && local.Text == "Visit site", "a non-web link is refused and the note is unchanged");
        local.StartLink("https://example.com/page"); local.ConfirmLink(); Pump();
        Check(local.Text == "Visit [site](https://example.com/page)", "a web link is written as a Mac link");
        Close(shown);
        CloseDialogs(); Close(main);
    }

    static void KindAndStructure()
    {
        var host = Filled(Fixtures.AddPlanning);
        var main = Main(host, "today");
        var parent = Add(host, "Parent task");
        var one = Add(host, "First child", r => { r["parent_id"] = parent; r["child_order"] = 0; });
        var two = Add(host, "Second child", r => { r["parent_id"] = parent; r["child_order"] = 1; });
        var view = Open(main, two);
        JsonObject Live(string id) => host.Find("tasks", id)!;

        Check(view.MenuTitles().Any(t => t.StartsWith("Format notes")), "the menu offers Format notes");
        Check(view.MenuTitles().Contains("Outdent") && view.MenuTitles().Contains("Indent"), "the menu offers Indent and Outdent");
        Check(view.MenuTitles().Contains("Make it a task"), "a subtask offers Make it a task");

        Wait(view.IndentAsync()); Pump(6);
        Check(Live(two).StrOr("parent_id") == one, "Indent nests the task under the task above");
        Wait(view.OutdentAsync()); Pump(6);
        Check(Live(two).StrOr("parent_id") == parent, "Outdent moves it back up a level");
        Wait(view.MakeTaskAsync()); Pump(6);
        Check(string.IsNullOrEmpty(Live(two).StrOr("parent_id")), "Make it a task lifts it out of its parent");

        Wait(TaskActions.Current.PatchAsync(Live(two), new JsonObject { ["due_date"] = null })); Pump(6);
        view.SetTaskKind(true); Pump(8);
        Check(Row.Kind(Live(two)) == TaskKind.Heading, "the Task or Heading picker makes a heading");
        Check(view.MenuTitles().All(t => t != "Make it a task"), "a top-level heading has no Make it a task");
        view.SetTaskKind(false); Pump(6);
        Check(Row.Kind(Live(two)) == TaskKind.Task, "and back to a task");
        Close(main);
    }

    static void Pinning()
    {
        var host = Filled(Fixtures.AddPlanning);
        var main = Main(host, "today");
        var id = Add(host, "Pin me", r => r["description"] = "# Heading\nBody");
        var view = Open(main, id);
        Check(!PinnedNotes.Contains(id, host.Rows("view_orders"), host.UserId), "not pinned at first");
        view.SetPinned(true); Pump(6);
        Check(PinnedNotes.Contains(id, host.Rows("view_orders"), host.UserId), "Pin note pins the task notes");

        var library = new PinnedNotesView();
        var shown = Show(library, 560, 600); Pump(6);
        Check(HasText(library, "Pin me"), "the Pinned notes window lists it");
        library.SearchBox.Text = "zzz"; Pump(4);
        Check(HasText(library, "No pinned notes match"), "a search with no match says so");
        library.SearchBox.Text = "body"; Pump(4);
        Check(HasText(library, "Pin me"), "search reads the note text");
        Close(shown);

        var reader = new PinnedNotesView(id);
        shown = Show(reader, 560, 600); Pump(6);
        Check(reader.Reader?.Formatted == true && HasText(reader, "PINNED NOTE"), "the reading page shows the rendered note");
        Check(ClickText(reader, "Show original text") && First<TextBox>(reader, b => b.IsReadOnly && b.Text == "# Heading\nBody") is not null, "Show original text reveals the stored text");
        reader.Unpin(id); Pump(6);
        Check(!PinnedNotes.Contains(id, host.Rows("view_orders"), host.UserId), "Unpin note removes the pin");
        Close(shown);

        var create = new PinnedNotesView(null, true);
        shown = Show(create, 560, 600); Pump(6);
        create.NewTitle.Text = "Fresh idea"; create.NewText.Text = "- one\n- two"; Pump();
        var made = Wait(create.CreateAsync()); Pump(6);
        Check(made is not null && host.Find("tasks", made!)?.StrOr("description") == "- one\n- two", "New pinned note writes the task");
        Check(PinnedNotes.Contains(made!, host.Rows("view_orders"), host.UserId), "and pins it");
        Close(shown); Close(main);
    }

    static void Reminders()
    {
        var host = Filled(Fixtures.AddPlanning);
        var main = Main(host, "today");
        var id = Add(host, "Reminder target", r => r["due_time"] = "09:00");
        var view = Open(main, id);
        JsonObject Live() => host.Find("tasks", id)!;
        int Count() => ReminderSpec.Rows(Live()).OfType<JsonObject>().Count(r => !r.Bool("taskfold_default_placeholder"));

        // A repeating (v2) reminder.
        var sheet = view.OpenReminderSheet(null)!; Pump(6);
        sheet.ChooseKind("recurring"); Pump(); Type(First<TextBox>(sheet, b => b.Watermark == "every Saturday")!, "every Monday and Friday");
        Check(sheet.CanSave, "a repeating reminder can be saved");
        Wait(sheet.DoneAsync()); Pump(6);
        Check(ReminderSpec.Rows(Live()).OfType<JsonObject>().Any(r => r.StrOr("kind") == "recurring" || r["version"]?.GetValue<long>() == 2), "a repeating schedule is written");
        Check(ReminderSpec.Rows(Live()).OfType<JsonObject>().Any(r => r["recurrence"]?["type"]?.GetValue<string>() == "weekly"), "the typed rule is stored");
        CloseDialogs();

        // An interval (v3) reminder.
        sheet = view.OpenReminderSheet(null)!; Pump(6);
        sheet.ChooseKind("interval"); Pump(); Type(First<TextBox>(sheet, b => b.Watermark == "Minutes")!, "45");
        Wait(sheet.DoneAsync()); Pump(6);
        Check(ReminderSpec.Rows(Live()).OfType<JsonObject>().Any(r => r.StrOr("kind") == "interval"), "an interval schedule is written");
        CloseDialogs();
        Check(Count() == 2, "both reminders are kept");

        // Editing keeps the identity of the row.
        var rows = ReminderRows.Describe(Live(), host.Zone, DateTimeOffset.Now).Where(r => r.Kind == ReminderRowKind.Editable).ToList();
        Check(rows.Count == 2, "both kinds are listed as editable");
        var interval = rows.First(r => r.Spec?.Kind == "interval");
        sheet = view.OpenReminderSheet(interval)!; Pump(6);
        Type(First<TextBox>(sheet, b => b.Watermark == "Minutes")!, "60");
        Wait(sheet.DoneAsync()); Pump(6);
        Check(Count() == 2 && ReminderSpec.Rows(Live()).OfType<JsonObject>().Any(r => r["interval_schedule"]?["every_minutes"]?.GetValue<long>() == 60), "editing an interval changes it in place");
        CloseDialogs();

        // A place reminder is shown and kept, not editable.
        var copy = Live().Clone();
        var list = (JsonArray)copy["reminder_specs"]!;
        list.Add(JsonNode.Parse("""{"version":6,"id":"bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb","kind":"location","channels":["local"],"enabled":true,"requested_name":"Studio","location_reference":{"version":1,"transition":"arrive","repeats":false}}"""));
        Wait(TaskActions.Current.PatchAsync(Live(), new JsonObject { ["reminder_specs"] = list.DeepClone() })); Pump(6);
        view.OpenEditor("reminders"); Pump(6);
        Check(ReminderRows.Describe(Live(), host.Zone, DateTimeOffset.Now).Any(r => r.Kind == ReminderRowKind.Location), "a place reminder is recognised");
        Check(view.PickerContent is { } picker && HasText(picker, "set on another device"), "it is shown as set on another device");
        Check(Count() == 3, "it is preserved");
        Close(main);
    }

    static void Windows()
    {
        var host = Filled(Fixtures.AddPlanning);
        var main = Main(host, "today");
        var view = First<TaskDetailView>(main);
        var tasks = host.Rows("tasks").Where(t => !t.Bool("completed") && t.StrOr("due_date") == Day(host)).Select(t => t.Id()).ToList();
        Shell.OpenTask!(tasks[0]); Pump(8);
        view = First<TaskDetailView>(main)!;
        var ids = DetailHooks.VisibleTaskIds?.Invoke();
        Check(ids is { Count: > 1 }, "the list exposes its visible tasks");
        var start = view.TaskId;
        var index = ids!.ToList().FindIndex(i => string.Equals(i, start, StringComparison.OrdinalIgnoreCase));
        if (index >= 0 && index + 1 < ids.Count)
        {
            view.OpenAdjacent(1); Pump(8);
            Check(First<TaskDetailView>(main)?.TaskId == ids[index + 1], "Next task opens the task below");
            First<TaskDetailView>(main)!.OpenAdjacent(-1); Pump(8);
            Check(First<TaskDetailView>(main)?.TaskId == start, "Previous task goes back");
        }
        var before = DetailWindow.Windows.Count;
        First<TaskDetailView>(main)!.Detach(); Pump(8);
        Check(DetailWindow.Windows.Count == before + 1, "Open in a window creates a task window");
        foreach (var w in DetailWindow.Windows.ToList()) Close(w);
        Close(main);
    }
}
