using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Board;
using Taskfold.App.Views.Calendar;
using Taskfold.App.Views.Rows;
using Taskfold.Core;
using CalendarMode = Taskfold.Core.CalendarMode;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// Board and Upcoming cards, the calendar's cards, blocks, chips and day-panel rows behave like the list's rows: hover fill and actions, the date button,
/// the date colour roles, indicators, the linger with undo, and the flash of an added card. All through the headless pointer on the real controls.
/// </summary>
internal static class CardPartsTests
{
    public static void Run() => Group("cards", () => { Board(); Calendar(); });

    static AppHost Host() => Filled(h => { Fixtures.AddPlanning(h); Preview.RowPartsPreviews.Decorate(h); });

    static Point Centre(Control c, Visual window) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window) ?? default;
    static void Move(Window w, Point p) { w.MouseMove(p, RawInputModifiers.None); Pump(); }
    static void Click(Window w, Control c)
    {
        var p = Centre(c, w);
        w.MouseMove(p, RawInputModifiers.None); Pump();
        w.MouseDown(p, MouseButton.Left, RawInputModifiers.None); Pump();
        w.MouseUp(p, MouseButton.Left, RawInputModifiers.None); Pump();
    }
    static Border Strip(Visual card) => All<Border>(card).First(b => b.Classes.Contains("rowActions"));
    static Button Named(Visual root, string tag) => All<Button>(root).First(b => b.Tag as string == tag);
    static bool Struck(Visual card) => All<TextBlock>(card).Any(t => t.TextDecorations is { Count: > 0 });

    // ---- Board ----

    static BoardView OpenBoard(MainWindow window, AppHost host, TaskScope scope)
    {
        var ws = First<WorkspaceView>(window)!;
        ws.Model.Navigate(ShellSection.Of(scope)); Pump();
        Shell.Commands.Find(c => c.Id == "view.layout.board")?.Run(); Pump(8);
        return First<BoardView>(window)!;
    }

    static Border? CardOf(Visual root, string title) => All<Border>(root).FirstOrDefault(b => b.Tag is ValueTuple<JsonObject, LayoutColumn> t && t.Item1.StrOr("title") == title);

    static void Board()
    {
        var host = Host();
        var window = Main(host, "today"); window.Height = 1300; Pump(6);
        var board = OpenBoard(window, host, TaskScope.Today);
        var review = CardOf(board, "Review homepage copy");
        Check(review is not null, "the Today board shows the card");
        if (review is null) { Close(window); return; }

        // Hover: the fill and the actions appear under the pointer, and are gone otherwise (their space stays).
        var actions = Strip(review);
        var face = (Border)review.Child!;
        Move(window, new Point(2, 2));
        Check(actions.Opacity == 0 && face.Background is ISolidColorBrush { Opacity: 0 } or null or { } && actions.Bounds.Width > 40, "actions are hidden at rest but keep their space");
        var restFill = face.Background;
        Move(window, Centre(review, window));
        Check(actions.Opacity == 1, "hovering a card shows Schedule and the more button");
        Check(!Equals(face.Background, restFill), "hovering a card fills it");
        Move(window, new Point(2, 2));
        Check(actions.Opacity == 0, "the actions go with the pointer");

        // Indicators, like the list row.
        var names = All<Control>(review).Select(c => AutomationProperties.GetName(c)).Where(n => n is { Length: > 0 }).ToList();
        Check(names.Contains("2 comments") && names.Contains("1 attachment") && names.Contains("Has a reminder"), "comments, attachments and the reminder show on the card: " + string.Join("|", names));
        Check(All<Control>(CardOf(board, "Water the plants")!).Any(c => AutomationProperties.GetName(c) == "Repeats"), "a repeating task shows the repeat glyph");
        Check(All<Control>(CardOf(board, "Book train to the coast")!).Any(c => AutomationProperties.GetName(c) is { } n && n.StartsWith("Blocked by")), "a blocked task shows the lock");
        Check(All<CheckRing>(review).First().DoneFill is not null, "the ring is filled in the project colour when done");

        // Date colour roles through the real date button.
        var roles = All<TextBlock>(board).Where(t => t.Classes.Contains("rowDate")).SelectMany(t => new[] { "overdue", "today", "tomorrow", "week" }.Where(t.Classes.Contains)).Distinct().ToList();
        Check(roles.Contains("overdue") && roles.Contains("today"), "dates carry their nearness role: " + string.Join(",", roles));
        Check(TaskCardParts.RoleClass(RowDates.Role(host.Today.AddDays(1), host.Today)) == "tomorrow" && TaskCardParts.RoleClass(RowDates.Role(host.Today.AddDays(3), host.Today)) == "week"
              && TaskCardParts.RoleClass(RowDates.Role(host.Today.AddDays(30), host.Today)) == "later", "the five roles map to their styles");

        // "More actions" opens the shared task menu; Schedule opens the date choices.
        Move(window, Centre(review, window));
        Click(window, Named(review, "more-actions"));
        Check(TaskCardParts.LastMenu is { IsOpen: true, Items.Count: > 5 }, "the more button opens the task menu");
        // Copy link from this menu really reaches the clipboard (the menu once had no anchor, copied nothing and still said "Link copied").
        if (TaskCardParts.LastMenu?.Items.OfType<MenuItem>().FirstOrDefault(i => i.Header as string == "Copy link") is { } copyLink && window.Clipboard is { } clip)
        {
            Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clip, "something else").GetAwaiter().GetResult();
            copyLink.Command?.Execute(null); Pump(4);
            var copied = Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clip).GetAwaiter().GetResult();
            Check(copied is not null && copied.StartsWith("taskfold://task/", StringComparison.Ordinal), "Copy link from a card's more button puts the link on the clipboard (" + copied + ")");
        }
        else Check(false, "the card menu has Copy link");
        TaskCardParts.LastMenu?.Close(); Pump();
        TaskCardParts.LastFlyout = null;
        Click(window, Named(review, "schedule"));
        var content = TaskCardParts.LastFlyout?.Content as Control;
        Check(content is not null && new[] { "Today", "Tomorrow", "This weekend", "Next week", "Someday", "No date" }.All(n => All<Button>(content).Any(b => b.Tag as string == n)), "Schedule opens the date choices");
        TaskCardParts.LastFlyout?.Hide(); Pump();
        TaskCardParts.LastFlyout = null;
        var dateButton = All<Button>(review).FirstOrDefault(b => b.Tag as string == "date");
        if (dateButton is not null) { Click(window, dateButton); Check(TaskCardParts.LastFlyout is not null, "the date text opens the date popover"); TaskCardParts.LastFlyout?.Hide(); Pump(); }

        // Completing: the card stays, checked and struck through, then folds away; checking again within the linger undoes it.
        var was = CompletionLinger.LingerSeconds;
        try
        {
            CompletionLinger.LingerSeconds = 600;
            var id = ((ValueTuple<JsonObject, LayoutColumn>)CardOf(First<BoardView>(window)!, "Call the bank")!.Tag!).Item1.Id();
            Click(window, All<CheckRing>(CardOf(First<BoardView>(window)!, "Call the bank")!).First());
            Check(Until(() => CompletionLinger.IsLingering(id)), "completing a card starts its linger");
            Pump(8);
            var staying = CardOf(First<BoardView>(window)!, "Call the bank");
            Check(staying is not null && Struck(staying) && All<CheckRing>(staying).First().IsChecked, "the card stays, checked and struck through");
            Click(window, All<CheckRing>(staying!).First());
            Check(Until(() => !CompletionLinger.IsLingering(id) && Task(host, "Call the bank")!.Bool("completed") == false), "checking again within the linger undoes the completion");
            Pump(8);
            Check(CardOf(First<BoardView>(window)!, "Call the bank") is { } back && !Struck(back), "and the card is open again");

            CompletionLinger.LingerSeconds = 0.3;
            Click(window, All<CheckRing>(CardOf(First<BoardView>(window)!, "Call the bank")!).First());
            Check(Until(() => CardOf(First<BoardView>(window)!, "Call the bank") is null, 6000), "after the linger the completed card leaves the board");
        }
        finally { CompletionLinger.LingerSeconds = was; CompletionLinger.Clear(); }

        // A card added in a column is scrolled to and flashed.
        var flashes = TaskCardParts.FlashCount;
        var add = ButtonStarting(First<BoardView>(window)!, "Add task");
        Check(add is not null, "a column offers Add task");
        if (add is not null)
        {
            Qa.Click(add);
            var box = First<TextBox>(First<BoardView>(window)!);
            if (box is not null)
            {
                Type(box, "Flash me please"); box.Focus(); Pump();
                Press(window, Key.Enter);
                Check(Until(() => CardOf(First<BoardView>(window)!, "Flash me please") is not null, 5000), "the added task appears as a card");
                Check(Until(() => TaskCardParts.FlashCount > flashes, 4000), "the added card is flashed");
                var added = CardOf(First<BoardView>(window)!, "Flash me please");
                var scroller = added?.FindAncestorOfType<ScrollViewer>();
                Check(added is not null && scroller is not null && added.TranslatePoint(default, scroller) is { } at && at.Y >= -1 && at.Y + added.Bounds.Height <= scroller.Bounds.Height + 1, "and it is inside its column's visible part");
            }
        }
        Close(window);

        // Upcoming: a subtask outside its parent says whose it is; day columns keep the time only.
        var uwindow = Main(host, "today"); uwindow.Height = 1300; Pump(6);
        var upcoming = OpenBoard(uwindow, host, TaskScope.Upcoming);
        var child = CardOf(upcoming, "Proofread the footer");
        Check(child is not null && Texts(child).Any(t => t.StartsWith("↳") && t.Contains("Review homepage copy")), "an Upcoming card shows its parent: " + (child is null ? "no card" : string.Join("|", Texts(child))));
        Close(uwindow);
    }

    // ---- Calendar ----

    static void Calendar()
    {
        var host = Host();
        var window = Main(host, "calendar"); window.Height = 1300; Pump(6);
        var cal = First<CalendarSection>(window)!;
        cal.Mode = CalendarMode.Week; cal.GoToToday(); Pump(8);
        var columns = First<DayColumnsView>(cal)!;
        bool OnScreen(Control c) => c.Bounds.Height > 0 && Centre(c, window) is { } p && p.Y > 0 && p.Y < window.Height && p.X > 0 && p.X < window.Width;
        var card = All<Border>(columns).FirstOrDefault(b => b.Tag is JsonObject t && !t.Bool("completed") && b.ContextMenu is not null && OnScreen(b));
        Check(card is not null, "the week shows task cards");
        if (card is not null)
        {
            var task = (JsonObject)card.Tag!;
            var strip = Strip(card);
            Move(window, new Point(2, 2));
            Check(strip.Opacity == 0, "a week card's actions are hidden at rest");
            Move(window, Centre(card, window));
            Check(strip.Opacity == 1 && !Equals(((Border)card.Child!).Background, Brushes.Transparent), "hovering a week card fills it and shows the more button");
            Click(window, Named(card, "more-actions"));
            Check(TaskCardParts.LastMenu is { IsOpen: true }, "its more button opens the task menu");
            TaskCardParts.LastMenu?.Close(); Pump();

            var was = CompletionLinger.LingerSeconds;
            try
            {
                CompletionLinger.LingerSeconds = 600;
                Click(window, All<CheckRing>(card).First());
                Check(Until(() => CompletionLinger.IsLingering(task.Id())), "completing a week card lingers");
                Pump(8);
                var staying = All<Border>(First<DayColumnsView>(cal)!).FirstOrDefault(b => b.Tag is JsonObject t && t.Id() == task.Id());
                Check(staying is not null && Struck(staying), "the week card stays, struck through");
                if (staying is not null)
                {
                    Click(window, All<CheckRing>(staying).First());
                    Check(Until(() => !CompletionLinger.IsLingering(task.Id()) && !host.Find("tasks", task.Id())!.Bool("completed")), "checking it again undoes the completion");
                }
            }
            finally { CompletionLinger.LingerSeconds = was; CompletionLinger.Clear(); }
        }

        // The day: blocks of the hour grid.
        cal.Mode = CalendarMode.Day; cal.GoToToday(); Pump(8);
        var grid = First<TimeGridCanvas>(cal);
        var block = grid is null ? null : All<Border>(grid).FirstOrDefault(b => b.Classes.Contains("hoverRow") && OnScreen(b));
        Check(block is not null, "the day grid shows task blocks");
        if (block is not null)
        {
            var strip = Strip(block);
            Move(window, new Point(2, 2));
            Check(strip.Opacity == 0, "a block's more button is hidden at rest");
            Move(window, Centre(block, window));
            Check(strip.Opacity == 1, "hovering a block shows the more button");
            Click(window, (Button)strip.Child!);
            Check(TaskCardParts.LastMenu is { IsOpen: true }, "a block's more button opens the task menu");
            TaskCardParts.LastMenu?.Close(); Pump();
        }

        // The month: chips.
        cal.Mode = CalendarMode.Month; cal.GoToToday(); Pump(8);
        var month = First<MonthView>(cal)!;
        var chip = All<Grid>(month).FirstOrDefault(g => g.Tag is JsonObject && g.Classes.Contains("hoverRow") && OnScreen(g));
        Check(chip is not null, "the month shows task chips");
        if (chip is not null)
        {
            var strip = Strip(chip);
            Move(window, new Point(2, 2));
            Check(strip.Opacity == 0, "a chip's more button is hidden at rest");
            Move(window, Centre(chip, window));
            Check(strip.Opacity == 1, "hovering a chip shows its more button");
            Click(window, Named(chip, "more-actions"));
            Check(TaskCardParts.LastMenu is { IsOpen: true }, "a chip's more button opens the task menu");
            TaskCardParts.LastMenu?.Close(); Pump();
        }
        var panel = First<DayPanel>(cal);
        if (panel is not null && All<Grid>(panel).FirstOrDefault(g => g.Classes.Contains("hoverRow") && OnScreen(g)) is { } row)
        {
            Move(window, Centre(row, window));
            Check(Strip(row).Opacity == 1, "hovering a day-panel row shows its more button");
        }
        Close(window);
    }
}
