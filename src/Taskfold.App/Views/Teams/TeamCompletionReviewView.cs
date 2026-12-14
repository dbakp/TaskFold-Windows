using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Threading;
using FluentIcons.Common;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Teams;

/// <summary>
/// "Review completion" / "Review task selection": the sheet for a saved team completion (or a saved selection) whose answer was lost or
/// whose task changed. It states what the service recorded, shows the current synced task and the recurring-series successor beside the
/// device's saved one, and offers only actions that keep the person's work: continue sync, retry the same saved action, apply it to
/// the current task, keep the synced task, keep the edits as a saved draft, check again, or decide later. Mirrors the Mac's
/// <c>TeamCompletionReviewContent</c> and <c>TeamCompletionBatchReviewContent</c>; the engine sits behind <see cref="ITeamCompletionReviewHost"/>.
/// </summary>
public sealed class TeamCompletionReviewView : UserControl
{
    public const string ReviewTitle = "Review completion", GroupTitle = "Review task selection";

    readonly ITeamCompletionReviewHost _host;
    readonly Action _close;
    TeamCompletionReviewPresentation _review;
    bool _checking;
    string? _message;
    long _epoch;

    public bool Working => _checking;

    public static Control Build(ITeamCompletionReviewHost host, Action close) => new TeamCompletionReviewView(host, close);

    /// <summary>Opens the sheet for the engine's pending review, or does nothing when there is none.</summary>
    public static void Open(ITeamCompletionReviewHost host)
    {
        if (host.Current is not { } review) return;
        Control? view = null;
        view = Build(host, () => { if (view is not null) Services.Shell.CloseDialog(view); });
        _ = Services.Shell.ShowDialogAsync(view, review.IsGroup ? GroupTitle : ReviewTitle, 620, 700);
    }

    public TeamCompletionReviewView(ITeamCompletionReviewHost host, Action close)
    {
        _host = host; _close = close;
        _review = host.Current ?? throw new InvalidOperationException("There is no review to show.");
        host.Changed += OnChanged;
        DetachedFromVisualTree += (_, _) => { _epoch++; host.Changed -= OnChanged; };
        Rebuild();
    }

