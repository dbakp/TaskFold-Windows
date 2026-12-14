using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;
using Taskfold.Core;

namespace Taskfold.App.Views;

/// <summary>What a view adds to, or changes in, the shared task menu.</summary>
public sealed class TaskMenuOptions
{
    /// <summary>Opens a task (default: the workspace's popover).</summary>
    public Action<string>? Open { get; init; }
    /// <summary>"list" shows the list's shortcuts next to the items, "card" only Enter and Space; null shows none.</summary>
    public string? Keys { get; init; }
    /// <summary>Whether the view the menu belongs to is the Someday list (the item then brings tasks back).</summary>
    public bool? InSomeday { get; init; }
    /// <summary>Items a view adds after "Edit estimates…" (move to section, This Evening…).</summary>
    public Func<IEnumerable<object>>? Planning { get; init; }
    /// <summary>Items a view adds after "Duplicate" (move up and down, templates, commands…). Only for a single task.</summary>
    public Func<IEnumerable<object>>? Arrange { get; init; }
    /// <summary>Opens the batch editor for the selected tasks; when set, a menu for several tasks starts with "Edit N tasks…" (the Mac's item).</summary>
    public Action? EditBatch { get; init; }
    /// <summary>Adds a subtask under the clicked task; null leaves the item out.</summary>
    public Action<JsonObject>? AddSubtask { get; init; }
    /// <summary>Called before an action runs (the list remembers its place).</summary>
    public Action? Before { get; init; }
}

