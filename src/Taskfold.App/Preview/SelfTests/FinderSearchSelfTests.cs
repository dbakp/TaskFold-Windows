using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Detail;
using Taskfold.App.Views.Palette;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// The finder overlay (no second top-level window), the one toolbar search with its scope switch, the task popover's title focus
/// (a click leaves it alone, a keyboard open puts the caret at the end with nothing selected), the selection tint and the popover's clamping.
/// </summary>
internal static class FinderSearchSelfTests
{
    public static void Run()
    {
        Group("finder overlay", Overlay);
        Group("finder window", WindowPath);
        Group("toolbar search", ToolbarSearch);
        Group("popover title focus", TitleFocus);
        Group("popover clamp", PopoverClamp);
    }

    static Point Centre(Visual target, Visual window) => target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window) ?? default;

    static void Click(Window window, Point at)
    {
        window.MouseMove(at); Pump();
        window.MouseDown(at, MouseButton.Left); Pump();
        window.MouseUp(at, MouseButton.Left); Pump();
    }

    static void Overlay()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        var before = OpenDialogs().Count;

        Shell.Run("app.palette"); Pump(6);
        Check(ws.FinderIsOpen, "Ctrl+K opens the finder inside the window");
        Check(OpenDialogs().Count == before && !PaletteWindow.IsWindowOpen, "...without a second top-level window");
        var card = ws.FinderContent!;
        Check(Math.Abs(card.Bounds.Width - 640) < 1, "the card is 640 wide (" + card.Bounds.Width + ")");
        var top = card.TranslatePoint(default, window)!.Value;
        var centre = card.TranslatePoint(new Point(card.Bounds.Width / 2, 0), window)!.Value.X;
        Check(Math.Abs(centre - window.Bounds.Width / 2) < 2 && top.Y < 140 && top.Y > 40, "it is centred near the top (" + top.Y + ")");
        Check(Until(() => window.FocusManager?.GetFocusedElement() is TextBox b && card.IsVisualAncestorOf(b)), "the keyboard is in its field");

        Press(window, Key.Escape);
        Check(!ws.FinderIsOpen, "Esc closes it");
        Check(OpenDialogs().Count == before, "...and no window was left");

        Shell.Run("app.palette"); Pump(6);
        Press(window, Key.K, KeyModifiers.Control);
        Check(!ws.FinderIsOpen, "Ctrl+K toggles it closed");

        // The scrim: a click on it closes, a click in the card does not.
        Shell.Run("app.palette"); Pump(6);
        var inside = ws.FinderContent!.TranslatePoint(new Point(24, 26), window)!.Value;
        Click(window, inside);
        Check(ws.FinderIsOpen, "a click inside the card keeps it open");
        Click(window, new Point(window.Bounds.Width - 30, window.Bounds.Height - 30));
        Check(!ws.FinderIsOpen, "a click on the scrim closes it");

        // Shortcuts of the app stay out of it (Ctrl+N would start a task under the scrim).
        Shell.Run("app.palette"); Pump(6);
        Press(window, Key.N, KeyModifiers.Control);
        Check(ws.FinderIsOpen && !ws.FindControl<Border>("CaptureCard")!.IsVisible, "other shortcuts are ignored while it is open");
        Press(window, Key.Escape);

        // Choosing a task closes it and opens that task in the popover, with no window.
        ws.OpenFinder("Call the bank"); Pump(6);
        Check(ws.FinderIsOpen && ws.FinderContent!.Query == "Call the bank", "it opens with a query");
        Press(window, Key.Enter); Pump(6);
        Check(!ws.FinderIsOpen && ws.PopoverIsOpen && OpenDialogs().Count == before, "Enter on a result closes it and opens the task's popover");

        // The scrim dims the title bar too.
        ws.ClosePopover();
        ws.OpenFinder(); Pump(6);
        Check(window.FindControl<Border>("TopDim") is { IsVisible: true }, "the finder's dim reaches over the title bar");
        ws.CloseFinder(); Pump(2);
        Check(window.FindControl<Border>("TopDim") is { IsVisible: false }, "...and it is gone when the finder closes");

        // Keyboard navigation of the results: Up/Down and Ctrl+N/Ctrl+P move, the ends stop.
        ws.OpenFinder("re"); Pump(6);
        var finder = ws.FinderContent!;
        Check(Until(() => window.FocusManager?.GetFocusedElement() is TextBox b && finder.IsVisualAncestorOf(b)) && finder.Rows.Count >= 3, "the finder lists results for \"re\" with the keyboard in its field (" + finder.Rows.Count + ")");
        Check(finder.SelectedIndex == 0, "the first result is highlighted");
        Press(window, Key.Down); Press(window, Key.Down);
        Check(finder.SelectedIndex == 2, "Down moves the highlight (" + finder.SelectedIndex + ")");
        Press(window, Key.Up);
        Check(finder.SelectedIndex == 1, "Up moves it back");
        Press(window, Key.N, KeyModifiers.Control);
        Check(finder.SelectedIndex == 2, "Ctrl+N moves down");
        Press(window, Key.P, KeyModifiers.Control); Press(window, Key.P, KeyModifiers.Control); Press(window, Key.Up);
        Check(finder.SelectedIndex == 0, "Ctrl+P and Up stop at the first result");
        Press(window, Key.PageDown);
        Check(finder.SelectedIndex == Math.Min(8, finder.Rows.Count - 1), "Page Down jumps");
        ws.CloseFinder();

        // Nothing found: the Mac's message with the query, and Enter does nothing.
        ws.OpenFinder("zzqxj"); Pump(6);
        finder = ws.FinderContent!;
        Check(finder.Rows.Count == 0 && HasText(finder, "No results for \u201Czzqxj\u201D") && HasText(finder, "Check the spelling or try a new search."), "an empty result shows \"No results for ...\" and a hint");
        Press(window, Key.Enter); Press(window, Key.Down); Press(window, Key.Up);
        Check(ws.FinderIsOpen && finder.SelectedIndex == -1, "Enter and the arrows do nothing with no results");
        Press(window, Key.Escape);
        Check(!ws.FinderIsOpen, "Esc closes it");

        // A narrow window: the card shrinks with it.
        window.MinWidth = 0; window.Width = 500; Pump(6);
        ws.OpenFinder(); Pump(6);
        Check(ws.FinderContent!.Width <= 500 - 48 + 0.5, "in a narrow window the card shrinks (" + ws.FinderContent.Width + ")");
        ws.CloseFinder();
        Close(window);
    }

    static void WindowPath()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        // With the main window hidden (the global hotkey) the finder is a window, and it closes after the activation change, not inside it.
        window.Hide(); Pump();
        PaletteWindow.Open(); Pump(6);
        var palette = PaletteWindow.Current;
        Check(palette is not null && !ws.FinderIsOpen, "with the main window hidden the finder is a window");
        if (palette is not null)
        {
            Taskfold.App.Platform.FlyoutClose.Defer(palette);          // what Deactivated and Done do
            Check(PaletteWindow.IsWindowOpen, "closing on deactivation is deferred (the window is still there right after the call)");
            Check(Until(() => !PaletteWindow.IsWindowOpen), "it closes right after");
        }
        window.Show(); Pump(6);
        Check(window.IsVisible, "(the main window is back)");
        Close(window);
    }

    static void ToolbarSearch()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        var search = ws.Search;
        Check(!All<TextBox>(ws).Any(b => b.PlaceholderText == "Search this list") && All<Button>(ws).All(b => !(ToolTip.GetTip(b) is string t && t.StartsWith("Search everything", StringComparison.Ordinal))),
            "the toolbar has no second search (no \"Search this list\" box, no magnifier button)");
        Check(search.Box.PlaceholderText == "Search" && All<ToolbarSearchBox>(ws).Count() == 1, "one box with the placeholder \"Search\"");
        Check(!search.ScopeVisible, "the scope switch is hidden while the box is idle");
        foreach (var b in All<Button>(ws.FindControl<Button>("MoreButton")!.GetVisualParent()!).Where(b => b.Classes.Contains("icon")))
            Check(Math.Abs(b.Bounds.Width - 32) < 0.5 && Math.Abs(b.Bounds.Height - 32) < 0.5 && ToolTip.GetTip(b) is string, "toolbar button \"" + ToolTip.GetTip(b) + "\" is 32 x 32 with a tooltip");

        // Ctrl+F focuses it; the switch appears.
        Press(window, Key.F, KeyModifiers.Control);
        Check(window.FocusManager?.GetFocusedElement() == search.Box, "Ctrl+F puts the keyboard in the search box");
        Check(search.ScopeVisible && search.Scope == SearchScope.List, "the scope switch shows, on \"This list\"");

        // This list: filters as you type.
        var all = ws.Model.Rows.OfType<TaskLine>().Count();
        Type(search.Box, "bank");
        Check(ws.Model.SearchText == "bank" && ws.Model.Rows.OfType<TaskLine>().Count() < all, "\"This list\" filters the list as you type");
        Check(!ws.FinderIsOpen, "(and opens nothing)");

        // Switch to Everywhere: the list filter is dropped, the text stays.
        var everywhere = All<Border>(search).First(b => b.Tag is SearchScope.Everywhere);
        Click(window, Centre(everywhere, window));
        Check(search.Scope == SearchScope.Everywhere && search.Text == "bank" && ws.Model.SearchText == "", "\"Everywhere\" keeps the text and stops filtering the list");
        Check(window.FocusManager?.GetFocusedElement() == search.Box, "the box keeps the keyboard when the scope is chosen");
        Check(ws.Model.Rows.OfType<TaskLine>().Count() == all, "the list is whole again");

        // Enter opens the finder with the query.
        Press(window, Key.Enter);
        Check(ws.FinderIsOpen && ws.FinderContent!.Query == "bank", "Everywhere + Enter opens the finder with the query");
        Check(OpenDialogs().Count == 0 && !PaletteWindow.IsWindowOpen, "...as an overlay");
        Check(search.Text == "", "the search box is empty again");
        Press(window, Key.Escape);
        Check(!ws.FinderIsOpen, "Esc closes the finder");

        // Back to This list; Esc clears the text, then leaves the box.
        Press(window, Key.F, KeyModifiers.Control);
        var list = All<Border>(search).First(b => b.Tag is SearchScope.List);
        Click(window, Centre(list, window));
        Check(search.Scope == SearchScope.List, "\"This list\" again");
        Type(search.Box, "xyz");
        Press(window, Key.Escape);
        Check(search.Text == "" && ws.Model.SearchText == "", "Esc clears the text");
        Press(window, Key.Escape);
        Check(window.FocusManager?.GetFocusedElement() != search.Box, "a second Esc leaves the box");

        // The scope switch works from the keyboard too (Tab reaches the segments, Space or Enter chooses and the field keeps the keyboard).
        Press(window, Key.F, KeyModifiers.Control);
        var everywhereSegment = All<Border>(search).First(b => b.Tag is SearchScope.Everywhere);
        var listSegment = All<Border>(search).First(b => b.Tag is SearchScope.List);
        Check(everywhereSegment.Focusable && listSegment.Focusable && everywhereSegment.IsTabStop, "the scope segments can be focused");
        everywhereSegment.Focus(); Pump(2); Press(window, Key.Space);
        Check(search.Scope == SearchScope.Everywhere && window.FocusManager?.GetFocusedElement() == search.Box, "Space on \"Everywhere\" chooses it and returns to the field");
        listSegment.Focus(); Pump(2); Press(window, Key.Enter);
        Check(search.Scope == SearchScope.List && window.FocusManager?.GetFocusedElement() == search.Box, "Enter on \"This list\" chooses it");
        Press(window, Key.Escape); Press(window, Key.Escape);

        // Enter in "This list" hands the keyboard to the list (it opens nothing).
        Press(window, Key.F, KeyModifiers.Control);
        Type(search.Box, "bank");
        Press(window, Key.Enter);
        Check(!ws.FinderIsOpen && window.FocusManager?.GetFocusedElement() != search.Box, "Enter in \"This list\" moves the keyboard to the list");
        Press(window, Key.F, KeyModifiers.Control); Type(search.Box, ""); Press(window, Key.Escape);

        // Where there is no list the field searches everywhere.
        Shell.Go(ShellSection.FromKey("calendar")!); Pump(8);
        Check(search.Scope == SearchScope.Everywhere && !search.ListAvailable, "in Calendar the field searches everywhere (no list to filter)");
        Shell.Go(ShellSection.Of(TaskScope.Today)); Pump(8);
        Check(search.Scope == SearchScope.List && search.ListAvailable, "and \"This list\" is back in a list");
        Close(window);
    }

    static void TitleFocus()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        var task = ws.Model.Rows.OfType<TaskLine>().First(r => r.Depth == 0);
        bool InCard() => ws.PopoverCard is { } card && window.FocusManager?.GetFocusedElement() is Visual f && card.IsVisualAncestorOf(f);

        // What the other screens call (a Calendar chip, a Board card, a search result) is a click.
        Shell.OpenTask!(task.Id); Pump(8);
        Check(ws.PopoverIsOpen && ws.OpenTaskId == task.Id, "opening a task from another screen shows the popover");
        Check(!InCard(), "...without focusing the title");
        var title = ws.PopoverEditor!.TitleBox;
        Check(!title.IsFocused && title.SelectionStart == title.SelectionEnd, "the title is neither focused nor selected");
        ws.ClosePopover(); Pump();

        // Keyboard open: focus in the title, caret at the end, nothing selected.
        ws.OpenTask(task.Id); Pump(8);
        Check(Until(InCard), "a keyboard open puts the keyboard in the card");
        title = ws.PopoverEditor!.TitleBox;
        var length = (title.Text ?? "").Length;
        Check(title.IsFocused && title.CaretIndex == length && title.SelectionStart == title.SelectionEnd && (title.SelectedText ?? "") == "", "the caret is at the end of the title (" + title.CaretIndex + "/" + length + ") with an empty selection");
        ws.ClosePopover(); Pump();

        // The same through Ctrl+E.
        Press(window, Key.E, KeyModifiers.Control);
        Check(Until(() => ws.PopoverIsOpen && InCard()), "Ctrl+E opens it with the title focused");
        title = ws.PopoverEditor!.TitleBox;
        Check(title.SelectionStart == title.SelectionEnd && title.CaretIndex == (title.Text ?? "").Length, "...caret at the end, nothing selected");
        // (the popover stays open for the selection check below)

        // The selection tint is soft, not a solid block.
        var brush = title.SelectionBrush as ISolidColorBrush;
        Check(brush is not null && brush.Color.A < 0x90 && brush.Opacity <= 1, "text selection is a translucent accent tint (alpha " + (brush?.Color.A.ToString() ?? "none") + ")");
        Close(window);
    }

    static void PopoverClamp()
    {
        // The rule itself.
        var area = new Size(1000, 700);
        var m = WorkspaceView.PopoverMargin;
        Check(m == 12, "the margin is 12");
        var far = WorkspaceView.Clamp(area, new Point(990, 690), new Size(440, 400));
        Check(far.X + 440 <= 1000 - m + 0.01 && far.Y + 400 <= 700 - m + 0.01, "an anchor past the bottom right corner is pulled inside (" + far + ")");
        var near = WorkspaceView.Clamp(area, new Point(-30, -30), new Size(440, 400));
        Check(near.X == m && near.Y == m, "an anchor past the top left corner is pulled inside too");
        var fine = WorkspaceView.Clamp(area, new Point(100, 100), new Size(440, 400));
        Check(fine == new Point(100, 100), "a card that fits stays where it is");

        // In the window: a task opened right after a click on the far right edge (a Calendar day panel row, a Board card).
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        var layer = ws.FindControl<Canvas>("PopoverLayer")!;
        var elsewhere = host.Rows("tasks").First(t => !ws.Model.Rows.OfType<TaskLine>().Any(r => r.Id == t.Id()) && !t.Bool("completed"));
        foreach (var spot in new[] { new Point(window.Bounds.Width - 3, 120), new Point(window.Bounds.Width - 3, window.Bounds.Height - 3), new Point(3, 3) })
        {
            Click(window, spot);
            Shell.OpenTask!(elsewhere.Id()); Pump(8);
            var card = ws.PopoverCard!;
            var at = card.TranslatePoint(default, layer)!.Value;
            Check(at.X >= m - 0.5 && at.Y >= m - 0.5 && at.X + card.Bounds.Width <= layer.Bounds.Width - m + 0.5 && at.Y + card.Bounds.Height <= layer.Bounds.Height - m + 0.5,
                "a card opened at " + spot + " lies inside the window with 12 px to spare (" + at + " " + card.Bounds.Size + " in " + layer.Bounds.Size + ")");
            ws.ClosePopover(); Pump();
        }

        // A window narrower than 440 + 24: the card shrinks.
        window.MinWidth = 0; window.Width = 400; Pump(8);
        Shell.OpenTask!(elsewhere.Id()); Pump(8);
        var narrow = ws.PopoverCard!;
        Check(narrow.Bounds.Width <= layer.Bounds.Width - 2 * m + 0.5 && narrow.Bounds.Width < 440, "in a narrow window the card shrinks to fit (" + narrow.Bounds.Width + " in " + layer.Bounds.Width + ")");
        Close(window);
    }
}
