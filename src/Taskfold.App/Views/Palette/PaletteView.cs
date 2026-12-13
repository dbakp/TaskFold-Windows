using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Models;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Palette;

/// <summary>
/// The command bar (Ctrl+K / Ctrl+F): one search field over tasks, projects, labels, filters, destinations and every app command.
/// Up/Down (or Ctrl+N / Ctrl+P) choose, Enter opens, Esc closes.
/// </summary>
public sealed class PaletteView : UserControl
{
    public const string Placeholder = "Search tasks, projects, labels, and commands";

    readonly TextBox _box = new() { PlaceholderText = Placeholder, BorderThickness = new Thickness(0), FontSize = 17, Background = Brushes.Transparent, VerticalContentAlignment = VerticalAlignment.Center };
    readonly ListBox _list = new() { Background = Brushes.Transparent, Padding = new Thickness(6), BorderThickness = new Thickness(0) };
    // The Mac's empty search state: a title with the query and a hint under it.
    readonly TextBlock _emptyTitle = new() { FontWeight = FontWeight.SemiBold, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center };
    readonly TextBlock _emptyHint = new() { Text = "Check the spelling or try a new search.", FontSize = 12, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
    readonly StackPanel _empty = new() { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24, 40), IsVisible = false };
    List<PaletteRow> _rows = [];
    readonly Func<GlobalSearch.Catalog> _catalog;
    readonly Func<IReadOnlyList<PaletteCommand>> _commands;

    /// <summary>Raised after a choice was made (the host closes the window).</summary>
    public event Action? Done;

    public PaletteView() : this(CurrentCatalog, CurrentCommands) { }

