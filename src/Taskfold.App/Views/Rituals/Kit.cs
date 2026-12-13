using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Rituals;

/// <summary>Small builders so the ritual screens read like the Mac ones: calm cards, quiet buttons, one primary action.</summary>
static class Kit
{
    // ---- Theme-aware brushes (follow the light/dark switch) ----

    public static T Dyn<T>(this T control, AvaloniaProperty property, string key) where T : Control
    {
        control.Bind(property, control.GetResourceObservable(key));
        return control;
    }

    public static Border Fill(this Border b, string key) => b.Dyn(Border.BackgroundProperty, key);
    public static Border Stroke(this Border b, string key = "Separator", double thickness = 1) { b.BorderThickness = new Thickness(thickness); return b.Dyn(Border.BorderBrushProperty, key); }
    public static TextBlock Ink(this TextBlock t, string key) => t.Dyn(TextBlock.ForegroundProperty, key);

    // ---- Text ----

    public static TextBlock Text(string text, params string[] classes)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        foreach (var c in classes) t.Classes.Add(c);
        return t;
    }

    public static TextBlock Secondary(string text) => Text(text, "secondary");
    public static TextBlock Note(string text) => Text(text, "note");
    public static TextBlock Heading(string text) => Text(text, "inspectorTitle");
    public static TextBlock Section(string text) { var t = Text(text, "sectionHeader"); return t.Ink("TextSecondary"); }

    // ---- Layout ----

    public static StackPanel Stack(double spacing, params Control?[] children)
    {
        var s = new StackPanel { Spacing = spacing };
        foreach (var c in children) if (c is not null) s.Children.Add(c);
        return s;
    }

    public static StackPanel Row(double spacing, params Control?[] children)
    {
        var s = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing };
        foreach (var c in children) if (c is not null) s.Children.Add(c);
        return s;
    }

    public static Border Card(Control child, double pad = 16, string fill = "Cell", double radius = 14)
        => new Border { Child = child, Padding = new Thickness(pad), CornerRadius = new CornerRadius(radius) }.Fill(fill).Stroke();

    public static Border Tray(Control child, double pad = 12)
        => new Border { Child = child, Padding = new Thickness(pad), CornerRadius = new CornerRadius(10) }.Fill("Tray");

    public static Border Pill(Control child, string fill = "ChipFill", double h = 9, double v = 4)
        => new Border { Child = child, Padding = new Thickness(h, v), CornerRadius = new CornerRadius(999), HorizontalAlignment = HorizontalAlignment.Left }.Fill(fill);

    public static Control Gap(double height) => new Border { Height = height };

    public static Border Capsule(double fraction, bool caution, double height = 6)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        var track = new Grid { Height = height };
        track.Children.Add(new Border { CornerRadius = new CornerRadius(999) }.Fill("SurfaceSunken"));
        var bar = new Border { CornerRadius = new CornerRadius(999), HorizontalAlignment = HorizontalAlignment.Left }.Fill(caution ? "Caution" : "Accent");
        track.SizeChanged += (_, e) => bar.Width = fraction <= 0 ? 0 : Math.Max(height, e.NewSize.Width * fraction);
        track.Children.Add(bar);
        return new Border { Child = track };
    }

    // ---- Icons ----

    public static SymbolIcon Icon(Symbol symbol, double size = 16, string? ink = null)
    {
        var icon = new SymbolIcon { Symbol = symbol, FontSize = size, VerticalAlignment = VerticalAlignment.Center };
        if (ink is not null) icon.Dyn(TemplatedControl.ForegroundProperty, ink);
        return icon;
    }

    // ---- Buttons ----

    public static Button Btn(string text, Action click, string? kind = "quiet", Symbol? icon = null, bool enabled = true)
    {
        object content = text;
        if (icon is { } symbol) content = Row(8, Icon(symbol, 16), new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        var b = new Button { Content = content, IsEnabled = enabled, HorizontalContentAlignment = HorizontalAlignment.Center };
        if (kind is not null) b.Classes.Add(kind);
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>A key-hint button like the Mac's triage actions: icon, title and the shortcut letter.</summary>
    public static Button Tile(string title, Symbol icon, string key, Action click, bool prominent = false, bool enabled = true, string tint = "TextPrimary")
    {
        var ink = prominent ? "OnAccent" : tint;
        var stack = Stack(4, Icon(icon, 20, ink), Text(title, "chip").Ink(ink), KeyCap(key, prominent));
        foreach (var c in stack.Children) c.HorizontalAlignment = HorizontalAlignment.Center;
        var b = new Button
        {
            Content = stack, IsEnabled = enabled, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(6, 10), CornerRadius = new CornerRadius(12), MinHeight = 68, BorderThickness = new Thickness(0),
        };
        b.Dyn(TemplatedControl.BackgroundProperty, prominent ? "AccentFill" : "ChipFill");
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>A shortcut shown as a key cap, the same shape as on the keyboard shortcuts sheet.</summary>
    public static Border KeyCap(string key, bool onAccent = false)
    {
        var text = new TextBlock { Text = key, FontSize = 12, FontWeight = FontWeight.Medium, HorizontalAlignment = HorizontalAlignment.Center }.Ink(onAccent ? "OnAccent" : "TextPrimary");
        var cap = new Border { Child = text, Padding = new Thickness(6, 1), MinWidth = 22, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1) };
        if (onAccent) { cap.BorderBrush = new SolidColorBrush(Colors.White, 0.55); cap.Background = new SolidColorBrush(Colors.White, 0.14); }
        else cap.Fill("Cell").Stroke("Separator");
        return cap;
    }

    public static Button Link(string text, Action click)
    {
        var b = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left };
        b.Classes.Add("link");
        b.Click += (_, _) => click();
        return b;
    }

    public static Button IconButton(Symbol symbol, string tip, Action click, bool enabled = true)
    {
        var b = new Button { Content = Icon(symbol, 16), IsEnabled = enabled, Width = 32, Height = 32, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center };
        b.Classes.Add("ghost");
        ToolTip.SetTip(b, tip);
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>A button that opens a list of choices.</summary>
    public static Button MenuButton(object content, IEnumerable<(string Title, Action Run, bool Checked)> items, bool ghost = true)
    {
        var b = new Button { Content = content };
        if (ghost) b.Classes.Add("ghost"); else b.Classes.Add("quiet");
        var flyout = new MenuFlyout();
        foreach (var (title, run, isChecked) in items)
        {
            var item = new MenuItem { Header = (isChecked ? "✓  " : "") + title };
            item.Click += (_, _) => run();
            flyout.Items.Add(item);
        }
        b.Flyout = flyout;
        return b;
    }

    public static Border RoundCheck(bool on, Action toggle, double size = 20)
    {
        var inner = new Grid { Width = size, Height = size };
        inner.Children.Add(new Border { CornerRadius = new CornerRadius(size) }.Fill(on ? "Accent" : "Cell").Stroke(on ? "Accent" : "TextSecondary", 1.4));
        if (on) inner.Children.Add(Icon(Symbol.Checkmark, size * 0.6, "OnAccent"));
        var host = new Border { Child = inner, Padding = new Thickness(6), Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand) };
        host.PointerPressed += (_, e) => { toggle(); e.Handled = true; };
        return host;
    }

    // ---- Dialog frame ----

    public static Grid Frame(Control header, Control body, Control? footer, double maxBodyWidth = 640, bool centerVertically = false)
    {
        // Header, body and footer share one centred column (capped at maxBodyWidth plus the 28 px side padding), so a wide window
        // never leaves the content hugging the top-left corner.
        var width = maxBodyWidth + 56;
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        header.Margin = new Thickness(28, 22, 28, 10);
        grid.Children.Add(new Grid { MaxWidth = width, Children = { header } });
        var column = new Grid { MaxWidth = width, VerticalAlignment = centerVertically ? VerticalAlignment.Center : VerticalAlignment.Top };
        column.Children.Add(new Border { Child = body, Padding = new Thickness(28, 6, 28, centerVertically ? 56 : 22) });
        var scroll = new ScrollViewer { Content = column, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 1);
        grid.Children.Add(scroll);
        if (footer is not null)
        {
            var bar = new Border { Child = new Grid { MaxWidth = width, Margin = new Thickness(28, 0), Children = { footer } }, Padding = new Thickness(0, 12) }.Fill("Sidebar");
            var rule = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Top }.Fill("Separator");
            var host = new Grid { Children = { bar, rule } };
            Grid.SetRow(host, 2);
            grid.Children.Add(host);
        }
        return grid;
    }

    public static Control Header(string title, string? trailing, Action? close, string closeText = "Close")
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        grid.Children.Add(Text(title, "contentTitle"));
        if (trailing is not null)
        {
            var t = Text(trailing, "meta").Ink("TextSecondary"); t.VerticalAlignment = VerticalAlignment.Center; t.Margin = new Thickness(0, 0, 14, 0);
            Grid.SetColumn(t, 1); grid.Children.Add(t);
        }
        if (close is not null)
        {
            var b = Btn(closeText, close); Grid.SetColumn(b, 2); b.VerticalAlignment = VerticalAlignment.Center; grid.Children.Add(b);
        }
        return grid;
    }

    /// <summary>Segments like the Mac's step indicator: filled up to the current step, titles underneath.</summary>
    public static Control Steps(IReadOnlyList<string> titles, int current)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(string.Join(",", titles.Select(_ => "*"))), RowDefinitions = new RowDefinitions("Auto,Auto") };
        for (var i = 0; i < titles.Count; i++)
        {
            var bar = new Border { Height = 4, CornerRadius = new CornerRadius(999), Margin = new Thickness(i == 0 ? 0 : 3, 0, i == titles.Count - 1 ? 0 : 3, 0) }.Fill(i <= current ? "Accent" : "SurfaceSunken");
            Grid.SetColumn(bar, i); grid.Children.Add(bar);
            var label = Text(titles[i], "chip"); label.Margin = new Thickness(i == 0 ? 0 : 3, 6, 0, 0);
            label.Ink(i == current ? "TextPrimary" : "TextSecondary");
            Grid.SetColumn(label, i); Grid.SetRow(label, 1); grid.Children.Add(label);
        }
        return grid;
    }

    public static string Dur(int minutes) => DayPlan.Duration(minutes);
}

