using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Controls;

/// <summary>
/// The task check. Priority is the strength of the ring, not a hue: P1 2.5 crimson with a tint,
/// P2 opaque light crimson, P3 amber, P4 ink (all opaque or above 3:1 on the card, in light and dark; high contrast uses the system text colour).
/// </summary>
public sealed class CheckRing : Control
{
    public static readonly StyledProperty<int> PriorityProperty = AvaloniaProperty.Register<CheckRing, int>(nameof(Priority), 4);
    public static readonly StyledProperty<bool> IsCheckedProperty = AvaloniaProperty.Register<CheckRing, bool>(nameof(IsChecked));
    public static readonly StyledProperty<bool> IsHeadingProperty = AvaloniaProperty.Register<CheckRing, bool>(nameof(IsHeading));
    public static readonly StyledProperty<double> DiameterProperty = AvaloniaProperty.Register<CheckRing, double>(nameof(Diameter), 18);

    public int Priority { get => GetValue(PriorityProperty); set => SetValue(PriorityProperty, value); }
    public bool IsChecked { get => GetValue(IsCheckedProperty); set => SetValue(IsCheckedProperty, value); }
    public bool IsHeading { get => GetValue(IsHeadingProperty); set => SetValue(IsHeadingProperty, value); }
    public double Diameter { get => GetValue(DiameterProperty); set => SetValue(DiameterProperty, value); }

    /// <summary>Raised when the user clicks the ring. The owner performs the completion.</summary>
    public event EventHandler? Toggled;

    bool _hover;

    static CheckRing()
    {
        AffectsRender<CheckRing>(PriorityProperty, IsCheckedProperty, IsHeadingProperty, DiameterProperty);
        AffectsMeasure<CheckRing>(DiameterProperty);
        FocusableProperty.OverrideDefaultValue<CheckRing>(false);
        CursorProperty.OverrideDefaultValue<CheckRing>(new Cursor(StandardCursorType.Hand));
    }

    public CheckRing() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    protected override Size MeasureOverride(Size availableSize) => new(Diameter + 6, Diameter + 6);

    protected override void OnPointerEntered(PointerEventArgs e) { _hover = true; InvalidateVisual(); base.OnPointerEntered(e); }
    protected override void OnPointerExited(PointerEventArgs e) { _hover = false; InvalidateVisual(); base.OnPointerExited(e); }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!IsHeading && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            e.Handled = true;
            Toggled?.Invoke(this, EventArgs.Empty);
        }
        base.OnPointerPressed(e);
    }

    public override void Render(DrawingContext context)
    {
        if (IsHeading) return;
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        var s = Strength(Priority);
        var tone = Tone(Priority, dark);
        var centre = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var radius = Diameter / 2 - s.LineWidth / 2;
        // Transparent hit area so the whole square is clickable.
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));

        if (IsChecked)
        {
            var fill = new SolidColorBrush(ToColor(tone), Priority is 1 or 2 ? 0.85 : Priority == 3 ? 0.6 : 0.45);
            context.DrawEllipse(fill, null, centre, Diameter / 2, Diameter / 2);
            DrawCheck(context, centre, new Pen(new SolidColorBrush(ToColor(Brand.Ground.Value(dark))), 1.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round));
            return;
        }

        var strokeOpacity = dark ? s.StrokeDark : s.StrokeLight;
        var fillOpacity = dark ? s.FillDark : s.FillLight;
        IBrush? inner = fillOpacity > 0 ? new SolidColorBrush(ToColor(AppTheme.HighContrast ? tone : Brand.Crimson.Value(dark)), fillOpacity) : null;
        if (_hover) inner = new SolidColorBrush(ToColor(tone), Math.Max(fillOpacity, 0.10));
        context.DrawEllipse(inner, new Pen(new SolidColorBrush(ToColor(tone), strokeOpacity), s.LineWidth), centre, radius, radius);
        if (_hover) DrawCheck(context, centre, new Pen(new SolidColorBrush(ToColor(tone), 0.7), 1.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round));
    }

    // P3/P4 rings were 1-1.5px at 25-45% (about 1.3:1 on the ground); the ring is the row's main control, so keep it above 3:1 while P4 < P3 < P2 < P1.
    static CheckStrength Strength(int priority) => priority switch
    {
        2 => new(2, true, 1, 1, 0, 0),
        3 => new(1.75, false, 1, 1, 0, 0),
        <= 0 or > 3 => new(1.5, false, 0.55, 0.60, 0, 0),
        _ => CheckStrength.ForPriority(priority),
    };

    // Opaque tones: P2 #D6455C / #FF8FA0 and P3 amber #B25E00 / #F2A33A clear 3:1 against Ground and Cell (matches the Priority2/3 tokens).
    static BrandRgb Tone(int priority, bool dark)
    {
        if (AppTheme.HighContrast && AppTheme.ContrastInk is { } ink) return new BrandRgb(ink.R / 255.0, ink.G / 255.0, ink.B / 255.0);
        return priority switch
        {
            1 => Brand.Crimson.Value(dark),
            2 => dark ? new BrandRgb(1.0, 0x8F / 255.0, 0xA0 / 255.0) : new BrandRgb(0xD6 / 255.0, 0x45 / 255.0, 0x5C / 255.0),
            3 => dark ? new BrandRgb(0xF2 / 255.0, 0xA3 / 255.0, 0x3A / 255.0) : new BrandRgb(0xB2 / 255.0, 0x5E / 255.0, 0),
            _ => Brand.Ink.Value(dark),
        };
    }

    void DrawCheck(DrawingContext context, Point c, IPen pen)
    {
        var u = Diameter / 18.0;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(c.X - 3.6 * u, c.Y + 0.2 * u), false);
            g.LineTo(new Point(c.X - 1.1 * u, c.Y + 2.7 * u));
            g.LineTo(new Point(c.X + 3.8 * u, c.Y - 2.6 * u));
            g.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geometry);
    }

    internal static Color ToColor(BrandRgb c) => Color.FromRgb((byte)BrandRgb.Byte(c.Red), (byte)BrandRgb.Byte(c.Green), (byte)BrandRgb.Byte(c.Blue));
}
