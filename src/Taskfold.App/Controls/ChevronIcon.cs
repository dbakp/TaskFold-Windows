using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;

namespace Taskfold.App.Controls;

/// <summary>
/// The disclosure chevron: one right-pointing glyph that turns a quarter turn when open, eased over <see cref="Motion.Quick"/>
/// (instantly with reduced motion), instead of swapping between two glyphs.
/// </summary>
public sealed class ChevronIcon : Decorator
{
    public static readonly StyledProperty<bool> IsOpenProperty = AvaloniaProperty.Register<ChevronIcon, bool>(nameof(IsOpen));
    public static readonly StyledProperty<double> FontSizeProperty = AvaloniaProperty.Register<ChevronIcon, double>(nameof(FontSize), 12);
    public static readonly StyledProperty<IBrush?> ForegroundProperty = AvaloniaProperty.Register<ChevronIcon, IBrush?>(nameof(Foreground));

    public bool IsOpen { get => GetValue(IsOpenProperty); set => SetValue(IsOpenProperty, value); }
    public double FontSize { get => GetValue(FontSizeProperty); set => SetValue(FontSizeProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    /// <summary>The turn right now, in degrees (0 closed, 90 open); the transition animates this.</summary>
    public static readonly StyledProperty<double> AngleProperty = AvaloniaProperty.Register<ChevronIcon, double>(nameof(Angle));
    public double Angle { get => GetValue(AngleProperty); private set => SetValue(AngleProperty, value); }

    readonly SymbolIcon _icon = new() { Symbol = Symbol.ChevronRight };
    bool _shown;

    static ChevronIcon() => AngleProperty.Changed.AddClassHandler<ChevronIcon>((c, e) => c.Turn((double)e.NewValue!));

    public ChevronIcon()
    {
        IsHitTestVisible = false;
        Child = _icon;
        _icon.RenderTransformOrigin = RelativePoint.Center;
    }

    void Turn(double angle) => _icon.RenderTransform = TransformOperations.Parse($"rotate({angle.ToString(System.Globalization.CultureInfo.InvariantCulture)}deg)");

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Transitions = null;
        Angle = IsOpen ? 90 : 0;
        _shown = true;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsOpenProperty)
        {
            if (!_shown || Motion.Reduced) { Transitions = null; Angle = IsOpen ? 90 : 0; }
            else { Transitions = [Motion.Double(AngleProperty, Motion.Quick)]; Angle = IsOpen ? 90 : 0; }
        }
        else if (change.Property == FontSizeProperty) { _icon.FontSize = FontSize; }
        else if (change.Property == ForegroundProperty) _icon.Foreground = Foreground;
    }
}
