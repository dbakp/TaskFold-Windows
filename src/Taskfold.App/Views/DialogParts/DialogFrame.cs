using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Views.Settings;

namespace Taskfold.App.Views.DialogParts;

/// <summary>
/// The one anatomy every dialog shares: the title in the dialog title style, a body with 24 side padding and a 16 gap,
/// and a footer under a hairline with the primary action right-most (Cancel left of it, an optional secondary action far left).
/// The body scrolls when the window is shorter than its content, so nothing is ever cut off at larger text sizes.
/// Escape cancels and Enter accepts through the buttons' IsCancel / IsDefault, as everywhere else.
/// </summary>
public sealed class DialogFrame : ContentControl
{
    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<DialogFrame, string?>(nameof(Title));
    public static readonly StyledProperty<string?> SubtitleProperty = AvaloniaProperty.Register<DialogFrame, string?>(nameof(Subtitle));
    public static readonly StyledProperty<object?> FooterProperty = AvaloniaProperty.Register<DialogFrame, object?>(nameof(Footer));
    public static readonly StyledProperty<object?> LeadingProperty = AvaloniaProperty.Register<DialogFrame, object?>(nameof(Leading));

    /// <summary>Title text, shown at the top in the dialog title style and used as the dialog's accessible name.</summary>
    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    /// <summary>An optional sentence under the title (what the dialog is for).</summary>
    public string? Subtitle { get => GetValue(SubtitleProperty); set => SetValue(SubtitleProperty, value); }
    /// <summary>The right-aligned buttons, Cancel first and the primary action last.</summary>
    public object? Footer { get => GetValue(FooterProperty); set => SetValue(FooterProperty, value); }
    /// <summary>An optional secondary action on the far left of the footer (Delete…, Reset).</summary>
    public object? Leading { get => GetValue(LeadingProperty); set => SetValue(LeadingProperty, value); }

    /// <summary>Side padding of the title, body and footer.</summary>
    public const double Inset = 24;
    /// <summary>Gap between the title block and the body, and between the body and the footer rule.</summary>
    public const double Gap = 16;

    public DialogFrame()
    {
        Template = new FuncControlTemplate<DialogFrame>(Build);
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        TitleProperty.Changed.AddClassHandler<DialogFrame>((f, _) => AutomationProperties.SetName(f, f.Title));
    }

    protected override Type StyleKeyOverride => typeof(ContentControl);

    static Control Build(DialogFrame frame, INameScope scope)
    {
        var title = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(Inset, 22, Inset, 0) };
        title.Classes.Add("inspectorTitle"); title.Classes.Add("dialogTitle");
        title.Bind(TextBlock.TextProperty, frame.GetObservable(TitleProperty));
        title.Bind(Visual.IsVisibleProperty, frame.GetObservable(TitleProperty, t => !string.IsNullOrEmpty(t)));
        var subtitle = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(Inset, 6, Inset, 0) };
        subtitle.Classes.Add("note");
        subtitle.Bind(TextBlock.TextProperty, frame.GetObservable(SubtitleProperty));
        subtitle.Bind(Visual.IsVisibleProperty, frame.GetObservable(SubtitleProperty, t => !string.IsNullOrEmpty(t)));
        var header = new StackPanel { Children = { title, subtitle } };

        var presenter = new ContentPresenter { Name = "PART_ContentPresenter", Margin = new Thickness(Inset, Gap, Inset, Gap) };
        presenter.Bind(ContentPresenter.ContentProperty, frame.GetObservable(ContentProperty));
        presenter.Bind(ContentPresenter.ContentTemplateProperty, frame.GetObservable(ContentTemplateProperty));
        scope.Register("PART_ContentPresenter", presenter);
        // A scroll viewer around the body: it only shows a bar while the body is taller than the window.
        var body = new ScrollViewer { Content = presenter, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };

        var leading = new ContentPresenter { VerticalAlignment = VerticalAlignment.Center };
        leading.Bind(ContentPresenter.ContentProperty, frame.GetObservable(LeadingProperty));
        var footerContent = new ContentPresenter { HorizontalAlignment = HorizontalAlignment.Right };
        footerContent.Bind(ContentPresenter.ContentProperty, frame.GetObservable(FooterProperty));
        var footerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(Inset, 12) };
        footerRow.Children.Add(leading);
        Grid.SetColumn(footerContent, 2); footerRow.Children.Add(footerContent);
        var footer = new Border { Child = footerRow, BorderThickness = new Thickness(0, 1, 0, 0) }
            .Res(Border.BorderBrushProperty, "Separator");
        footer.Bind(Visual.IsVisibleProperty, frame.GetObservable(FooterProperty, f => f is not null));

        // One base for every dialog, whatever window it sits in.
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") }.Res(Panel.BackgroundProperty, "Ground");
        root.Children.Add(header);
        Grid.SetRow(body, 1); root.Children.Add(body);
        Grid.SetRow(footer, 2); root.Children.Add(footer);
        return root;
    }

    /// <summary>The standard right-aligned button row: <paramref name="buttons"/> in order, the primary one last.</summary>
    public static StackPanel Buttons(params Control[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var b in buttons) row.Children.Add(b);
        return row;
    }

    /// <summary>Marks a button as the dialog's Cancel: it takes Escape.</summary>
    public static Button Cancel(Action run, string text = "Cancel")
    {
        var b = new Button { Content = text, IsCancel = true };
        b.Classes.Add("quiet");
        b.Click += (_, _) => run();
        return b;
    }

    /// <summary>The primary button: accent fill, takes Enter.</summary>
    public static Button Primary(string text, Action run, bool isDefault = true)
    {
        var b = new Button { Content = text, IsDefault = isDefault };
        b.Classes.Add("primary");
        b.Click += (_, _) => run();
        return b;
    }

    /// <summary>
    /// Makes a primary button read as a destructive action: a filled danger colour with white text, one clear cue instead of two.
    /// It is never the default button (Enter), so a stray key press cannot delete anything.
    /// </summary>
    public static void MakeDestructive(Button button)
    {
        if (Application.Current is { } app && app.TryGetResource("CrimsonFill", app.ActualThemeVariant, out var fill) && fill is IBrush brush)
            button.Resources["AccentFill"] = brush;
        button.Resources["OnAccent"] = Brushes.White;
        button.IsDefault = false;
    }

    /// <summary>A body made of labelled fields stacked with the standard 16 gap.</summary>
    public static StackPanel Stack(IEnumerable<Control> children)
    {
        var stack = new StackPanel { Spacing = Gap };
        foreach (var c in children) stack.Children.Add(c);
        return stack;
    }
}
