using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using FluentIcons.Avalonia;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

using Weight = Avalonia.Media.FontWeight;
using AvCalendar = Avalonia.Controls.Calendar;

namespace Taskfold.App.Views.Detail;

public sealed partial class TaskDetailView
{
    static readonly string[] Frequencies = ["daily", "weekly", "monthly", "yearly", "custom"];
    static readonly string[] FrequencyNames = ["Daily", "Weekly", "Monthly", "Yearly", "Custom days"];
    static readonly string[] MonthNames = CultureInfo.InvariantCulture.DateTimeFormat.MonthNames.Take(12).ToArray();
    static readonly string[] DayNames = CultureInfo.InvariantCulture.DateTimeFormat.DayNames;

    void Repeat(JsonObject fields, string label = "Updated repeat") => _ = Actions.PatchAsync(Task!, fields, label);

    ToggleButton Choice(string text, bool on, Action<bool> changed, double width = 36)
    {
        var button = new ToggleButton { Content = text, IsChecked = on, Width = width, Padding = new Thickness(0, 5), HorizontalContentAlignment = HorizontalAlignment.Center, FontSize = 12 };
        button.IsCheckedChanged += (_, _) => changed(button.IsChecked == true);
        return button;
    }

    // ---- Repeat editor (writes is_recurring / recurrence_pattern like the Mac RecurrenceFields) ----

    Control RepeatEditor(JsonObject task) => RepeatFields.Build(task, () => Task ?? task, (fields, label) => Repeat(fields, label), Today, Host.ZoneId,
        Team.IsTeam ? null : Daily.DailyServices.HabitTracked(Host, Task ?? task), on => _ = Daily.DailyServices.SetHabitAsync(Host, Task ?? task, on));

    // ---- Reminders ----

    Control ReminderEditor(JsonObject task, List<ReminderSpec> specs)
    {
        var panel = K.Stack(6);
        var hasPlan = Row.Due(task) is not null;
        var rows = ReminderRows.Describe(task, Host.Zone, DateTimeOffset.Now);

        // "At planned time" is the built-in row: a switch, like the Mac's.
        var planned = rows.FirstOrDefault(r => r.Kind == ReminderRowKind.Planned);
        var plannedOn = ReminderSpec.PlannedEnabled(task);
        var plannedEditable = planned is null ? ReminderSpec.Rows(task).Count < ReminderSpec.Maximum : planned.Spec?.LocallyEditable == true;
        var toggle = new ToggleSwitch { IsChecked = plannedOn, IsEnabled = plannedEditable, OnContent = null, OffContent = null };
        toggle.IsCheckedChanged += (_, _) =>
        {
            var current = Task ?? task;
            if (toggle.IsChecked == ReminderSpec.PlannedEnabled(current)) return;
            var copy = current.Clone();
            if (!ReminderSpec.SetPlanned(toggle.IsChecked == true, copy)) { Shell.Toast?.Invoke("Another reminder is already enabled at planned time. Turn it off or delete it first."); return; }
            _ = Actions.PatchAsync(current, new JsonObject { ["reminder_specs"] = copy["reminder_specs"]?.DeepClone() }, toggle.IsChecked == true ? "Turned on planned-time reminder" : "Turned off planned-time reminder");
        };
        panel.Children.Add(K.Split(K.Text("At planned time"), toggle));
        panel.Children.Add(K.Text(!hasPlan ? "Choose a planned date to activate reminders relative to the task. Fixed-date and repeating reminders work without one."
            : task.StrOr("due_time").Length == 0 ? "With a date but no time, the planned reminder is at 8:00 AM in this device’s time zone."
            : "Before and after reminders move with the task’s planned time.", "meta", "TextSecondary"));

        var custom = rows.Where(r => r.Kind != ReminderRowKind.Planned).ToList();
        if (custom.Count > 0) panel.Children.Add(K.Text("Custom reminders", "meta", "TextSecondary", Weight.SemiBold));
        foreach (var row in custom) panel.Children.Add(ReminderLine(task, row));
        var add = K.Btn("Add reminder", () => OpenReminderSheet(null), "quiet small");
        add.IsEnabled = ReminderSpec.Rows(task).Count < ReminderSpec.Maximum;
        add.HorizontalAlignment = HorizontalAlignment.Left;
        var addPlace = K.Btn("Add place reminder", () => OpenPlaceReminderSheet(null, null), "quiet small");
        addPlace.IsEnabled = add.IsEnabled;
        addPlace.HorizontalAlignment = HorizontalAlignment.Left;
        panel.Children.Add(K.Wrap(8, add, addPlace));
        if (!add.IsEnabled) panel.Children.Add(K.Text("This task has the maximum of 20 reminder settings.", "meta", "TextSecondary"));
        return panel;
    }

