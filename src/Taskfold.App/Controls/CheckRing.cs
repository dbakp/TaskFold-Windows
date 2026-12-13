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
    /// <summary>The colour of the done disc: the task's project colour (the Mac's doneColor). Without it the priority tone fills.</summary>
    public static readonly StyledProperty<IBrush?> DoneFillProperty = AvaloniaProperty.Register<CheckRing, IBrush?>(nameof(DoneFill));
    /// <summary>0 (open ring) to 1 (done disc): animated when <see cref="IsChecked"/> flips, so the fill grows instead of snapping.</summary>
    public static readonly StyledProperty<double> FillProgressProperty = AvaloniaProperty.Register<CheckRing, double>(nameof(FillProgress));

    public int Priority { get => GetValue(PriorityProperty); set => SetValue(PriorityProperty, value); }
    public bool IsChecked { get => GetValue(IsCheckedProperty); set => SetValue(IsCheckedProperty, value); }
    public bool IsHeading { get => GetValue(IsHeadingProperty); set => SetValue(IsHeadingProperty, value); }
    public double Diameter { get => GetValue(DiameterProperty); set => SetValue(DiameterProperty, value); }
    public IBrush? DoneFill { get => GetValue(DoneFillProperty); set => SetValue(DoneFillProperty, value); }
    public double FillProgress { get => GetValue(FillProgressProperty); set => SetValue(FillProgressProperty, value); }

    /// <summary>Raised when the user clicks the ring. The owner performs the completion.</summary>
    public event EventHandler? Toggled;

    bool _hover;

    static CheckRing()
    {
        AffectsRender<CheckRing>(PriorityProperty, IsCheckedProperty, IsHeadingProperty, DiameterProperty, DoneFillProperty, FillProgressProperty);
        AffectsMeasure<CheckRing>(DiameterProperty);
        FocusableProperty.OverrideDefaultValue<CheckRing>(false);
        CursorProperty.OverrideDefaultValue<CheckRing>(new Cursor(StandardCursorType.Hand));
    }

    public CheckRing() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    bool _shown;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // The first state is shown as it is; only a later flip animates.
        Transitions = null;
        FillProgress = IsChecked ? 1 : 0;
        _shown = true;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsCheckedProperty) return;
        if (!_shown || Motion.Reduced) { Transitions = null; FillProgress = IsChecked ? 1 : 0; return; }
        Transitions = [Motion.Double(FillProgressProperty, Motion.Quick)];
        FillProgress = IsChecked ? 1 : 0;
    }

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

        var progress = Math.Clamp(_shown ? FillProgress : IsChecked ? 1 : 0, 0, 1);
        if (progress > 0)
        {
            // The disc grows and the check fades in; the open ring fades out underneath while it does.
            var projectColour = AppTheme.HighContrast ? null : DoneFill as SolidColorBrush;
            IBrush fill = projectColour is { } project ? new SolidColorBrush(project.Color) : new SolidColorBrush(ToColor(tone), Priority is 1 or 2 ? 0.85 : Priority == 3 ? 0.6 : 0.45);
            var ink = projectColour is { } p ? (Luminance(p.Color) > 0.62 ? Color.FromRgb(0x1C, 0x19, 0x1B) : Colors.White) : ToColor(Brand.Ground.Value(dark));
            if (progress < 1) DrawOpen(context, tone, s, centre, radius, dark, 1 - progress);
            var scale = 0.7 + 0.3 * progress;
            using (context.PushOpacity(Math.Min(1, progress * 1.6)))
            using (context.PushTransform(Matrix.CreateTranslation(-centre.X, -centre.Y) * Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(centre.X, centre.Y)))
            {
                context.DrawEllipse(fill, null, centre, Diameter / 2, Diameter / 2);
                using (context.PushOpacity(progress))
                    DrawCheck(context, centre, new Pen(new SolidColorBrush(ink), 1.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round));
            }
            return;
        }
        DrawOpen(context, tone, s, centre, radius, dark, 1);
    }

    static double Luminance(Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    void DrawOpen(DrawingContext context, BrandRgb tone, CheckStrength s, Point centre, double radius, bool dark, double opacity)
    {
        using var _ = context.PushOpacity(opacity);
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