    public PaletteView(Func<GlobalSearch.Catalog> catalog, Func<IReadOnlyList<PaletteCommand>> commands, string? initialQuery = null)
    {
        _catalog = catalog; _commands = commands;
        Width = 640; Height = 460;
        _emptyTitle.Res(TextBlock.ForegroundProperty, "TextPrimary");
        _emptyHint.Res(TextBlock.ForegroundProperty, "TextSecondary");
        _empty.Children.Add(_emptyTitle); _empty.Children.Add(_emptyHint);
        Avalonia.Automation.AutomationProperties.SetLiveSetting(_empty, Avalonia.Automation.AutomationLiveSetting.Polite);
        _list.ItemTemplate = new FuncDataTemplate<PaletteRow>((row, _) => row is null ? null : Cell(row), true);

        var search = new SymbolIcon { Symbol = Symbol.Search, FontSize = 18, Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        search.Res(SymbolIcon.ForegroundProperty, "TextSecondary");
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Height = 52 };
        top.Children.Add(search);
        foreach (var key in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused", "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused" })
            _box.Resources[key] = Brushes.Transparent;
        _box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        Grid.SetColumn(_box, 1); _box.Margin = new Thickness(6, 0);
        top.Children.Add(_box);

        var footer = Ui.Text("↑↓ to move · Enter to open · Esc to close", "meta secondary", wrap: false);
        footer.Margin = new Thickness(16, 8);
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto") };
        var rule1 = new Border { Height = 1 }.Res(Border.BackgroundProperty, "Separator");
        var rule2 = new Border { Height = 1 }.Res(Border.BackgroundProperty, "Separator");
        body.Children.Add(top);
        Grid.SetRow(rule1, 1); body.Children.Add(rule1);
        var center = new Grid { Children = { _list, _empty } };
        Grid.SetRow(center, 2); body.Children.Add(center);
        var bottom = new StackPanel { Children = { rule2, footer } };
        Grid.SetRow(bottom, 3); body.Children.Add(bottom);
        var card = new Border { CornerRadius = new CornerRadius(12), Child = body, BorderThickness = new Thickness(1), ClipToBounds = true };
        card.Res(Border.BackgroundProperty, "Surface"); card.Res(Border.BorderBrushProperty, "Separator");
        Content = card;

        _box.TextChanged += (_, _) => Refresh();
        _box.AddHandler(KeyDownEvent, OnKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _list.DoubleTapped += (_, _) => Choose();
        _list.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == MouseButton.Left && e.Source is Control c && c.FindAncestorOfType<ListBoxItem>() is not null) Choose(); };
        // Right-click on a task result: the shared task menu.
        _list.ContextRequested += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>() is not { DataContext: PaletteRow { Kind: SearchTargetKind.Task } found } item) return;
            if (AppHost.Current.Find("tasks", found.Target) is not { } task) return;
            TaskMenu.Build(AppHost.Current, [task], task, item, new TaskMenuOptions { Open = id => { Done?.Invoke(); Shell.OpenTask?.Invoke(id); } }).Open(item);
            e.Handled = true;
        };
        if (initialQuery is not null) _box.Text = initialQuery;
        Refresh();
        AttachedToVisualTree += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => _box.Focus(), Avalonia.Threading.DispatcherPriority.Input);
    }

    public string Query => _box.Text ?? "";
    /// <summary>The highlighted row (the self test drives the arrow keys).</summary>
    internal int SelectedIndex => _list.SelectedIndex;
    public IReadOnlyList<PaletteRow> Rows => _rows;

    void Refresh()
    {
        _rows = CommandPalette.Rows(_catalog(), _commands(), Query);
        _list.ItemsSource = _rows;
        _empty.IsVisible = _rows.Count == 0;
        if (_rows.Count == 0) _emptyTitle.Text = "No results for \u201C" + Query.Trim() + "\u201D";
        _list.SelectedIndex = _rows.Count > 0 ? 0 : -1;
    }

    void Move(int delta)
    {
        if (_rows.Count == 0) return;
        var index = Math.Clamp((_list.SelectedIndex < 0 ? 0 : _list.SelectedIndex) + delta, 0, _rows.Count - 1);
        _list.SelectedIndex = index;
        _list.ScrollIntoView(index);
    }

    void OnKey(object? sender, KeyEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        switch (e.Key)
        {
            case Key.Down: Move(1); e.Handled = true; break;
            case Key.Up: Move(-1); e.Handled = true; break;
            case Key.N when ctrl: Move(1); e.Handled = true; break;
            case Key.P when ctrl: Move(-1); e.Handled = true; break;
            case Key.PageDown: Move(8); e.Handled = true; break;
            case Key.PageUp: Move(-8); e.Handled = true; break;
            case Key.Enter: Choose(); e.Handled = true; break;
            case Key.Escape: Done?.Invoke(); e.Handled = true; break;
        }
    }

    /// <summary>Does what Enter does for the selected row.</summary>
    public void Choose()
    {
        if (_list.SelectedItem is not PaletteRow row) return;
        var settings = AppHost.Current.Settings;
        switch (row.Kind)
        {
            case SearchTargetKind.Search: _box.Text = row.Target; _box.CaretIndex = row.Target.Length; return;
            case SearchTargetKind.Task:
                Remember(settings, Query); Done?.Invoke();
                Shell.OpenTask?.Invoke(row.Target);
                return;
            case SearchTargetKind.Destination:
                Remember(settings, Query); RememberDestination(settings, row.Target); Done?.Invoke();
                if (ShellSection.FromKey(row.Target) is { } section) Shell.Go(section);
                return;
            default:
                Done?.Invoke();
                // Let the window close first so a command that opens its own dialog gets the focus.
                Avalonia.Threading.Dispatcher.UIThread.Post(() => Shell.Run(row.Target), Avalonia.Threading.DispatcherPriority.Background);
                return;
        }
    }

    static void Remember(AppSettings settings, string query)
    {
        if (query.Trim().Length == 0) return;
        settings.Set(AppSettings.RecentSearches, Rec.ArrayOf(GlobalSearch.RememberSearch(Recent(settings), query)));
    }

    static void RememberDestination(AppSettings settings, string key)
    {
        var list = settings.Node("recentDestinations") is JsonArray a ? a.Select(n => n?.GetValue<string>() ?? "").ToList() : [];
        list.RemoveAll(k => k == key); list.Insert(0, key);
        settings.Set("recentDestinations", Rec.ArrayOf(list.Take(4)));
    }

    static List<string> Recent(AppSettings settings) => settings.Node(AppSettings.RecentSearches) is JsonArray a ? a.Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList() : [];

    // ---- Data ----

    public static GlobalSearch.Catalog CurrentCatalog()
    {
        var host = AppHost.Current;
        var settings = host.Settings;
        return new GlobalSearch.Catalog
        {
            Tasks = host.Rows("tasks").ToList(), Projects = host.Rows("projects").Where(p => !p.Bool("is_archived")).ToList(), Labels = host.Rows("labels").ToList(),
            SavedViews = host.Rows("saved_views").ToList(), SignedIn = host.Mode != AccountMode.SignedOut, OnCalendar = Shell.Model?.Section.Kind == SectionKind.Calendar,
            RecentSearches = Recent(settings),
            RecentDestinations = settings.Node("recentDestinations") is JsonArray a ? a.Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList() : [],
        };
    }

    /// <summary>Every enabled app command except the command bar itself.</summary>
    public static IReadOnlyList<PaletteCommand> CurrentCommands()
        => Shell.Commands.Where(c => c.Id is not ("app.palette" or "app.search") && (c.Enabled?.Invoke() ?? true)).Select(c => new PaletteCommand(c.Id, c.Title.TrimEnd('…', '.'), c.Menu, GestureText.Of(c.Gesture))).ToList();

    // ---- Rows ----

    static Symbol IconFor(string hint) => hint switch
    {
        "task" => Symbol.Circle, "completed" => Symbol.CheckmarkCircle, "project" => Symbol.Folder, "label" => Symbol.NumberSymbol, "filter" => Symbol.Filter,
        "recent" => Symbol.History, "command" => Symbol.Flash, _ => Symbol.ArrowRight,
    };

    static Control Cell(PaletteRow row)
    {
        var icon = new SymbolIcon { Symbol = IconFor(row.Symbol), FontSize = 16, Width = 20, VerticalAlignment = VerticalAlignment.Center };
        icon.Res(SymbolIcon.ForegroundProperty, "TextSecondary");
        var title = new TextBlock { Text = row.Title, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0) };
        var detail = new TextBlock { Text = row.Detail == "Go to" ? "" : row.Detail, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 220 };
        detail.Res(TextBlock.ForegroundProperty, "TextSecondary");
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(10, 7), Background = Brushes.Transparent };
        grid.Children.Add(icon);
        Grid.SetColumn(title, 1); grid.Children.Add(title);
        Grid.SetColumn(detail, 2); grid.Children.Add(detail);
        if (row.Kind == SearchTargetKind.Task && row.Symbol == "completed") title.Opacity = 0.6;
        return grid;
    }
}