    Control ReminderLine(JsonObject task, ReminderRowView row)
    {
        var index = row.Index;
        var icon = new SymbolIcon { Symbol = row.Kind == ReminderRowKind.Location ? FluentIcons.Common.Symbol.Location : row.Spec?.Kind == "absolute" ? FluentIcons.Common.Symbol.CalendarClock : FluentIcons.Common.Symbol.Alert, FontSize = 15, Foreground = K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 8, 0) };
        var placeInfo = row.Kind == ReminderRowKind.Location && ReminderSpec.Rows(task) is { } allRows && index < allRows.Count ? PlaceReminders.Parse(allRows[index]) : null;
        var label = row.Label; var status = row.Status;
        if (placeInfo is not null)
        {
            var places = PlaceStore.Load(AppHost.Current.Settings);
            (label, _) = PlaceReminders.Text((JsonObject)ReminderSpec.Rows(task)[index]!, places, PlaceStore.Account(AppHost.Current));
            status = PlaceReminders.Status((JsonObject)ReminderSpec.Rows(task)[index]!, places, PlaceStore.Account(AppHost.Current));
        }
        var text = K.Stack(1, K.Text(label, row.Enabled ? null : "tertiary"), K.Text(status, "meta", "TextSecondary"));
        if (row.Kind == ReminderRowKind.OtherChannel)
            text.Children.Add(K.Text("This reminder uses another delivery channel. Its settings are preserved; this app delivers only local notifications.", "meta", "TextSecondary"));
        if (row.Kind == ReminderRowKind.Location && placeInfo is null)
            text.Children.Add(K.Text("This place reminder uses settings this app can\u2019t edit. It is kept as it is.", "meta", "TextSecondary"));
        var left = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        left.Children.Add(icon); Grid.SetColumn(text, 1); left.Children.Add(text);
        Control content = left;
        if (row.Kind == ReminderRowKind.Editable || placeInfo is not null)
        {
            var edit = new Button { Content = left, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            edit.Classes.Add("pick");
            ToolTip.SetTip(edit, "Edit this reminder");
            Avalonia.Automation.AutomationProperties.SetName(edit, "Edit reminder " + row.Label);
            edit.Click += (_, _) => { if (placeInfo is not null) OpenPlaceReminderSheet(index, placeInfo); else OpenReminderSheet(row); };
            content = edit;
        }
        var remove = K.IconBtn(FluentIcons.Common.Symbol.Dismiss, row.Kind == ReminderRowKind.Unsupported ? "Delete unsupported reminder" : "Remove reminder", () => RemoveReminderAt(index));
        return K.Split(content, remove);
    }

    /// <summary>Opens the add (<paramref name="row"/> null) or edit sheet for a reminder.</summary>
    internal ReminderSheet? OpenReminderSheet(ReminderRowView? row)
    {
        var task = Task;
        if (task is null) return null;
        var draft = row?.Spec is { } spec ? ReminderDraft.Editing(spec, Host.Zone, DateTimeOffset.Now) : ReminderDraft.New(Host.Zone, DateTimeOffset.Now);
        var originalRows = ReminderSpec.Rows(task);
        var sheet = new ReminderSheet(draft, Host.Zone, async saved =>
        {
            var current = Task;
            if (current is null) return "This task is no longer available.";
            if (!Rec.Same(new JsonArray(ReminderSpec.Rows(current).ToArray()), new JsonArray(originalRows.ToArray())))
                return "This task or its reminder settings changed. Cancel and reopen the reminder.";
            var copy = current.Clone();
            if (ReminderDraft.Apply(saved, copy, row?.Index) is { } refused) return refused;
            return await Actions.PatchAsync(current, new JsonObject { ["reminder_specs"] = copy["reminder_specs"]?.DeepClone() }, row is null ? "Added reminder" : "Edited reminder") ? null : "The reminder could not be saved.";
        });
        _ = Shell.ShowDialogAsync(sheet, row is null ? "Add reminder" : "Edit reminder", 520, 640);
        return sheet;
    }

    /// <summary>Opens the add (<paramref name="index"/> null) or edit sheet for a place reminder.</summary>
    internal Views.Places.PlaceReminderSheet? OpenPlaceReminderSheet(int? index, PlaceReminderInfo? info)
    {
        var task = Task;
        if (task is null) return null;
        var originalRows = ReminderSpec.Rows(task);
        var sheet = new Views.Places.PlaceReminderSheet(AppHost.Current, task, info, async row =>
        {
            var current = Task;
            if (current is null) return "This task is no longer available.";
            if (!Rec.Same(new JsonArray(ReminderSpec.Rows(current).ToArray()), new JsonArray(originalRows.ToArray())))
                return "This task or its reminder settings changed. Cancel and reopen the reminder.";
            var copy = current.Clone();
            if (PlaceReminders.Apply(row, copy, index) is { } refused) return refused;
            return await Actions.PatchAsync(current, new JsonObject { ["reminder_specs"] = copy["reminder_specs"]?.DeepClone() }, index is null ? "Added place reminder" : "Edited place reminder") ? null : "The reminder could not be saved.";
        });
        _ = Views.Places.PlaceReminderSheet.ShowAsync(sheet, index is not null);
        return sheet;
    }

    void RemoveReminderAt(int index)
    {
        var task = Task;
        if (task is null) return;
        var copy = task.Clone();
        ReminderDraft.Remove(copy, index);
        _ = Actions.PatchAsync(task, new JsonObject { ["reminder_specs"] = copy["reminder_specs"]?.DeepClone() }, "Removed reminder");
    }
}
