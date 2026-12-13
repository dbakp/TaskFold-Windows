using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Taskfold.App.Views.Detail;

/// <summary>
/// A cheap drop shadow for a floating card: a few flat translucent rounded rectangles instead of a blurred <c>BoxShadow</c>.
/// A blurred box shadow on a large card is rasterised again every time the content on it scrolls (it measured at 5 to 14 ms of a 20 to 30 ms frame in
/// the off-screen renderer); flat fills cost almost nothing, and the card hides the part under it. It sits beside the card, never inside it:
/// the control is the card's rectangle grown by <see cref="Pad"/> on every side, and it draws only inside itself.
/// </summary>
public sealed class SoftShadow : Control
{
    const int Layers = 10;
    const double Reach = 22, Drop = 8;

    /// <summary>How far the control extends beyond the card on every side.</summary>
    public const double Pad = Reach + Drop;

    /// <summary>The corner radius of the card it belongs to.</summary>
    public double Radius { get; set; } = 14;
    /// <summary>The colour of the shadow (alpha is the opacity of the whole stack right next to the card).</summary>
    public Color Tint { get; set; } = Color.FromArgb(0x50, 0, 0, 0);

    public SoftShadow() { IsHitTestVisible = false; Focusable = false; }

    /// <summary>Puts the shadow behind a card of this size (in the card's own coordinates the shadow starts at -<see cref="Pad"/>).</summary>
    public void Fit(Size card) { Width = card.Width + 2 * Pad; Height = card.Height + 2 * Pad; }

    public override void Render(DrawingContext context)
    {
        var card = new Rect(Pad, Pad, System.Math.Max(0, Bounds.Width - 2 * Pad), System.Math.Max(0, Bounds.Height - 2 * Pad));
        if (card.Width <= 0 || card.Height <= 0) return;
        var each = (byte)System.Math.Max(1, Tint.A / (Layers * 1.5));
        var brush = new ImmutableSolidColorBrush(Color.FromArgb(each, Tint.R, Tint.G, Tint.B));
        // Each layer is larger than the one before; the stack is darkest at the card and fades out to nothing, roughly a blur.
        for (var i = Layers; i >= 1; i--)
        {
            var grow = Reach * i / Layers;
            context.DrawRectangle(brush, null, new Rect(card.X - grow, card.Y - grow + Drop, card.Width + 2 * grow, card.Height + 2 * grow), Radius + grow, Radius + grow);
        }
    }
}
