using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Calendar;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// A smart word can stay plain text: Esc while its suggestion shows, or a click on the marked word, keeps it in the title and drops what it set.
/// Everything here is real headless keyboard typing (KeyTextInput, KeyPress) and a real mouse press on the word's glyphs.
/// </summary>
internal static class ParseDeclineSelfTests
{
    public static void Run()
    {
        Group("parse decline: quick add window", QuickAdd);
        Group("parse decline: inline capture", Capture);
        Group("parse decline: calendar day add", DayAdd);
        Group("parse decline: subtask and title", DetailFields);
        Group("parse decline: board add box", BoardAdd);
    }

    /// <summary>Types the way a person does: one key at a time into the focused field.</summary>
    static void TypeKeys(TopLevel top, TextBox box, string text)
    {
        box.Focus(); Pump(2);
        foreach (var c in text) { top.KeyTextInput(c.ToString()); Pump(1); }
        Pump(3);
    }

    /// <summary>Where a word's glyphs are, in window coordinates (from the field's own text layout).</summary>
    static Point WordPoint(TopLevel top, TextBox box, string word)
    {
        var presenter = box.GetVisualDescendants().OfType<TextPresenter>().First();
        var at = (box.Text ?? "").IndexOf(word, StringComparison.Ordinal);
        var rect = presenter.TextLayout.HitTestTextRange(at, word.Length).First();
        return presenter.TranslatePoint(rect.Center, top) ?? default;
    }

    static void MouseClick(TopLevel top, Point at)
    {
        top.MouseMove(at, RawInputModifiers.None); Pump(2);
        top.MouseDown(at, MouseButton.Left, RawInputModifiers.LeftMouseButton); Pump(2);
        top.MouseUp(at, MouseButton.Left, RawInputModifiers.None); Pump(4);
    }

    static void QuickAdd()
    {
        var host = Filled(Fixtures.AddPlanning);
        // Esc while the suggestion for the word shows.
        QuickAddWindow.Open(); Pump(6);
        var window = QuickAddWindow.Current!;
        var box = window.FindControl<TextBox>("Box")!;
        TypeKeys(window, box, "Call about tomorrow");
        Check(window.Composer.Completion.IsOpen, "quick add: the suggestion shows while the word is typed");
        Check(window.Composer.Chips.Any(c => c.Kind == "date" && c.IsSet), "quick add: the word is read as a date meanwhile");
        Press(window, Key.Escape);
        Check(window.IsVisible, "quick add: Esc on the suggestion does not close the window");
        Check(!window.Composer.Chips.Any(c => c.Kind == "date" && c.IsSet) && window.Composer.Highlight.Spans.Count == 0, "quick add: Esc keeps the word as text (no date chip, no mark)");
        Press(window, Key.Enter);
        Check(Until(() => host.Rows("tasks").Any(t => t.StrOr("title").StartsWith("Call about", StringComparison.Ordinal))), "quick add: Enter adds the task");
        var saved = host.Rows("tasks").First(t => t.StrOr("title").StartsWith("Call about", StringComparison.Ordinal));
        Check(saved.StrOr("title").Contains("tomorrow") && (saved.Str("due_date") ?? "") == "", "quick add: saved with 'tomorrow' in the title and no date (" + saved.StrOr("title") + ", " + saved.Str("due_date") + ")");
        Close(window);

        // Esc with no suggestion still closes the window.
        QuickAddWindow.Open(); Pump(6);
        window = QuickAddWindow.Current!; box = window.FindControl<TextBox>("Box")!;
        TypeKeys(window, box, "Water the ferns ");
        Press(window, Key.Escape);
        Check(Until(() => !window.IsVisible), "quick add: Esc with no suggestion closes as before");
        Close(window);

        // A click on the marked word, after the space.
        QuickAddWindow.Open(); Pump(6);
        window = QuickAddWindow.Current!; box = window.FindControl<TextBox>("Box")!;
        TypeKeys(window, box, "Read tomorrow ");
        Check(!window.Composer.Completion.IsOpen, "quick add: no suggestion after the space");
        Check(window.Composer.Highlight.Spans.Any(s => box.Text!.Substring(s.Start, s.Length) == "tomorrow"), "quick add: the word is marked");
        window.MouseMove(WordPoint(window, box, "tomorrow"), RawInputModifiers.None); Pump(3);
        Check(window.Composer.Highlight.IsHintShown && ReferenceEquals(box.Cursor, QuickHighlight.HandCursor) && ToolTip.GetTip(box) as string == "Click to keep as text", "quick add: over the marked word the cursor is a hand and the hint says Click to keep as text");
        window.MouseMove(WordPoint(window, box, "Read"), RawInputModifiers.None); Pump(3);
        Check(!window.Composer.Highlight.IsHintShown && !ReferenceEquals(box.Cursor, QuickHighlight.HandCursor) && ToolTip.GetTip(box) as string != "Click to keep as text", "quick add: over a plain word the hint and the hand are gone");
        MouseClick(window, WordPoint(window, box, "Read"));
        Check(window.Composer.State.Declined.Count == 0 && window.Composer.Chips.Any(c => c.Kind == "date" && c.IsSet), "quick add: a click on a plain word declines nothing");
        MouseClick(window, WordPoint(window, box, "tomorrow"));
        Check(box.CaretIndex > 5 && box.CaretIndex < 14, "quick add: the caret lands where it was clicked, inside the word (" + box.CaretIndex + ")");
        Check(box.IsFocused, "quick add: the field keeps the focus");
        Check(window.Composer.State.Declined.Contains("due_date"), "quick add: a click on the marked word declines its group");
        Check(!window.Composer.Chips.Any(c => c.Kind == "date" && c.IsSet) && window.Composer.Highlight.Spans.Count == 0, "quick add: the chip and the mark are gone");
        Check(box.Text == "Read tomorrow " && window.Composer.Entry!.Title.Contains("tomorrow"), "quick add: the word stays in the title (" + box.Text + ")");
        Press(window, Key.End);
        TypeKeys(window, box, "now");
        Check(box.Text!.EndsWith("now") && window.Composer.Highlight.Spans.Count == 0, "quick add: typing goes on normally and the word is not read again (" + box.Text + ")");
        Press(window, Key.Enter);
        Check(Until(() => host.Rows("tasks").Any(t => t.StrOr("title").StartsWith("Read tomorrow", StringComparison.Ordinal))), "quick add: Enter adds the task (clicked word)");
        saved = host.Rows("tasks").First(t => t.StrOr("title").StartsWith("Read tomorrow", StringComparison.Ordinal));
        Check((saved.Str("due_date") ?? "") == "", "quick add: saved without a date (" + saved.Str("due_date") + ")");
        Close(window);
    }

