using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.Core;

namespace Taskfold.App.Controls;

/// <summary>
/// A round person avatar (Mac <c>AvatarCircle</c>): the photo scaled to fill and clipped to a circle, else the initials on a tinted circle
/// (also while the photo loads and when it fails), else a person glyph. A hairline ring edges it.
/// </summary>
public sealed class AvatarCircle : UserControl
{
    static readonly double[] Hues = [0.58, 0.08, 0.38, 0.75, 0.95, 0.13];

    string _name = "", _email = "";
    Bitmap? _source;
    double _size = 30;
    readonly Panel _root = new();
    readonly Border _tint = new();
    readonly TextBlock _initials = new() { FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxLines = 1 };
    readonly SymbolIcon _glyph = new() { Symbol = Symbol.Person, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly Image _photo = new() { Stretch = Stretch.UniformToFill, Opacity = 0 };
    readonly Ellipse _ring = new() { StrokeThickness = 0.5, Opacity = 0.14, IsHitTestVisible = false };
    readonly Border _clip = new() { ClipToBounds = true };

    public AvatarCircle()
    {
        _photo.Transitions = [new Avalonia.Animation.DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(150), Easing = new Avalonia.Animation.Easings.CubicEaseOut() }];
        _root.Children.Add(_tint);
        _root.Children.Add(_initials);
        _root.Children.Add(_glyph);
        _root.Children.Add(_photo);
        _clip.Child = _root;
        var host = new Panel();
        host.Children.Add(_clip);
        host.Children.Add(_ring);
        Content = host;
        _ring.Bind(Shape.StrokeProperty, this.GetResourceObservable("TextPrimary"));
        _glyph.Bind(FluentIcons.Avalonia.SymbolIcon.ForegroundProperty, this.GetResourceObservable("TextSecondary"));
        ActualThemeVariantChanged += (_, _) => Update();
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Update();
    }

    public string Name { get => _name; set { _name = value ?? ""; Update(); } }
    public string Email { get => _email; set { _email = value ?? ""; Update(); } }
    public Bitmap? Source { get => _source; set { _source = value; Update(); } }
    public double Size { get => _size; set { _size = value; Update(); } }

    /// <summary>The initials shown (empty when the glyph is).</summary>
    public string Initials => ProfileInitials.Make(_name, _email);
    /// <summary>The hue (0-1) the tint and initials share, from the name or else the email.</summary>
    public double Hue => Hues[ProfileInitials.Bucket(_name.Length > 0 ? _name : _email, Hues.Length)];

    static Color Hsv(double hue, double s, double v, double a = 1) => new HsvColor(a, hue * 360, s, v).ToRgb();

    void Update()
    {
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        Width = Height = _size;
        _clip.Width = _clip.Height = _size;
        _clip.CornerRadius = new CornerRadius(_size / 2);
        _ring.Width = _ring.Height = _size;
        var hue = Hue;
        _tint.Background = new SolidColorBrush(Hsv(hue, 0.5, dark ? 0.8 : 0.85, dark ? 0.28 : 0.22));
        var initials = Initials;
        _initials.IsVisible = initials.Length > 0;
        _glyph.IsVisible = initials.Length == 0;
        _glyph.FontSize = _size * 0.46;
        _initials.Text = initials;
        _initials.FontSize = _size * (initials.EnumerateRunes().Count() == 1 ? 0.44 : 0.38);
        _initials.Foreground = new SolidColorBrush(Hsv(hue, 0.65, dark ? 0.95 : 0.42));
        _photo.Source = _source;
        _photo.Opacity = _source is null ? 0 : 1;
        AutomationProperties.SetName(this, _source is not null ? "Photo of " + _name : "Profile photo");
    }
}
