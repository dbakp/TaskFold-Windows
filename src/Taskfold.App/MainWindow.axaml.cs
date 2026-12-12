using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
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
            Hide();
        }
    }

    void ApplyChrome()
    {
        // Where the system keeps its own title bar (the client area could not be extended), drawing a second one would stack two.
        TitleBar.IsVisible = IsExtendedIntoWindowDecorations;
        WindowChrome.SetDarkTitleBar(this, ActualThemeVariant == ThemeVariant.Dark);
        WindowChrome.SetBackdrop(this, WindowBackdrop.Mica);
    }
}
