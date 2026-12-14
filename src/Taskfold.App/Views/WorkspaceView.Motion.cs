using System;
using System.Linq;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Controls;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views;

/// <summary>Motion of the workspace: the strip sliding in and out, and a completed row folding away once its linger is over.</summary>
public partial class WorkspaceView
{
    IDisposable? _stripHiding;
    ListBoxItem? _folded;

    /// <summary>The lists rebuild when a completed row has left, and the folding row animates away when its linger ends.</summary>
    void AttachMotion()
    {
        _doneSeen = DoneIds();
        _host.DataChanged += OnDataForFlight;
        CompletionLinger.Ended += OnLingerEnded;
        CompletionLinger.FoldStarted += FoldRow;
        TaskList.PointerMoved += OnListHover;
        TaskList.PointerExited += OnListHoverEnd;
    }

    void DetachMotion()
    {
        _host.DataChanged -= OnDataForFlight;
        AbandonFlights();
        CompletionLinger.Ended -= OnLingerEnded;
        CompletionLinger.FoldStarted -= FoldRow;
        TaskList.PointerMoved -= OnListHover;
        TaskList.PointerExited -= OnListHoverEnd;
    }

    // ---- Today ring link: hovering a row lifts its segment of the ring ----

    string? _hoverRing;

    void OnListHover(object? sender, Avalonia.Input.PointerEventArgs e)
    {
        string? id = null;
        if (_model.ShowHero && e.Source is Avalonia.Visual v && v.FindAncestorOfType<ListBoxItem>() is { DataContext: TaskLine line }) id = line.Id;
        LiftRing(id);
    }

    void OnListHoverEnd(object? sender, Avalonia.Input.PointerEventArgs e) => LiftRing(null);

    void LiftRing(string? id)
    {
        if (id == _hoverRing) return;
        _hoverRing = id;
        (TodayHeaderHost.Content as Daily.TodayHeaderView)?.Lift(id);
    }

    // ---- Flight: a completed row sends a mark into the Today ring ----

    /// <summary>The most marks sent for one change (a bulk completion sends a few, not dozens).</summary>
    internal const int MaxFlights = 3;
    HashSet<string> _doneSeen = new(StringComparer.OrdinalIgnoreCase);
    readonly List<(Control Dot, System.Threading.CancellationTokenSource Timer)> _flying = [];

    HashSet<string> DoneIds() => _host.Rows("tasks").Where(t => t.Bool("completed")).Select(t => t.Id()).ToHashSet(StringComparer.OrdinalIgnoreCase);

    void OnDataForFlight()
    {
        try
        {
            var now = DoneIds();
            // Only completions made here (they linger; the linger starts before the save): a task done on another device or by a sync pull sends no mark.
            var fresh = now.Where(id => !_doneSeen.Contains(id) && CompletionLinger.IsLingering(id)).ToList();
            _doneSeen = now;
            if (fresh.Count > 0) FlyToRing(fresh);
        }
        catch (Exception) { /* the mark is decoration: never let it break a data change */ }
    }

