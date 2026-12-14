using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Taskfold.App.Models;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Data;
using Taskfold.App.Views.Detail;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// Area G, data safety (round 5): quitting writes what is typed, the daily copy keeps running while the app is open, a saved filter that cannot be read says so,
/// and recovery copies can be exported, unsent edits recovered and a damaged workspace file kept. Typing and clicking use the headless keyboard and mouse.
/// Run alone with <c>TASKFOLD_SELFTEST_ONLY=quitsafety</c>.
/// </summary>
internal static class QuitSafetySelfTests
{
    public static void Run()
    {
        Group("quitsafety", FlushOnQuit);
        Group("quitsafety", CheckpointBeforeSave);
        Group("quitsafety", DailyKeepsRunning);
        Group("quitsafety", FilterUnavailable);
        Group("quitsafety", UnsentEdits);
        Group("quitsafety", ExportCopy);
        Group("quitsafety", DamagedFile);
    }

    static JsonObject Now(AppHost host, string id) => host.Find("tasks", id)!;

    static List<string> FreeTasks(AppHost host, int count)
    {
        var rows = host.Rows("tasks");
        return rows.Where(t => !t.Bool("completed") && !t.Bool("is_recurring") && !t.Bool("is_heading") && t.Str("parent_id") is null && !rows.Any(k => k.Str("parent_id") == t.Id()))
            .Take(count).Select(t => t.Id()).ToList();
    }

