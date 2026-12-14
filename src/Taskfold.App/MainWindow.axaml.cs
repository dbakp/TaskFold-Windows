using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.Core;

namespace Taskfold.App;

/// <summary>
/// Shows the sign-in screen or the workspace, following the account mode. Started with <c>startup: true</c> (the real app) it
/// first shows a loading state until <see cref="FinishLoading"/>, remembers its size and position, matches the title bar to the
/// theme and hides to the tray on close. Previews build it without that.
/// </summary>
public partial class MainWindow : Window
{
    const double DefaultWidth = 1380, DefaultHeight = 840;

    AccountMode? _shown;
    readonly bool _startup;
    bool _loading;
    WindowPlacement? _normal;
    readonly DispatcherTimer? _saveTimer;

    public MainWindow() : this(false) { }

    public MainWindow(bool startup)
    {
        InitializeComponent();
        MaximizedFrame.Install(this);
        Shell.Window = this;
        _startup = startup;
        _loading = startup;
        var host = AppHost.Current;
        host.AccountChanged += ShowContent;
        Closed += (_, _) => host.AccountChanged -= ShowContent;

        if (startup)
        {
            Root.Content = new LoadingView();
            RestorePlacement(host.Settings);
            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); PersistPlacement(); };
            PositionChanged += (_, _) => Track();
            Resized += (_, _) => Track();
            PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty) Track(); };
            Opened += (_, _) => { ApplyChrome(); Track(); };
            ActualThemeVariantChanged += (_, _) => ApplyChrome();
            Closing += OnClosing;
            Activated += (_, _) => TitleText.Opacity = 1;
            Deactivated += (_, _) => TitleText.Opacity = 0.6; // the inactive window dims its title like Windows does
            ContrastMode.Changed += _ => ApplyChrome();
            Closed += (_, _) => AppLifecycle.MainWindowClosed();
        }
        else ShowContent();
    }

    /// <summary>Swaps the loading state for the sign-in screen or the workspace.</summary>
    public void FinishLoading()
    {
        _loading = false;
        _shown = null;
        ShowContent();
    }

    /// <summary>Replaces the loading state with what went wrong at startup (a reason, Try again, and Work offline when a local copy exists).</summary>
    public void ShowStartupFailure(string reason, Action retry, Action? workOffline)
    {
        if (!_loading) return;
        if (Root.Content is not LoadingView view) Root.Content = view = new LoadingView();
        view.Fail("Taskfold couldn't open your tasks", reason, retry, workOffline);
    }
    /// <summary>Dims the title bar and notices while a modal layer (expanded task, finder) covers the workspace.</summary>
    internal void SetModalDim(bool on) => TopDim.IsVisible = on;

    void ShowContent()
    {
        if (_loading) return;
        var host = AppHost.Current;
        var signedIn = host.Mode != AccountMode.SignedOut;
        if (_shown is { } was && (was != AccountMode.SignedOut) == signedIn && Root.Content is not null) { _shown = host.Mode; return; }
        _shown = host.Mode;
        Root.Content = signedIn ? new WorkspaceView(host) : new AuthView();
        TitleSidebar.IsVisible = signedIn;
    }

    // ---- Size and position ----

    void RestorePlacement(AppSettings settings)
    {
        var saved = WindowPlacementStore.FromJson(settings.Node(WindowPlacementStore.SettingsKey));
        var result = WindowPlacementLogic.Resolve(saved, ScreenAreas(), DefaultWidth, DefaultHeight, MinWidth, MinHeight);
        Width = result.Width;
        Height = result.Height;
        if (result.HasPosition)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(result.X!.Value, result.Y!.Value);
        }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (result.Maximized) WindowState = WindowState.Maximized;
    }

    IReadOnlyList<ScreenArea> ScreenAreas()
    {
        var list = new List<ScreenArea>();
        try
        {
            foreach (var s in Screens.All)
                list.Add(new ScreenArea(new PixelBox(s.WorkingArea.X, s.WorkingArea.Y, s.WorkingArea.Width, s.WorkingArea.Height), s.Scaling));
        }
        catch (Exception) { /* no screen information: keep what was saved */ }
        return list;
    }

    void Track()
    {
        if (!IsVisible) return;
        if (WindowState == WindowState.Normal)
            _normal = new WindowPlacement(Position.X, Position.Y, ClientSize.Width, ClientSize.Height, false, RenderScaling);
        _saveTimer?.Stop();
        _saveTimer?.Start();
    }

    /// <summary>Saves the window placement now (crash handling and quit).</summary>
    public void PersistNow() => PersistPlacement();

    // ---- Banners ----

    /// <summary>Shows a quiet notice under the title bar, replacing one with the same key. Optional action button and a dismiss button.</summary>
    public void ShowBanner(string key, string message, string? actionLabel = null, Action? action = null, Action? dismissed = null)
    {
        HideBanner(key);
        var text = new TextBlock { Text = message, FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        text.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("TextPrimary"));
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin = new Thickness(16, 6, 8, 6) };
        row.Children.Add(text);
        var bar = new Border { Tag = key, BorderThickness = new Thickness(0, 0, 0, 1), Child = row };
        bar.Bind(Border.BackgroundProperty, this.GetResourceObservable("SurfaceSunken"));
        bar.Bind(Border.BorderBrushProperty, this.GetResourceObservable("Separator"));
        AutomationProperties.SetName(bar, message);
        AutomationProperties.SetLiveSetting(bar, AutomationLiveSetting.Polite);
        if (actionLabel is not null && action is not null)
        {
            var go = new Button { Content = actionLabel, MinHeight = 28, Margin = new Thickness(12, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
            go.Click += (_, _) => action();
            Grid.SetColumn(go, 1);
            row.Children.Add(go);
        }
        var close = new Button { Content = "Dismiss", MinHeight = 28, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        close.Click += (_, _) => { BannerStack.Children.Remove(bar); dismissed?.Invoke(); };
        Grid.SetColumn(close, 2);
        row.Children.Add(close);
        BannerStack.Children.Add(bar);
    }

    public void HideBanner(string key)
    {
        for (var i = BannerStack.Children.Count - 1; i >= 0; i--)
            if (BannerStack.Children[i] is Border b && Equals(b.Tag, key)) BannerStack.Children.RemoveAt(i);
    }

    void PersistPlacement()
    {
        if (_normal is not { } normal) return;
        var placement = normal with { Maximized = WindowState == WindowState.Maximized };
        AppHost.Current.Settings.Set(WindowPlacementStore.SettingsKey, WindowPlacementStore.ToJson(placement));
    }

    // ---- Close, chrome ----

    void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        PersistPlacement();
        if (e.CloseReason == WindowCloseReason.WindowClosing && AppLifecycle.ShouldHideOnClose)
        {
            e.Cancel = true;
            AppLifecycle.FlushEditors();   // hiding keeps the editors alive, so nothing detaches to write them
            Hide();
            return;
        }
        // Really closing: Alt+F4 or the close button with the tray off, Windows shutdown or log-off. The editors write what is typed
        // (and signed-in writes in flight are awaited) before the window and the process go.
        AppLifecycle.PrepareForExit();
    }

    void ApplyChrome()
    {
        // Where the system keeps its own title bar (the client area could not be extended), drawing a second one would stack two.
        TitleBar.IsVisible = IsExtendedIntoWindowDecorations;
        WindowChrome.SetDarkTitleBar(this, ActualThemeVariant == ThemeVariant.Dark);
        // A contrast theme wants solid system colours, not the Mica material.
        WindowChrome.SetBackdrop(this, ContrastMode.IsActive ? WindowBackdrop.None : WindowBackdrop.Mica);
    }
}
