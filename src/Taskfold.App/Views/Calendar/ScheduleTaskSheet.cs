using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Calendar;

/// <summary>
/// "Schedule a task…" of the Day view (the Mac's planner scheduling sheet): pick an open task by searching its title or project, then give it a start,
/// fixed or floating, and an estimate, with the overlaps it would have. Opened from the Day header, from a click on an empty slot (at that time),
/// from an all-day chip and from a block's menu (for that task).
/// </summary>
public static class ScheduleTaskSheet
{
    /// <summary>Saves the chosen task's schedule columns; returns an error message to show in the sheet, or null when it was saved.</summary>
    public delegate Task<string?> Save(JsonObject task, JsonObject fields);

    /// <summary>Shows the sheet over the main window.</summary>
    public static Task ShowAsync(AppHost host, JsonObject? task, DateTimeOffset start, Save save)
    {
        var content = Build(host, task, start, save);
        return Shell.ShowDialogAsync(content, task is null ? "Schedule a task" : "Schedule task", 520, task is null ? 600 : 560);
    }

    /// <summary>The sheet's content: the chooser when no task is given, else (and after a choice) the form.</summary>
    public static Control Build(AppHost host, JsonObject? task, DateTimeOffset start, Save save)
    {
        var root = new Border { Tag = "scheduleTaskSheet" };
        void Close() => Shell.CloseDialog(root);
        void ShowForm(JsonObject chosen, DateTimeOffset from) => root.Child = Form(host, chosen, from, save, Close);
        // For a task already given the sheet starts from its own time (else the time asked for); a task picked from the list takes the time asked for.
        if (task is not null) { var live = host.Find("tasks", task.Id()) ?? task; ShowForm(live, TaskPlanning.Start(live, host.Zone) ?? start); }
        else root.Child = Chooser(host, start, picked => ShowForm(picked, start), Close);
        return root;
    }

    // ---- Step 1: choose a task ----

