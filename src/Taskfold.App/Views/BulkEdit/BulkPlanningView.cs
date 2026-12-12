using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;
using AvCalendar = Avalonia.Controls.Calendar;

namespace Taskfold.App.Views.BulkEdit;

/// <summary>
/// Edit deadlines / Edit estimates for the selected tasks (Mac: BulkTaskPlanningEditor). One choice (set or clear) is applied to
/// every selected task that differs, and the whole change is one undoable step. The logic is in <see cref="BulkPlanningModel"/>.
/// </summary>
public sealed class BulkPlanningView : UserControl
{
    readonly BulkPlanningField _field;
    readonly IReadOnlyList<JsonObject> _tasks;
    bool _clearing;
    DateTime _date;
    string _minutes;
    readonly AvCalendar _calendar = new() { SelectionMode = CalendarSelectionMode.SingleDate, HorizontalAlignment = HorizontalAlignment.Left };
    readonly TextBox _minutesBox = new() { Width = 110, HorizontalContentAlignment = HorizontalAlignment.Right, Watermark = "Minutes" };
    readonly StackPanel _input = new() { Spacing = 10 };
    readonly TextBlock _summary = Ui.Text("", "secondary");
    readonly TextBlock _problem = Ui.Text("", "note");
    readonly TextBlock _error = Ui.Text("", "note");
    readonly Button _apply;
    bool _busy;

    /// <summary>Creates the dialog for a snapshot of the selected tasks.</summary>
    public BulkPlanningView(BulkPlanningField field, IReadOnlyList<JsonObject> tasks, DateOnly today)
    {
        _field = field; _tasks = tasks;
        var shared = BulkPlanningModel.SharedDeadline(tasks) ?? today;
        _date = shared.ToDateTime(TimeOnly.MinValue);
        _minutes = (BulkPlanningModel.SharedMinutes(tasks) ?? BulkPlanningModel.DefaultMinutes).ToString();
        _minutesBox.Text = _minutes;
        _calendar.DisplayDate = _date; _calendar.SelectedDate = _date;
        _calendar.SelectedDatesChanged += (_, _) => { if (_calendar.SelectedDate is { } d) { _date = d; Refresh(); } };
        _minutesBox.TextChanged += (_, _) => { _minutes = _minutesBox.Text ?? ""; Refresh(); };
        _problem.Res(TextBlock.ForegroundProperty, "Crimson");
        _error.Res(TextBlock.ForegroundProperty, "Crimson");

        var deadline = field == BulkPlanningField.Deadline;
        var choice = Ui.Segmented(new[] { (deadline ? "Set deadline" : "Set estimate", "set"), (deadline ? "Clear deadlines" : "Clear estimates", "clear") }, "set", v => { _clearing = v == "clear"; _input.IsVisible = !_clearing; Refresh(); }, 140);
        choice.HorizontalAlignment = HorizontalAlignment.Left;
        if (deadline) _input.Children.Add(_calendar);
        else
        {
            var presets = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var preset in BulkPlanningModel.EstimatePresets)
                presets.Children.Add(Ui.Action(preset + " min", () => { _minutesBox.Text = preset.ToString(); }, "quiet"));
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { Ui.Text("Minutes", null, false), _minutesBox } };
            row.Children[0].VerticalAlignment = VerticalAlignment.Center;
            _input.Children.Add(row); _input.Children.Add(presets); _input.Children.Add(_problem);
        }

        var list = new StackPanel { Spacing = 10 };
        foreach (var task in tasks)
        {
            var item = new StackPanel { Spacing = 1 };
            item.Children.Add(new TextBlock { Text = task.StrOr("title"), FontWeight = FontWeight.Medium, TextWrapping = TextWrapping.Wrap });
            item.Children.Add(Ui.Text(BulkPlanningModel.CurrentValue(task, field), "note"));
            if (deadline) item.Children.Add(Ui.Text(BulkPlanningModel.Planned(task), "note"));
            list.Children.Add(item);
        }

        _apply = Ui.Action("Apply", () => _ = ApplyAsync(), "primary");
        _apply.IsDefault = true;
        var cancel = Ui.Action("Cancel", () => Shell.CloseDialog(this), "quiet");
        cancel.IsCancel = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, _apply } };

        var body = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                choice, _input, Ui.Note(BulkPlanningModel.Footnote(field)),
                Ui.Text("Selected tasks", "sectionHeader"), list,
                _summary, Ui.Note("Save this selection as one undoable step."), _error,
            },
        };
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(24, 22, 24, 18) };
        grid.Children.Add(Ui.Text(field.Title(), "inspectorTitle"));
        var scroll = new ScrollViewer { Content = body, Margin = new Thickness(0, 14, 0, 0), HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 1); grid.Children.Add(scroll);
        buttons.Margin = new Thickness(0, 14, 0, 0);
        Grid.SetRow(buttons, 2); grid.Children.Add(buttons);
        Content = grid;
        Refresh();
    }

    /// <summary>The choice as a column change, or null while it is not valid (a bad estimate).</summary>
    JsonObject? Fields()
    {
        try { return _field.Fields(_field == BulkPlanningField.Deadline ? Wire.Day(DateOnly.FromDateTime(_date)) : null, _minutes, _clearing); }
        catch (PlannerFailure) { return null; }
    }

    void Refresh()
    {
        var fields = Fields();
        var changed = fields is null ? 0 : BulkPlanningModel.ChangedCount(_tasks, fields);
        _problem.Text = !_clearing && _field == BulkPlanningField.Estimate ? BulkPlanningModel.MinutesProblem(_minutes) ?? "" : "";
        _problem.IsVisible = _problem.Text.Length > 0;
        _summary.Text = BulkPlanningModel.ChangeSummary(changed, _tasks.Count, fields is not null);
        _apply.IsEnabled = !_busy && fields is not null && changed > 0;
    }

    /// <summary>Applies the choice; true when it was saved (or nothing needed to change).</summary>
    internal async Task<bool> ApplyAsync()
    {
        _error.Text = ""; _error.IsVisible = false;
        if (_busy || Fields() is not { } fields) return false;
        var host = AppHost.Current;
        var current = _tasks.Select(t => host.Find("tasks", t.Id())).ToList();
        if (current.Any(t => t is null)) { Fail("This selection changed. Select the tasks again."); return false; }
        var changing = BulkPlanningModel.Changing(current!, fields);
        if (changing.Count == 0) { Shell.CloseDialog(this); return true; }
        // Shared tasks never save from this sheet: the selection goes to the review ("Review changes") and saves as one team batch.
        if (TaskActions.Current.ReviewSharedPatch(changing, fields, "Review changes", BulkPlanningModel.Label(_field, _clearing), () => { })) { Shell.CloseDialog(this); return true; }
        _busy = true; Refresh();
        var ok = await TaskActions.Current.PatchAsync(changing, fields, BulkPlanningModel.Label(_field, _clearing));
        _busy = false;
        if (ok) Shell.CloseDialog(this); else { Fail("The selected tasks could not be saved. Try again."); Refresh(); }
        return ok;
    }

    void Fail(string text) { _error.Text = text; _error.IsVisible = true; }

    // Test and preview access.
    internal Button ApplyButton => _apply;
    internal TextBox MinutesBox => _minutesBox;
    internal AvCalendar DeadlineCalendar => _calendar;
    internal string SummaryText => _summary.Text ?? "";
    internal void SetClearing(bool clearing) { _clearing = clearing; _input.IsVisible = !clearing; Refresh(); }
}
