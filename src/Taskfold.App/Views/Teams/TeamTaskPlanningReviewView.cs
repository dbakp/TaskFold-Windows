using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using FluentIcons.Common;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Teams;

/// <summary>
/// What a team selection review needs from the app (the Mac's <c>TeamTaskPlanningRequest</c> and <c>store.reviewedTeamTask…Selection</c>):
/// whether the frozen selection is still allowed, how to hand it to the sync queue, and names to show. The review never sends anything;
/// saving hands the whole selection to the queue, which sends it as one batch.
/// </summary>
public sealed class TeamTaskReviewContext
{
    /// <summary>Null while the selection still matches the live rows and permissions; otherwise the reason it is paused.</summary>
    public required Func<string?> Refusal { get; init; }
    /// <summary>Hands the selection to the queue; false when it could not be saved (the rows stay unchanged).</summary>
    public required Func<bool> Save { get; init; }
    /// <summary>Called once after a successful save.</summary>
    public Action? Completed { get; init; }
    /// <summary>Returns to the editor that produced the selection ("Edit choice"); null when there is none.</summary>
    public Action? Back { get; init; }
    public Func<string, string?>? ProjectName { get; init; }
    /// <summary>The display name of the assignee for an "assign" change.</summary>
    public string? AssignmentName { get; init; }
    /// <summary>The text of the last save failure, if the app recorded one.</summary>
    public Func<string?>? SaveFailure { get; init; }
}

/// <summary>
/// "Review changes" for a team selection edit (planning fields, assignment or shared labels): names the tasks and the changes, says the change
/// affects everyone with access and that the complete selection saves together. Mirrors the Mac's <c>TeamTaskPlanningReview</c>.
/// </summary>
public sealed class TeamTaskPlanningReviewView : UserControl
{
    public const string PausedNotice = "Planning paused", Confirm = "Save changes together";

    readonly TeamTaskPlanningSelection _selection;
    readonly string _title;
    readonly TeamTaskReviewContext _ctx;
    readonly Action _close;
    bool _done;
    string? _message;

    public bool Completed => _done;

    public static Control Build(TeamTaskPlanningSelection selection, string title, TeamTaskReviewContext context, Action close) => new TeamTaskPlanningReviewView(selection, title, context, close);

    public TeamTaskPlanningReviewView(TeamTaskPlanningSelection selection, string title, TeamTaskReviewContext context, Action close)
    {
        _selection = selection; _title = title; _ctx = context; _close = close;
        Rebuild();
    }

    bool ChangesLabels => _selection.Changes.Values.Any(c => c.ContainsKey("labels"));
    bool ChangesAssignment => _selection.Changes.Values.Any(c => c.ContainsKey("assigned_to"));

    string? Refusal => _done ? "This selection has already been saved." : _ctx.Refusal();

    void Save()
    {
        if (_done || Refusal is not null) return;
        if (_ctx.Save()) { _done = true; _ctx.Completed?.Invoke(); _close(); return; }
        _message = _ctx.SaveFailure?.Invoke() ?? "The selection could not be saved. Your tasks are unchanged; try again.";
        Rebuild();
    }

    static string FieldTitle(string key) => key switch
    {
        "priority" => "Priority", "due_date" => "Date", "due_time" => "Time", "time_zone" => "Time zone", "scheduled_at" => "Date and time", "deadline_date" => "Deadline",
        "duration_minutes" => "Estimate", "assigned_to" => "Assign to", _ => "Planning",
    };

    /// <summary>The changed fields in the order the Mac lists them, without the ones a date change already implies.</summary>
    public static List<string> DisplayKeys(JsonObject fields)
        => new[] { "priority", "due_date", "due_time", "time_zone", "scheduled_at", "deadline_date", "duration_minutes", "assigned_to", "labels" }.Where(key =>
        {
            if (!fields.ContainsKey(key)) return false;
            if (key == "scheduled_at" && (fields.ContainsKey("due_date") || fields.ContainsKey("due_time"))) return false;
            if (fields.ContainsKey("due_date") && fields["due_date"] is null && (key is "due_time" or "time_zone") && fields[key] is null) return false;
            return true;
        }).ToList();