/// <summary>
/// Opens the finder. With the main window showing it is an overlay inside that window (a scrim and a card, see <c>WorkspaceView.Finder.cs</c>),
/// so there is no second top-level window and no activation to lose. Only when the main window is hidden (the global hotkey, the tray)
/// does it use this borderless window, which closes after it loses focus (posted, never inside <c>Deactivated</c>).
/// </summary>
public sealed class PaletteWindow : Window
{
    static PaletteWindow? _open;

    /// <summary>The open window form (null when closed); the self test uses it.</summary>
    internal static PaletteWindow? Current => _open;

    /// <summary>True while the window form of the finder is open.</summary>
    public static bool IsWindowOpen => _open is not null;

    public static void Open(string? query = null)
    {
        if (_open is { } existing) { FlyoutClose.Defer(existing); return; }
        if (Shell.Window is { IsVisible: true, WindowState: not WindowState.Minimized } && Shell.Finder?.Invoke(query) == true) return;
        var window = new PaletteWindow(query);
        _open = window;
        window.Closed += (_, _) => _open = null;
        if (Shell.Window is { IsVisible: true } owner) window.Show(owner); else window.Show();
    }

    bool _activatedOnce;

    PaletteWindow(string? query)
    {
        var view = new PaletteView(PaletteView.CurrentCatalog, PaletteView.CurrentCommands, query);
        view.Done += () => FlyoutClose.Defer(this);
        Content = view;
        Width = 640; Height = 460; CanResize = false; ShowInTaskbar = false; WindowDecorations = WindowDecorations.None;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; Topmost = true;
        Activated += (_, _) => _activatedOnce = true;
        Deactivated += (_, _) => { if (_activatedOnce) FlyoutClose.Defer(this); };
    }
}
