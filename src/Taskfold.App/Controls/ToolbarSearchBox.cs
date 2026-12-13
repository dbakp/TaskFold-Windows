using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Views.Settings;

namespace Taskfold.App.Controls;

/// <summary>Where the toolbar search looks.</summary>
public enum SearchScope { List, Everywhere }

/// <summary>
/// The one search field of the toolbar (the Mac's <c>ToolbarSearch</c>), in the shape of the Windows 11 AutoSuggestBox: a magnifier inside a
/// rounded field with the placeholder "Search", a bottom accent line while focused, and a compact "This list | Everywhere" switch that shows
/// while the field has the focus or holds text. The host decides what the two scopes do; this control only reports.
/// </summary>
public sealed class ToolbarSearchBox : UserControl
{
    public const string Placeholder = "Search";
    public const string ListName = "This list", EverywhereName = "Everywhere";
    const double IdleWidth = 232, ActiveWidth = 392;

    readonly TextBox _box = new()
    {
        PlaceholderText = Placeholder, BorderThickness = new Thickness(0), FontSize = 13, Background = Brushes.Transparent, MinHeight = 0, Padding = new Thickness(0),
        VerticalContentAlignment = VerticalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };
    readonly Border _frame = new() { Height = 32, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), ClipToBounds = true };
    readonly Border _clear, _scopeHost, _listSegment, _everywhereSegment;
    readonly TextBlock _listLabel = new() { Text = ListName, FontSize = 12, VerticalAlignment = VerticalAlignment.Center }, _everywhereLabel = new() { Text = EverywhereName, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    SearchScope _scope = SearchScope.List;
    bool _listAvailable = true;

    /// <summary>The text changed (typed, cleared or set by the host).</summary>
    public event Action<string>? TextEdited;
    /// <summary>The user picked the other scope.</summary>
    public event Action<SearchScope>? ScopeChosen;
    /// <summary>Enter in the "Everywhere" scope.</summary>
    public event Action<string>? Submitted;
    /// <summary>Enter or Down in the "This list" scope, or Esc on an empty field: the keyboard goes to the list.</summary>
    public event Action? ReturnToList;

    public ToolbarSearchBox()
    {
        Width = IdleWidth;
        var glyph = new SymbolIcon { Symbol = Symbol.Search, FontSize = 15, Margin = new Thickness(10, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        glyph.Res(SymbolIcon.ForegroundProperty, "TextSecondary");

        foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused", "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused" })
            _box.Resources[key] = Brushes.Transparent;
        _box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        AutomationProperties.SetName(_box, "Search");

        var dismiss = new SymbolIcon { Symbol = Symbol.Dismiss, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        dismiss.Res(SymbolIcon.ForegroundProperty, "TextSecondary");
        _clear = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(4), Background = Brushes.Transparent, Child = dismiss, Margin = new Thickness(0, 0, 4, 0), Cursor = new Cursor(StandardCursorType.Hand), IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(_clear, "Clear search");
        ToolTip.SetTip(_clear, "Clear");
        _clear.PointerPressed += (_, e) => { e.Handled = true; _box.Text = ""; _box.Focus(); };

        _listSegment = Segment(_listLabel, SearchScope.List);
        _everywhereSegment = Segment(_everywhereLabel, SearchScope.Everywhere);
        _scopeHost = new Border
        {
            CornerRadius = new CornerRadius(5), Padding = new Thickness(2), Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, IsVisible = false,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Children = { _listSegment, _everywhereSegment } },
        };
        _scopeHost.Res(Border.BackgroundProperty, "ChipFill");
        AutomationProperties.SetName(_scopeHost, "Search scope");

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };
        grid.Children.Add(glyph);
        Grid.SetColumn(_box, 1); grid.Children.Add(_box);
        Grid.SetColumn(_clear, 2); grid.Children.Add(_clear);
        Grid.SetColumn(_scopeHost, 3); grid.Children.Add(_scopeHost);
        _frame.Child = grid;
        _frame.Res(Border.BackgroundProperty, "Surface");
        Content = _frame;

        _box.TextChanged += (_, _) => { TextEdited?.Invoke(Text); UpdateState(); };
        _box.AddHandler(KeyDownEvent, OnKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        UpdateState();
    }

    Border Segment(TextBlock label, SearchScope scope)
    {
        var segment = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 0), Height = 24, Child = label, Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand), Tag = scope };
        AutomationProperties.SetName(segment, label.Text);
        // Reachable by keyboard and screen reader as well: Tab from the field lands on a segment, Space or Enter chooses it and hands the keyboard back to the field.
        segment.Focusable = true; segment.IsTabStop = true;
        segment.BorderThickness = new Thickness(1); segment.BorderBrush = Brushes.Transparent;
        segment.GotFocus += (_, _) => segment.Res(Border.BorderBrushProperty, "Accent");
        segment.LostFocus += (_, _) => segment.BorderBrush = Brushes.Transparent;
        void Choose()
        {
            if (scope == SearchScope.List && !_listAvailable) return;
            if (scope != _scope) ScopeChosen?.Invoke(scope);
            _box.Focus();
        }
        segment.PointerPressed += (_, e) => { e.Handled = true; Choose(); };   // the field keeps the keyboard
        segment.KeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Space or Key.Enter) || e.KeyModifiers != KeyModifiers.None) return;
            e.Handled = true; Choose();
        };
        return segment;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsKeyboardFocusWithinProperty) UpdateState();
    }

    /// <summary>The scope in use.</summary>
    public SearchScope Scope => _scope;

    /// <summary>Whether "This list" can be chosen (there is no list on screen in Calendar, Habits and the like).</summary>
    public bool ListAvailable
    {
        get => _listAvailable;
        set { _listAvailable = value; UpdateState(); }
    }

    /// <summary>The field's text.</summary>
    public string Text
    {
        get => _box.Text ?? "";
        set { if ((_box.Text ?? "") != value) _box.Text = value; }
    }

    /// <summary>The field itself (for the self test and for focus).</summary>
    internal TextBox Box => _box;

    /// <summary>Sets the scope without telling the host.</summary>
    public void SetScope(SearchScope scope) { _scope = scope; UpdateState(); }

    /// <summary>Gives the field the keyboard and selects what it holds.</summary>
    public void FocusBox() { _box.Focus(); _box.SelectAll(); }

    /// <summary>Whether the scope switch shows (the field has the keyboard or holds text).</summary>
    public bool ScopeVisible => _scopeHost.IsVisible;

    void OnKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter when e.KeyModifiers == KeyModifiers.None:
                if (_scope == SearchScope.Everywhere) Submitted?.Invoke(Text); else ReturnToList?.Invoke();
                e.Handled = true; break;
            case Key.Down when _scope == SearchScope.List: ReturnToList?.Invoke(); e.Handled = true; break;
            case Key.Escape:
                if (Text.Length > 0) Text = ""; else ReturnToList?.Invoke();
                e.Handled = true; break;
        }
    }

    void UpdateState()
    {
        var active = IsKeyboardFocusWithin || Text.Length > 0;
        var focused = IsKeyboardFocusWithin;
        _scopeHost.IsVisible = active;
        _clear.IsVisible = Text.Length > 0;
        Width = active ? ActiveWidth : IdleWidth;
        _frame.BorderThickness = focused ? new Thickness(1, 1, 1, 2) : new Thickness(1);
        _frame.Res(Border.BorderBrushProperty, focused ? "Accent" : "Separator");
        Mark(_listSegment, _listLabel, _scope == SearchScope.List, _listAvailable);
        Mark(_everywhereSegment, _everywhereLabel, _scope == SearchScope.Everywhere, true);
    }

    static void Mark(Border segment, TextBlock label, bool on, bool enabled)
    {
        if (on) segment.Res(Border.BackgroundProperty, "Surface"); else segment.Background = Brushes.Transparent;
        label.Res(TextBlock.ForegroundProperty, on ? "TextPrimary" : "TextSecondary");
        label.FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal;
        segment.Opacity = enabled ? 1 : 0.4;
        segment.Cursor = new Cursor(enabled ? StandardCursorType.Hand : StandardCursorType.Arrow);
    }
}
