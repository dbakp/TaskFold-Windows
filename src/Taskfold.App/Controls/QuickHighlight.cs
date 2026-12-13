using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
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
    IReadOnlyList<QuickHighlightSpan> _current = [];
    bool _attached;

    QuickHighlight(TextBox box, Func<string, IReadOnlyList<QuickHighlightSpan>> spans)
    {
        _box = box; _spans = spans;
        IsHitTestVisible = false;
        Focusable = false;
        box.TextChanged += (_, _) => Recompute();
        box.SizeChanged += (_, _) => InvalidateVisual();
        box.AttachedToVisualTree += (_, _) => Attach();
        box.DetachedFromVisualTree += (_, _) => Detach();
        box.PropertyChanged += (_, e) => { if (e.Property == TextBox.FontSizeProperty || e.Property == TextBox.FontFamilyProperty) InvalidateVisual(); };
        if (box.IsAttachedToVisualTree()) Attach();
    }

    /// <summary>The spans currently drawn (for tests and previews).</summary>
    public IReadOnlyList<QuickHighlightSpan> Spans => _current;

    /// <summary>Highlights recognised words in <paramref name="box"/>; <paramref name="spans"/> maps the text to the spans to mark (return none when parsing does not apply).</summary>
    public static QuickHighlight Attach(TextBox box, Func<string, IReadOnlyList<QuickHighlightSpan>> spans) => new(box, spans);

    /// <summary>Highlights using the real quick-entry grammar for the given context.</summary>
    public static QuickHighlight Attach(TextBox box, Func<string, QuickEntry?> parse)
        => new(box, text => parse(text) is { } entry ? QuickEntryHighlight.Spans(text, entry.Tokens) : []);

    /// <summary>Highlight for an "add a task" field: the same grammar the add itself uses (<see cref="TaskActions.AddAsync"/>).</summary>
    public static QuickHighlight Mark(TextBox box, Func<string?>? project = null, ISet<string>? disabled = null)
        => Attach(box, text => AppHost.Current is null || TaskActions.Current is null ? null : TaskActions.Current.Parse(text, project?.Invoke(), disabled));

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
        try { _current = text.Trim().Length == 0 ? [] : _spans(text); } catch { _current = []; }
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
    public static (QuickCompletionPopup Completion, QuickHighlight Highlight) Wire(TextBox box, Func<string?> project, Func<ISet<string>> disabled, Func<JsonObject?> task, bool planning = false)
    {
        var completion = QuickCompletionPopup.Attach(box, project, planning, task());
        var highlight = Attach(box, text => AppHost.Current is null ? null : Services.TaskActions.Current.Parse(text, project(), disabled(), task()));
        return (completion, highlight);
    }
}
