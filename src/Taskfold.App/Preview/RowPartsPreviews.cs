using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>
/// Preview screens of the list row and its headers: indicators, parent line, hover actions and the date popover, Upcoming day headers with
/// load and quiet runs, the Overdue header, project section headers, and compact density. Invented data only.
/// </summary>
public static class RowPartsPreviews
{
    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        // Today: every indicator a row can carry, a subtask outside its parent, an empty title, a note written with markup; one row selected (its actions show).
        yield return ("rows-indicators", () =>
        {
            var (window, ws, _) = Open("today", null, 1300);
            Select(ws, "Review homepage copy");
            return window;
        });
        // The pointer on a row shows the same actions without selecting it.
        yield return ("rows-hover", () =>
        {
            var (window, ws, _) = Open("today", null, 1300);
            Hover(window, ws, "Book train to the coast");
            return window;
        });
        // The date popover opened from a row.
        yield return ("rows-date-popover", () =>
        {
            var (window, ws, _) = Open("today", null, 1300);
            var row = Line(ws, "Draft launch announcement");
            Select(ws, row.Title);
            ws.ShowRowDate(ws.RowAction(row, 0)!, row);
            Pump();
            return window;
        });
        // The "…" button opens the shared task menu.
        yield return ("rows-menu", () =>
        {
            var (window, ws, _) = Open("today", null, 1300);
            var row = Line(ws, "Water the plants");
            ws.ShowRowMenu(ws.RowAction(row, 1)!, row);
            Pump();
            return window;
        });
        // Upcoming: day headers with a small ring and the day's load, a day off, a quiet run of empty days, a subtask under "↳ Parent".
        yield return ("rows-upcoming", () => Open("upcoming", null, 2200).Window);
        // ...scrolled to its end: a day off, a day with nothing, and the run of empty days folded into one quiet line.
        yield return ("rows-upcoming-end", () =>
        {
            var (window, ws, _) = Open("upcoming", null, 900);
            ws.FindControl<ScrollViewer>("ListScroll")!.Offset = new Vector(0, 100000);
            Pump();
            return window;
        });
        // The Today board: the pointer on one card shows its actions and fill; another card was just completed and lingers, struck through.
        yield return ("cards-board-hover", () =>
        {
            var (window, ws, _) = Open("today", null, 1000);
            var board = OpenBoard(window, ws);
            HoverCard(window, board, "Review homepage copy");
            return window;
        });
        yield return ("cards-board-linger", () =>
        {
            var (window, ws, host) = Open("today", null, 1000);
            Services.CompletionLinger.LingerSeconds = 600;
            TaskActions.Current.ToggleAsync(host.Rows("tasks").First(t => t.StrOr("title") == "Call the bank")).GetAwaiter().GetResult();
            Pump();
            var board = OpenBoard(window, ws);
            HoverCard(window, board, "Book train to the coast");
            return window;
        });
        // Compact density.
        yield return ("rows-compact", () => Open("today", h => h.Settings.Set(AppSettings.Density, "compact"), 1300).Window);
        // A project with sections: the pointer on a section header shows "Add section" and its "+".
        yield return ("rows-project", () =>
        {
            var (window, ws, host) = Open("today", null, 1300);
            var project = host.Rows("projects").First(p => p.StrOr("name") == "Website relaunch");
            ws.Model.Navigate(ShellSection.Of(TaskScope.Project(project.Id())));
            Pump();
            var header = ws.Model.Rows.OfType<HeaderRow>().First(h => h.IsProjectSection);
            var list = ws.FindControl<ListBox>("TaskList")!;
            if (list.ContainerFromItem(header) is { } container && container.TranslatePoint(new Point(200, 26), window) is { } at) { window.MouseMove(at); Pump(); }
            return window;
        });
    }

    /// <summary>The fixture workspace dressed for these screens: working hours Monday to Friday, indicators on a few tasks, a subtask and an untitled task.</summary>
    public static void Decorate(AppHost host)
    {
        var user = AppHost.LocalUserId;
        host.Settings.Set("showBlockedTasks.today", true);   // these fixtures show the lock and hourglass on Today rows, which hide blocked tasks by default
        JsonObject Find(string title) => host.Rows("tasks").First(t => t.StrOr("title") == title);
        void Patch(string title, JsonObject fields) => TaskActions.Current.PatchAsync(Find(title), fields).GetAwaiter().GetResult();
        JsonObject Comment(string who, string text, int hoursAgo) => new() { ["id"] = Rec.NewId(), ["text"] = text, ["createdAt"] = Wire.Instant(DateTimeOffset.UtcNow.AddHours(-hoursAgo)), ["authorName"] = who };
        JsonObject File(string name) => new() { ["id"] = Rec.NewId(), ["name"] = name, ["size"] = 182_400, ["type"] = "application/pdf" };

        host.CommitAsync([new Mutation
        {
            Table = "view_preferences", RecordId = "planner", Method = Mutation.Post,
            Fields = new JsonObject { ["id"] = "planner", ["user_id"] = user, ["working_hours"] = new WorkingHours(540, 1050, [2, 3, 4, 5, 6]).Document() },
        }]).GetAwaiter().GetResult();

        var review = Find("Review homepage copy");
        var reminded = review.DeepClone().AsObject();
        ReminderSpec.Append(ReminderSpec.Relative(-30), reminded);
        Patch("Review homepage copy", new JsonObject
        {
            ["comments"] = new JsonArray(Comment("Maria", "Looks good, one question on the headline.", 30), Comment("You", "Fixed.", 3)),
            ["attachments"] = new JsonArray(File("homepage-copy.pdf")), ["reminder_specs"] = reminded["reminder_specs"]!.DeepClone(),
            ["description"] = "**Confirm** the headline with Maria, then send the _final_ copy for review.",
        });
        Patch("Water the plants", new JsonObject { ["is_recurring"] = true });
        Patch("Draft launch announcement", new JsonObject { ["waiting_on"] = "Legal sign-off", ["attachments"] = new JsonArray(File("brief.pdf"), File("logo.png"), File("figures.xlsx")) });
        Patch("Send revised quote to the printer", new JsonObject { ["comments"] = new JsonArray(Comment("Dana", "They can do Thursday.", 20)) });

        var train = Find("Book train to the coast");
        var inserts = new List<Mutation> { TaskDependencies.Add(train.Id(), review.Id(), user, DateTimeOffset.UtcNow) };
        var child = MutationCapture.NewTask(user, review.Str("project_id"), host.Today.AddDays(1));
        child["title"] = "Proofread the footer"; child["parent_id"] = review.Id(); child["priority"] = 4; child["description"] = ""; child["child_order"] = 50;
        child["created_at"] = Wire.Instant(DateTimeOffset.UtcNow.AddMinutes(50));
        inserts.Add(new Mutation { Table = "tasks", RecordId = child.Id(), Method = Mutation.Post, Fields = child });
        var untitled = MutationCapture.NewTask(user, null, host.Today);
        untitled["title"] = ""; untitled["priority"] = 4; untitled["description"] = ""; untitled["child_order"] = 51;
        untitled["created_at"] = Wire.Instant(DateTimeOffset.UtcNow.AddMinutes(51));
        inserts.Add(new Mutation { Table = "tasks", RecordId = untitled.Id(), Method = Mutation.Post, Fields = untitled });
        host.CommitAsync(inserts).GetAwaiter().GetResult();
    }

    internal static (MainWindow Window, WorkspaceView Workspace, AppHost Host) Open(string section, Action<AppHost>? extra, double height = 860)
    {
        var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
        Fixtures.AddPlanning(host);
        Decorate(host);
        extra?.Invoke(host);
        host.Settings.Set(AppSettings.Section, section);
        FeatureRegistry.Register();
        var window = new MainWindow { Width = 1180, Height = height };
        window.Show();
        Pump();
        return (window, window.GetVisualDescendants().OfType<WorkspaceView>().First(), host);
    }

    static Views.Board.BoardView OpenBoard(Window window, WorkspaceView ws)
    {
        ws.Model.Navigate(ShellSection.Of(TaskScope.Today)); Pump();
        Shell.Commands.Find(c => c.Id == "view.layout.board")?.Run(); Pump();
        return window.GetVisualDescendants().OfType<Views.Board.BoardView>().First();
    }

    static void HoverCard(Window window, Views.Board.BoardView board, string title)
    {
        var card = board.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Tag is ValueTuple<JsonObject, Taskfold.Core.LayoutColumn> t && t.Item1.StrOr("title") == title);
        if (card is not null && card.TranslatePoint(new Point(card.Bounds.Width / 2, card.Bounds.Height / 2), window) is { } at) { window.MouseMove(at); Pump(); }
    }

    static TaskLine Line(WorkspaceView ws, string title) => ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == title);

    static void Select(WorkspaceView ws, string title)
    {
        var list = ws.FindControl<ListBox>("TaskList")!;
        list.SelectedItems?.Clear();
        list.SelectedItems?.Add(Line(ws, title));
        Pump();
    }

    static void Hover(Window window, WorkspaceView ws, string title)
    {
        var list = ws.FindControl<ListBox>("TaskList")!;
        if (list.ContainerFromItem(Line(ws, title)) is { } container && container.TranslatePoint(new Point(300, 12), window) is { } at) { window.MouseMove(at); Pump(); }
    }

    static void Pump() { for (var i = 0; i < 8; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); } }
}
