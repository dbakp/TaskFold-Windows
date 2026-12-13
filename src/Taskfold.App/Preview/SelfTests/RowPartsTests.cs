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

/// <summary>The list row and its headers: indicators, parent line, note preview, untitled titles, hover actions, the date popover, density, and the Overdue and Upcoming headers.</summary>
internal static class RowPartsTests
{
    public static void Run() => Group("rowparts", Rows);

    static void Rows()
    {
        var host = Filled(h => { Fixtures.AddPlanning(h); RowPartsPreviews.Decorate(h); });
        var window = Main(host, "today"); window.Height = 1300; Pump(6);
        var ws = window.GetVisualDescendants().OfType<WorkspaceView>().First();
        TaskLine Line(string title) => ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == title);
        var today = host.Today;

        // Indicators.
        var review = Line("Review homepage copy");
        Check(review.CommentCount == 2 && review.HasComments && review.AttachmentCount == 1 && review.HasAttachments, "comment and attachment counts show on the row");
        Check(Line("Book train to the coast").HasBlocked && !Line("Book train to the coast").BlockedIsWaiting, "a task blocked by another shows the lock");
        Check(Line("Draft launch announcement").HasBlocked && Line("Draft launch announcement").BlockedIsWaiting, "a task waiting on someone shows the hourglass");
        Check(!Line("Call the bank").HasBlocked && !Line("Call the bank").HasComments, "a plain task carries no indicators");
        Check(Line("Review homepage copy").Note == "Confirm the headline with Maria, then send the final copy for review.", "the note preview has no markup: " + review.Note);

        // Untitled.
        var untitled = ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == "");
        Check(untitled.DisplayTitle == "Untitled task" && untitled.TitleOpacity < 1, "an empty title reads Untitled task, muted");

        // Date roles.
        Check(RowDates.Role(today.AddDays(-1), today) == DueRole.Overdue && RowDates.Role(today, today) == DueRole.Today, "date roles");
        Check(Line("Plan the week").Role == DueRole.Overdue && Line("Plan the week").IsDueToday == false, "an overdue row carries the Overdue role");

        // Overdue header.
        var overdue = ws.Model.Rows.OfType<HeaderRow>().First(h => h.IsOverdue);
        Check(overdue.ShowsReschedule, "Overdue offers Reschedule");

        // Hover actions: both buttons exist and are focusable.
        ws.FindControl<ListBox>("TaskList")!.SelectedItems!.Add(review); Pump();
        var schedule = ws.RowAction(review, 0); var more = ws.RowAction(review, 1);
        Check(schedule is { Focusable: true, IsEffectivelyVisible: true } && more is { Focusable: true }, "Schedule and More are real, focusable buttons");
        Check(schedule is not null && schedule.GetValue(Avalonia.Automation.AutomationProperties.NameProperty) is { Length: > 0 }, "Schedule has an accessible name");

        // The date popover: quick choices apply.
        var gym = Line("Gym"); var flyout = ws.ShowRowDate(schedule!, gym); Pump();
        var content = (Control)flyout.Content!;
        var names = content.GetVisualDescendants().OfType<Button>().Select(b => b.Tag as string).Where(t => t is not null).ToList();
        Check(new[] { "Today", "Tomorrow", "This weekend", "Next week", "Someday", "No date" }.All(names.Contains), "the popover offers every quick choice");
        Check(content.GetVisualDescendants().OfType<Avalonia.Controls.Calendar>().Any(), "and a calendar");
        content.GetVisualDescendants().OfType<Button>().First(b => (b.Tag as string) == "Tomorrow").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Pump(8);
        Check(Wire.ParseDay(Task(host, "Gym")!.Str("due_date")) == today.AddDays(1), "Tomorrow reschedules the task");

        // The "…" button opens the shared task menu.
        var menu = ws.ShowRowMenu(ws.RowAction(Line("Water the plants"), 1)!, Line("Water the plants")); Pump();
        Check(menu.IsOpen && menu.Items.Count > 5, "More opens the task menu"); menu.Close(); Pump();
        Check(Shell.Commands.Any(c => c.Id == "task.date"), "Change date is a command with a shortcut");
        Close(window);

        // Parent line: a subtask outside its parent says where it belongs.
        var upcoming = Main(host, "upcoming"); upcoming.Height = 2400; Pump(8);
        var uws = upcoming.GetVisualDescendants().OfType<WorkspaceView>().First();
        var child = uws.Model.Rows.OfType<TaskLine>().FirstOrDefault(r => r.Title == "Proofread the footer");
        Check(child is { HasParentLine: true } && child.ParentLine.Contains("Review homepage copy"), "a subtask outside its parent shows its parent: " + child?.ParentLine);

        // Upcoming headers: load, day off, quiet runs.
        var headers = uws.Model.Rows.OfType<HeaderRow>().ToList();
        Check(headers.Any(h => h.HasFigure && h.FigureLead.Length > 0), "Upcoming days show their load");
        Check(headers.Any(h => h.Title.EndsWith("Day off")), "a day off says so");
        Check(headers.Any(h => h.IsQuiet && h.QuietText.Contains("nothing planned")), "runs of empty days fold into one quiet line");
        Close(upcoming);

        // Density.
        host.Settings.Set(AppSettings.Density, "compact");
        var compact = Main(host, "today"); Pump(6);
        var cws = compact.GetVisualDescendants().OfType<WorkspaceView>().First();
        Check(cws.Model.Rows.OfType<TaskLine>().All(r => r.Compact), "compact density reaches every row");
        host.Settings.Set(AppSettings.Density, "roomy"); Pump(4);
        Check(cws.Model.Rows.OfType<TaskLine>().All(r => !r.Compact), "and roomy takes it back, live");
        Close(compact);
    }
}