/// <summary>Shared base: rebuilds from live rows, keeps an overlay slot for nested rituals, and runs writes.</summary>
public abstract class RitualView : UserControl
{
    readonly Grid _root = new();
    readonly ContentControl _overlay = new() { IsVisible = false };
    bool _queued;

    protected RitualView()
    {
        Focusable = true;
        Resources.ThemeDictionaries[Avalonia.Styling.ThemeVariant.Light] = new ResourceDictionary { ["Caution"] = new SolidColorBrush(Color.Parse("#B25E00")) };
        Resources.ThemeDictionaries[Avalonia.Styling.ThemeVariant.Dark] = new ResourceDictionary { ["Caution"] = new SolidColorBrush(Color.Parse("#F2A33A")) };
        Closing = () => Shell.CloseDialog(this);
        _overlay.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _overlay.VerticalContentAlignment = VerticalAlignment.Stretch;
        _overlay.Dyn(TemplatedControl.BackgroundProperty, "Ground");
        _root.Children.Add(_page);
        _root.Children.Add(_overlay);
        Content = _root;
        AttachedToVisualTree += (_, _) => { AppHost.Current.DataChanged += OnData; Dispatcher.UIThread.Post(() => Focus(), DispatcherPriority.Background); };
        DetachedFromVisualTree += (_, _) => AppHost.Current.DataChanged -= OnData;
        KeyDown += OnKey;
    }

