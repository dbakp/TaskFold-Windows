using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;
using AvCalendar = Avalonia.Controls.Calendar;

namespace Taskfold.App.Views.BulkEdit;

/// <summary>
/// Several tasks at once (the Mac's BatchTaskEditor): "N tasks", what they share or "Mixed", a picker for When, Deadline, Priority, Project and Tags,
/// and Complete, Duplicate and Delete. It is the content of the task card when several rows are selected and Enter (or Ctrl+E, or a double-click) is pressed.
/// Every choice goes through <see cref="TaskActions"/>, so each is one undoable step for all the tasks. The logic that decides what a row says is
/// <see cref="BatchEditModel"/>.
/// </summary>
public sealed class BatchEditor : UserControl
{
    const double LabelColumn = 84;
    readonly AppHost _host;
    readonly IReadOnlyList<string> _ids;
    readonly Action _close;
    readonly Dictionary<string, (Button Row, TextBlock Value)> _rows = new();
    bool _queued;

    public BatchEditor(AppHost host, IReadOnlyList<string> ids, Action close)
    {
        _host = host; _ids = ids; _close = close;
        Build();
        AttachedToVisualTree += (_, _) => _host.DataChanged += OnDataChanged;
        DetachedFromVisualTree += (_, _) => _host.DataChanged -= OnDataChanged;
    }

    /// <summary>The selected tasks as they are now, in the order they were selected.</summary>
    internal List<JsonObject> Tasks => _ids.Select(id => _host.Find("tasks", id)).OfType<JsonObject>().ToList();

    void OnDataChanged()
    {
        if (_queued) return;
        _queued = true;
        Dispatcher.UIThread.Post(() => { _queued = false; Build(); }, DispatcherPriority.Background);
    }

    string Day(DateOnly day) => ShellModel.ShortDay(day, _host.Today);

    // ---- What the rows say ----

    /// <summary>The text a row shows ("Mixed  · Today, Tomorrow", "P1", "None"); the self test reads it.</summary>
    internal string RowText(string label) => !_rows.TryGetValue(label, out var row) ? "" : row.Value.Text ?? string.Concat(row.Value.Inlines?.OfType<Run>().Select(r => r.Text) ?? []);

    /// <summary>The row buttons by label (When, Deadline, Priority, Project, Tags).</summary>
    internal Button? RowButton(string label) => _rows.TryGetValue(label, out var row) ? row.Row : null;

    BatchSummary When(List<JsonObject> tasks) => BatchEditModel.When(tasks, Day);
    BatchSummary Deadline(List<JsonObject> tasks) => BatchEditModel.Deadline(tasks, Day);

    // ---- Layout ----

