using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using FluentIcons.Common;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Teams;

/// <summary>The seam between the batch conflict sheet and the sync engine; previews and self tests supply a fake.</summary>
public interface ITeamBatchConflictHost
{
    TeamBatchConflict? Current { get; }
    event Action? Changed;
    /// <summary>Send the same saved selection again.</summary>
    Task<bool> RetryAsync();
    /// <summary>Keep the synced tasks; <paramref name="saveDraft"/> first keeps the selection as a saved draft on this device.</summary>
    Task<bool> KeepSyncedAsync(bool saveDraft);
    /// <summary>The message of the last failed action, or the fallback.</summary>
    string? TakeFailure(string fallback);
}

/// <summary>The engine-backed <see cref="ITeamBatchConflictHost"/>.</summary>
public sealed class EngineTeamBatchConflictHost : ITeamBatchConflictHost, IDisposable
{
    readonly SyncEngine _engine;
    readonly Func<TeamBatchRecoveryVault?> _shelf;

    public EngineTeamBatchConflictHost(SyncEngine engine, Func<TeamBatchRecoveryVault?> shelf)
    {
        _engine = engine; _shelf = shelf;
        engine.BatchConflictChanged += OnChanged;
    }

    void OnChanged(TeamBatchConflict? _) => Changed?.Invoke();
    public void Dispose() => _engine.BatchConflictChanged -= OnChanged;

    public TeamBatchConflict? Current => _engine.PendingBatchConflict;
    public event Action? Changed;
    public Task<bool> RetryAsync() => _engine.RetryBatchConflictAsync();
    public Task<bool> KeepSyncedAsync(bool saveDraft) => _engine.KeepSyncedForConflictAsync(saveDraft ? _shelf() : null);
    public string? TakeFailure(string fallback) => string.IsNullOrEmpty(_engine.ReviewMessage) ? fallback : _engine.ReviewMessage;
}

/// <summary>
/// "Review task selection" for a saved edit, delete or restore selection the service refused because its tasks changed. The Mac keeps such a selection queued and
/// shows its conflict notice; this sheet offers the actions that keep the work: retry the same saved selection, or keep the synced tasks (saving the selection as a
/// draft first). Nothing is sent by the sheet itself and nothing is dropped without a choice.
/// </summary>
public sealed class TeamBatchConflictReviewView : UserControl
{
    public const string Title = "Review task selection";

    readonly ITeamBatchConflictHost _host;
    readonly Action _close;
    bool _busy;
    string? _message;

    public bool Working => _busy;

    public static Control Build(ITeamBatchConflictHost host, Action close) => new TeamBatchConflictReviewView(host, close);

    public static void Open(ITeamBatchConflictHost host)
    {
        if (host.Current is null) return;
        Control? view = null;
        view = Build(host, () => { if (view is not null) Services.Shell.CloseDialog(view); });
        _ = Services.Shell.ShowDialogAsync(view, Title, 560, 560);
    }

    public TeamBatchConflictReviewView(ITeamBatchConflictHost host, Action close)
    {
        _host = host; _close = close;
        host.Changed += OnChanged;
        DetachedFromVisualTree += (_, _) => host.Changed -= OnChanged;
        Rebuild();
    }

    void OnChanged() => Dispatcher.UIThread.Post(() => { if (_host.Current is null && !_busy) _close(); else Rebuild(); });

    static string Verb(TeamBatchOperation operation) => operation switch
    {
        TeamBatchOperation.Delete => "deleting", TeamBatchOperation.Restore => "restoring", TeamBatchOperation.Edit => "editing", _ => "changing",
    };

    async Task PerformAsync(Func<Task<bool>> action, string fallback)
    {
        if (_busy) return;
        _busy = true; _message = null; Rebuild();
        bool ok;
        try { ok = await action(); } catch (Exception) { ok = false; }
        _busy = false;
        if (ok) { _close(); return; }
        _message = _host.TakeFailure(fallback) ?? fallback;
        Rebuild();
    }

    void Rebuild()
    {
        var content = new StackPanel { Spacing = 14, Margin = new Thickness(24, 20, 24, 12) };
        content.Children.Add(Settings.Ui.Text(Title, "inspectorTitle"));
        if (_host.Current is not { } conflict)
        {
            content.Children.Add(Settings.Ui.Text("There is nothing to review.", "secondary"));
            content.Children.Add(Settings.Ui.Action("Close", _close, "quiet"));
        }
        else
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new FluentIcons.Avalonia.SymbolIcon { Symbol = Symbol.CheckmarkCircle, FontSize = 18, VerticalAlignment = VerticalAlignment.Center }.Res(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, "Accent"));
            row.Children.Add(Settings.Ui.Text("Your work is saved", "sectionHeader"));
            content.Children.Add(row);
            content.Children.Add(Settings.Ui.Text(TeamTaskBatch.ConflictMessage, "secondary"));
            content.Children.Add(Settings.Ui.Text($"The saved selection for {Verb(conflict.Operation)} {conflict.Count} shared {(conflict.Count == 1 ? "task" : "tasks")} was not sent. Retrying keeps exactly what you chose. Keeping the synced tasks sets this selection aside after saving a copy you can read later.", "secondary"));
            var names = conflict.Titles.Take(8).Select(t => (Control?)Settings.Ui.Body(Settings.Ui.Text(t))).ToList();
            if (conflict.Count > 8) names.Add(Settings.Ui.Body(Settings.Ui.Text($"and {conflict.Count - 8} more", "secondary")));
            content.Children.Add(Settings.Ui.Card(names.ToArray()));
            if (_busy) content.Children.Add(Settings.Ui.Text("Working…", "secondary"));
            if (!string.IsNullOrEmpty(_message)) content.Children.Add(Settings.Ui.Text(_message, "secondary"));
            var bar = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            void Add(Control c) { c.Margin = new Thickness(4, 0, 0, 4); bar.Children.Add(c); }
            Add(Settings.Ui.Action("Retry saved selection", () => _ = PerformAsync(_host.RetryAsync, "The selection remains saved. Try again."), "primary", !_busy));
            Add(Settings.Ui.Action("Keep synced tasks", () => _ = PerformAsync(() => _host.KeepSyncedAsync(true), "The selection remains saved. Check again before continuing."), "quiet", !_busy));
            Add(Settings.Ui.Action("Later", _close, "quiet", !_busy));
            content.Children.Add(bar);
        }
        Content = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    }
}