    readonly ContentControl _page = new();

    void OnData()
    {
        if (_queued) return;
        _queued = true;
        Dispatcher.UIThread.Post(() => { _queued = false; if (_overlay.IsVisible) return; Rebuild(); }, DispatcherPriority.Background);
    }

    /// <summary>Redraws the page from the current state.</summary>
    protected void Rebuild() => _page.Content = Build();

    protected abstract Control Build();
    protected virtual void OnKey(object? sender, KeyEventArgs e) { }

    /// <summary>Called by the host after construction; draws the first page.</summary>
    protected void Start() => Rebuild();

    /// <summary>Shows a nested ritual on top of this one. It returns through <paramref name="closed"/>.</summary>
    protected void ShowOver(RitualView inner, Action? closed = null)
    {
        inner.Closing = () => { _overlay.IsVisible = false; _overlay.Content = null; Rebuild(); closed?.Invoke(); Focus(); };
        _overlay.Content = inner;
        _overlay.IsVisible = true;
    }

    /// <summary>What closing this view does: the dialog closes unless a host replaced it.</summary>
    public Action Closing { get; set; }

    protected void Close() => Closing();

    /// <summary>Runs an async write and redraws.</summary>
    protected async void Do(Func<Task> work)
    {
        try { await work(); }
        catch (Exception e) when (e is PlannerFailure or PlannerFailureException or InvalidOperationException or ArgumentException) { Shell.Toast?.Invoke(e.Message); }
        Rebuild();
    }

    protected void Toast(string text) => Shell.Toast?.Invoke(text);
}
