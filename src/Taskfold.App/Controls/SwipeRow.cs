using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.Core;

namespace Taskfold.App.Controls;

/// <summary>
/// Hosts a task row's content and slides it sideways, revealing the swipe actions in the strip it leaves (Mac: <c>MacSwipeRow</c>).
/// It draws only; <see cref="Views.Swipe.RowSwipeController"/> owns the gesture. At rest it costs nothing: the content fills the row and the
/// action strip has no size.
/// </summary>
public sealed class SwipeRow : Panel
{
    // Readable darker fills with white labels, as on the Mac.
    static readonly IBrush Green = new SolidColorBrush(Color.FromRgb(0x1F, 0x73, 0x47));
    static readonly IBrush Amber = new SolidColorBrush(Color.FromRgb(0x99, 0x52, 0x0A));
    static readonly IBrush Blue = new SolidColorBrush(Color.FromRgb(0x1F, 0x59, 0xAD));
    static readonly IBrush Red = new SolidColorBrush(Color.FromRgb(0xAD, 0x24, 0x33));

    readonly Grid _strip = new() { IsVisible = false };
    double _offset;
    RowSwipeAction _leading, _trailing;
    bool _completed, _armed;

    /// <summary>Raised when a revealed button is activated.</summary>
    public event Action<RowSwipeCommand>? Activated;

    /// <summary>Creates the host.</summary>
    public SwipeRow()
    {
        ClipToBounds = true;
        Children.Add(_strip);
    }

    /// <summary>The strip that holds the action buttons (hit tests inside it count as a button press).</summary>
    public Control Strip => _strip;
    /// <summary>The displacement of the content (positive: moved right, revealing the leading edge).</summary>
    public double Offset => _offset;

    /// <summary>Shows the row displaced by <paramref name="offset"/> with these edge actions.</summary>
    public void Show(double offset, RowSwipeAction leading, RowSwipeAction trailing, bool completed, bool armed)
    {
        var rebuild = _leading != leading || _trailing != trailing || _completed != completed || _armed != armed || (offset == 0) != (_offset == 0) || Math.Sign(offset) != Math.Sign(_offset);
        _offset = offset; _leading = leading; _trailing = trailing; _completed = completed; _armed = armed;
        if (rebuild) Rebuild();
        // While displaced the row sits on an opaque ground, so a selection or hover fill behind it does not show through the gap.
        Background = offset != 0 && Application.Current is { } app && app.TryGetResource("Ground", ActualThemeVariant, out var ground) ? ground as IBrush : null;
        InvalidateArrange();
    }

    /// <summary>Puts the row back at rest.</summary>
    public void Reset() => Show(0, _leading, _trailing, _completed, false);

    void Rebuild()
    {
        _strip.Children.Clear();
        _strip.ColumnDefinitions.Clear();
        _strip.IsVisible = _offset != 0;
        if (_offset == 0) return;
        if (_offset > 0)
        {
            _strip.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            Add(Button(_leading), 0);
            return;
        }
        if (_armed || _trailing == RowSwipeAction.None)
        {
            _strip.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            Add(Button(_trailing), 0);
        }
        else
        {
            _strip.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            _strip.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            Add(Command("Delete", Symbol.Delete, Red, RowSwipeCommand.Delete), 0);
            Add(Button(_trailing), 1);
        }
    }

    void Add(Control? control, int column)
    {
        if (control is null) return;
        Grid.SetColumn(control, column);
        _strip.Children.Add(control);
    }

    Control? Button(RowSwipeAction action) => action switch
    {
        RowSwipeAction.Complete => Command(_completed ? "Reopen" : "Complete", _completed ? Symbol.ArrowUndo : Symbol.Checkmark, Green, RowSwipeCommand.Complete),
        RowSwipeAction.Tomorrow => Command("Tomorrow", Symbol.WeatherSunny, Amber, RowSwipeCommand.Tomorrow),
        RowSwipeAction.Edit => Command("Edit", Symbol.Edit, Blue, RowSwipeCommand.Edit),
        _ => null,
    };

    Control Command(string title, Symbol symbol, IBrush fill, RowSwipeCommand command)
    {
        var label = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        label.Children.Add(new SymbolIcon { Symbol = symbol, FontSize = 16, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center });
        label.Children.Add(new TextBlock { Text = title, Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeight.Medium, HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center });
        var button = new Button
        {
            Content = label, Background = fill, Foreground = Brushes.White, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(0),
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(4),
            Focusable = false, Cursor = new Cursor(StandardCursorType.Hand),
        };
        // Keep the fill under hover and press (the default button template would lighten it).
        button.Resources["ButtonBackgroundPointerOver"] = fill; button.Resources["ButtonBackgroundPressed"] = fill;
        button.Resources["ButtonForegroundPointerOver"] = Brushes.White; button.Resources["ButtonForegroundPressed"] = Brushes.White;
        Avalonia.Automation.AutomationProperties.SetName(button, title);
        button.Click += (_, e) => { e.Handled = true; Activated?.Invoke(command); };
        return button;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = 0, height = 0;
        foreach (var child in Children)
        {
            if (child == _strip) continue;
            child.Measure(availableSize);
            width = Math.Max(width, child.DesiredSize.Width); height = Math.Max(height, child.DesiredSize.Height);
        }
        return new Size(double.IsInfinity(availableSize.Width) ? width : Math.Max(width, 0), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children)
        {
            if (child == _strip) continue;
            child.Arrange(new Rect(_offset, 0, finalSize.Width, finalSize.Height));
        }
        var magnitude = Math.Min(Math.Abs(_offset), finalSize.Width);
        var width = magnitude;
        _strip.Measure(new Size(Math.Max(width, 0), finalSize.Height));
        _strip.Arrange(new Rect(_offset >= 0 ? 0 : finalSize.Width - width, 0, width, finalSize.Height));
        return finalSize;
    }
}