    string ValueTitle(JsonNode? value, string key)
    {
        if (value is null) return key == "assigned_to" ? "Unassigned" : "None";
        if (value is JsonValue v)
        {
            if (v.TryGetValue<string>(out var text))
            {
                if (key == "assigned_to") return _ctx.AssignmentName ?? "Team member";
                if (key == "due_time" && text.Length >= 5 && text[2] == ':') return text[..5];
                if (key is "due_date" or "deadline_date" && Civil.Parse(text) is { } day) return day.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
                if (key == "scheduled_at" && Wire.ParseInstant(text) is { } at) return at.ToLocalTime().ToString("d MMM yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                return text;
            }
            if (v.TryGetValue<long>(out var whole) || v.TryGetValue<int>(out var small) && (whole = small) == small || v.TryGetValue<double>(out _))
            {
                var number = v.TryGetValue<double>(out var d) ? d : whole;
                if (key == "priority" && number == 4) return "None";
                return number.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + (key == "duration_minutes" ? " min" : "");
            }
        }
        return "Review required";
    }

    Control Member(TeamBatchMember member)
    {
        var lines = new StackPanel { Spacing = 4 };
        lines.Children.Add(new TextBlock { Text = member.Source.StrOr("title").Length > 0 ? member.Source.StrOr("title") : "Untitled task", FontSize = 14, FontWeight = Avalonia.Media.FontWeight.SemiBold, TextWrapping = Avalonia.Media.TextWrapping.Wrap }.Res(TextBlock.ForegroundProperty, "TextPrimary"));
        lines.Children.Add(Ui.Text(_ctx.ProjectName?.Invoke(member.Scope.Project) ?? "Shared project", "note"));
        var changes = _selection.Changes[member.Source.Id()];
        foreach (var key in DisplayKeys(changes))
        {
            if (key == "labels")
            {
                lines.Children.Add(Ui.Text("Labels after change", "note"));
                var labels = changes["labels"] as JsonArray ?? [];
                if (labels.Count == 0) lines.Children.Add(Ui.Text("No labels"));
                foreach (var label in labels) lines.Children.Add(Ui.Text(TeamTaskLabelsDraft.DisplayName(label is JsonValue lv && lv.TryGetValue<string>(out var s) ? s : "") ?? "Unrecognized saved label"));
            }
            else
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                row.Children.Add(Ui.Text(FieldTitle(key), "secondary"));
                var value = Ui.Text(ValueTitle(changes[key], key)); value.TextAlignment = Avalonia.Media.TextAlignment.Right; Grid.SetColumn(value, 1);
                row.Children.Add(value);
                lines.Children.Add(row);
            }
        }
        return Ui.Body(lines);
    }

    void Rebuild()
    {
        var blocked = Refusal; var count = _selection.Members.Count;
        var content = new StackPanel { Spacing = 14, Margin = new Thickness(24, 20, 24, 12) };
        var icon = ChangesLabels ? Symbol.Tag : ChangesAssignment ? Symbol.PersonAvailable : Symbol.CalendarCheckmark;
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        head.Children.Add(new FluentIcons.Avalonia.SymbolIcon { Symbol = icon, FontSize = 22, VerticalAlignment = VerticalAlignment.Center }.Res(TemplatedControl.ForegroundProperty, "Accent"));
        head.Children.Add(Ui.Text(_title, "inspectorTitle"));
        content.Children.Add(head);
        content.Children.Add(Ui.Text($"Review {count} shared {(count == 1 ? "task" : "tasks")}. This change affects everyone with access. The complete selection saves together; a changed or unavailable task pauses the whole action.", "secondary"));
        if (blocked is null)
        {
            content.Children.Add(Ui.Heading("Selected tasks and changes"));
            content.Children.Add(Ui.Card(_selection.Members.Select(Member).ToArray()));
            content.Children.Add(new StackPanel { Spacing = 4, Children =
            {
                Ui.Text("Undo stays available on this device", "sectionHeader"),
                Ui.Text(ChangesAssignment ? "Undo requires current access and the same saved task contents. Notes, conversations, repeat rules and other planning details are kept."
                    : "Undo requires current access and the same saved task contents. Notes, conversations, assignments and repeat rules are kept.", "secondary"),
            } });
        }
        else
        {
            content.Children.Add(Ui.Heading(PausedNotice));
            content.Children.Add(Ui.Text(blocked, "secondary"));
        }
        if (!string.IsNullOrEmpty(_message)) content.Children.Add(Ui.Text(_message, "secondary"));
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        if (_ctx.Back is { } back) bar.Children.Add(Ui.Action("Edit choice", back, "quiet"));
        bar.Children.Add(Ui.Action("Cancel", _close, "quiet"));
        bar.Children.Add(Ui.Action(Confirm, Save, "primary", blocked is null && !_done));
        var footer = new Border { Padding = new Thickness(24, 12), BorderThickness = new Thickness(0, 1, 0, 0), Child = bar }.Res(Border.BorderBrushProperty, "Separator").Res(Border.BackgroundProperty, "Surface");
        var dock = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);
        dock.Children.Add(new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = dock;
    }
}

