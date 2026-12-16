using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Controls;

/// <summary>
/// Marks the smart words recognised in a title field while typing (the Mac's QuickAddHighlight): priorities, dates and times, #projects,
/// @labels, repeats and reminders get a soft role-coloured fill and underline drawn over the field. The TextBox stays the only source of text,
/// caret, selection and IME; the overlay never takes focus or clicks.
/// </summary>
public sealed class QuickHighlight : Control
{
    readonly TextBox _box;
    readonly Func<string, IReadOnlyList<QuickHighlightSpan>> _spans;
    readonly QuickComposer? _declines;
    IReadOnlyList<QuickHighlightSpan> _current = [];
    bool _attached;
    int _pressedSpan = -1;
    Point _pressedAt;
    bool _hint;
    object? _tipBefore;

    /// <summary>The hint over a marked word.</summary>
    public const string HintText = "Click to keep as text";
    /// <summary>The cursor over a marked word (tests compare it with the field's).</summary>
    internal static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    QuickHighlight(TextBox box, Func<string, IReadOnlyList<QuickHighlightSpan>> spans, QuickComposer? declines = null)
    {
        _box = box; _spans = spans; _declines = declines;
        IsHitTestVisible = false;
        Focusable = false;
        box.TextChanged += (_, _) => Recompute();
        box.SizeChanged += (_, _) => InvalidateVisual();
        box.AttachedToVisualTree += (_, _) => Attach();
        box.DetachedFromVisualTree += (_, _) => Detach();
        box.PropertyChanged += (_, e) => { if (e.Property == TextBox.FontSizeProperty || e.Property == TextBox.FontFamilyProperty) InvalidateVisual(); };
        if (declines is not null)
        {
            // A click on a marked word keeps it as plain text (the press and release must both be on the word, so a drag that selects it is left alone).
            box.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
            box.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
            box.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
            box.PointerExited += (_, _) => ShowHint(false);
        }
        if (box.IsAttachedToVisualTree()) Attach();
    }

    /// <summary>True while the pointer is over a marked word and the "keep as text" hint shows.</summary>
    public bool IsHintShown => _hint;

    /// <summary>Index of the marked word under a pointer event, or -1. Uses the same glyph rectangles the marks are drawn with.</summary>
    int SpanIndexAt(PointerEventArgs e)
    {
        if (_current.Count == 0) return -1;
        var presenter = _box.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        if (presenter?.TextLayout is not { } layout) return -1;
        var p = e.GetPosition(presenter);
        var text = _box.Text ?? "";
        for (var i = 0; i < _current.Count; i++)
        {
            var span = _current[i];
            if (span.Start < 0 || span.Start + span.Length > text.Length) continue;
            foreach (var rect in layout.HitTestTextRange(span.Start, span.Length)) if (rect.Contains(p)) return i;
        }
        return -1;
    }

