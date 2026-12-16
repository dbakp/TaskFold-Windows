using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Controls;

/// <summary>
/// A small completion popup under a <see cref="TextBox"/> for quick entry: # project, @ label, + person, and date suggestions, driven by
/// <see cref="QuickCompletionMenu"/> with the real parser. Up/Down choose, Enter or Tab accepts, Esc closes until the text changes again.
/// Nothing is shown unless the caret sits in a word the menu can complete.
/// </summary>
public sealed class QuickCompletionPopup
{
    readonly TextBox _box;
    readonly Func<string?> _project;
    readonly bool _planning;
    readonly JsonObject? _task;
    readonly QuickComposer? _declines;
    readonly Func<IEnumerable<string>>? _extraDisabled;
    readonly Popup _popup;
    readonly Border _surface = new();
    QuickCompletionMenu? _menu;
    int _index;
    bool _suppress;
    string _dismissedFor = "";

    QuickCompletionPopup(TextBox box, Func<string?> project, bool planning, JsonObject? task, QuickComposer? declines, Func<IEnumerable<string>>? extraDisabled)
    {
        _box = box; _project = project; _planning = planning; _task = task; _declines = declines; _extraDisabled = extraDisabled;
        _popup = new Popup
        {
            PlacementTarget = box, Placement = PlacementMode.BottomEdgeAlignedLeft, IsLightDismissEnabled = false, Child = _surface, MinWidth = 260, MaxWidth = 420,
        };
        box.TextChanged += (_, _) => Update();
        box.AddHandler(InputElement.KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        box.LostFocus += (_, _) => Close();
        // Keeping a word as text (a click on it) takes its suggestion away too.
        if (declines is not null) declines.Changed += Update;
        box.PropertyChanged += (_, e) => { if (e.Property == TextBox.CaretIndexProperty) Update(); };
    }

    /// <summary>Adds completion to <paramref name="box"/>. <paramref name="project"/> names the project the text is being entered into, if any.</summary>
    /// <param name="declines">What the person keeps as text: Esc on the open popup adds the groups of the word being completed (the Mac's keepLiteral), and the menu leaves declined groups alone.</param>
    /// <param name="extraDisabled">Groups the surface never reads (a subtask keeps its parent's project), so they are not offered either.</param>
    public static QuickCompletionPopup Attach(TextBox box, Func<string?>? project = null, bool planning = true, JsonObject? task = null, QuickComposer? declines = null, Func<IEnumerable<string>>? extraDisabled = null)
    {
        var popup = new QuickCompletionPopup(box, project ?? (() => null), planning, task, declines, extraDisabled);
        s_byBox.AddOrUpdate(box, popup);
        return popup;
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TextBox, QuickCompletionPopup> s_byBox = new();

    /// <summary>The completion popup attached to a field, if any (a host asks whether Esc belongs to it before closing itself).</summary>
    public static QuickCompletionPopup? For(TextBox box) => s_byBox.TryGetValue(box, out var popup) ? popup : null;

    /// <summary>True while the popup shows choices.</summary>
    public bool IsOpen => _popup.IsOpen;

    /// <summary>True when the popup is open and would use this key itself (a host above the box should leave it alone).</summary>
    public bool Handles(KeyEventArgs e)
        => _popup.IsOpen && (e.Key is Key.Up or Key.Down or Key.Escape || (e.Key is Key.Enter or Key.Tab && e.KeyModifiers == KeyModifiers.None));

    /// <summary>Hides the list until the text changes (a picker opened elsewhere owns the keyboard now, so its Esc must not reach a word).</summary>
    public void Dismiss() { _dismissedFor = _box.Text ?? ""; Close(); }

    /// <summary>Recomputes the choices for the current text and caret.</summary>
    public void Update()
    {
        if (_suppress) return;
        var text = _box.Text ?? "";
        if (text.Length == 0 || text == _dismissedFor || AppHost.Current is not { } host) { Close(); return; }
        try
        {
            // Like the Mac, only declined groups (and the surface's own) switch a menu off; a value picked by hand does not.
            HashSet<string>? disabled = null;
            if (_declines is not null || _extraDisabled is not null)
            {
                var set = new HashSet<string>(_declines?.Declined ?? [], StringComparer.Ordinal);
                if (_extraDisabled?.Invoke() is { } extra) set.UnionWith(extra);
                disabled = set;
            }
            var menu = QuickCompletionAdapter.Menu(host, text, Math.Clamp(_box.CaretIndex, 0, text.Length), _project(), _planning, disabled, _task);
            if (menu.Range is null || menu.Options.Count == 0) { Close(); return; }
            // Words already kept as text are not offered again (the person said this group stays plain text).
            if (_declines is not null && menu.LiteralGroups.Count > 0 && menu.LiteralGroups.All(_declines.Declined.Contains)) { Close(); return; }
            _menu = menu; _index = 0;
            Render();
            if (!_popup.IsOpen) { EnsureParent(); _popup.Open(); }
        }
        catch { Close(); }
    }

    void EnsureParent()
    {
        if (_popup.Parent is null) ((Avalonia.Controls.ISetLogicalParent)_popup).SetParent(_box);
    }

    void Close() { if (_popup.IsOpen) _popup.Close(); _menu = null; }

    void Render()
    {
        if (_menu is null) return;
        _surface.Child = BuildList(_menu, _index, Accept);
        _surface.CornerRadius = new CornerRadius(8); _surface.BorderThickness = new Thickness(1); _surface.Padding = new Thickness(4);
        _surface.Background = Brush("Surface"); _surface.BorderBrush = Brush("Separator");
    }

    static IBrush Brush(string key) => Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var v) && v is IBrush b ? b : Brushes.Gray;

    /// <summary>The list as a control (used by the popup, and by previews to show it without a popup window).</summary>
    public static Control BuildList(QuickCompletionMenu menu, int selected, Action<QuickCompletionOption> pick)
    {
        var stack = new StackPanel { Spacing = 1 };
        if (menu.Prompt.Length > 0) stack.Children.Add(new TextBlock { Text = menu.Prompt, FontSize = 12, Margin = new Thickness(8, 4, 8, 4), Foreground = Brush("TextSecondary") });
        for (var i = 0; i < menu.Options.Count; i++)
        {
            var option = menu.Options[i];
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(8, 5) };
            row.Children.Add(new TextBlock { Text = option.CreatesLabel ? "Create “" + option.Name + "”" : option.Name, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brush("TextPrimary") });
            if (option.Detail.Length > 0) { var d = new TextBlock { Text = option.Detail, FontSize = 12, Margin = new Thickness(12, 0, 0, 0), Foreground = Brush("TextSecondary") }; Grid.SetColumn(d, 1); row.Children.Add(d); }
            var item = new Border { Child = row, CornerRadius = new CornerRadius(6), Background = i == selected ? Brush("SelectionFill") : Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand) };
            var captured = option;
            item.PointerPressed += (_, e) => { e.Handled = true; pick(captured); };
            stack.Children.Add(item);
        }
        return stack;
    }

    void Accept(QuickCompletionOption option)
    {
        if (_menu is null) return;
        var text = _box.Text ?? "";
        if (_menu.Choosing(option, text) is not { } chosen) return;
        _suppress = true;
        try { _box.Text = chosen.Text; _box.CaretIndex = Math.Clamp(chosen.CaretUtf16, 0, chosen.Text.Length); }
        finally { _suppress = false; }
        Close();
        Dispatcher.UIThread.Post(() => { _box.Focus(); Update(); }, DispatcherPriority.Input);
    }

    void OnKey(object? sender, KeyEventArgs e)
    {
        if (!_popup.IsOpen || _menu is null) return;
        switch (e.Key)
        {
            case Key.Down: _index = (_index + 1) % _menu.Options.Count; Render(); e.Handled = true; break;
            case Key.Up: _index = (_index - 1 + _menu.Options.Count) % _menu.Options.Count; Render(); e.Handled = true; break;
            case Key.Tab or Key.Enter when e.KeyModifiers == KeyModifiers.None: e.Handled = true; Accept(_menu.Options[_index]); break;
            case Key.Escape:
                // Esc keeps the word being completed as plain text (it is not read as a date, repeat, project...) and hides the list until the text changes.
                e.Handled = true; _dismissedFor = _box.Text ?? "";
                var literal = _menu.LiteralGroups.ToList();
                Close();
                _declines?.Decline(literal);
                break;
        }
    }
}