/// <summary>
/// The one right-click menu of a task, used by the list, the board, the calendar (day, week and month cells, the time grid, the day panel)
/// and the finder, so every view offers the same core actions: open, complete, schedule, priority, move, duplicate and delete.
/// </summary>
public static class TaskMenu
{
    /// <summary>Builds the menu for <paramref name="tasks"/> (the clicked one is <paramref name="clicked"/>).</summary>
    public static ContextMenu Build(AppHost host, IReadOnlyList<JsonObject> tasks, JsonObject clicked, Visual? anchor, TaskMenuOptions? options = null)
    {
        // The records as they are now (the menu may have been built from an older copy of the row).
        tasks = tasks.Select(t => host.Find("tasks", t.Id()) ?? t).ToList();
        clicked = host.Find("tasks", clicked.Id()) ?? clicked;
        var o = options ?? new TaskMenuOptions();
        var actions = TaskActions.Current;
        var today = host.Today;
        var single = tasks.Count == 1;
        var full = o.Keys == "list";
        var any = o.Keys is not null;
        var menu = new ContextMenu();

        MenuItem Item(string title, Symbol? symbol, Func<Task> run, string? gesture = null, bool enabled = true)
        {
            var item = new MenuItem
            {
                Header = title, IsEnabled = enabled,
                InputGesture = gesture is null ? null : Shell.ParseGesture(gesture),
                Command = new Relay(async () => await Taskfold.App.Platform.UiGuard.Run(() => { o.Before?.Invoke(); return run(); }, "TaskMenu")),
            };
            if (symbol is { } s) item.Icon = new SymbolIcon { Symbol = s, FontSize = 14 };
            return item;
        }
        static Task Done() => Task.CompletedTask;
        // "This weekend" / "Next week" follow Settings, Planning, Date words; disabled while the saved words are unsupported (as on the Mac).
        MenuItem DateWordItem(string title, string phrase)
        {
            var day = actions.DateWordDay(phrase);
            return Item(title, null, () => actions.ScheduleAsync(tasks, day), null, day is not null);
        }

        var done = tasks.All(t => t.Bool("completed"));   // what Complete will do: reopen only when every selected task is done
        var open = o.Open ?? (id => Shell.OpenTask?.Invoke(id));
        if (!single && o.EditBatch is { } editBatch) menu.Items.Add(Item($"Edit {tasks.Count} tasks…", Symbol.Edit, () => { editBatch(); return Done(); }, any ? "Enter" : null));
        else menu.Items.Add(Item("Open", Symbol.Open, () => { open(clicked.Id()); return Done(); }, any ? "Enter" : null, single));
        if (single) menu.Items.Add(Item("Open in a window", Symbol.WindowNew, () =>
        {
            if (DetailHooks.OpenTaskId?.Invoke() is { } shown && string.Equals(shown, clicked.Id(), StringComparison.OrdinalIgnoreCase)) DetailHooks.CloseInspector?.Invoke();
            DetailWindow.Open(clicked.Id());
            return Done();
        }));
        menu.Items.Add(Item(done ? "Mark as not done" : "Complete", done ? Symbol.ArrowUndo : Symbol.CheckmarkCircle, () => actions.CompleteSelectionAsync(tasks), any ? "Space" : null));
        menu.Items.Add(new Separator());

        var inSomeday = o.InSomeday ?? tasks.All(t => TaskLists.SomedayListed(host.Rows("view_orders"), host.UserId).Contains(t.Id()));
        var schedule = new MenuItem { Header = "Schedule", Icon = new SymbolIcon { Symbol = Symbol.Calendar, FontSize = 14 } };
        foreach (var sub in new object[]
        {
            Item("Today", Symbol.CalendarToday, () => actions.ScheduleAsync(tasks, today), full ? "Ctrl+T" : null),
            Item("Tomorrow", Symbol.CalendarArrowRight, () => actions.ScheduleAsync(tasks, today.AddDays(1))),
            DateWordItem("This weekend", "this weekend"),
            DateWordItem("Next week", "next week"),
            Item("Pick a date…", Symbol.CalendarSearch, () => { PickDate(anchor, tasks, clicked, actions); return Done(); }),
            new Separator(),
            Item("No date", Symbol.CalendarCancel, () => actions.ScheduleAsync(tasks, null)),
            Item(inSomeday ? "Bring back from Someday" : "Someday", Symbol.Clock, () => actions.SomedayAsync(tasks, !inSomeday)),
        }) schedule.Items.Add(sub);
        menu.Items.Add(schedule);

        var priority = new MenuItem { Header = "Priority", Icon = new SymbolIcon { Symbol = Symbol.Flag, FontSize = 14 } };
        var current = clicked.Int("priority");
        for (var p = 1; p <= 4; p++)
        {
            var level = p;
            var item = Item(p == 4 ? "None" : "Priority " + p, null, () => actions.PriorityAsync(tasks, level), full ? "Ctrl+" + p : null);
            if (single && current == p) item.Icon = new SymbolIcon { Symbol = Symbol.Checkmark, FontSize = 14 };
            priority.Items.Add(item);
        }
        menu.Items.Add(priority);

        var move = new MenuItem { Header = "Move to", Icon = new SymbolIcon { Symbol = Symbol.Folder, FontSize = 14 } };
        var here = clicked.Str("project_id") ?? "";
        MenuItem Dest(string name, string? id)
        {
            var item = Item(name, null, () => actions.MoveAsync(tasks, id));
            if (single && string.Equals(id ?? "", here, StringComparison.OrdinalIgnoreCase)) item.Icon = new SymbolIcon { Symbol = Symbol.Checkmark, FontSize = 14 };
            return item;
        }
        move.Items.Add(Dest("Inbox", null));
        foreach (var p in OrganizationOrder.Sorted(host.Rows("projects").Where(p => !p.Bool("is_archived")))) move.Items.Add(Dest(p.StrOr("name"), p.Id()));
        menu.Items.Add(move);

        menu.Items.Add(Item("Edit deadlines…", Symbol.CalendarClock, () => Features.PlanningFeature.EditAsync(BulkPlanningField.Deadline, tasks), full ? "Ctrl+Alt+Shift+D" : null));
        menu.Items.Add(Item("Edit estimates…", Symbol.Timer, () => Features.PlanningFeature.EditAsync(BulkPlanningField.Estimate, tasks)));
        if (o.Planning?.Invoke() is { } planning) foreach (var extra in planning) menu.Items.Add(extra);
        menu.Items.Add(new Separator());

        if (single)
        {
            if (o.AddSubtask is { } add) menu.Items.Add(Item("Add subtask", Symbol.Add, () => { add(clicked); return Done(); }));
            if (Daily.DailyServices.HabitTracked(host, clicked) is { } tracked)
                menu.Items.Add(Item(tracked ? "Stop tracking as habit" : "Track as habit", Symbol.ArrowSync, () => Daily.DailyServices.SetHabitAsync(host, clicked, !tracked)));
            menu.Items.Add(Item("Duplicate", Symbol.Copy, () => actions.DuplicateAsync(clicked), full ? "Ctrl+D" : null));
            if (o.Arrange?.Invoke() is { } arrange) foreach (var extra in arrange) menu.Items.Add(extra);
            menu.Items.Add(Item("Copy title", Symbol.TextCaseTitle, async () =>
            {
                if (await CopyAsync(anchor, clicked.StrOr("title"))) Shell.Toast?.Invoke("Copied title");
            }));
            // A taskfold://task/<id>?account=<account> link, the Mac's format; opening it (the registered scheme) shows this task.
            menu.Items.Add(Item("Copy link", Symbol.Link, async () =>
            {
                if (await CopyAsync(anchor, TaskfoldLink.ForTask(clicked.Id(), host.UserId))) Shell.Toast?.Invoke("Link copied");
                else Shell.Toast?.Invoke("Couldn’t copy the link");
            }));
            menu.Items.Add(new Separator());
        }

        if (actions.HasShared(tasks))
        {
            menu.Items.Add(Item(single ? "Complete shared task…" : "Complete shared tasks…", null, () => { actions.ReviewSharedCompletion(tasks); return Done(); }));
            menu.Items.Add(Item(single ? "Assign shared task…" : "Assign shared tasks…", Symbol.PersonAdd, () => { actions.AssignShared(tasks); return Done(); }));
        }
        var delete = Item(single ? "Delete" : $"Delete {tasks.Count} tasks", Symbol.Delete, () => actions.ReviewSharedDelete(tasks) ? Done() : actions.DeleteAsync(tasks), any ? "Delete" : null);
        if (Application.Current is { } app && app.TryGetResource("Crimson", app.ActualThemeVariant, out var crimson) && crimson is IBrush red) delete.Foreground = red;
        menu.Items.Add(delete);
        return menu;
    }

