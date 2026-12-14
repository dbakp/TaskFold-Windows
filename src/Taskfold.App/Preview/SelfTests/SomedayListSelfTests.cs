using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// Someday as a place to add ideas (the add row, Ctrl+N and the composer all create Someday tasks), the weekly "Review Someday" card,
/// and collapsed groups that survive a restart and belong to one list. Every click is a real headless mouse press.
/// </summary>
internal static class SomedayListSelfTests
{
    public static void Run()
    {
        Group("someday", Adding);
        Group("someday", Review);
        Group("someday", ReviewSnooze);
        Group("collapse", Collapse);
    }

    static WorkspaceView Workspace(Window window) => First<WorkspaceView>(window)!;
    static ListBox List(WorkspaceView ws) => ws.FindControl<ListBox>("TaskList")!;

    /// <summary>A real left click in the middle of a control (or at a fraction of its width).</summary>
    static void RealClick(TopLevel window, Visual target, double fraction = 0.5)
    {
        var at = target.TranslatePoint(new Point(target.Bounds.Width * fraction, target.Bounds.Height / 2), window)!.Value;
        window.MouseMove(at); Pump(2);
        window.MouseDown(at, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(at, MouseButton.Left, RawInputModifiers.None);
        Pump(6);
    }

    static TextBlock? Visible(Visual root, string text) => All<TextBlock>(root).FirstOrDefault(t => t.IsEffectivelyVisible && t.Text == text);


    static void Adding()
    {
        var host = Filled(Fixtures.AddRitualData);
        var window = Main(host, "someday");
        var ws = Workspace(window);
        Pump(6);
        var add = Visible(window, "Add an idea for someday");
        Check(add is not null, "Someday has an \"Add an idea for someday\" row");
        if (add is null) { Close(window); return; }

        // The row, clicked with the mouse, opens the composer for ideas.
        RealClick(window, add, 0.2);
        var card = ws.FindControl<Border>("CaptureCard")!;
        var box = ws.FindControl<TextBox>("CaptureBox")!;
        Check(card.IsVisible, "clicking the row opens the capture card");
        Check(ws.FindControl<TextBlock>("CaptureDestination")!.Text == "Adds to Someday", "the card says it adds to Someday");
        box.Text = "Try a rowing class"; Pump();
        Press(window, Key.Enter);
        Check(Until(() => Task(host, "Try a rowing class") is not null), "Enter adds the idea");
        var rowing = Task(host, "Try a rowing class");
        Check(rowing is not null && Planning.ListedSomeday(host.Rows("view_orders"), host.UserId).Contains(rowing.Id()), "an idea added from the row is listed in Someday");
        Check(rowing?.Str("due_date") is null && rowing?.Str("project_id") is null, "and has no date and no project");
        Pump(8);
        Check(ws.Model.Section.Kind == SectionKind.Someday && ws.Model.Rows.OfType<TaskLine>().Any(r => r.Title == "Try a rowing class"), "the idea shows in the Someday list on screen");

        // Ctrl+N, with a date typed: the date is dropped, the idea is parked.
        window.Focus(); Pump();
        Press(window, Key.N, KeyModifiers.Control); Pump(6);
        Check(card.IsVisible && ws.FindControl<TextBlock>("CaptureDestination")!.Text == "Adds to Someday", "Ctrl+N opens the same composer for ideas");
        box.Text = "Learn chess tomorrow"; Pump();
        Press(window, Key.Enter);
        Check(Until(() => Task(host, "Learn chess") is not null || Task(host, "Learn chess tomorrow") is not null), "Ctrl+N then Enter adds the idea");
        var chess = Task(host, "Learn chess") ?? Task(host, "Learn chess tomorrow");
        Check(chess is not null && Planning.ListedSomeday(host.Rows("view_orders"), host.UserId).Contains(chess.Id()) && chess.Str("due_date") is null, "a Ctrl+N idea is in Someday and undated even when a date was typed");
        Check(!host.Rows("tasks").Any(t => t.StrOr("title").StartsWith("Try a rowing") && t.Str("project_id") is null && !Planning.ListedSomeday(host.Rows("view_orders"), host.UserId).Contains(t.Id())), "nothing landed in the Inbox instead");

        // Undo takes the idea and its Someday entry back together.
        var chessId = chess!.Id();
        window.Focus(); Pump();
        Press(window, Key.Z, KeyModifiers.Control);
        Check(Until(() => host.Find("tasks", chessId) is null && !Planning.ListedSomeday(host.Rows("view_orders"), host.UserId).Contains(chessId)), "Undo removes the idea and its Someday entry");
        Close(window);
    }

    static void Review()
    {
        var host = Filled(Fixtures.AddRitualData);
        var window = Main(host, "someday");
        var ws = Workspace(window);
        Pump(6);
        var fresh = ws.Model.Rows.OfType<TaskLine>().Count();
        Check(Visible(window, "Review Someday") is not null, "a Review Someday card shows when ideas have waited more than a month");
        Check(Visible(window, "3 ideas have been here for over a month. A quick look can keep the list light.") is not null, "it says how many ideas have waited");
        Check(ButtonNamed(window, "Review") is not null && ButtonNamed(window, "Not now") is not null && ButtonNamed(window, "Done reviewing") is null, "it offers Review and Not now");

        // Add one new idea, so the review's filter has something to leave out.
        _ = TaskActions.Current.AddAsync("A brand new idea", new System.Text.Json.Nodes.JsonObject(), null, true).GetAwaiter().GetResult();
        Pump(8);
        var all = ws.Model.Rows.OfType<TaskLine>().Count();
        Check(all == fresh + 1, "the new idea is listed (" + all + ")");

        RealClick(window, ButtonNamed(window, "Review")!);
        var shown = ws.Model.Rows.OfType<TaskLine>().Select(r => r.Title).ToList();
        Check(shown.Count == 3 && !shown.Contains("A brand new idea"), "Review lists only the stale ideas (" + string.Join(", ", shown) + ")");
        Check(ButtonNamed(window, "Done reviewing") is not null && ButtonNamed(window, "Review") is null, "the card now offers Done reviewing");
        Check(HasText(window, "Schedule what’s ready, delete what isn’t. Nothing is urgent."), "and the reviewing copy");

        RealClick(window, ButtonNamed(window, "Done reviewing")!);
        Check(Visible(window, "Review Someday") is null, "Done reviewing hides the card");
        Check(ws.Model.Rows.OfType<TaskLine>().Count() == all, "and the whole list is back");
        Check(host.Settings.Has(ShellModel.SomedayLastReviewKey), "the review time is stored on this device");
        Close(window);
    }


    static void ReviewSnooze()
    {
        var host = Filled(Fixtures.AddRitualData);
        var window = Main(host, "someday");
        Pump(6);
        RealClick(window, ButtonNamed(window, "Not now")!);
        Check(Visible(window, "Review Someday") is null, "Not now hides the card");
        var next = Main(host, "someday");
        Pump(6);
        Check(Visible(next, "Review Someday") is null, "and it stays away when Someday is opened again");
        Close(next); Close(window);

        var quiet = Filled();
        var w2 = Main(quiet, "someday");
        Pump(6);
        Check(Visible(w2, "Review Someday") is null, "no card without stale ideas");
        Close(w2);
    }

    static void Collapse()
    {
        var host = Filled(Fixtures.AddRitualData);
        var window = Main(host, "upcoming");
        var ws = Workspace(window);
        Pump(8);
        var header = ws.Model.Rows.OfType<HeaderRow>().FirstOrDefault(h => h.Day is not null && !h.IsCollapsed && ws.Model.Rows.OfType<TaskLine>().Any());
        if (header is null) { Check(false, "Upcoming has a day header"); Close(window); return; }
        var id = header.Id;
        var before = ws.Model.Rows.Count;
        var item = List(ws).ContainerFromItem(header) as Control;
        // A real click on the left of the header row folds the day.
        RealClick(window, item!, 0.15);
        Check(ws.Model.IsGroupCollapsed(id, false), "clicking a day header folds it");
        Check(ws.Model.Rows.Count < before || ws.Model.Rows.OfType<HeaderRow>().First(h => h.Id == id).IsCollapsed, "and its rows leave the list");

        // Another list does not share it.
        ws.Model.Navigate(ShellSection.Of(TaskScope.Today)); Pump(6);
        Check(!ws.Model.IsGroupCollapsed(id, false), "the same group id in another list is not folded");
        ws.Model.Navigate(ShellSection.Of(TaskScope.Upcoming)); Pump(6);
        Check(ws.Model.IsGroupCollapsed(id, false), "coming back, the day is still folded");

        // Overdue is per list and synced: a view_preferences row of the list.
        var overdue = ws.Model.Rows.OfType<HeaderRow>().FirstOrDefault(h => h.IsOverdue);
        if (overdue is null) Check(false, "Upcoming has an Overdue header");
        else
        {
            RealClick(window, (List(ws).ContainerFromItem(overdue) as Control)!, 0.15);
            Check(Until(() => host.Rows("view_preferences").FirstOrDefault(r => r.Id() == "upcoming")?.Bool("overdue_collapsed") == true), "folding Overdue writes overdue_collapsed on the list's view preference row");
            ws.Model.Navigate(ShellSection.Of(TaskScope.Today)); Pump(6);
            Check(ws.Model.Rows.OfType<HeaderRow>().Where(h => h.IsOverdue).All(h => !h.IsCollapsed), "Overdue folded in Upcoming is not folded in Today");
            ws.Model.Navigate(ShellSection.Of(TaskScope.Upcoming)); Pump(6);
        }
        Close(window);

        // A restart: a new window on the same data and settings.
        var again = Main(host, "upcoming");
        var ws2 = Workspace(again);
        Pump(8);
        Check(ws2.Model.IsGroupCollapsed(id, false), "a folded day is still folded after a restart");
        if (overdue is not null) Check(ws2.Model.Rows.OfType<HeaderRow>().Where(h => h.IsOverdue).All(h => h.IsCollapsed), "and so is Overdue");
        var model = new ShellModel(host);
        model.Navigate(ShellSection.Of(TaskScope.Upcoming));
        Check(model.IsGroupCollapsed(id, false), "a fresh model reads the folded groups from the settings file");
        Close(again);
    }
}