/// <summary>
/// "Complete shared tasks?" for a team selection: lists each task (and says which are already completed and stay unchanged), the next
/// repeat occurrences, and saves the whole selection together. Mirrors the Mac's <c>TeamTaskCompletionReview</c>.
/// </summary>
public sealed class TeamTaskCompletionReviewView : UserControl
{
    public const string PausedNotice = "Completion paused";

    readonly TeamTaskCompletionSelection _selection;
    readonly TeamTaskReviewContext _ctx;
    readonly Action _close;
    bool _done;
    string? _message;

    public bool Completed => _done;

    public static Control Build(TeamTaskCompletionSelection selection, TeamTaskReviewContext context, Action close) => new TeamTaskCompletionReviewView(selection, context, close);

    public TeamTaskCompletionReviewView(TeamTaskCompletionSelection selection, TeamTaskReviewContext context, Action close)
    {
        _selection = selection; _ctx = context; _close = close;
        Rebuild();
    }

    string? Refusal => _done ? "This selection has already been saved." : _ctx.Refusal();

    string ConfirmText => $"Complete {_selection.CompletingCount} {(_selection.CompletingCount == 1 ? "task" : "tasks")}";

    void Save()
    {
        if (_done || Refusal is not null) return;
        if (_ctx.Save()) { _done = true; _ctx.Completed?.Invoke(); _close(); return; }
        _message = _ctx.SaveFailure?.Invoke() ?? "The selection could not be saved. Try again.";
        Rebuild();
    }

    void Rebuild()
    {
        var blocked = Refusal;
        var content = new StackPanel { Spacing = 14, Margin = new Thickness(24, 20, 24, 12) };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        head.Children.Add(new FluentIcons.Avalonia.SymbolIcon { Symbol = Symbol.CheckmarkCircle, FontSize = 22, VerticalAlignment = VerticalAlignment.Center }.Res(TemplatedControl.ForegroundProperty, "Accent"));
        head.Children.Add(Ui.Text("Complete together", "inspectorTitle"));
        content.Children.Add(head);
        content.Children.Add(Ui.Text("Review the shared tasks below. The entire selection saves together for everyone with access. Undo stays available on this device.", "secondary"));
        if (blocked is null)
        {
            content.Children.Add(Ui.Heading("Selected tasks"));
            content.Children.Add(Ui.Card(_selection.Members.Select(m =>
            {
                var lines = new StackPanel { Spacing = 3 };
                lines.Children.Add(new TextBlock { Text = m.Source.StrOr("title").Length > 0 ? m.Source.StrOr("title") : "Untitled task", FontSize = 14, FontWeight = Avalonia.Media.FontWeight.SemiBold, TextWrapping = Avalonia.Media.TextWrapping.Wrap }.Res(TextBlock.ForegroundProperty, "TextPrimary"));
                lines.Children.Add(Ui.Text(Row.Completed(m.Source) ? "Already completed · unchanged" : "Will complete", "note"));
                lines.Children.Add(Ui.Text(_ctx.ProjectName?.Invoke(m.Scope.Project) ?? "Shared project", "note"));
                return (Control?)Ui.Body(lines);
            }).ToArray()));
            if (_selection.Successors.Count > 0)
            {
                content.Children.Add(Ui.Heading("Next repeat occurrences"));
                content.Children.Add(Ui.Text("The next occurrence is kept if it already exists. Other occurrences stay in place.", "secondary"));
                content.Children.Add(Ui.Card(_selection.Successors.Select(s =>
                {
                    var lines = new StackPanel { Spacing = 3 };
                    lines.Children.Add(Ui.Text(Row.Title(s)));
                    lines.Children.Add(Ui.Text(Civil.Parse(s.StrOr("due_date")) is { } d ? d.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture) : s.StrOr("due_date"), "note"));
                    return (Control?)Ui.Body(lines);
                }).ToArray()));
            }
        }
        else
        {
            content.Children.Add(Ui.Heading(PausedNotice));
            content.Children.Add(Ui.Text(blocked, "secondary"));
        }
        if (!string.IsNullOrEmpty(_message)) content.Children.Add(Ui.Text(_message, "secondary"));
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        bar.Children.Add(Ui.Action("Cancel", _close, "quiet"));
        bar.Children.Add(Ui.Action(ConfirmText, Save, "primary", blocked is null && !_done, Symbol.CheckmarkCircle));
        var footer = new Border { Padding = new Thickness(24, 12), BorderThickness = new Thickness(0, 1, 0, 0), Child = bar }.Res(Border.BorderBrushProperty, "Separator").Res(Border.BackgroundProperty, "Surface");
        var dock = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);
        dock.Children.Add(new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = dock;
    }
}