    static Control Chooser(AppHost host, DateTimeOffset start, Action<JsonObject> choose, Action close)
    {
        var limit = PlannerTaskCatalog.PageSize;
        var search = new TextBox { Watermark = "Find a task or project", Tag = "plannerTaskSearch" };
        AutomationProperties.SetName(search, "Search tasks to schedule");
        var list = new StackPanel { Spacing = 2 };
        var note = Ui.Text("For " + TimeFormat.DayAndTime(TimeZoneInfo.ConvertTime(start, host.Zone).DateTime, false), 12, "TextSecondary", null, false);
        note.Tag = "plannerTaskTargetTime";

        void Fill()
        {
            var page = PlannerTaskCatalog.Search(host.Rows("tasks"), host.Rows("projects"), host.Rows("sections"), search.Text ?? "", limit, host.Zone);
            list.Children.Clear();
            if (page.Total == 0)
            {
                var none = (search.Text ?? "").Trim().Length == 0;
                list.Children.Add(Ui.Text(none ? "No open tasks" : "No tasks found", 14, "TextPrimary", FontWeight.SemiBold, false).WithMargin(4, 16, 0, 0));
                list.Children.Add(Ui.Text(none ? "Add a task to start planning your day." : "Try another task or project name.", 12.5, "TextSecondary", null, false).WithMargin(4, 0, 0, 0));
                return;
            }
            foreach (var option in page.Options)
            {
                var texts = new StackPanel { Spacing = 1 };
                texts.Children.Add(Ui.Text(option.Title, 13.5, "TextPrimary", FontWeight.Medium));
                texts.Children.Add(Ui.Text(option.Location, 12, "TextSecondary"));
                texts.Children.Add(Ui.Text(option.Summary, 12, "TextSecondary"));
                var button = new Button { Content = texts, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(10, 7), Tag = "plannerChoose-" + option.Id };
                button.Classes.Add("ghost");
                AutomationProperties.SetName(button, option.Title);
                var id = option.Id;
                button.Click += (_, _) => { if (host.Find("tasks", id) is { } live) choose(live); };
                list.Children.Add(button);
            }
            if (page.Options.Count < page.Total)
            {
                list.Children.Add(Ui.Text($"Showing {page.Options.Count} of {page.Total} tasks", 12, "TextSecondary", null, false).WithMargin(10, 8, 0, 0));
                var more = new Button { Content = "Show more", Tag = "showMorePlannerTasks", HorizontalAlignment = HorizontalAlignment.Left };
                more.Classes.Add("link");
                more.Click += (_, _) => { limit += PlannerTaskCatalog.PageSize; Fill(); };
                list.Children.Add(more);
            }
        }
        search.TextChanged += (_, _) => { limit = PlannerTaskCatalog.PageSize; Fill(); };
        Fill();

        var cancel = new Button { Content = "Cancel", Tag = "cancelPlannerTaskSearch", Padding = new Thickness(16, 6), HorizontalAlignment = HorizontalAlignment.Right };
        cancel.Click += (_, _) => close();
        var dock = new DockPanel { Margin = new Thickness(24, 20, 24, 18) };
        var head = new StackPanel { Spacing = 8 };
        head.Children.Add(Ui.Text("Schedule a task", 18, "TextPrimary", FontWeight.SemiBold, false));
        head.Children.Add(search);
        head.Children.Add(note);
        DockPanel.SetDock(head, Dock.Top); dock.Children.Add(head);
        DockPanel.SetDock(cancel, Dock.Bottom); cancel.Margin = new Thickness(0, 12, 0, 0); dock.Children.Add(cancel);
        dock.Children.Add(new ScrollViewer { Content = list, Margin = new Thickness(-4, 8, -4, 0), VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        dock.KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; close(); } };
        dock.AttachedToVisualTree += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => search.Focus(), Avalonia.Threading.DispatcherPriority.Input);
        return dock;
    }

    // ---- Step 2: start, fixed time, estimate ----

    static Control Form(AppHost host, JsonObject task, DateTimeOffset start, Save save, Action close)
    {
        var zone = host.Zone;
        var initial = TimeZoneInfo.ConvertTime(start, zone);
        var date = new CalendarDatePicker { SelectedDate = initial.Date, HorizontalAlignment = HorizontalAlignment.Left, Tag = "plannerStartDate" };
        var time = new TimePicker { SelectedTime = initial.TimeOfDay, MinuteIncrement = 5, Tag = "plannerStartTime" };
        AutomationProperties.SetName(date, "Start date"); AutomationProperties.SetName(time, "Start time");
        var fixedTime = new CheckBox { Content = "Fixed time", IsChecked = task.StrOr("time_zone").Length > 0 || task.StrOr("due_time").Length == 0, Tag = "plannerFixedTime" };
        var fixedNote = Ui.Text("", 12, "TextSecondary", null, false); fixedNote.TextWrapping = TextWrapping.Wrap;
        var estimated = new CheckBox { Content = "Set an estimate", IsChecked = Row.DurationMinutes(task) is not null, Tag = "plannerHasEstimate" };
        var minutes = new TextBox { Text = Row.DurationMinutes(task)?.ToString() ?? "", Watermark = "Minutes", Width = 120, HorizontalAlignment = HorizontalAlignment.Left, Tag = "plannerEstimate" };
        AutomationProperties.SetName(minutes, "Minutes");
        var estimateNote = Ui.Text("", 12, "TextSecondary", null, false); estimateNote.TextWrapping = TextWrapping.Wrap;
        var estimateError = Ui.Text("", 12, "Crimson", null, false); estimateError.TextWrapping = TextWrapping.Wrap; estimateError.Tag = "plannerEstimateValidation";
        var overlaps = new StackPanel { Spacing = 2 };
        var error = Ui.Text("", 12.5, "Crimson", null, false); error.TextWrapping = TextWrapping.Wrap; error.Tag = "plannerScheduleError";
        var saveButton = new Button { Content = "Save", Padding = new Thickness(18, 6), IsDefault = true, Tag = "plannerSave" };
        saveButton.Classes.Add("primary");

        int? Estimate(out string? failure)
        {
            failure = null;
            if (estimated.IsChecked != true) return null;
            if (!int.TryParse((minutes.Text ?? "").Trim(), out var m) || m is < 1 or > 10080) { failure = "Choose an estimate between 1 minute and 7 days."; return null; }
            return m;
        }

        DateTimeOffset? Start()
        {
            if (date.SelectedDate is not { } d || time.SelectedTime is not { } t) return null;
            return TimeGridGeometry.InstantOf(DateOnly.FromDateTime(d), (int)t.TotalMinutes, zone);
        }

        void Refresh()
        {
            fixedNote.Text = fixedTime.IsChecked == true
                ? $"Keeps the same moment when you travel. Displayed in {zone.Id}."
                : "Keeps this clock time when you travel.";
            minutes.IsVisible = estimated.IsChecked == true;
            Estimate(out var failure);
            estimateError.Text = failure ?? ""; estimateError.IsVisible = failure is not null;
            estimateNote.Text = estimated.IsChecked == true ? "Choose 1–10,080 minutes. Resize the block to adjust later." : "The timeline shows an anchor. No time is reserved without an estimate.";
            saveButton.IsEnabled = failure is null && Start() is not null;
            overlaps.Children.Clear();
            if (Start() is { } s && failure is null)
            {
                var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(s, zone).DateTime);
                var clashes = TaskPlanner.Conflicts(task, s, Estimate(out _), host.Rows("tasks"), CalendarServices.Hub.PlannerEventsOn(day, zone), zone);
                if (clashes.Count > 0)
                {
                    overlaps.Children.Add(Ui.Text("Overlaps", 12, "TextSecondary", FontWeight.SemiBold, false));
                    foreach (var title in clashes) overlaps.Children.Add(Ui.Text(title, 12.5, "TextPrimary"));
                    overlaps.Children.Add(Ui.Text("You can keep these overlaps or choose another time.", 12, "TextSecondary", null, false));
                }
            }
        }
        date.SelectedDateChanged += (_, _) => Refresh();
        time.SelectedTimeChanged += (_, _) => Refresh();
        fixedTime.IsCheckedChanged += (_, _) => Refresh();
        estimated.IsCheckedChanged += (_, _) => Refresh();
        minutes.TextChanged += (_, _) => Refresh();
        Refresh();

        async Task Submit()
        {
            error.Text = "";
            var minutesValue = Estimate(out var failure);
            if (failure is not null) { error.Text = failure; return; }
            if (Start() is not { } s) { error.Text = "Choose a start."; return; }
            if (!PlannerBlockActions.TrySchedule(task, s, fixedTime.IsChecked == true, minutesValue, zone, out var fields, out var why)) { error.Text = why ?? "That time cannot be used."; return; }
            var current = host.Find("tasks", task.Id()) ?? task;
            // Nothing changed: close without writing.
            if (fields!.All(kv => Row.Eq(current.TryGetPropertyValue(kv.Key, out var now) ? now : null, kv.Value))) { close(); return; }
            var failureText = await save(current, fields!);
            if (failureText is null) close(); else error.Text = failureText;
        }
        saveButton.Click += async (_, _) => await Taskfold.App.Platform.UiGuard.Run(Submit, "ScheduleTask");
        var cancel = new Button { Content = "Cancel", Padding = new Thickness(16, 6), IsCancel = true };
        cancel.Click += (_, _) => close();

        var body = new StackPanel { Spacing = 10 };
        var title = new TextBlock { Text = Row.Title(task).Length == 0 ? "Untitled task" : Row.Title(task), Classes = { "inspectorTitle" }, TextWrapping = TextWrapping.Wrap };
        body.Children.Add(title);
        body.Children.Add(Section("Start"));
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { date, time } });
        body.Children.Add(fixedTime); body.Children.Add(fixedNote);
        body.Children.Add(Section("Estimate"));
        if (Row.Kind(task) == TaskKind.Heading) body.Children.Add(Ui.Text("Headings keep their date as context. Their estimates do not count toward capacity.", 12, "TextSecondary", null, false));
        body.Children.Add(estimated); body.Children.Add(minutes); body.Children.Add(estimateError); body.Children.Add(estimateNote);
        if (Row.Deadline(task) is { } deadline)
        {
            body.Children.Add(Section("Deadline"));
            body.Children.Add(Ui.Text(deadline.ToString("d MMM yyyy"), 12.5, "TextPrimary", null, false));
            body.Children.Add(Ui.Text("Scheduling keeps this deadline.", 12, "TextSecondary", null, false));
        }
        body.Children.Add(overlaps);
        body.Children.Add(error);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0), Children = { cancel, saveButton } };
        var dock = new DockPanel { Margin = new Thickness(24, 20, 24, 18) };
        DockPanel.SetDock(buttons, Dock.Bottom); dock.Children.Add(buttons);
        dock.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        dock.KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; close(); } };
        return dock;

        static TextBlock Section(string text) => Ui.Text(text, 12, "TextSecondary", FontWeight.SemiBold, false).WithMargin(0, 6, 0, 0);
    }
}
