using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Teams;

/// <summary>The seam previews and self tests use to swap the hosted batch and completion services.</summary>
public static class TeamCompletionServices
{
    public static ITeamCompletionService? Override;
    public static ITeamTaskBatchService? BatchOverride;

    static BackendException SignIn() => new(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.");

    public static ITeamCompletionService Current => Override ?? new TeamCompletionClient(CloudServices.Backend ?? throw SignIn());

    public static ITeamTaskBatchService Batch => BatchOverride ?? new TeamTaskBatchClient(CloudServices.Backend ?? throw SignIn());
}

/// <summary>What the deletion review needs from the app: the frozen selection, the live rows, who may still delete, and what to do once the server confirms.</summary>
public sealed class TeamTaskDeletionContext
{
    public required TeamTaskDeletionSelection Selection { get; init; }
    /// <summary>The live rows of every selected task, by id (a missing row means it changed or is gone).</summary>
    public required Func<IReadOnlyDictionary<string, JsonObject>> Current { get; init; }
    public required Func<TeamBatchMember, bool> Permits { get; init; }
    /// <summary>Called after the server confirmed; the engine removes the rows and keeps the inverse for Undo.</summary>
    public required Func<TeamTaskBatch, Task> Deleted { get; init; }
}

/// <summary>
/// "Delete shared tasks?": names the tasks, says what deleting does, and sends the whole selection in one request. Mirrors the Mac's
/// <c>TeamTaskDeletionReview</c> (without the audio recovery section). A busy or changed selection keeps the saved tasks and says so.
/// </summary>
public sealed class TeamTaskDeletionReviewView : UserControl
{
    public const string PausedNotice = "Deletion paused";

    readonly TeamTaskDeletionContext _ctx;
    readonly Action _close;
    bool _busy, _done;
    string? _message;
    long _epoch;

    public bool Working => _busy;
    public bool Completed => _done;

    public static Control Build(TeamTaskDeletionContext context, Action close) => new TeamTaskDeletionReviewView(context, close);

    public TeamTaskDeletionReviewView(TeamTaskDeletionContext context, Action close)
    {
        _ctx = context; _close = close;
        Rebuild();
        DetachedFromVisualTree += (_, _) => _epoch++;
    }

    int Count => _ctx.Selection.Members.Count;
    string Noun => Count == 1 ? "task" : "tasks";

    /// <summary>The selection still matches what was opened and every member may still be deleted.</summary>
    bool Intact()
    {
        if (!TeamFeatureFlags.Current.TeamsEnabled) return false;
        var live = _ctx.Current();
        return _ctx.Selection.Members.All(m => live.TryGetValue(m.Source.Id(), out var row) && Rec.Same(row, m.Source) && _ctx.Permits(m));
    }

    async Task DeleteAsync()
    {
        if (_busy || _done) return;
        TeamTaskBatch batch;
        try { batch = _ctx.Selection.Command(_ctx.Current(), _ctx.Permits); }
        catch (BackendException e) { _message = e.Message; Rebuild(); return; }
        _busy = true; _message = null; Rebuild();
        var epoch = _epoch;
        try
        {
            await TeamCompletionServices.Batch.SendAsync(batch).ConfigureAwait(false);
            await _ctx.Deleted(batch).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() => { if (epoch == _epoch) { _done = true; _close(); } });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            var text = e is TeamWorkspaceUnavailable ? TeamMessages.Unavailable : e is BackendException { Kind: BackendErrorKind.AuthRequired } ? TeamMessages.SignInAgain : e is BackendException be && be.Message.Length > 0 ? be.Message : TeamTaskBatch.InvalidMessage;
            await Dispatcher.UIThread.InvokeAsync(() => _message = text);
        }
        finally { await Dispatcher.UIThread.InvokeAsync(() => { _busy = false; Rebuild(); }); }
    }

    static Control Notice(string text, Symbol icon)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new FluentIcons.Avalonia.SymbolIcon { Symbol = icon, FontSize = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) }.Res(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, "TextSecondary"));
        row.Children.Add(Settings.Ui.Text(text));
        return row;
    }

    void Rebuild()
    {
        var content = new StackPanel { Spacing = 12, Margin = new Thickness(24) };
        content.Children.Add(Settings.Ui.Text(Count == 1 ? "Delete shared task?" : "Delete shared tasks?", "inspectorTitle"));
        if (!Intact())
        {
            content.Children.Add(Notice(PausedNotice, Symbol.ShieldLock));
            content.Children.Add(Settings.Ui.Text(TeamTaskBatch.ConflictMessage, "secondary"));
            content.Children.Add(Settings.Ui.Action("Close", _close, "quiet"));
        }
        else
        {
            content.Children.Add(Settings.Ui.Text($"{Count} shared {Noun}", "sectionHeader"));
            content.Children.Add(Settings.Ui.Text("Delete only the tasks listed below. Everyone with access to their projects stops seeing them.", "secondary"));
            var names = _ctx.Selection.Members.Take(8).Select(m => (Control?)Settings.Ui.Body(Settings.Ui.Text(m.Source.StrOr("title") is { Length: > 0 } t ? t : "Untitled task"))).ToList();
            if (Count > 8) names.Add(Settings.Ui.Body(Settings.Ui.Text($"and {Count - 8} more", "secondary")));
            content.Children.Add(Settings.Ui.Card(names.ToArray()));
            content.Children.Add(Settings.Ui.Note("Undo stays available on this device."));
            if (_busy) content.Children.Add(Settings.Ui.Text("Deleting…", "secondary"));
            if (!string.IsNullOrEmpty(_message)) content.Children.Add(Settings.Ui.Text(_message, "secondary"));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(Settings.Ui.Action("Cancel", _close, "quiet", !_busy));
            buttons.Children.Add(Settings.Ui.Action(Count == 1 ? "Delete task for everyone" : $"Delete {Count} tasks for everyone", () => _ = DeleteAsync(), "danger", !_busy, Symbol.Delete));
            content.Children.Add(buttons);
        }
        Content = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    }
}
