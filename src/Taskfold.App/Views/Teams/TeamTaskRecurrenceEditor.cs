using System;
using System.Linq;
using System.Text.Json.Nodes;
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
/// "Repeat" for a shared task: the same rule controls as a personal task, plus an explicit shared-task review. The rule is edited on a draft and only
/// handed to the task editor on Apply, after <see cref="TeamTaskRecurrence.ReviewedChanges"/> has checked that nothing but the repeat columns and
/// the planned date changed. Mirrors the Mac's <c>TeamTaskRecurrenceEditor</c>.
/// </summary>
public sealed class TeamTaskRecurrenceEditor : UserControl
{
    /// <summary>The entry point.</summary>
    /// <param name="task">The task row as it is now (the opening record the review compares against).</param>
    /// <param name="available">True while the person may still edit the task; false shows "Repeat editing paused".</param>
    /// <param name="apply">Receives the edited record; returns a reason when it refuses, else null.</param>
    /// <param name="close">Closes the dialog.</param>
    /// <param name="today">The local date (the app's when null).</param>
    /// <param name="zoneId">The device time zone id shown with a task time (the app's when null).</param>
    public static Control Build(JsonObject task, Func<bool> available, Func<JsonObject, string?> apply, Action close, DateOnly? today = null, string? zoneId = null)
        => new TeamTaskRecurrenceEditor(task, available, apply, close, today, zoneId);

    public const string PausedNotice = "Repeat editing paused";
    public const string SharedNote = "This repeat rule is shared with the project. When enabled, completing the task creates its next occurrence until the rule ends. Changing the rule leaves the current task in place.";

    readonly JsonObject _opening;
    readonly JsonObject _draft;
    readonly Func<bool> _available;
    readonly Func<JsonObject, string?> _apply;
    readonly Action _close;
    readonly DateOnly _today;
    readonly string _zone;
    readonly StackPanel _root = new() { Spacing = 12, Margin = new Thickness(24) };
    string? _message;

    public string? Message => _message;
    public JsonObject Draft => _draft;
    public bool Finished { get; private set; }
    public bool Changed => !Rec.Same(_draft, _opening);

    TeamTaskRecurrenceEditor(JsonObject task, Func<bool> available, Func<JsonObject, string?> apply, Action close, DateOnly? today, string? zoneId)
    {
        _opening = task.Clone(); _draft = task.Clone(); _available = available; _apply = apply; _close = close;
        _today = today ?? AppHost.Current?.Today ?? DateOnly.FromDateTime(DateTime.Today);
        _zone = zoneId ?? AppHost.Current?.ZoneId ?? TimeZoneInfo.Local.Id;
        Content = new ScrollViewer { Content = _root, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Rebuild();
    }

    void Rebuild()
    {
        _root.Children.Clear();
        var open = _available();
        var supported = TeamTaskRecurrence.Supported(_opening);
        var apply = Settings.Ui.Action("Apply", Apply, "primary", open && supported);
        var cancel = Settings.Ui.Action(open ? "Cancel" : "Close", () => { Finished = true; _close(); }, "quiet");
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        header.Children.Add(Settings.Ui.Text("Repeat", "inspectorTitle"));
        Grid.SetColumn(cancel, 1); Grid.SetColumn(apply, 2); apply.Margin = new Thickness(8, 0, 0, 0);
        header.Children.Add(cancel); header.Children.Add(apply);
        _root.Children.Add(header);

        if (!open)
        {
            _root.Children.Add(Settings.Ui.Text(PausedNotice, "sectionHeader"));
            _root.Children.Add(Settings.Ui.Text("Project access changed. Reopen the task’s current details before editing again.", "secondary"));
            return;
        }
        if (!supported)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new SymbolIcon { Symbol = Symbol.LockClosed, FontSize = 16 }.Res(TemplatedControl.ForegroundProperty, "TextSecondary"));
            row.Children.Add(Settings.Ui.Text("Saved repeat rule", "sectionHeader"));
            _root.Children.Add(row);
            _root.Children.Add(Settings.Ui.Text("These settings can’t be edited here. The original rule is kept unchanged; review it in the app or version that created it.", "secondary"));
            return;
        }
        _root.Children.Add(Settings.Ui.Card(Settings.Ui.Body(RepeatFields.Build(_draft, () => _draft, Change, _today, _zone))));
        _root.Children.Add(Settings.Ui.Note(SharedNote));
        if (_message is { Length: > 0 } message) _root.Children.Add(Settings.Ui.Text(message, "secondary"));
    }

    /// <summary>A control changed the rule: merge its fields into the draft and show the result.</summary>
    void Change(JsonObject fields, string label)
    {
        foreach (var (key, value) in fields) _draft[key] = value?.DeepClone();
        _message = null;
        Rebuild();
    }

    /// <summary>The Apply button: review the edit as the Mac does, then hand the record to the task editor.</summary>
    internal void Apply()
    {
        if (!_available() || !TeamTaskRecurrence.Supported(_opening)) return;
        try { TeamTaskRecurrence.ReviewedChanges(_opening, _draft); }
        catch (BackendException e) { _message = e.Message; Rebuild(); return; }
        if (_apply(_draft.Clone()) is { } failure) { _message = failure; Rebuild(); return; }
        Finished = true; _close();
    }

    /// <summary>Changes the repeat the way the controls do (self tests).</summary>
    internal void Set(JsonObject fields) => Change(fields, "");
}
