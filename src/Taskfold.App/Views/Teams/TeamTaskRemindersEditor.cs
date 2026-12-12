using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Teams;

/// <summary>
/// "Shared reminders" for a shared task: the portable reminder choices that belong to the task. Private, future and other-channel rows stay as they
/// are and are shown as "Saved reminder". Mirrors the Mac's <c>TeamTaskRemindersEditor</c>. Nothing is sent from here: <c>apply</c> hands the new
/// <c>reminder_specs</c> value to the task editor, which saves it as an ordinary scoped team edit.
/// </summary>
public sealed class TeamTaskRemindersEditor : UserControl
{
    /// <summary>The entry point.</summary>
    /// <param name="task">The task row (its <c>reminder_specs</c> are the draft's source).</param>
    /// <param name="available">True while the person may still edit the task; false shows "Reminder editing paused".</param>
    /// <param name="apply">Receives the rows to save (the original value when nothing changed); returns a reason when it refuses, else null.</param>
    /// <param name="close">Closes the dialog.</param>
    /// <param name="zone">The device time zone the reminder sheet uses (the app's zone when null).</param>
    /// <param name="openSheet">Hosts the add/edit reminder sheet (the app's dialog when null); previews and self tests replace it.</param>
    public static Control Build(JsonObject task, Func<bool> available, Func<JsonNode?, string?> apply, Action close, TimeZoneInfo? zone = null, Action<ReminderSheet, string>? openSheet = null)
        => new TeamTaskRemindersEditor(task, available, apply, close, zone, openSheet);

    public const string PausedNotice = "Reminder editing paused";
    public const string FooterNote = "These choices are shared with people who can read this task. Each device controls its own delivery. Device settings and private places stay separate.";
    public const string PlannedNote = "Before and after reminders move with the task’s plan. A date without a time uses 8:00 AM in each device’s time zone.";
    public const string FullNote = "This task has 20 reminder choices. Remove an editable one before adding another.";

