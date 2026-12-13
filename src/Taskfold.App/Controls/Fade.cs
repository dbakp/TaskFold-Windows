using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Taskfold.App.Services;

namespace Taskfold.App.Controls;

/// <summary>XAML switch for a fade-in on appearing (empty states): <c>c:Fade.In="True"</c>. Instant with reduced motion.</summary>
public static class Fade
{
    public static readonly AttachedProperty<bool> InProperty = AvaloniaProperty.RegisterAttached<Control, Control, bool>("In");
    public static bool GetIn(Control c) => c.GetValue(InProperty);
    public static void SetIn(Control c, bool value) => c.SetValue(InProperty, value);

    static Fade() => InProperty.Changed.AddClassHandler<Control>((c, e) =>
    {
        if (e.NewValue is not true) return;
        c.AttachedToVisualTree += (_, _) => Motion.FadeIn(c);
        if (TopLevel.GetTopLevel(c) is not null) Motion.FadeIn(c);
    });
}
