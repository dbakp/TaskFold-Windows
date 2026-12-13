using System;
using System.Linq;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Services;

namespace Taskfold.App.Views;

/// <summary>Motion of the workspace: the strip sliding in and out, and a completed row folding away once its linger is over.</summary>
public partial class WorkspaceView
{
    IDisposable? _stripHiding;
    ListBoxItem? _folded;

    /// <summary>The lists rebuild when a completed row has left, and the folding row animates away when its linger ends.</summary>
    void AttachMotion()
    {
        CompletionLinger.Ended += OnLingerEnded;
        CompletionLinger.FoldStarted += FoldRow;
        TaskList.PointerMoved += OnListHover;
        TaskList.PointerExited += OnListHoverEnd;
    }

    void DetachMotion()
    {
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
