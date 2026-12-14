using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Tsk = System.Threading.Tasks.Task;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Taskfold.App.Models;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Board;
using Taskfold.App.Views.Calendar;
using Taskfold.App.Views.Detail;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// Regression checks for the review of the data-safety and board/calendar work: a kept copy outlives a refused save, a second editor never clears it, a press that
/// ends elsewhere is not a drag, a dragged selection follows each card's own column, attachments have a total cap, collapsed columns are not in the visible order,
/// and exiting runs its work once. Run alone with <c>TASKFOLD_SELFTEST_ONLY=reviewfix</c>.
/// </summary>
internal static class ReviewFixesSelfTests
{
    public static void Run()
    {
        Group("reviewfix", UnsentSurvivesRefusedSave);
        Group("reviewfix", SecondEditorKeepsTheCopy);
        Group("reviewfix", PressEndedElsewhere);
        Group("reviewfix", BoardSelectionAcrossColumns);
        Group("reviewfix", AttachmentTotalCap);
        Group("reviewfix", ExitRunsOnce);
    }

    static JsonObject Now(AppHost host, string id) => host.Find("tasks", id)!;

    static string FreeTask(AppHost host)
    {
        var rows = host.Rows("tasks");
        return rows.First(t => !t.Bool("completed") && !t.Bool("is_recurring") && !t.Bool("is_heading") && t.Str("parent_id") is null && !rows.Any(k => k.Str("parent_id") == t.Id())).Id();
    }

    static void TypeInto(Window window, TextBox box, string text)
    {
        window.Activate(); Pump(2);
        box.Focus(); Pump(2);
        Press(window, Key.A, KeyModifiers.Control);
        window.KeyTextInput(text);
        Pump(2);
    }

    // ---- 1. A refused save keeps the copy until the stored row holds the text ----

    static void UnsentSurvivesRefusedSave()
    {
        var host = Filled(Fixtures.AddPlanning);
        var a = FreeTask(host);
        var old = Now(host, a).StrOr("title");
        var vault = UnsentKeeper.Vault(host)!;
        var view = new TaskDetailView(a);
        var window = Show(view, 440, 900);
        var toasts = new List<string>(); var oldToast = Shell.Toast; Shell.Toast = t => toasts.Add(t);
        try
        {
            TypeInto(window, view.TitleBox, "Refused title");
            TaskDetailView.SaveOverride = (_, _) => Tsk.FromResult(false);   // the save is refused
            view.Flush(); Pump(4);
            Check(Now(host, a).StrOr("title") == old, "the refused save left the stored title alone");
            Check(vault.UnsentFor(a)?.Title == "Refused title", "the copy is kept right after the refused save");
            view.Checkpoint();   // what the draft timer, closing the editor and CheckpointAll at exit do
            Check(vault.UnsentFor(a)?.Title == "Refused title", "a checkpoint after a refused save keeps the copy (it used to find 'no edit' and delete it)");
            AppLifecycle.PrepareForExit();
            Check(vault.UnsentFor(a)?.Title == "Refused title", "so does quitting while the save is still refused");
            Check(toasts.Any(t => t.Contains("could not be saved")), "and the person is told");
            TaskDetailView.SaveOverride = null;
            AppLifecycle.PrepareForExit();   // the next write tries again with the same text
            Check(Now(host, a).StrOr("title") == "Refused title" && vault.UnsentFor(a) is null, "once the stored row has the text the copy goes");
        }
        finally { TaskDetailView.SaveOverride = null; Shell.Toast = oldToast; Close(window); }
    }

    // ---- 8. An untouched second editor on the same task must not clear the copy ----

    static void SecondEditorKeepsTheCopy()
    {
        var host = Filled(Fixtures.AddPlanning);
        var a = FreeTask(host);
        var vault = UnsentKeeper.Vault(host)!;
        var first = new TaskDetailView(a);
        var w1 = Show(first, 440, 900);
        TaskDetailView.SaveOverride = (_, _) => Tsk.FromResult(false);   // not saved yet: the copy is all that holds the text
        TypeInto(w1, first.TitleBox, "Typed in the pop-up");
        first.Checkpoint();
        Check(vault.UnsentFor(a)?.Title == "Typed in the pop-up", "the first editor's typing is kept");
        var second = new TaskDetailView(a);
        var w2 = Show(second, 440, 900);
        second.Checkpoint();
        Check(vault.UnsentFor(a)?.Title == "Typed in the pop-up", "an untouched second editor's checkpoint does not clear it");
        Close(w2);   // detaching checkpoints too
        Check(vault.UnsentFor(a)?.Title == "Typed in the pop-up", "nor does closing the untouched editor");
        TaskDetailView.SaveOverride = null;
        AppLifecycle.PrepareForExit();
        Check(Now(host, a).StrOr("title") == "Typed in the pop-up" && vault.UnsentFor(a) is null, "the editor that typed saves it, and then the copy goes");
        Close(w1);
    }

    // ---- 2. A press that ends away from an all-day chip is not a drag ----

