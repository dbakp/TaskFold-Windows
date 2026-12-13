using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>
/// A task just completed keeps its place in the list, checked and dimmed, for a moment, then folds away (the Mac's beginLinger):
/// <see cref="CraftMoments.LingerDuration"/> in place, then the fold of <see cref="CraftMoments.FoldPlan"/>. Checking the ring again while it
/// lingers undoes the completion (TaskActions.ToggleAsync). Lists ask <see cref="Overlay"/> for rows that still count as open and
/// <see cref="IsLingering"/> for which rows to draw as done.
/// </summary>
public static class CompletionLinger
{
    static readonly Dictionary<string, IDisposable> _timers = new(StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> _folding = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A row's linger is over and it starts to fold: the list animates its row away.</summary>
    public static event Action<string>? FoldStarted;
    /// <summary>A row left for good (or all were dropped): lists rebuild.</summary>
    public static event Action? Ended;

    /// <summary>The seconds a completed row stays (CraftMoments.LingerDuration); tests may stretch or shrink it.</summary>
    public static double LingerSeconds { get; set; } = CraftMoments.LingerDuration;

    /// <summary>The fold in seconds: CraftMoments.FoldPlan, none at all with reduced motion.</summary>
    public static double FoldSeconds(bool? reduced = null) => (reduced ?? AppTheme.ReducedMotion) ? 0 : CraftMoments.FoldPlan(false).Duration;

    public static bool Any => _timers.Count > 0;

    /// <summary>True while a task checked a moment ago is still shown (its stored row is completed and its linger has not ended).</summary>
    public static bool IsLingering(string id)
        => _timers.ContainsKey(id) && AppHost.Current?.Find("tasks", id)?.Bool("completed") == true;

    public static bool IsFolding(string id) => _folding.Contains(id);

    /// <summary>Starts the linger. Call before the completion is committed, so the first rebuild already keeps the row.</summary>
    public static void Begin(string id)
    {
        Stop(id);
        _timers[id] = After(() => Fold(id), LingerSeconds);
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread after a delay; disposing cancels it. (Posted rather than a DispatcherTimer, so the headless self test pumps it too.)</summary>
    static IDisposable After(Action action, double seconds)
    {
        var cts = new System.Threading.CancellationTokenSource();
        _ = System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(seconds), cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) Dispatcher.UIThread.Post(() => { if (!cts.IsCancellationRequested) action(); });
        }, System.Threading.Tasks.TaskScheduler.Default);
        return cts;
    }

    static void Fold(string id)
    {
        if (!_timers.ContainsKey(id)) return;
        _folding.Add(id);
        FoldStarted?.Invoke(id);
        var fold = FoldSeconds();
        if (fold <= 0) { End(id); return; }
        _timers[id] = After(() => End(id), fold);
    }

    static void End(string id)
    {
        if (!_timers.ContainsKey(id)) return;
        Stop(id);
        Ended?.Invoke();
    }

    static void Stop(string id)
    {
        if (_timers.Remove(id, out var timer)) timer.Dispose();
        _folding.Remove(id);
    }

    /// <summary>Drops one row's linger without a rebuild (its caller changes the data, which rebuilds).</summary>
    public static void Cancel(string id) => Stop(id);

    /// <summary>Undo and redo put every pending row back to its true state at once.</summary>
    public static void Clear()
    {
        if (_timers.Count == 0) return;
        foreach (var id in _timers.Keys.ToList()) Stop(id);
        Ended?.Invoke();
    }

    /// <summary>An undo or redo touched these tasks: only their lingers end (others keep going).</summary>
    public static void Clear(IEnumerable<string> ids)
    {
        var any = false;
        foreach (var id in ids.ToList()) if (_timers.ContainsKey(id)) { Stop(id); any = true; }
        if (any) Ended?.Invoke();
    }

    /// <summary>
    /// The tasks as lists should read them: a lingering task (completed in the store) shows as open, so the list's own rules keep it where it was.
    /// Rows are cloned; the stored rows are untouched.
    /// </summary>
    public static List<JsonObject> Overlay(IEnumerable<JsonObject> tasks)
    {
        var list = tasks as List<JsonObject> ?? tasks.ToList();
        if (_timers.Count == 0) return list;
        return list.Select(t =>
        {
            if (!IsLingering(t.Id())) return t;
            var copy = t.Clone();
            copy["completed"] = false;
            return copy;
        }).ToList();
    }
}