    void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressedSpan = -1;
        if (!e.GetCurrentPoint(_box).Properties.IsLeftButtonPressed || e.KeyModifiers != KeyModifiers.None) return;
        var at = SpanIndexAt(e);
        if (at < 0) return;
        _pressedSpan = _current[at].Start; _pressedAt = e.GetPosition(_box);
    }

    void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        var start = _pressedSpan;
        _pressedSpan = -1;
        if (start < 0 || e.InitialPressMouseButton != MouseButton.Left || _declines is null) return;
        var at = SpanIndexAt(e);
        if (at < 0 || _current[at].Start != start) return;
        var moved = e.GetPosition(_box) - _pressedAt;
        if (Math.Abs(moved.X) > 4 || Math.Abs(moved.Y) > 4 || _box.SelectionStart != _box.SelectionEnd) return;
        ShowHint(false);
        _declines.Decline(_current[at]);
    }

    void OnMoved(object? sender, PointerEventArgs e) => ShowHint(SpanIndexAt(e) >= 0);

    void ShowHint(bool on)
    {
        if (on == _hint) return;
        _hint = on;
        if (on)
        {
            _tipBefore = ToolTip.GetTip(_box);
            _box.Cursor = HandCursor;
            ToolTip.SetTip(_box, HintText);
        }
        else
        {
            _box.ClearValue(InputElement.CursorProperty);
            if (_tipBefore is null) _box.ClearValue(ToolTip.TipProperty); else ToolTip.SetTip(_box, _tipBefore);
            _tipBefore = null;
        }
    }

    /// <summary>The spans currently drawn (for tests and previews).</summary>
    public IReadOnlyList<QuickHighlightSpan> Spans => _current;

    /// <summary>Highlights recognised words in <paramref name="box"/>; <paramref name="spans"/> maps the text to the spans to mark (return none when parsing does not apply).</summary>
    public static QuickHighlight Attach(TextBox box, Func<string, IReadOnlyList<QuickHighlightSpan>> spans, QuickComposer? declines = null) => new(box, spans, declines);

    /// <summary>Highlights using the real quick-entry grammar for the given context.</summary>
    public static QuickHighlight Attach(TextBox box, Func<string, QuickEntry?> parse, QuickComposer? declines = null)
        => new(box, text => parse(text) is { } entry ? QuickEntryHighlight.Spans(text, entry.Tokens) : [], declines);

    /// <summary>Highlight for an "add a task" field: the same grammar the add itself uses (<see cref="TaskActions.AddAsync"/>).</summary>
    /// <param name="declines">What the person keeps as text (a click on a marked word); the field's parse leaves those groups alone, and the surface passes them on when it adds.</param>
    public static QuickHighlight Mark(TextBox box, Func<string?>? project = null, ISet<string>? disabled = null, QuickComposer? declines = null)
        => Attach(box, text => AppHost.Current is null || TaskActions.Current is null ? null : TaskActions.Current.Parse(text, project?.Invoke(), declines is null ? disabled : declines.Disabled(disabled)), declines);

    void Attach()
    {
        if (_attached) return;
        var layer = AdornerLayer.GetAdornerLayer(_box);
        if (layer is null) { Dispatcher.UIThread.Post(() => { if (!_attached && _box.IsAttachedToVisualTree()) Attach(); }, DispatcherPriority.Loaded); return; }
        if (layer.Children.Contains(this)) { _attached = true; return; }
        AdornerLayer.SetAdornedElement(this, _box);
        layer.Children.Add(this);
        _attached = true;
        Recompute();
    }

    void Detach()
    {
        if (!_attached) return;
        if (Parent is Panel panel) panel.Children.Remove(this);
        _attached = false;
    }

    /// <summary>Recomputes the spans for the current text and repaints.</summary>
    public void Recompute()
    {
        var text = _box.Text ?? "";
        // An emptied field forgets what was kept as text (the Mac clears it when the field is sent or emptied).
        if (text.Trim().Length == 0) _declines?.ClearDeclined();
        try { _current = text.Trim().Length == 0 ? [] : _spans(text); } catch { _current = []; }
        if (_hint && _current.Count == 0) ShowHint(false);
        InvalidateVisual();
        // The presenter lays its text out after the text changes; paint again once it has.
        Dispatcher.UIThread.Post(InvalidateVisual, DispatcherPriority.Render);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_current.Count == 0) return;
        var presenter = _box.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        if (presenter?.TextLayout is not { } layout || presenter.TranslatePoint(default, this) is not { } origin) return;
        var text = _box.Text ?? "";
        foreach (var span in _current)
        {
            if (span.Start < 0 || span.Start + span.Length > text.Length) continue;
            var brush = Roles.BrushFor(span);
            foreach (var rect in layout.HitTestTextRange(span.Start, span.Length))
            {
                var r = new Rect(rect.X + origin.X, rect.Y + origin.Y, rect.Width, rect.Height);
                context.DrawRectangle(new SolidColorBrush(((ISolidColorBrush)brush).Color, 0.18), null, r.Deflate(new Thickness(0, 1)), 4, 4);
                context.DrawLine(new Pen(brush, 1.5), new Point(r.Left + 1, r.Bottom - 1), new Point(r.Right - 1, r.Bottom - 1));
            }
        }
    }

    /// <summary>Role colours from the theme tokens (dates info, projects success, labels warning, priorities their own tones).</summary>
    static class Roles
    {
        public static IBrush BrushFor(QuickHighlightSpan span)
        {
            var key = span.Role switch
            {
                "date" or "reminder" => "Info",
                "project" => "Success",
                "label" => "Warning",
                "priority" => span.Priority is >= 1 and <= 4 ? "Priority" + span.Priority : "Priority4",
                _ => "TextSecondary",
            };
            return Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var v) && v is ISolidColorBrush b ? b : Brushes.Gray;
        }
    }

    /// <summary>Wires a quick-entry title field with the shared pieces: completion popup and live highlight.</summary>
    public static (QuickCompletionPopup Completion, QuickHighlight Highlight) Wire(TextBox box, Func<string?> project, Func<ISet<string>> disabled, Func<JsonObject?> task, bool planning = false, QuickComposer? declines = null)
    {
        var completion = QuickCompletionPopup.Attach(box, project, planning, task(), declines, declines is null ? null : () => disabled());
        var highlight = Attach(box, text => AppHost.Current is null ? null : Services.TaskActions.Current.Parse(text, project(), declines is null ? disabled() : declines.Disabled(disabled()), task()), declines);
        return (completion, highlight);
    }
}