    void OnChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_host.Current is { } latest && latest.RequestId == _review.RequestId) _review = latest;
        Rebuild();
    });

    bool Current => _host.IsCurrent(_review);

    async Task PerformAsync(Func<TeamCompletionReviewPresentation, Task<bool>> action, string fallback, bool closeOnSuccess = true)
    {
        if (_checking || !Current) return;
        _checking = true; _message = null; Rebuild();
        var epoch = _epoch; var review = _review;
        bool success;
        try { success = await action(review); }
        catch (OperationCanceledException) { return; }
        catch (Exception) { success = false; }
        if (epoch != _epoch) return;
        _checking = false;
        if (success && closeOnSuccess) { _close(); return; }
        if (!success) _message = _host.TakeFailure(fallback) ?? fallback;
        Rebuild();
    }

    // ------------------------------------------------------------------ pieces

    static string Day(string? text) => Civil.Parse(text) is { } d ? d.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture) : text ?? "";
    static string Moment(string? text) => Wire.ParseInstant(text) is { } t ? TimeFormat.DayAndTime(t) : text ?? "";

    static Control Section(string title, params Control?[] rows) => new StackPanel { Spacing = 6, Children = { Ui.Heading(title), Ui.Card(rows.OfType<Control>().Select(r => r).ToArray()) } };

    static StackPanel Stack(double spacing, IEnumerable<Control> items)
    {
        var panel = new StackPanel { Spacing = spacing };
        foreach (var item in items) panel.Children.Add(item);
        return panel;
    }

    static Control Lines(params Control[] lines) => Ui.Body(Stack(4, lines));

    static Control Note(string text) => Ui.Body(Ui.Text(text, "secondary"));

    static Control Notice(string text, Symbol icon, string? tint = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new FluentIcons.Avalonia.SymbolIcon { Symbol = icon, FontSize = 18, VerticalAlignment = VerticalAlignment.Center }.Res(TemplatedControl.ForegroundProperty, tint ?? "TextSecondary"));
        row.Children.Add(new TextBlock { Text = text, FontSize = 14, FontWeight = Avalonia.Media.FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextWrapping = Avalonia.Media.TextWrapping.Wrap }.Res(TextBlock.ForegroundProperty, tint ?? "TextPrimary"));
        return row;
    }

    static Control TaskSummary(JsonObject? task, string missing)
    {
        if (task is null) return Note(missing);
        var lines = new List<Control>
        {
            new TextBlock { Text = Row.Title(task).Length > 0 ? Row.Title(task) : "Untitled task", FontSize = 14, FontWeight = Avalonia.Media.FontWeight.SemiBold, TextWrapping = Avalonia.Media.TextWrapping.Wrap }.Res(TextBlock.ForegroundProperty, "TextPrimary"),
            Ui.Text(Row.Completed(task) ? "Completed" : "Open", "secondary"),
        };
        if (Row.Completed(task) && task.Str("completed_at") is { Length: > 0 } at) lines.Add(Ui.Text("Completed at " + Moment(at), "secondary"));
        if (task.StrOr("description").Length > 0) lines.Add(Ui.Text(task.StrOr("description")));
        if (task.StrOr("due_date").Length > 0) lines.Add(Ui.Text("Planned date " + Day(task.StrOr("due_date")), "secondary"));
        return Lines(lines.ToArray());
    }

    static Button Primary(string text, Action click, bool enabled) => Ui.Action(text, click, "primary", enabled);

    // ------------------------------------------------------------------ layout

    void Rebuild()
    {
        var content = new StackPanel { Spacing = 14, Margin = new Thickness(24, 20, 24, 12) };
        var bar = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        if (_review.IsGroup) BuildGroup(content, bar); else BuildSingle(content, bar);
        if (_checking) content.Children.Add(Ui.Text(_review.IsGroup ? "Checking saved selection…" : "Checking saved action…", "secondary"));
        if (!string.IsNullOrEmpty(_message))
        {
            content.Children.Add(Notice("Review could not finish", Symbol.ErrorCircle, "Danger"));
            content.Children.Add(Ui.Text(_message, "secondary"));
        }
        var footer = new Border { Padding = new Thickness(24, 12), BorderThickness = new Thickness(0, 1, 0, 0), Child = bar }.Res(Border.BorderBrushProperty, "Separator").Res(Border.BackgroundProperty, "Surface");
        var dock = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);
        dock.Children.Add(new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Content = dock;
    }

    void BuildSingle(StackPanel content, WrapPanel bar)
    {
        var review = _review; var result = review.Single!; var command = result.Command; var current = Current; var canContinue = current && _host.CanContinue(review);
        var park = TeamCompletionDraft.Candidate.TryCreate(result, review.Local);
        var projectKnown = review.Local.RowsOf("projects").Any(p => p.Id() == command.Scope.Project);
        var rebase = projectKnown ? result.RebaseAction() : null;
        var canUseSynced = current && _host.CanUseSynced(review);

        content.Children.Add(Notice("Your work is saved", Symbol.CheckmarkCircle, "Accent"));
        content.Children.Add(Ui.Text(command.Source.StrOr("title").Length > 0 ? command.Source.StrOr("title") : "Untitled task", "inspectorTitle"));
        content.Children.Add(Ui.Text(result.IsCancelled ? "This saved action was cancelled. Keep the synced task to continue."
            : result.IsRecorded ? "This action was recorded. Check the current task below before continuing sync."
            : "This action has no recorded result yet. You can check again or retry the same saved action.", "secondary"));
        if (park is not null)
            content.Children.Add(Section("Keep your edited next task", Note("Save your local edits and comment drafts separately on this device, keep the shared task unchanged, and let sync continue. Saved team drafts are available in Back up and restore.")));
        var saved = new List<Control?>
        {
            Ui.Row(command.Operation == TeamCompletionOperation.Complete ? "Complete task" : "Reopen task", icon: command.Operation == TeamCompletionOperation.Complete ? Symbol.CheckmarkCircle : Symbol.ArrowUndo),
        };
        if (Wire.ParseInstant(command.CompletedAt) is not null) saved.Add(Ui.CountRow("Completion time", Moment(command.CompletedAt)));
        content.Children.Add(Section("Your saved action", saved.ToArray()));
        content.Children.Add(Section("Current synced task", TaskSummary(result.Task, "The original task is no longer available here.")));
        if (command.Proposed is { } proposed)
        {
            content.Children.Add(Section("Current synced next occurrence", TaskSummary(result.Successor, "No next occurrence is available in this review.")));
            if (review.Local.RowsOf("tasks").FirstOrDefault(t => t.Id() == proposed.Id()) is { } local && Rec.Same(local["task_generation"], proposed["task_generation"]) && !TeamCompletion.SameLocal(local, proposed))
                content.Children.Add(Section("Your saved next occurrence", TaskSummary(local, "")));
        }
        if (rebase is not null)
        {
            var rows = new List<Control?>();
            if (command.Operation == TeamCompletionOperation.Complete)
            {
                rows.Add(Note("Complete the task shown above using your original completion time. Its current notes, repeat rule and other details are kept."));
                if (rebase.Completion?.Proposed is { } next) rows.Add(Ui.CountRow("Next planned date", Day(next.StrOr("due_date"))));
                else rows.Add(Note("No new occurrence is planned."));
                rows.Add(Note("Existing shared occurrences are kept."));
            }
            else rows.Add(Note("Reopen the task shown above. Its current notes and existing next occurrence are kept."));
            content.Children.Add(Section("Apply to the current version", rows.ToArray()));
        }
        var notes = new List<string>();
        if (park is null && ((result.IsRecorded && !canContinue) || (!result.IsRecorded && !canUseSynced))) notes.Add("Additional task changes are saved on this device. They need a separate review before sync can resume.");
        if (result.IsRecorded && canContinue && review.Local.Pending.Count > 0) notes.Add("Later edits remain saved and queued on this device. They sync only when your current project access allows them.");
        if (!result.IsRecorded && !result.IsCancelled) notes.Add("Retry keeps your original action and completion time. If the task changed, your work stays saved for review.");
        if (!result.IsRecorded) notes.Add("Use synced task cancels only this saved action and removes its untouched local next occurrence. A recovery copy is saved first. Related edits and comment drafts stay protected.");
        if (!result.IsRecorded && !result.CanEditCurrent && result.Task is not null) notes.Add("Editing is not available for this task right now. You can keep the synced version or check again after project access changes.");
        if (!result.IsRecorded && result.CanEditCurrent && !projectKnown) notes.Add("This project isn’t in your current workspace. Your saved action is protected; reopen the project before applying it to the current task.");
        if (rebase is null && result.CanEditCurrent && command.Operation == TeamCompletionOperation.Complete && result.Task is { } t && !Row.Completed(t) && Row.FlagOf(t["is_recurring"])
            && t.StrOr("recurrence_parent_id").Length > 0 && !result.CanEditSeries) notes.Add("Editing access to the repeat series is needed before this completion can be applied.");
        if (result.Role == TeamProjectRole.Viewer) notes.Add("You currently have view access to this project.");
        if (notes.Count > 0) content.Children.Add(Stack(6, notes.Select(n => (Control)Ui.Text(n, "secondary"))));

        if (park is not null) bar.Children.Add(Primary("Keep edits as draft", () => _ = PerformAsync(r => _host.KeepDraftAsync(r), "Your draft remains saved for review."), current && !_checking));
        if (rebase is not null) bar.Children.Add(Primary(command.Operation == TeamCompletionOperation.Complete ? "Complete current task" : "Reopen current task", () => _ = PerformAsync(r => _host.RebaseAsync(r), "Your task changed. Check again before continuing."), current && !_checking));
        if (!result.IsCancelled && park is null)
        {
            if (result.IsRecorded) bar.Children.Add(Primary("Continue sync", () => _ = PerformAsync(r => _host.ContinueAsync(r), "Reopen the current sync review."), canContinue && !_checking));
            else bar.Children.Add(Ui.Action("Retry saved action", () => _ = PerformAsync(r => _host.ContinueAsync(r), "Reopen the current sync review."), "quiet", canContinue && !_checking && result.Role != TeamProjectRole.Viewer));
        }
        if (!result.IsRecorded) bar.Children.Add(Ui.Action("Use synced task", () => _ = PerformAsync(r => _host.UseSyncedAsync(r), "Your task changed. Check again before continuing."), "quiet", canUseSynced && !_checking));
        AddCommon(bar);
    }

    void BuildGroup(StackPanel content, WrapPanel bar)
    {
        var review = _review; var group = review.Group!; var current = Current;
        content.Children.Add(Notice("Your work is saved", Symbol.CheckmarkCircle, "Accent"));
        content.Children.Add(Ui.Text(group.IsCancelled ? "This selection was cancelled. Keep the synced tasks to continue."
            : group.IsRecorded ? "This selection reached the server. Review its result before continuing sync."
            : "No synced result is available yet. Retrying keeps the changes and completion time you chose.", "secondary"));
        if (current)
        {
            var members = group.Members.Select(m =>
            {
                var command = m.Command;
                var lines = new List<Control>
                {
                    new TextBlock { Text = command.Source.StrOr("title").Length > 0 ? command.Source.StrOr("title") : "Untitled task", FontSize = 14, FontWeight = Avalonia.Media.FontWeight.SemiBold, TextWrapping = Avalonia.Media.TextWrapping.Wrap }.Res(TextBlock.ForegroundProperty, "TextPrimary"),
                    Ui.Text(command.Operation == TeamCompletionOperation.Complete ? "Complete task" : "Undo completion", "secondary"),
                };
                if (m.Task is { } task)
                {
                    lines.Add(Ui.Text(Row.Completed(task) ? "Synced: completed" : "Synced: open"));
                    if (Row.Title(task) != command.Source.StrOr("title")) lines.Add(Ui.Text(Row.Title(task), "secondary"));
                }
                else lines.Add(Ui.Text("This task is no longer available under its saved identity.", "secondary"));
                if (m.Successor is { } next) lines.Add(Ui.Text("Next occurrence: " + Row.Title(next), "secondary"));
                return (Control?)Lines(lines.ToArray());
            }).ToArray();
            content.Children.Add(Section("Saved selection", members));
            content.Children.Add(Ui.Text(group.IsRecorded
                ? "The whole selection is reviewed together. Later edits remain saved and queued on this device. They sync only when your current project access allows them."
                : "The whole selection is reviewed together. Choosing Keep synced tasks keeps this device’s later edits queued for review; nothing is sent automatically.", "secondary"));
            if (!group.IsRecorded) content.Children.Add(Ui.Text("Keep synced tasks saves a recovery copy before setting aside this device’s completion changes. If the selection has already synced, you’ll see its result before continuing.", "secondary"));
        }
        else
        {
            content.Children.Add(Notice("Review paused", Symbol.ShieldLock));
            content.Children.Add(Ui.Text("Your workspace or project access changed. Reopen the current review to continue.", "secondary"));
        }
        // Later edits of the recorded tasks can be set aside as a saved draft on this device so sync continues (the Mac's canPreserveRecordedDraft).
        if (group.IsRecorded && current && TeamBatchRecoveryDraft.ForRecorded(group, review.Local) is not null)
            bar.Children.Add(Ui.Action("Keep edits as draft", () => _ = PerformAsync(r => _host.KeepDraftAsync(r), "Your edits remain saved on this device."), "quiet", !_checking));
        if (!group.IsCancelled) bar.Children.Add(Primary(group.IsRecorded ? "Continue sync" : "Retry saved selection", () => _ = PerformAsync(r => _host.ContinueAsync(r), "The selection remains saved. Check the current result before continuing."), current && !_checking));
        if (!group.IsRecorded) bar.Children.Add(Ui.Action("Keep synced tasks", () => _ = PerformAsync(r => _host.UseSyncedAsync(r), "The selection remains saved. Check the current result before continuing."), "quiet", current && !_checking));
        AddCommon(bar);
    }

    void AddCommon(WrapPanel bar)
    {
        bar.Children.Add(Ui.Action("Check again", () => _ = PerformAsync(r => _host.CheckAgainAsync(r), "Reopen the current sync review.", closeOnSuccess: false), "quiet", Current && !_checking));
        bar.Children.Add(Ui.Action("Later", _close, "quiet", !_checking));
    }
}