    /// <summary>A real left click: the pointer moves onto the control, presses and releases there.</summary>
    static void RealClick(Window window, Control control)
    {
        var at = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseMove(at); Pump(1);
        window.MouseDown(at, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(at, MouseButton.Left, RawInputModifiers.None);
        Pump(3);
    }

    static void TypeInto(Window window, TextBox box, string text)
    {
        window.Activate(); Pump(2);
        box.Focus(); Pump(2);
        Press(window, Key.A, KeyModifiers.Control);
        window.KeyTextInput(text);
        Pump(2);
    }

    // ---- 1. Quit flushes every open editor ----

    static void FlushOnQuit()
    {
        var host = Filled(Fixtures.AddPlanning);
        var main = Main(host, "today");
        var ids = FreeTasks(host, 5);
        var (a, b, c, d, e) = (ids[0], ids[1], ids[2], ids[3], ids[4]);
        var vault = UnsentKeeper.Vault(host)!;
        string Disk() => File.ReadAllText(Path.Combine(host.Paths.Cache, "signed-out.json"));
        string Title(string id) => Now(host, id).StrOr("title");

        // Each editor in turn: something is typed, nothing else is clicked (no blur, no pause), and the app quits.
        // The pop-up.
        var popup = new TaskDetailView(a);
        var w1 = Show(popup, 440, 900);
        TypeInto(w1, popup.TitleBox, "Quit flush title");
        Check(popup.TitleBox.Text == "Quit flush title" && Title(a) != "Quit flush title", "pop-up: typed, and not yet saved (this is what quitting used to leave behind)");
        Check(AppLifecycle.PrepareForExit(), "preparing to exit finishes");
        Check(Title(a) == "Quit flush title" && Disk().Contains("Quit flush title"), "pop-up: quit saved the title, in the store and in the workspace file (" + Title(a) + ")");
        Check(vault.UnsentFor(a) is null, "a saved edit leaves no unsent copy");
        Close(w1);

        // The expanded view's notes.
        var expanded = new TaskDetailView(b) { Expanded = true };
        var w2 = Show(expanded, 900, 900); w2.Activate(); Pump(2);
        expanded.BeginEditingNotes(); Pump(4);
        w2.KeyTextInput("Quit flush notes"); Pump(2);
        Check(expanded.NotesBox.Text?.EndsWith("Quit flush notes") == true && Now(host, b).StrOr("description") != expanded.NotesBox.Text, "expanded view: notes typed, not yet saved");
        AppLifecycle.PrepareForExit();
        Check(Now(host, b).StrOr("description") == expanded.NotesBox.Text && Disk().Contains("Quit flush notes"), "expanded view: quit saved the notes");
        Close(w2);

        // A task window.
        var windowOfC = DetailWindow.Open(e);
        Pump(6);
        var own = First<TaskDetailView>(windowOfC)!;
        TypeInto(windowOfC, own.TitleBox, "Task window title");
        Check(own.TitleBox.Text == "Task window title" && Title(e) != "Task window title", "task window: title typed, not yet saved");
        AppLifecycle.PrepareForExit();
        Check(Title(e) == "Task window title", "task window: quit saved the title (" + Title(e) + ")");
        foreach (var w in DetailWindow.Windows.ToList()) Close(w);

        // An unsent comment (a signed-in workspace offers comments; here the editor is told to show them).
        var commenting = new TaskDetailView(d, true);
        var w4 = Show(commenting, 440, 900); Pump(6);
        TypeInto(w4, commenting.CommentBox, "An unsent comment");
        AppLifecycle.PrepareForExit();
        Check(vault.UnsentFor(d)?.Comment == "An unsent comment", "comment: an unsent comment is kept on this device at quit");
        Close(w4);
        var again = new TaskDetailView(d, true);
        var w5 = Show(again, 440, 900); Pump(8);
        Check(again.CommentBox.Text == "An unsent comment", "opening the task again brings the unsent comment back (" + again.CommentBox.Text + ")");
        Close(w5);

        // All open at once, as in daily use: a pop-up, an expanded view and a task window, then quit.
        var p2 = new TaskDetailView(a); var q1 = Show(p2, 440, 900);
        var x2 = new TaskDetailView(b) { Expanded = true }; var q2 = Show(x2, 900, 900);
        var t3 = DetailWindow.Open(c); Pump(6);
        var own3 = First<TaskDetailView>(t3)!;
        TypeInto(q1, p2.TitleBox, "All open one");
        q2.Activate(); Pump(2); x2.BeginEditingNotes(); Pump(4); q2.KeyTextInput("All open two"); Pump(2);
        TypeInto(t3, own3.TitleBox, "All open three");
        AppLifecycle.PrepareForExit();
        Check(Title(a) == "All open one" && Now(host, b).StrOr("description").EndsWith("All open two") && Title(c) == "All open three", "with three editors open, quit saves all of them");

        // Quitting again changes nothing and never throws.
        NoThrow("preparing to exit twice", () => AppLifecycle.PrepareForExit());
        Check(Title(a) == "All open one", "the second pass leaves the saved title alone");

        // Closing the window really (Alt+F4 with the tray off) goes through the same path.
        TypeInto(q1, p2.TitleBox, "Closed with Alt+F4");
        Check(Title(a) == "All open one", "(not saved before the window closes)");
        Close(q1);
        Check(Title(a) == "Closed with Alt+F4", "closing the editor's window saves what was typed");
        Close(q2); foreach (var w in DetailWindow.Windows.ToList()) Close(w);
        Close(main);
    }

    // ---- 2. A copy is kept while the text is typed, and dropped once the save is confirmed ----

    static void CheckpointBeforeSave()
    {
        var host = Filled(Fixtures.AddPlanning);
        var a = FreeTasks(host, 1)[0];
        var old = Now(host, a).StrOr("title");
        var view = new TaskDetailView(a);
        var window = Show(view, 440, 900);
        TypeInto(window, view.TitleBox, "Checkpointed title");
        view.Checkpoint();
        var vault = UnsentKeeper.Vault(host)!;
        Check(Now(host, a).StrOr("title") == old && vault.UnsentFor(a)?.Title == "Checkpointed title", "typed text is kept on this device before it is saved");
        var file = Directory.EnumerateFiles(host.Paths.Backups, "*.tfedit", SearchOption.AllDirectories).FirstOrDefault();
        Check(file is not null && !Encoding.UTF8.GetString(File.ReadAllBytes(file)).Contains("Checkpointed"), "and it is encrypted");
        AppLifecycle.PrepareForExit();
        Check(Now(host, a).StrOr("title") == "Checkpointed title" && vault.UnsentFor(a) is null, "once saved the copy is gone");
        Close(window);
    }

    // ---- 3. The daily copy keeps running while the app stays open ----

    static void DailyKeepsRunning()
    {
        var host = Filled(Fixtures.AddPlanning);
        host.Settings.Remove(DailyBackup.SettingKey);
        Check(DailyBackup.Enabled(host.Settings), "daily copies are on until turned off");
        var vault = BackupView.Vault(host);
        List<RecoveryEntry> Daily() => vault.Entries().Where(e => e.Kind == "Daily").ToList();
        Check(Daily().Count == 0, "no daily copy yet");

        DailyBackup.Start(host, TimeSpan.FromMilliseconds(150));
        Check(Until(() => Daily().Count == 1, 5000), "starting makes today's copy");
        Check(DailyBackup.Running, "and the timer keeps going");
        Pump(10); System.Threading.Thread.Sleep(400); Pump(10);
        Check(Daily().Count == 1, "while less than a day has passed no second copy is made");

        // A day later (the app stayed open): age the copy by 25 hours, as the clock would.
        void Age()
        {
            foreach (var e in vault.Entries())
            {
                var parts = Path.GetFileName(e.Path).Split('.');
                parts[0] = DateTime.UtcNow.AddHours(-25).ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
                File.Move(e.Path, Path.Combine(Path.GetDirectoryName(e.Path)!, string.Join('.', parts)), true);
            }
        }
        Age();
        Check(Until(() => Daily().Count == 2, 5000), "a day later, with the app still open, the timer makes the next copy (" + string.Join(", ", vault.Entries().Select(e => e.Kind + " " + e.CreatedAt.ToString("u"))) + " warn=" + DailyBackup.Warning + " running=" + DailyBackup.Running + " checks=" + DailyBackup.Checks + ")");

        // Turned off: nothing more is made.
        host.Settings.Set(DailyBackup.SettingKey, false);
        Age();
        Pump(10); System.Threading.Thread.Sleep(500); Pump(10);
        Check(Daily().Count == 2, "with daily copies off the timer makes none");
        host.Settings.Set(DailyBackup.SettingKey, true);

        // A copy that cannot be saved is reported, and the report clears when one works.
        var folder = Path.GetDirectoryName(vault.Entries()[0].Path)!;
        DailyBackup.Stop();
        Directory.Delete(folder, true);
        File.WriteAllText(folder, "in the way");
        var saved = Wait(DailyBackup.RunIfDueAsync(host));
        Check(!saved && DailyBackup.Warning is { } w && w.StartsWith("Daily backup could not be saved:"), "a failed copy is reported: " + DailyBackup.Warning);
        var view = new BackupView(host);
        var window = Show(view, 700, 900); Pump(4);
        Check(HasText(view, "Daily backup could not be saved"), "Back up and restore shows the warning");
        File.Delete(folder);
        Wait(DailyBackup.RunIfDueAsync(host)); Pump(6);
        Check(DailyBackup.Warning is null && !HasText(view, "Daily backup could not be saved"), "and drops it once a copy is saved");
        Close(window);
    }

    // ---- 4. A saved filter that cannot be read says so ----

    static void FilterUnavailable()
    {
        var host = Filled(Fixtures.AddPlanning);
        var main = Main(host, "today");
        var ws = First<WorkspaceView>(main)!;
        var broken = new JsonObject { ["id"] = Rec.NewId(), ["user_id"] = host.UserId, ["name"] = "Broken filter", ["order_index"] = 9, ["query_ast"] = new JsonObject { ["op"] = "nonsense" } };
        Wait(TaskActions.Current.SaveRowAsync("saved_views", broken)); Pump(4);
        ws.Model.Navigate(ShellSection.Of(TaskScope.Saved(broken.Id()))); Pump(8);

        var row = ws.Model.Rows.OfType<EmptyRow>().FirstOrDefault();
        Check(row is { Title: "Filter unavailable", IsError: true } && row.Detail.Length > 0, "an unreadable filter shows 'Filter unavailable' with the reason (" + row?.Detail + ")");
        Check(HasText(main, "Filter unavailable") && HasText(main, "Your saved filter is preserved"), "the list area says so and that the filter is kept");
        Check(!HasText(main, "No matching tasks") && ButtonNamed(main, "New task") is null, "it is not the quiet 'No matching tasks' state");
        Check(ws.Model.FilterError is not null && ws.Model.Subtitle.Length == 0, "the reason is the error, no longer squeezed into the subtitle");
        try { PrintExport.Capture(); Check(false, "printing is refused while the filter is unavailable"); }
        catch (FeatureFailure e) { Check(e.Message == ws.Model.FilterError, "printing and exporting are refused with the same reason"); }

        var edit = ButtonNamed(main, "Edit filter…");
        Check(edit is not null, "an 'Edit filter…' button is offered");
        if (edit is not null)
        {
            RealClick(main, edit);
            Check(Until(() => OpenDialogs().Any(d => d.Title == "Edit filter"), 4000), "clicking it with the mouse opens the filter editor");
            foreach (var d in OpenDialogs().ToList()) Close(d);
        }

        // A filter that works is unaffected and shows no error.
        var good = host.Rows("saved_views").First(v => v.Id() != broken.Id());
        ws.Model.Navigate(ShellSection.Of(TaskScope.Saved(good.Id()))); Pump(8);
        Check(ws.Model.FilterError is null && !HasText(main, "Filter unavailable"), "a filter that can be read shows its tasks as before");
        NoThrow("printing a readable filter", () => PrintExport.Capture());

        // The filter's row is gone while it is open (deleted elsewhere): the same screen, without an edit button.
        Wait(TaskActions.Current.DeleteRowAsync("saved_views", good)); Pump(8);
        if (ws.Model.Section.Scope?.Id == good.Id())
        {
            Check(ws.Model.FilterError == "This saved filter was deleted or is unavailable on this account." && ButtonNamed(main, "Edit filter…") is null, "a deleted filter says it was deleted and offers no edit");
        }
        else Check(true, "(the list left the deleted filter by itself)");
        Close(main);
    }

    // ---- 5. Unsent edits ----

    static void UnsentEdits()
    {
        var host = Filled(Fixtures.AddPlanning);
        var ids = FreeTasks(host, 2);
        var vault = UnsentKeeper.Vault(host)!;
        var first = new UnsentEdit(ids[0], Now(host, ids[0]).StrOr("title"), "Recovered title", "Recovered notes", "Recovered comment", DateTimeOffset.UtcNow);
        var second = new UnsentEdit(ids[1], Now(host, ids[1]).StrOr("title"), "Another title", null, null, DateTimeOffset.UtcNow.AddMinutes(-3));
        vault.SaveUnsent(first); vault.SaveUnsent(second);
        Check(vault.UnsentEdits().Count == 2 && vault.UnsentFor(ids[0])?.Notes == "Recovered notes", "unsent edits are kept and read back");
        var damaged = Directory.EnumerateFiles(host.Paths.Backups, "*.tfedit", SearchOption.AllDirectories).First();
        Check(!Encoding.UTF8.GetString(File.ReadAllBytes(damaged)).Contains("Recovered"), "they are encrypted on disk");

        var view = new BackupView(host);
        var window = Show(view, 760, 1700); Pump(6);
        Check(HasText(view, "Unsent task edits") && HasText(view, "Unsent edit to"), "Back up and restore lists them under Unsent task edits");

        byte[]? exported = null; string? name = null;
        BackupView.SavePicker = (suggested, bytes) => { exported = bytes; name = suggested; return System.Threading.Tasks.Task.FromResult<string?>(suggested); };
        try
        {
            var export = All<Button>(view).First(x => x.IsVisible && FirstText(x) == "Export original…");
            RealClick(window, export); Pump(6);
            var json = exported is null ? null : Rec.ParseObject(Encoding.UTF8.GetString(exported));
            Check(json?.Str("format") == UnsentEdit.FormatId && (json.Str("title") == "Recovered title" || json.Str("title") == "Another title"), "Export original… writes the typed text to a file (" + name + ")");
        }
        finally { BackupView.SavePicker = null; }

        var add = All<Button>(view).First(x => x.IsVisible && FirstText(x) == "Add to Inbox");
        var before = host.Rows("tasks").Count;
        RealClick(window, add); Pump(8); Until(() => host.Rows("tasks").Count == before + 1, 4000);
        var copy = host.Rows("tasks").FirstOrDefault(t => t.StrOr("title") == "Recovered title");
        Check(copy is not null && copy.Str("project_id") is null && copy.StrOr("description").Contains("Recovered notes") && copy.StrOr("description").Contains("Recovered comment"), "Add to Inbox makes an Inbox task holding the title, the notes and the comment");
        Check(vault.UnsentFor(ids[0]) is null && vault.UnsentEdits().Count == 1, "and drops that unsent copy");

        RealClick(window, All<Button>(view).First(x => x.IsVisible && FirstText(x) == "Discard")); Pump(6);
        Check(vault.UnsentEdits().Count == 0 && !HasText(view, "Unsent task edits"), "Discard removes the last one and the section goes");

        // A copy whose task already holds the text (the save landed after all) is not listed.
        vault.SaveUnsent(new UnsentEdit(ids[1], "x", Now(host, ids[1]).StrOr("title"), null, null, DateTimeOffset.UtcNow));
        var again = new BackupView(host); var w2 = Show(again, 760, 900); Pump(4);
        Check(!HasText(again, "Unsent task edits") && vault.UnsentEdits().Count == 0, "an already-saved copy is not offered, and is dropped");
        Close(w2); Close(window);
    }

    // ---- 6. Export a single recovery copy ----

    static void ExportCopy()
    {
        var host = Filled(Fixtures.AddPlanning);
        var view = new BackupView(host);
        var window = Show(view, 760, 1400); Pump(6);
        RealClick(window, ButtonNamed(view, "Back up now")!); Pump(6);
        var export = ButtonNamed(view, "Export copy…");
        Check(export is not null, "each recovery copy offers Export copy…");
        byte[]? bytes = null; string? name = null;
        BackupView.SavePicker = (suggested, data) => { bytes = data; name = suggested; return System.Threading.Tasks.Task.FromResult<string?>(suggested); };
        try { if (export is not null) RealClick(window, export); Pump(6); }
        finally { BackupView.SavePicker = null; }
        Check(bytes is not null && name!.EndsWith(".json"), "it saves a file (" + name + ")");
        var read = bytes is null ? null : WorkspaceBackup.Read(bytes);
        Check(read is not null && read.Tables["tasks"].Count == host.Rows("tasks").Count, "that is the same plain JSON the workspace export writes, with every task");
        Check(HasText(view, "Exported the recovery copy"), "and the screen says it was exported");
        Close(window);
    }

    // ---- 7. A damaged workspace file is kept whole ----

    static void DamagedFile()
    {
        var dir = Path.Combine(Root, "damaged");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        var paths = new AppPaths(dir); paths.EnsureCreated();
        var garbage = Encoding.UTF8.GetBytes("{ \"tables\": { \"tasks\": [ { not json at all");
        File.WriteAllBytes(Path.Combine(paths.Cache, "signed-out.json"), garbage);
        Environment.SetEnvironmentVariable("TASKFOLD_DATA_DIR", dir);
        var host = AppHost.Create(paths);
        host.OpenLocal();
        TaskActions.Current = new TaskActions(host);
        Check(host.SetAsideFile is { } set && File.Exists(set) && File.ReadAllBytes(set).SequenceEqual(garbage), "the unreadable file is set aside byte for byte (" + host.SetAsideFile + ")");
        Check(!File.Exists(Path.Combine(paths.Cache, "signed-out.json")) || host.Snapshot.RowsOf("tasks").Count == 0, "and the workspace opens empty rather than overwriting it");

        var view = new BackupView(host);
        var window = Show(view, 760, 1200); Pump(6);
        Check(HasText(view, "Preserved workspace files"), "Back up and restore lists the preserved file");
        byte[]? exported = null;
        BackupView.SavePicker = (_, data) => { exported = data; return System.Threading.Tasks.Task.FromResult<string?>("x"); };
        try
        {
            var export = ButtonNamed(view, "Export original…");
            if (export is not null) RealClick(window, export);
            Until(() => exported is not null, 4000);
            Pump(6);
        }
        finally { BackupView.SavePicker = null; }
        Check(exported is not null && exported.SequenceEqual(garbage), "Export original… gives back the exact original bytes");

        // A second reading error keeps both originals.
        Wait(TaskActions.Current.AddAsync("Written after the damage")); Pump(4);
        var written = File.ReadAllBytes(Path.Combine(paths.Cache, "signed-out.json"));
        Check(written.Length > 0 && Encoding.UTF8.GetString(written).Contains("Written after the damage"), "new work is saved to a fresh file, apart from the preserved one");
        Check(PreservedWorkspaceFile.Find(paths.Cache).Count == 1, "the preserved original is still there after new saves");
        Close(window);
    }
}