    readonly Func<bool> _available;
    readonly Func<JsonNode?, string?> _apply;
    readonly Action _close;
    readonly TimeZoneInfo _zone;
    readonly Action<ReminderSheet, string> _openSheet;
    readonly TeamTaskRemindersDraft _draft;
    readonly StackPanel _root = new() { Spacing = 12, Margin = new Thickness(24) };
    readonly TextBlock _message = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false };
    bool _editing;

    public string? Message => _message.IsVisible ? _message.Text : null;
    public TeamTaskRemindersDraft Draft => _draft;
    public bool Finished { get; private set; }
    /// <summary>True while a reminder sheet is open on top of this editor.</summary>
    public bool Editing => _editing;

    TeamTaskRemindersEditor(JsonObject task, Func<bool> available, Func<JsonNode?, string?> apply, Action close, TimeZoneInfo? zone, Action<ReminderSheet, string>? openSheet)
    {
        _available = available; _apply = apply; _close = close;
        _zone = zone ?? AppHost.Current?.Zone ?? TimeZoneInfo.Local;
        _openSheet = openSheet ?? ((sheet, title) => _ = Shell.ShowDialogAsync(sheet, title, 520, 640));
        _draft = new TeamTaskRemindersDraft(task["reminder_specs"]);
        _message.Classes.Add("secondary");
        Content = new ScrollViewer { Content = _root, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Rebuild();
    }

    void Rebuild()
    {
        _root.Children.Clear();
        var open = _available();
        var apply = Settings.Ui.Action("Apply", Apply, "primary", open && _draft.Supported && !_editing);
        var cancel = Settings.Ui.Action(open ? "Cancel" : "Close", () => { Finished = true; _close(); }, "quiet", !_editing);
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        header.Children.Add(Settings.Ui.Text("Shared reminders", "inspectorTitle"));
        Grid.SetColumn(cancel, 1); Grid.SetColumn(apply, 2); apply.Margin = new Thickness(8, 0, 0, 0);
        header.Children.Add(cancel); header.Children.Add(apply);
        _root.Children.Add(header);

        if (!open)
        {
            _root.Children.Add(Settings.Ui.Text(PausedNotice, "sectionHeader"));
            _root.Children.Add(Settings.Ui.Text("Project access changed. Reopen this task’s current details before editing again.", "secondary"));
            return;
        }
        if (!_draft.Supported)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new SymbolIcon { Symbol = Symbol.LockClosed, FontSize = 16 }.Res(TemplatedControl.ForegroundProperty, "TextSecondary"));
            row.Children.Add(Settings.Ui.Text("These settings can’t be edited here", "sectionHeader"));
            _root.Children.Add(row);
            _root.Children.Add(Settings.Ui.Text("The saved reminder choices are preserved.", "secondary"));
            return;
        }

        var planned = Settings.Ui.Switch(_draft.PlannedEnabled, on => { try { _draft.SetPlanned(on); Say(null); } catch (BackendException e) { Say(e.Message); } Rebuild(); }, _draft.PlannedEditable);
        Avalonia.Automation.AutomationProperties.SetName(planned, "At planned time");
        _root.Children.Add(Settings.Ui.Card(Settings.Ui.Row("At planned time", PlannedNote, planned)));

        _root.Children.Add(Settings.Ui.Heading("Reminder choices"));
        var rows = new List<Control?>();
        for (var i = 0; i < _draft.Rows.Count; i++)
        {
            var index = i;
            if (_draft.Editable(index) is { } spec)
            {
                if (spec.Id == ReminderSpec.PlannedId) continue;
                var line = new StackPanel { Spacing = 2 };
                line.Children.Add(Settings.Ui.Text(spec.LabelIn(_zone), null));
                line.Children.Add(Settings.Ui.Text(spec.Enabled ? (spec.TimeSensitive ? "Time Sensitive" : "Enabled") : "Off", "secondary"));
                var edit = new Button { Content = line, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, IsEnabled = !_editing };
                edit.Classes.Add("pick");
                Avalonia.Automation.AutomationProperties.SetName(edit, "Edit reminder " + spec.LabelIn(_zone));
                edit.Click += (_, _) => Begin(spec, index);
                var remove = Settings.Ui.Action("Remove", () => { try { _draft.Remove(index); Say(null); } catch (BackendException e) { Say(e.Message); } Rebuild(); }, "quiet", !_editing, Symbol.Delete);
                Avalonia.Automation.AutomationProperties.SetName(remove, "Remove " + spec.LabelIn(_zone));
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(8, 2) };
                grid.Children.Add(edit); Grid.SetColumn(remove, 1); grid.Children.Add(remove);
                rows.Add(grid);
            }
            else
            {
                var note = new StackPanel { Spacing = 2, Margin = new Thickness(16, 10) };
                var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                title.Children.Add(new SymbolIcon { Symbol = Symbol.LockClosed, FontSize = 14 }.Res(TemplatedControl.ForegroundProperty, "TextSecondary"));
                title.Children.Add(Settings.Ui.Text("Saved reminder", null));
                note.Children.Add(title);
                note.Children.Add(Settings.Ui.Text("Kept unchanged. Review its settings in the original app or device.", "secondary"));
                rows.Add(note);
            }
        }
        var add = Settings.Ui.Action("Add reminder", () => Begin(ReminderSpec.Relative(-10), null), "quiet", !_editing && _draft.Rows.Count < ReminderSpec.Maximum, Symbol.AddCircle);
        rows.Add(Settings.Ui.Body(add));
        _root.Children.Add(Settings.Ui.Card(rows.ToArray()));
        if (_draft.Rows.Count >= ReminderSpec.Maximum) _root.Children.Add(Settings.Ui.Text(FullNote, "secondary"));
        _root.Children.Add(Settings.Ui.Note(FooterNote));
        _root.Children.Add(_message);
    }

    void Say(string? text) { _message.Text = text; _message.IsVisible = !string.IsNullOrEmpty(text); }

    /// <summary>Opens the add (<paramref name="index"/> null) or edit sheet; the sheet's Done saves into the draft and closes it.</summary>
    internal ReminderSheet? Begin(ReminderSpec spec, int? index)
    {
        if (!_available() || _editing) return null;
        var opening = _draft.Rows.Select(r => r?.DeepClone()).ToList();
        var now = DateTimeOffset.Now;
        var reminder = index is null ? ReminderDraft.New(_zone, now) : ReminderDraft.Editing(spec, _zone, now);
        var sheet = new ReminderSheet(reminder, _zone, saved =>
        {
            if (!_available()) return Task.FromResult<string?>("Project access changed. Your reminder settings are kept privately.");
            try { _draft.Save(saved, index, opening); Say(null); }
            catch (BackendException e) { return Task.FromResult<string?>(e.Message); }
            return Task.FromResult<string?>(null);
        });
        _editing = true; Rebuild();
        sheet.DetachedFromVisualTree += (_, _) => { _editing = false; Rebuild(); };
        _openSheet(sheet, index is null ? "Add reminder" : "Edit reminder");
        return sheet;
    }

    void Apply()
    {
        if (!_available() || !_draft.Supported || _editing) return;
        if (_apply(_draft.Changed ? _draft.Value : _draft.Original) is { } failure) { Say(failure); return; }
        Finished = true; _close();
    }
}