    static void PressEndedElsewhere()
    {
        var host = Filled(Fixtures.AddPlanning);
        _ = TaskActions.Current.AddAsync("All day chip probe", new JsonObject { ["due_date"] = Day(host) }, null, false).GetAwaiter().GetResult();
        var window = Main(host, "calendar");
        var cal = First<CalendarSection>(window)!;
        cal.Mode = Taskfold.Core.CalendarMode.Day; cal.GoToToday(); Pump(8);
        var chip = All<Border>(cal).FirstOrDefault(b => b.Tag is JsonObject t && t.StrOr("title") == "All day chip probe" && b.Child is Grid);
        Check(chip is not null && TimeGridCanvas.Current is not null, "the Day view shows an all-day chip and the hour grid");
        if (chip is null) { Close(window); return; }
        var onChip = chip.TranslatePoint(new Point(40, chip.Bounds.Height / 2), window)!.Value;
        var away = new Point(onChip.X, onChip.Y + 260);
        var back = new Point(onChip.X + 30, onChip.Y);
        var before = chip.Cursor;
        IPointer? pointer = null;
        chip.PointerPressed += (_, e) => pointer = e.Pointer;
        window.MouseMove(onChip); Pump();
        window.MouseDown(onChip, MouseButton.Left, RawInputModifiers.None); Pump();
        pointer?.Capture(null); Pump();   // the press ends without a release reaching the chip (focus lost, released outside the window)
        window.MouseMove(away, RawInputModifiers.None); Pump();
        window.MouseMove(back, RawInputModifiers.None); Pump();                  // later hover, no button down
        Check(ReferenceEquals(before, chip.Cursor), "hovering the chip again, with no button down, does not start a phantom drag");
        window.MouseMove(away, RawInputModifiers.None); Pump();
        window.MouseMove(onChip, RawInputModifiers.None); Pump();
        var opened = false; var oldOpen = Shell.OpenTask; Shell.OpenTask = _ => opened = true;
        window.MouseDown(onChip, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(onChip, MouseButton.Left, RawInputModifiers.None); Pump();
        Shell.OpenTask = oldOpen;
        Check(opened, "and a plain click on the chip still opens the task");
        Close(window);
    }

    // ---- 3 and 6. A dragged selection follows each card's own column; collapsed columns are not in the visible order ----

    static void BoardSelectionAcrossColumns()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        ws.Model.Navigate(ShellSection.Of(TaskScope.Project(Project(host, "Website relaunch")!.Id()))); Pump();
        Shell.Commands.Find(c => c.Id == "view.layout.board")?.Run(); Pump(8);
        var board = First<BoardView>(window)!;
        var sections = board.Columns.Where(c => c.Kind.Type == "section" && board.CardsOf(c).Count >= 1).ToList();
        Check(sections.Count >= 3, "the board has three section columns with cards (" + sections.Count + ")");
        if (sections.Count < 3) { Close(window); return; }
        var (colA, colB, colC) = (sections[0], sections[1], sections[2]);
        var a1 = colA.Tasks[0]; var b1 = colB.Tasks[0];

        // Dropping a1 and b1 (a selection over two columns) on B: b1 is already there, so it is left alone; a1 moves.
        var touched = new List<string>();
        void Sent(IReadOnlyList<Mutation> m) => touched.AddRange(m.Select(x => x.RecordId));
        TaskActions.Sent += Sent;
        try { Wait(board.Drop([a1, b1], colA, colB)); Pump(4); }
        finally { TaskActions.Sent -= Sent; }
        Check(Until(() => (Now(host, a1.Id()).Str("section_id") ?? "") == colB.Kind.Section), "the card from another column moves to the target column");
        Check(!touched.Contains(b1.Id()), "the card that was already in the target column is not moved again (its own column's rule)");

        // Collapsed columns are not part of the order Ctrl+Down follows.
        var ids = colC.Tasks.Select(t => t.Id()).ToList();
        Check(ids.Count > 0 && ids.All(id => board.VisibleOrder().Contains(id)), "an open column's cards are in the visible order");
        board.SetCollapsed(colC, true); Pump(4);
        Check(ids.All(id => !board.VisibleOrder().Contains(id)), "a collapsed column's cards are not in the visible order");
        Close(window);
    }

    // ---- 5. Attachments: a total cap per task, per call and cumulative ----

    static void AttachmentTotalCap()
    {
        const int Mb = 1024 * 1024;
        var host = Filled(Fixtures.AddPlanning);
        var a = FreeTask(host);
        var view = new TaskDetailView(a);
        var window = Show(view, 440, 900);
        var toasts = new List<string>(); var oldToast = Shell.Toast; Shell.Toast = t => toasts.Add(t);
        PickedFile File(string name, int bytes) => new(name, _ => Tsk.FromResult(new byte[bytes]));
        int Count() => Row.ListOf(Now(host, a)["attachments"]).Count;
        try
        {
            Wait(view.AttachFilesAsync([File("one.bin", 4 * Mb), File("two.bin", 4 * Mb), File("three.bin", 4 * Mb)])); Pump(4);
            Check(Count() == 2, "in one call the files that fit are attached and the one past the total is not (" + Count() + ")");
            Check(toasts.Any(t => t.Contains("10 MB") && t.Contains("three.bin")), "with a clear message (" + string.Join("|", toasts) + ")");
            toasts.Clear();
            Wait(view.AttachFilesAsync([File("four.bin", 3 * Mb)])); Pump(4);
            Check(Count() == 2 && toasts.Any(t => t.Contains("10 MB")), "a later call counts what the task already holds");
            toasts.Clear();
            Wait(view.AttachFilesAsync([File("five.bin", 2 * Mb)])); Pump(4);
            Check(Count() == 3 && toasts.Count == 0, "a file that brings the total to exactly 10 MB is accepted");
        }
        finally { Shell.Toast = oldToast; Close(window); }
    }

    // ---- 7. Quit, the session ending and the window closing share one pass ----

    static void ExitRunsOnce()
    {
        AppLifecycle.ResetExitForTests();
        var first = AppLifecycle.PrepareOnce(); var second = AppLifecycle.PrepareOnce(); var third = AppLifecycle.PrepareOnce();
        Check(AppLifecycle.ExitPasses == 1, "three exit paths run the exit work once (" + AppLifecycle.ExitPasses + ")");
        Check(first == second && second == third, "and each reports the same result");
        AppLifecycle.ResetExitForTests();
    }
}