    /// <summary>
    /// Gives <paramref name="control"/> the shared menu for one task. The items are built each time the menu opens, so they always match the
    /// task as it is then. <paramref name="options"/> may be null.
    /// </summary>
    public static ContextMenu Attach(Control control, AppHost host, JsonObject task, Func<TaskMenuOptions?>? options = null)
    {
        var menu = new ContextMenu();
        void Refill()
        {
            var current = host.Find("tasks", task.Id()) ?? task;   // re-read when the menu opens, so Complete / Mark as not done match now
            var built = Build(host, [current], current, control, options?.Invoke());
            menu.Items.Clear();
            foreach (var item in built.Items.Cast<object>().ToList()) { built.Items.Remove(item); menu.Items.Add(item); }
        }
        menu.Tag = (Action)Refill;
        menu.Opening += (_, _) => Refill();
        control.ContextMenu = menu;
        return menu;
    }

    /// <summary>Builds the items of a menu made by <see cref="Attach"/> now (it does so itself when it opens; the self test reads it unopened).</summary>
    internal static ContextMenu Refresh(ContextMenu menu) { (menu.Tag as Action)?.Invoke(); return menu; }

    /// <summary>The next <paramref name="day"/> after <paramref name="today"/> (a week on when today is that day).</summary>
    internal static DateOnly Coming(DateOnly today, DayOfWeek day)
    {
        var ahead = ((int)day - (int)today.DayOfWeek + 7) % 7;
        return today.AddDays(ahead == 0 ? 7 : ahead);
    }

    /// <summary>
    /// Puts text on the clipboard of the anchor's window, else of the main window. True only when it was copied, so a toast never
    /// says "copied" over a clipboard that still holds something else.
    /// </summary>
    internal static async System.Threading.Tasks.Task<bool> CopyAsync(Visual? anchor, string text)
    {
        var top = anchor is not null ? TopLevel.GetTopLevel(anchor) : null;
        top ??= (Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (top?.Clipboard is not { } clipboard) return false;
        try { await clipboard.SetTextAsync(text); return true; }
        catch (Exception) { return false; }
    }

    /// <summary>"Pick a date…": a small calendar under the row; choosing a day plans the tasks for it.</summary>
    static void PickDate(Visual? anchor, IReadOnlyList<JsonObject> tasks, JsonObject clicked, TaskActions actions)
    {
        if (anchor is not Control target) return;
        var calendar = new Avalonia.Controls.Calendar { SelectionMode = CalendarSelectionMode.SingleDate };
        if (Wire.ParseDay(clicked.Str("due_date")) is { } due) { calendar.SelectedDate = due.ToDateTime(TimeOnly.MinValue); calendar.DisplayDate = calendar.SelectedDate.Value; }
        var flyout = new Flyout { Content = calendar, Placement = PlacementMode.Bottom };
        calendar.SelectedDatesChanged += async (_, _) => await Taskfold.App.Platform.UiGuard.Run(async () =>
        {
            if (calendar.SelectedDate is not { } picked) return;
            flyout.Hide();
            await actions.ScheduleAsync(tasks, DateOnly.FromDateTime(picked));
        }, "DatePick");
        flyout.ShowAt(target);
    }
}