    static void Capture()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "inbox");
        var ws = First<WorkspaceView>(window)!;
        var box = ws.FindControl<TextBox>("CaptureBox")!;
        ws.NewTask(); Pump(4);
        TypeKeys(window, box, "Call about tomorrow");
        Press(window, Key.Escape);
        Check(ws.FindControl<Border>("CaptureCard")!.IsVisible, "capture: Esc on the suggestion keeps the card open");
        Check(!ws.CaptureComposer.Chips.Any(c => c.Kind == "date" && c.IsSet), "capture: Esc keeps the word as text");
        Press(window, Key.Enter);
        Check(Until(() => host.Rows("tasks").Any(t => t.StrOr("title").StartsWith("Call about", StringComparison.Ordinal))), "capture: Enter adds the task");
        var saved = host.Rows("tasks").First(t => t.StrOr("title").StartsWith("Call about", StringComparison.Ordinal));
        Check(saved.StrOr("title").Contains("tomorrow") && (saved.Str("due_date") ?? "") == "", "capture: saved with 'tomorrow' in the title and no date (" + saved.StrOr("title") + ", " + saved.Str("due_date") + ")");

        ws.NewTask(); Pump(4);
        TypeKeys(window, box, "Read tomorrow ");
        MouseClick(window, WordPoint(window, box, "tomorrow"));
        Check(!ws.CaptureComposer.Chips.Any(c => c.Kind == "date" && c.IsSet), "capture: a click on the word keeps it as text");
        Check(!ws.CaptureComposer.Completion.IsOpen, "capture: and its suggestion goes (the caret sits in the word)");
        Press(window, Key.Enter);
        Check(Until(() => host.Rows("tasks").Any(t => t.StrOr("title").StartsWith("Read tomorrow", StringComparison.Ordinal))), "capture: Enter adds the task (clicked word) " + string.Join("|", host.Rows("tasks").Select(t => t.StrOr("title")).Where(t => t.Contains("Read")))+ " box=" + box.Text);
        saved = host.Rows("tasks").First(t => t.StrOr("title").StartsWith("Read tomorrow", StringComparison.Ordinal));
        Check((saved.Str("due_date") ?? "") == "", "capture: saved without a date (" + saved.Str("due_date") + ")");
        Close(window);
    }

    static void DayAdd()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "calendar");
        var cal = First<CalendarSection>(window)!;
        cal.Mode = Taskfold.Core.CalendarMode.Month; cal.GoToToday(); Pump(8);
        var day = host.Today.AddDays(3);
        cal.BeginQuickAdd(day); Pump(8);
        var box = First<DayQuickAdd>(cal)!.Box;
        TypeKeys(window, box, "Call about tomorrow");
        Press(window, Key.Escape);
        Check(First<DayQuickAdd>(cal) is not null, "day add: Esc on the suggestion keeps the field open");
        Press(window, Key.Enter);
        Check(Until(() => host.Rows("tasks").Any(t => t.StrOr("title").StartsWith("Call about", StringComparison.Ordinal))), "day add: Enter adds the task");
        var saved = host.Rows("tasks").First(t => t.StrOr("title").StartsWith("Call about", StringComparison.Ordinal));
        Check(saved.StrOr("title").Contains("tomorrow") && saved.Str("due_date") == Wire.Day(day), "day add: keeps 'tomorrow' in the title and the day's own date (" + saved.StrOr("title") + ", " + saved.Str("due_date") + ")");

        box = First<DayQuickAdd>(cal)!.Box;
        TypeKeys(window, box, "Read tomorrow ");
        MouseClick(window, WordPoint(window, box, "tomorrow"));
        Press(window, Key.Enter);
        Check(Until(() => host.Rows("tasks").Any(t => t.StrOr("title").StartsWith("Read tomorrow", StringComparison.Ordinal))), "day add: Enter adds the task (clicked word)");
        saved = host.Rows("tasks").First(t => t.StrOr("title").StartsWith("Read tomorrow", StringComparison.Ordinal));
        Check(saved.Str("due_date") == Wire.Day(day), "day add: a clicked word leaves the day's own date (" + saved.Str("due_date") + ")");
        Close(window);
    }

    static void DetailFields()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        var row = ws.Model.Rows.OfType<Models.TaskLine>().First(r => r.Depth == 0);
        ws.OpenTask(row.Id, false); Pump(8);
        var view = ws.PopoverEditor!;

        // Subtask field.
        var sub = view.SubtaskBox;
        TypeKeys(window, sub, "Call about tomorrow");
        Check(view.SubtaskCompletion!.IsOpen, "subtask: the suggestion shows while the word is typed");
        Press(window, Key.Escape);
        Check(sub.IsFocused && ws.PopoverEditor is not null, "subtask: Esc on the suggestion leaves the field and the card open");
        Press(window, Key.Enter);
        Check(Until(() => host.Rows("tasks").Any(t => t.StrOr("title").StartsWith("Call about", StringComparison.Ordinal))), "subtask: Enter adds it box=[" + sub.Text + "] vis=" + sub.IsEffectivelyVisible + " focus=" + sub.IsFocused + " titles=" + string.Join("|", host.Rows("tasks").Select(t => t.StrOr("title")).Where(t => t.Contains("about"))));
        var saved = host.Rows("tasks").First(t => t.StrOr("title").StartsWith("Call about", StringComparison.Ordinal));
        Check(saved.StrOr("title").Contains("tomorrow") && (saved.Str("due_date") ?? "") == "", "subtask: Esc keeps 'tomorrow' in the title and no date (" + saved.StrOr("title") + ", " + saved.Str("due_date") + ")");
        TypeKeys(window, sub, "Read tomorrow ");
        MouseClick(window, WordPoint(window, sub, "tomorrow"));
        Press(window, Key.Enter);
        Check(Until(() => host.Rows("tasks").Any(t => t.StrOr("title").StartsWith("Read tomorrow", StringComparison.Ordinal))), "subtask: Enter adds it (clicked word)");
        saved = host.Rows("tasks").First(t => t.StrOr("title").StartsWith("Read tomorrow", StringComparison.Ordinal));
        Check((saved.Str("due_date") ?? "") == "", "subtask: a clicked word sets no date (" + saved.Str("due_date") + ")");

        // Title of the open task: Esc on the suggestion, then (reopened) a click on the word.
        var dueBefore = host.Find("tasks", row.Id)!.Str("due_date") ?? "";
        var title = view.TitleBox;
        var start = title.Text ?? "";
        title.Focus(); Pump(2); title.CaretIndex = start.Length;
        TypeKeys(window, title, " tomorrow");
        Check(view.TitleBox.Text!.EndsWith("tomorrow"), "title: typed (" + title.Text + ")");
        Press(window, Key.Escape);
        view.Flush(); Pump(8);
        var after = host.Find("tasks", row.Id)!;
        Check(after.StrOr("title").EndsWith("tomorrow") && (after.Str("due_date") ?? "") == dueBefore, "title: Esc keeps 'tomorrow' in the title and sets no date (" + after.StrOr("title") + ", " + after.Str("due_date") + ")");
        ws.ClosePopover(); Pump(4);
        ws.OpenTask(row.Id, false); Pump(8);
        view = ws.PopoverEditor!; title = view.TitleBox;
        title.Focus(); Pump(2); title.CaretIndex = (title.Text ?? "").Length;
        TypeKeys(window, title, " friday ");
        MouseClick(window, WordPoint(window, title, "friday"));
        view.Flush(); Pump(8);
        after = host.Find("tasks", row.Id)!;
        Check(after.StrOr("title").Contains("friday") && (after.Str("due_date") ?? "") == dueBefore, "title: a clicked word stays in the title and sets no date (" + after.StrOr("title") + ", " + after.Str("due_date") + ")");
        Close(window);
    }

    /// <summary>The add box at the foot of an Upcoming board day column: Esc on the suggestion, then a click on the marked word.</summary>
    static void BoardAdd()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "upcoming");
        Shell.Commands.Find(c => c.Id == "view.layout.board")?.Run(); Pump(8);
        var board = First<Taskfold.App.Views.Board.BoardView>(window);
        Check(board is not null, "board add: Upcoming opens as a board");
        if (board is null) { Close(window); return; }
        var column = board.Columns.FirstOrDefault(c => c.Kind.Type == "day" && c.Kind.Day.Length > 0 && c.Kind.Day != Wire.Day(host.Today) && c.Kind.Day != Wire.Day(host.Today.AddDays(1)));
        Check(column is not null, "board add: a day column after tomorrow exists");
        if (column is null) { Close(window); return; }
        var day = column.Kind.Day;

        TextBox? OpenBox()
        {
            var b = First<Taskfold.App.Views.Board.BoardView>(window)!;
            var scroll = b.ScrollOf(b.Columns.First(c => c.Id == column.Id));
            var frame = All<Border>(b).FirstOrDefault(x => x.Child is DockPanel d && scroll is not null && d.Children.Contains(scroll));
            var add = frame?.GetVisualDescendants().OfType<Button>().FirstOrDefault(x => x.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Add task"));
            if (add is null) return null;
            add.BringIntoView(); Pump(4);
            MouseClick(window, add.TranslatePoint(new Point(add.Bounds.Width / 2, add.Bounds.Height / 2), window) ?? default);
            Pump(4);
            return frame!.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
        }

        var box = OpenBox();
        Check(box is not null, "board add: a mouse click on Add task opens the box");
        if (box is null) { Close(window); return; }
        TypeKeys(window, box, "Call about tomorrow");
        Check(QuickCompletionPopup.For(box)?.IsOpen == true, "board add: the suggestion shows for the word");
        Press(window, Key.Escape);
        Check(box.IsVisible && TopLevel.GetTopLevel(box) is not null, "board add: Esc on the suggestion keeps the box open");
        Press(window, Key.Enter);
        Check(Until(() => host.Rows("tasks").Any(t => t.StrOr("title").StartsWith("Call about", StringComparison.Ordinal))), "board add: Enter adds the task");
        var saved = host.Rows("tasks").First(t => t.StrOr("title").StartsWith("Call about", StringComparison.Ordinal));
        Check(saved.StrOr("title").Contains("tomorrow") && saved.Str("due_date") == day, "board add: keeps 'tomorrow' in the title and the column's own day (" + saved.StrOr("title") + ", " + saved.Str("due_date") + ", column " + day + ")");

        box = First<Taskfold.App.Views.Board.BoardView>(window) is { } now && All<TextBox>(now).FirstOrDefault() is { } still && TopLevel.GetTopLevel(still) is not null ? still : OpenBox();
        Check(box is not null, "board add: the box is ready for the next task");
        if (box is null) { Close(window); return; }
        TypeKeys(window, box, "Read tomorrow ");
        MouseClick(window, WordPoint(window, box, "tomorrow"));
        Press(window, Key.Enter);
        Check(Until(() => host.Rows("tasks").Any(t => t.StrOr("title").StartsWith("Read tomorrow", StringComparison.Ordinal))), "board add: Enter adds the task (clicked word)");
        saved = host.Rows("tasks").First(t => t.StrOr("title").StartsWith("Read tomorrow", StringComparison.Ordinal));
        Check(saved.Str("due_date") == day, "board add: a clicked word leaves the column's own day (" + saved.Str("due_date") + ", column " + day + ")");
        Close(window);
    }
}