    void Build()
    {
        _rows.Clear();
        var tasks = Tasks;
        if (tasks.Count == 0) { _close(); return; }
        var body = new StackPanel { Spacing = 12, Margin = new Thickness(16, 14, 16, 12) };
        body.Children.Add(Header(tasks));
        body.Children.Add(new Border { Height = 1 }.Res(Border.BackgroundProperty, "Separator"));
        var rows = new StackPanel { Spacing = 0 };
        rows.Children.Add(Row("When", ValueOf(When(tasks)), WhenMenu, picker: true));
        rows.Children.Add(Row("Deadline", ValueOf(Deadline(tasks)), null));
        rows.Children.Add(Row("Priority", PriorityValue(tasks), PriorityMenu));
        rows.Children.Add(Row("Project", ProjectValue(tasks), ProjectMenu));
        rows.Children.Add(Row("Tags", TagsValue(tasks), TagsMenu));
        body.Children.Add(rows);
        var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        grid.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Content = body });
        var footer = Footer(tasks);
        Grid.SetRow(footer, 1);
        grid.Children.Add(footer);
        Content = grid;
        Avalonia.Automation.AutomationProperties.SetName(this, Title(tasks.Count));
    }

    static string Title(int count) => BatchEditModel.Title(count);

    Control Header(List<JsonObject> tasks)
    {
        var stack = new StackPanel { Spacing = 8 };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        title.Children.Add(new SymbolIcon { Symbol = Symbol.TaskList, FontSize = 18, VerticalAlignment = VerticalAlignment.Center }.Res(SymbolIcon.ForegroundProperty, "TextSecondary"));
        title.Children.Add(new TextBlock { Text = Title(tasks.Count), Classes = { "inspectorTitle" }, VerticalAlignment = VerticalAlignment.Center, Name = "BatchTitle" });
        stack.Children.Add(title);
        var projects = _host.Rows("projects");
        var list = new StackPanel { Spacing = 3 };
        foreach (var task in tasks.Take(3))
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            var project = projects.FirstOrDefault(p => string.Equals(p.Id(), task.StrOr("project_id"), StringComparison.OrdinalIgnoreCase));
            line.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = ShellModel.ProjectBrush(project), VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(new TextBlock { Text = task.StrOr("title").Length == 0 ? "Untitled task" : task.StrOr("title"), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 }.Res(TextBlock.ForegroundProperty, "TextSecondary"));
            list.Children.Add(line);
        }
        if (tasks.Count > 3) list.Children.Add(new TextBlock { Text = "and " + (tasks.Count - 3) + " more", FontSize = 12 }.Res(TextBlock.ForegroundProperty, "TextSecondary"));
        stack.Children.Add(list);
        return stack;
    }

    // ---- Rows ----

    /// <summary>The secondary ink a little lighter, for the hint after "Mixed" and the counts after a label.</summary>
    static IBrush? Dim() => Ui.Brush("TextSecondary") is ISolidColorBrush b ? new SolidColorBrush(b.Color, 0.7) : Ui.Brush("TextSecondary");

    TextBlock ValueOf(BatchSummary summary)
    {
        var text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
        if (summary.IsMixed)
        {
            text.Inlines = new InlineCollection { new Run("Mixed") };
            if (summary.Hint.Length > 0) text.Inlines.Add(new Run("  · " + summary.Hint) { Foreground = Dim() });
            text.Res(TextBlock.ForegroundProperty, "TextSecondary");
        }
        else if (summary.IsNone) { text.Text = "None"; text.Res(TextBlock.ForegroundProperty, "TextSecondary"); text.Opacity = 0.7; }
        else { text.Text = summary.Value; text.Res(TextBlock.ForegroundProperty, "TextPrimary"); }
        return text;
    }

    Control Row(string label, TextBlock value, Func<List<JsonObject>, ContextMenu>? menu, bool picker = false)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(LabelColumn + ",*,Auto"), MinHeight = 32, Background = Brushes.Transparent };
        grid.Children.Add(new TextBlock { Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center }.Res(TextBlock.ForegroundProperty, "TextSecondary"));
        Grid.SetColumn(value, 1); grid.Children.Add(value);
        var chevron = new SymbolIcon { Symbol = Symbol.ChevronRight, FontSize = 12, VerticalAlignment = VerticalAlignment.Center }.Res(SymbolIcon.ForegroundProperty, "TextSecondary");
        Grid.SetColumn(chevron, 2); grid.Children.Add(chevron);
        var button = new Button { Content = grid, Classes = { "ghost" }, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(0), Name = "Batch" + label };
        Avalonia.Automation.AutomationProperties.SetName(button, label + ", " + value.Text);
        button.Click += (_, _) =>
        {
            if (label == "Deadline") { _close(); _ = Features.PlanningFeature.EditAsync(BulkPlanningField.Deadline, Tasks); return; }
            if (menu is not null && !MenuToggle.Swallow(button)) MenuToggle.Open(button, menu(Tasks));
        };
        _rows[label] = (button, value);
        return button;
    }

    TextBlock PriorityValue(List<JsonObject> tasks)
    {
        var summary = BatchEditModel.Priority(tasks);
        var value = ValueOf(summary);
        if (!summary.IsMixed && summary.Value == "P1") { value.Res(TextBlock.ForegroundProperty, "Crimson"); value.FontWeight = FontWeight.SemiBold; }
        return value;
    }

    TextBlock ProjectValue(List<JsonObject> tasks)
    {
        var ids = BatchEditModel.Projects(tasks);
        if (ids.Count != 1) return ValueOf(new BatchSummary(true, "", ""));
        var project = ids[0].Length == 0 ? null : _host.Find("projects", ids[0]);
        return ValueOf(new BatchSummary(false, project?.StrOr("name") ?? "Inbox", ""));
    }

    TextBlock TagsValue(List<JsonObject> tasks)
    {
        var labels = _host.Rows("labels");
        var info = BatchEditModel.Labels(tasks, labels.Select(l => l.Id()));
        string Name(string id) => labels.FirstOrDefault(l => string.Equals(l.Id(), id, StringComparison.OrdinalIgnoreCase))?.StrOr("name") ?? id;
        if (info.Shared.Count == 0 && info.Partial.Count == 0) return ValueOf(new BatchSummary(false, "", ""));
        var text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1, FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Inlines = new InlineCollection() };
        text.Res(TextBlock.ForegroundProperty, "TextPrimary");
        text.Inlines.Add(new Run(string.Join(", ", info.Shared.Select(Name))));
        foreach (var (id, count) in info.Partial.Take(2))
        {
            text.Inlines.Add(new Run((text.Inlines.Count > 1 || info.Shared.Count > 0 ? "  " : "") + Name(id)) { Foreground = Ui.Brush("TextSecondary") });
            text.Inlines.Add(new Run(" on " + count + " of " + tasks.Count) { Foreground = Dim() });
        }
        return text;
    }

    // ---- Pickers (each applies to every task as one undoable step) ----

    MenuItem Item(string title, Func<Task> run, Symbol? check = null)
    {
        var item = new MenuItem { Header = title, Command = new Relay(async () => await Taskfold.App.Platform.UiGuard.Run(run, "BatchEditorMenu")) };
        if (check is { } symbol) item.Icon = new SymbolIcon { Symbol = symbol, FontSize = 14 };
        return item;
    }

    /// <summary>Today, Tomorrow, This weekend, Next week, Pick a date and No date.</summary>
    internal ContextMenu WhenMenu(List<JsonObject> tasks)
    {
        var actions = TaskActions.Current;
        var today = _host.Today;
        var menu = new ContextMenu();
        menu.Items.Add(Item("Today", () => actions.ScheduleAsync(tasks, today)));
        menu.Items.Add(Item("Tomorrow", () => actions.ScheduleAsync(tasks, today.AddDays(1))));
        menu.Items.Add(Item("This weekend", () => actions.ScheduleAsync(tasks, RowDatePopover.DateWord("this weekend", today, DayOfWeek.Saturday))));
        menu.Items.Add(Item("Next week", () => actions.ScheduleAsync(tasks, RowDatePopover.DateWord("next week", today, DayOfWeek.Monday))));
        menu.Items.Add(Item("Pick a date…", () => { PickDate(tasks); return Task.CompletedTask; }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("No date", () => actions.ScheduleAsync(tasks, null)));
        return menu;
    }

    void PickDate(List<JsonObject> tasks)
    {
        if (!_rows.TryGetValue("When", out var row)) return;
        var calendar = new AvCalendar { SelectionMode = CalendarSelectionMode.SingleDate };
        var flyout = new Flyout { Content = calendar, Placement = PlacementMode.Bottom };
        calendar.SelectedDatesChanged += async (_, _) => await Taskfold.App.Platform.UiGuard.Run(async () =>
        {
            if (calendar.SelectedDate is not { } picked) return;
            flyout.Hide();
            await TaskActions.Current.ScheduleAsync(tasks, DateOnly.FromDateTime(picked));
        }, "DatePick");
        flyout.ShowAt(row.Row);
    }

    /// <summary>Priority 1 to 3 and None.</summary>
    internal ContextMenu PriorityMenu(List<JsonObject> tasks)
    {
        var menu = new ContextMenu();
        var shared = tasks.Select(t => t.Int("priority")).Distinct().ToList();
        for (var p = 1; p <= 4; p++)
        {
            var level = p;
            menu.Items.Add(Item(p == 4 ? "None" : "Priority " + p, () => TaskActions.Current.PriorityAsync(tasks, level), shared is [var only] && only == p ? Symbol.Checkmark : null));
        }
        return menu;
    }

    /// <summary>The Inbox and every project that is not archived.</summary>
    internal ContextMenu ProjectMenu(List<JsonObject> tasks)
    {
        var menu = new ContextMenu();
        var here = BatchEditModel.Projects(tasks);
        Symbol? Mark(string id) => here is [var only] && string.Equals(only, id, StringComparison.OrdinalIgnoreCase) ? Symbol.Checkmark : null;
        menu.Items.Add(Item("Inbox", () => TaskActions.Current.MoveAsync(tasks, null), Mark("")));
        foreach (var project in OrganizationOrder.Sorted(_host.Rows("projects").Where(p => !p.Bool("is_archived"))))
        {
            var id = project.Id();
            menu.Items.Add(Item(project.StrOr("name"), () => TaskActions.Current.MoveAsync(tasks, id), Mark(id)));
        }
        return menu;
    }

    /// <summary>"Add #x to all" for a label some tasks lack, "Remove #x from all" for one every task has.</summary>
    internal ContextMenu TagsMenu(List<JsonObject> tasks)
    {
        var menu = new ContextMenu();
        var labels = OrganizationOrder.Sorted(_host.Rows("labels")).ToList();
        if (labels.Count == 0) { menu.Items.Add(new MenuItem { Header = "No labels yet", IsEnabled = false }); return menu; }
        var info = BatchEditModel.Labels(tasks, labels.Select(l => l.Id()));
        foreach (var label in labels)
        {
            var id = label.Id(); var name = label.StrOr("name");
            var everyone = info.Shared.Contains(id, StringComparer.OrdinalIgnoreCase);
            menu.Items.Add(Item(everyone ? "Remove “" + name + "” from all" : "Add “" + name + "” to all", () => SetLabelAsync(tasks, id, name, !everyone), everyone ? Symbol.Subtract : Symbol.Add));
        }
        return menu;
    }

    /// <summary>Adds or removes one label on every task, as one undoable step.</summary>
    internal Task<bool> SetLabelAsync(List<JsonObject> tasks, string labelId, string name, bool on)
    {
        var edits = new List<RowEdit>();
        foreach (var task in tasks) if (BatchEditModel.LabelPatch(task, labelId, on) is { } patch) edits.Add(RowEdit.Patch(task, patch));
        return TaskActions.Current.RunUndoableAsync(edits, BatchEditModel.LabelSummary(name, on, tasks.Count));
    }

    // ---- Footer ----

    Control Footer(List<JsonObject> tasks)
    {
        var reopen = tasks.All(t => t.Bool("completed"));
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), Margin = new Thickness(16, 8, 16, 10) };
        var complete = Ui.Action((reopen ? "Reopen " : "Complete ") + tasks.Count, () => _ = ToggleAsync(), "primary");
        complete.Name = "BatchComplete";
        var duplicate = Ui.Action("Duplicate", () => _ = TaskActions.Current.DuplicateAsync(Tasks), "quiet", icon: Symbol.Copy);
        duplicate.Name = "BatchDuplicate"; duplicate.Margin = new Thickness(8, 0, 0, 0);
        var delete = Ui.Action("", () => _ = DeleteAsync(), "ghost", icon: Symbol.Delete);
        delete.Name = "BatchDelete";
        if (delete.Content is StackPanel inner && inner.Children.OfType<SymbolIcon>().FirstOrDefault() is { } icon) { inner.Children.Remove(inner.Children.OfType<TextBlock>().First()); icon.Res(SymbolIcon.ForegroundProperty, "Crimson"); }
        ToolTip.SetTip(delete, "Delete " + tasks.Count + " tasks");
        Avalonia.Automation.AutomationProperties.SetName(delete, "Delete " + tasks.Count + " tasks");
        Grid.SetColumn(duplicate, 1); Grid.SetColumn(delete, 3);
        bar.Children.Add(complete); bar.Children.Add(duplicate); bar.Children.Add(delete);
        return new Border { Child = bar, BorderThickness = new Thickness(0, 1, 0, 0) }.Res(Border.BorderBrushProperty, "Separator");
    }

    /// <summary>Complete all (or reopen all when they are all done).</summary>
    internal async Task ToggleAsync()
    {
        await TaskActions.Current.CompleteSelectionAsync(Tasks);
    }

    internal async Task DeleteAsync()
    {
        var tasks = Tasks;
        if (TaskActions.Current.ReviewSharedDelete(tasks)) { _close(); return; }
        _close();
        await TaskActions.Current.DeleteAsync(tasks);
    }
}