    /// <summary>
    /// Sends a small mark from each completed row's ring (at most <see cref="MaxFlights"/>) to the Today ring, ~400 ms, eased, on the overlay layer
    /// (no layout, no hit testing). Returns how many took off: none with reduced motion, off Today, with the ring hidden or the row off screen.
    /// </summary>
    internal int FlyToRing(IEnumerable<string> ids)
    {
        if (Motion.Reduced || !_model.ShowHero) return 0;
        if (TodayHeaderHost.Content is not Daily.TodayHeaderView header) return 0;
        if (OverlayLayer.GetOverlayLayer(this) is not { } layer) return 0;
        if (header.RingCenterIn(layer) is not { } target) return 0;
        var dark = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        var launched = 0;
        foreach (var id in ids)
        {
            if (launched >= MaxFlights) break;
            var item = TaskList.ItemsPanelRoot?.Children.OfType<ListBoxItem>().FirstOrDefault(c => c.DataContext is TaskLine l && string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase));
            var ring = item?.GetVisualDescendants().OfType<CheckRing>().FirstOrDefault();
            if (ring is null || ring.Bounds.Width <= 0) continue;
            if (ring.TranslatePoint(new Point(ring.Bounds.Width / 2, ring.Bounds.Height / 2), layer) is not { } from) continue;
            var pid = _host.Find("tasks", id)?.StrOr("project_id");
            var colour = CheckRing.ToColor(Daily.DailyServices.Hue(_host, pid).Pair.Value(dark));
            Launch(layer, from, target, colour, launched * 70);
            launched++;
        }
        return launched;
    }

    void Launch(Canvas layer, Point from, Point to, Color colour, int delayMs)
    {
        const double size = 10;
        var dot = new Ellipse { Width = size, Height = size, Fill = new SolidColorBrush(colour), IsHitTestVisible = false, Opacity = 0, Tag = "ringFlight" };
        layer.Children.Add(dot);
        Motion.FlightStarted();
        var started = System.Diagnostics.Stopwatch.StartNew();
        // Frames are posted from a delay loop rather than a DispatcherTimer, so the headless self test pumps them too (as CompletionLinger does).
        var timer = new System.Threading.CancellationTokenSource();
        var entry = (Dot: (Control)dot, Timer: timer);
        _flying.Add(entry);
        bool done = false;
        void Place(double t)
        {
            var p = Motion.FlightPoint(from, to, Motion.EaseInOut(t));
            var scale = 1 - 0.4 * t;
            Canvas.SetLeft(dot, p.X - size / 2); Canvas.SetTop(dot, p.Y - size / 2);
            dot.RenderTransformOrigin = RelativePoint.Center;
            dot.RenderTransform = TransformOperations.Parse("scale(" + scale.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
            dot.Opacity = t < 0.1 ? t / 0.1 : t > 0.85 ? Math.Max(0, (1 - t) / 0.15) : 1;
        }
        void Finish()
        {
            if (done) return;
            done = true;
            timer.Cancel();
            _flying.Remove(entry);
            layer.Children.Remove(dot);
            Motion.FlightEnded();
        }
        void Frame()
        {
            if (done) return;
            if (Motion.FlightFreeze is { } frozen) { Place(frozen); return; }
            var t = (started.Elapsed.TotalMilliseconds - delayMs) / Motion.Ms(Motion.Flight);
            if (t >= 1 || !this.IsAttachedToVisualTree()) { Finish(); return; }
            if (t > 0) Place(t);
        }
        Place(0);
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            while (!timer.IsCancellationRequested)
            {
                try { await System.Threading.Tasks.Task.Delay(16, timer.Token); } catch (OperationCanceledException) { return; }
                Dispatcher.UIThread.Post(Frame);
            }
        });
    }

    /// <summary>The marks in the air (for tests).</summary>
    internal int FlightsInAir => _flying.Count;

    void AbandonFlights()
    {
        foreach (var (dot, timer) in _flying.ToList()) { timer.Cancel(); (dot.Parent as Panel)?.Children.Remove(dot); Motion.FlightEnded(); }
        _flying.Clear();
    }

    void OnLingerEnded() { ResetFolded(); QueueRefresh(); }

    // ---- Strip ----

    static TransformOperations Rise(double y) => TransformOperations.Parse($"translateY({y.ToString(System.Globalization.CultureInfo.InvariantCulture)}px)");

    /// <summary>True while the strip is fading out (it is still in the tree until the slide is done).</summary>
    internal bool StripLeaving => _stripHiding is not null;

    void SlideStripIn()
    {
        _stripHiding?.Dispose(); _stripHiding = null;
        Strip.Transitions = null;
        if (Motion.Reduced) { Strip.Opacity = 1; Strip.RenderTransform = null; return; }
        Strip.Opacity = 0;
        Strip.RenderTransform = Rise(12);
        Dispatcher.UIThread.Post(() =>
        {
            Strip.Transitions = StripTransitions();
            Strip.Opacity = 1;
            Strip.RenderTransform = Rise(0);
        }, DispatcherPriority.Render);
    }

    static Transitions StripTransitions() =>
    [
        Motion.Double(OpacityProperty, Motion.Layout),
        new TransformOperationsTransition { Property = RenderTransformProperty, Duration = Motion.Span(Motion.Layout), Easing = new CubicEaseOut() },
    ];

    void HideStrip()
    {
        if (!Strip.IsVisible) return;
        if (Motion.Reduced) { Strip.IsVisible = false; return; }
        if (_stripHiding is not null) return;
        Strip.Transitions = StripTransitions();
        Strip.Opacity = 0;
        Strip.RenderTransform = Rise(12);
        _stripHiding = DispatcherTimer.RunOnce(() =>
        {
            _stripHiding = null;
            Strip.IsVisible = false;
            Strip.Transitions = null; Strip.Opacity = 1; Strip.RenderTransform = null;
        }, Motion.Span(Motion.Layout));
    }

    // ---- Fold ----

    /// <summary>
    /// The completed row fades and collapses (the Mac folds it up along its top edge; there is no 3D here), over CraftMoments' fold duration.
    /// The list rebuilds when the fold ends; with reduced motion the row simply goes.
    /// </summary>
    void FoldRow(string id)
    {
        if (Motion.Reduced) return;
        var item = TaskList.ItemsPanelRoot?.Children.OfType<ListBoxItem>().FirstOrDefault(c => c.DataContext is TaskLine l && string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase));
        if (item is null || item.Bounds.Height <= 0) return;
        ResetFolded();
        _folded = item;
        item.ClipToBounds = true;
        item.Height = item.Bounds.Height;
        item.Transitions = Motion.FoldTransitions();
        Dispatcher.UIThread.Post(() => { item.Opacity = 0; item.MinHeight = 0; item.Height = 0; }, DispatcherPriority.Render);
    }

    /// <summary>The list container is reused: give it back its size and look once its row has gone.</summary>
    void ResetFolded()
    {
        if (_folded is not { } item) return;
        _folded = null;
        item.Transitions = null;
        item.ClearValue(HeightProperty); item.ClearValue(MinHeightProperty); item.ClearValue(OpacityProperty); item.ClearValue(ClipToBoundsProperty);
    }
}
