using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Detail;
using Taskfold.Core;

namespace Taskfold.App.Platform;

/// <summary>
/// Owns the running app: startup order, the main window, tray, global shortcut, reminders, launch arguments and links, and quitting.
/// Only used by the real app (<c>Program.Main</c> → <c>App.OnFrameworkInitializationCompleted</c>); previews and the smoke test never touch it.
/// </summary>
public static class AppLifecycle
{
    static IClassicDesktopStyleApplicationLifetime? _desktop;
    static MainWindow? _window;
    static AppHost? _host;
    static SingleInstance? _instance;
    static TrayController? _tray;
    static GlobalHotKey? _hotKey;
    static Window? _hotKeyHost;
    static RemindersScheduler? _reminders;
    static PlaceMonitor? _places;
    static SoundPlayer? _sound;
    static WidgetPublisher? _widgets;
    static TaskbarBadgeController? _badge;
    static ConnectivityMonitor? _connectivity;
    static bool _quitting, _ready;
    static readonly List<string[]> _pending = new();

    /// <summary>Whether Settings ▸ Show in tray is on (default on, like the Mac's menu bar item).</summary>
    public static bool ShowInTray(AppSettings settings) => settings.Bool(AppSettings.ShowInTray, true);

    /// <summary>True while closing the window should hide it to the tray instead of quitting.</summary>
    public static bool ShouldHideOnClose => !_quitting && _tray is { Visible: true };

    /// <summary>The registered quick-add shortcut, or null when cleared or not registered.</summary>
    public static QuickAddShortcut? QuickAddShortcut => _hotKey?.Current;

    /// <summary>What happened when the shortcut was registered (for Settings ▸ General to show).</summary>
    public static HotKeyResult? HotKeyResult => _hotKey?.LastResult;

    /// <summary>The reminder scheduler (Settings can ask for its snooze delay).</summary>
    public static RemindersScheduler? Reminders => _reminders;

    /// <summary>The place reminder monitor (Settings shows its state).</summary>
    public static PlaceMonitor? Places => _places;

    /// <summary>The first instance's single-instance guard, handed over by <c>Program</c>; disposed by Program after the loop ends.</summary>
    public static void UseInstance(SingleInstance instance)
    {
        _instance = instance;
        instance.Activated += args => HandleLaunch(args);
    }

    // ---- Startup ----

    /// <summary>
    /// Builds everything and shows the loading window. Order: services (<see cref="AppHost"/>, <see cref="TaskActions"/>, features, theme)
    /// → main window in its loading state → tray, shortcut, reminders wiring → account restore → theme → launch arguments.
    /// </summary>
    public static void Begin(IClassicDesktopStyleApplicationLifetime desktop, string[] args)
    {
        _desktop = desktop;
        CrashHandler.Flush = () => { _window?.PersistNow(); };
        ContrastMode.Start();
        TextScaling.Start();
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown; // the tray keeps the app alive while the window is hidden
        var host = _host = AppHost.Create();
        TaskActions.Current = new TaskActions(host);
        FeatureRegistry.Register();
        AppTheme.Apply(host.Settings); // from the local settings file: right before the first frame, no flash

        var plan = LaunchRouter.Plan(args);
        var background = LaunchArguments.Parse(args).Background;
        _window = new MainWindow(startup: true);

        var notifier = PlatformServices.CreateNotifier(a => Dispatcher.UIThread.Post(a));
        _reminders = new RemindersScheduler(host, notifier);
        _places = new PlaceMonitor(host, notifier);
        _sound = new SoundPlayer();
        TaskActions.Current.Completed += OnCompleted;

        _tray = CreateTray(host);
        _tray?.SetVisible(ShowInTray(host.Settings));
        CreateHotKey(host);
        host.Settings.Changed += key => Dispatcher.UIThread.Post(() => OnSettingChanged(host, key));
        desktop.Exit += (_, _) => Cleanup();
        // Windows ending the session (shutdown, log-off) or any other shutdown request: the typed text is written before the process may end.
        desktop.ShutdownRequested += (_, _) => PrepareOnce();

        // The window shows (as "loading") unless the app was started for the background or only to add a task and the tray can keep it.
        var show = plan.ShowWindow || (!background && !(_tray?.Visible ?? false));
        if (show) ShowMainWindow();
        _pending.Add(args);
        _ = FinishStartupAsync(host);
    }

    static async Task FinishStartupAsync(AppHost host)
    {
        try { await host.StartAsync(); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("Account restore failed: " + ex.Message);
            ShowStartupFailure(host, ex);
            return;
        }
        CompleteStartup(host);
    }

    /// <summary>Shows why the workspace did not open, with Try again and (when this PC holds a local copy) Work offline. Nothing else starts until one is chosen.</summary>
    static void ShowStartupFailure(AppHost host, Exception ex)
    {
        ShowMainWindow(); // a start for the background would otherwise fail where nobody can see it
        _window?.ShowStartupFailure(StartupFailureReason(ex),
            retry: () => _ = FinishStartupAsync(host),
            workOffline: host.HasLocalWorkspaceFile ? () => { host.OpenLocal(); CompleteStartup(host); } : null);
    }

    /// <summary>One plain sentence for the loading screen's failure state.</summary>
    public static string StartupFailureReason(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Taskfold isn't allowed to read its data folder. Check the folder's permissions and try again.",
        IOException => "Your task data is in use by another program or the disk can't be read. Close other programs that may be using it and try again.",
        System.Net.Http.HttpRequestException or TaskCanceledException => "Taskfold couldn't reach the internet to open your account. Check your connection and try again.",
        _ => "Something went wrong while opening your tasks. Please try again.",
    };

    static void CompleteStartup(AppHost host)
    {
        AppTheme.Apply(host.Settings);
        _window?.FinishLoading();
        ShowSetAsideNotice(host);
        DailyBackup.Start(host); // a copy at launch when one is due, then a check every half hour for as long as the app stays open
        ReconcileStartupRegistration(host);
        _reminders?.Start();
        _places?.Start();
        CalendarServices.Start(host); // calendar subscriptions: cached events now, a refresh shortly after, then every 30 minutes
        HolidayRefresher.Start(host); // country holiday policies keep the years their reminders reach
        _tray?.SetVisible(ShowInTray(host.Settings));
        AgentServer.Start(host); // after the account is open, so the first agent call finds data
        KeepJumpListCurrent(host);
        StartWidgetsAndBadge(host);
        _ready = true;
        _connectivity = new ConnectivityMonitor(host);
        CrashHandler.OfferRecovery();
        UpdateService.StartDaily(host.Settings); // quiet: at most once a day, a minute after start
        var queued = _pending.ToArray();
        _pending.Clear();
        foreach (var args in queued) HandleLaunch(args, activate: false);
    }

    /// <summary>Writes the taskbar jump list now, and again (at most every few seconds, and only if it changed) when projects change.</summary>
    static void KeepJumpListCurrent(AppHost host)
    {
        if (!OperatingSystem.IsWindows()) return;
        JumpList.Refresh(host);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) => { timer.Stop(); JumpList.Refresh(host); };
        host.DataChanged += () => { if (!timer.IsEnabled) timer.Start(); };
    }

    /// <summary>Starts publishing the widget cards (the Windows widgets provider reads them) and the optional taskbar count.</summary>
    static void StartWidgetsAndBadge(AppHost host)
    {
        try { _widgets = new WidgetPublisher(host); _widgets.Start(); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Widget publishing unavailable: " + ex.Message); }
        if (!OperatingSystem.IsWindows()) return;
        _badge = new TaskbarBadgeController(host, () => _window?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
        _badge.Apply();
    }

    static TrayController? CreateTray(AppHost host)
    {
        try { return new TrayController(host, ShowMainWindow, () => QuickAddWindow.Open(), Quit, () => { ShowMainWindow(); Shell.Run("app.settings"); }); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Tray icon unavailable: " + ex.Message); return null; }
    }

    // ---- Global quick-add shortcut ----

    static void CreateHotKey(AppHost host)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            // The shortcut needs a window handle even when the main window is hidden or was never shown: a tiny off-screen tool window provides it.
            var window = new Window
            {
                Title = "Taskfold", Width = 1, Height = 1, CanResize = false, ShowInTaskbar = false, ShowActivated = false,
                WindowDecorations = WindowDecorations.None, WindowStartupLocation = WindowStartupLocation.Manual, Position = new PixelPoint(-32000, -32000),
            };
            window.Show();
            WindowChrome.MakeQuickAddWindow(window);
            window.Topmost = false;
            _hotKeyHost = window;
            var hotKey = _hotKey = new GlobalHotKey();
            hotKey.Pressed += () => Dispatcher.UIThread.Post(() => QuickAddWindow.Open());
            hotKey.Register(ReadShortcut(host.Settings));
            hotKey.Attach(window);
            ReportHotKey(hotKey.LastResult);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Global shortcut unavailable: " + ex.Message); }
    }

    /// <summary>The shortcut the user chose in settings (the default when never set; null when cleared), whether or not Windows accepted it.</summary>
    public static QuickAddShortcut? ConfiguredShortcut(AppSettings settings) => ReadShortcut(settings);

    static QuickAddShortcut? ReadShortcut(AppSettings settings)
    {
        var node = settings.Node(AppSettings.QuickAddShortcut);
        // The setting may be stored as an object or as the JSON text of one.
        return node is JsonValue v && v.TryGetValue<string>(out var text) ? QuickAddShortcutStore.FromJsonString(text) : QuickAddShortcutStore.FromJson(node);
    }

    static void ReportHotKey(HotKeyResult result)
    {
        if (!result.Success && result.Status is not (HotKeyStatus.Unsupported or HotKeyStatus.NoWindow) && result.Message.Length > 0)
            Shell.Toast?.Invoke(result.Message);
    }

    // ---- Settings that act on the system ----

    static void OnSettingChanged(AppHost host, string key)
    {
        switch (key)
        {
            case AppSettings.ShowInTray:
                _tray?.SetVisible(ShowInTray(host.Settings));
                break;
            case AppSettings.QuickAddShortcut when _hotKey is { } hotKey:
                hotKey.Register(ReadShortcut(host.Settings));
                ReportHotKey(hotKey.LastResult);
                break;
            case AppSettings.Appearance or AppSettings.Accent:
                AppTheme.Apply(host.Settings);
                break;
            case AppSettings.OpenAtLogin:
                ApplyOpenAtLogin(host.Settings);
                break;
        }
    }

    static void ApplyOpenAtLogin(AppSettings settings)
    {
        if (!OperatingSystem.IsWindows() || PlatformServices.ExecutablePath is not { } exe) return;
        try
        {
            var startup = PlatformServices.CreateStartupRegistration();
            if (settings.Bool(AppSettings.OpenAtLogin)) startup.Enable(exe); else startup.Disable();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            System.Diagnostics.Debug.WriteLine("Open at login failed: " + ex.Message);
        }
    }

    /// <summary>Keeps the Run key pointing at this exe when the user moved or updated the install.</summary>
    static void ReconcileStartupRegistration(AppHost host)
    {
        if (!OperatingSystem.IsWindows() || PlatformServices.ExecutablePath is not { } exe) return;
        try
        {
            var startup = PlatformServices.CreateStartupRegistration();
            if (host.Settings.Bool(AppSettings.OpenAtLogin) && !startup.IsEnabledFor(exe)) startup.Enable(exe);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            System.Diagnostics.Debug.WriteLine("Startup registration failed: " + ex.Message);
        }
    }

    // ---- Completion sound ----

    static void OnCompleted()
    {
        if (_host is { } host && host.Settings.Bool(AppSettings.PlayCompletionSound, true)) _sound?.Play(SoundEffect.Complete);
    }

    // ---- Launch arguments and links ----

    /// <summary>Handles the arguments of a second launch (forwarded by <see cref="SingleInstance"/>) or the first one's queued arguments.</summary>
    public static void HandleLaunch(string[] args, bool activate = true)
    {
        var plan = LaunchRouter.Plan(args);
        if (plan.Quit) { Quit(); return; }
        if (plan.ShowWindow && activate) ShowMainWindow();
        if (!_ready) { if (activate) _pending.Add(args); return; }
        foreach (var action in plan.Actions) Apply(action);
    }

    static void Apply(LaunchAction action)
    {
        try
        {
            switch (action.Kind)
            {
                case LaunchActionKind.QuickAdd: QuickAddWindow.Open(action.Value); break;
                case LaunchActionKind.CompleteGoogleSignIn:
                    if (AuthView.PendingGoogle is { } auth && action.Value is { } url) _ = CompleteGoogle(auth, url);
                    break;
                case LaunchActionKind.OpenTask when action.Value is { } id: if (_host is { } taskHost) OpenLinkedTask(taskHost, id, action.Account); else Shell.OpenTask?.Invoke(id); break;
                case LaunchActionKind.OpenProject when action.Value is { } project: Shell.Go(ShellSection.Of(TaskScope.Project(project))); break;
                case LaunchActionKind.GoToday: Shell.Go(ShellSection.Of(TaskScope.Today)); break;
                case LaunchActionKind.GoInbox: Shell.Go(ShellSection.Of(TaskScope.Inbox)); break;
                case LaunchActionKind.GoUpcoming: Shell.Go(ShellSection.Of(TaskScope.Upcoming)); break;
                case LaunchActionKind.OpenSettings: Shell.Run("app.settings"); break;
                case LaunchActionKind.Search: Shell.Run("app.palette"); break;
                case LaunchActionKind.GoAll: Shell.Run("go.all"); break;
                case LaunchActionKind.GoCalendar: Shell.Run("go.calendar"); break;
                case LaunchActionKind.OpenFocus: Shell.Run("focus.open"); break;
                case LaunchActionKind.OpenInvitations: Shell.Run("project.invitations"); break;
                case LaunchActionKind.OpenLabel when action.Value is { } label: Shell.Go(ShellSection.Of(TaskScope.Label(label))); break;
                case LaunchActionKind.OpenView when action.Value is { } view: Shell.Go(ShellSection.Of(TaskScope.Saved(view))); break;
                case LaunchActionKind.Notification when action.Notification is { } n: _reminders?.Handle(n); break;
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Launch action failed: " + ex.Message); }
    }

    /// <summary>
    /// Opens the task of a <c>taskfold://task/…</c> link (the "Copy link" item makes them, the Mac uses the same format). A link made under another
    /// account, or for a task that is gone, opens nothing and says so in a toast.
    /// </summary>
    internal static TaskLinkOutcome OpenLinkedTask(AppHost host, string id, string? account)
    {
        var outcome = TaskLinkAccess.Decide(account, host.UserId, host.Find("tasks", id) is not null);
        switch (outcome)
        {
            case TaskLinkOutcome.Open: Shell.OpenTask?.Invoke(id); break;
            case TaskLinkOutcome.OtherAccount: Shell.Toast?.Invoke("This link belongs to another account"); break;
            default: Shell.Toast?.Invoke("That task is not available"); break;
        }
        return outcome;
    }

    static async Task CompleteGoogle(AuthView auth, string url)
    {
        try { await auth.CompleteGoogleAsync(url); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Google sign-in callback failed: " + ex.Message); }
    }

    // ---- Window and quit ----

    /// <summary>Brings the main window to the front (showing it if it was hidden in the tray).</summary>
    public static void ShowMainWindow()
    {
        if (_window is not { } window) return;
        if (_desktop is not null) _desktop.MainWindow ??= window;
        WindowChrome.BringToForeground(window);
        _badge?.Apply(force: true); // the taskbar button is recreated when the window comes back from the tray
    }

    /// <summary>The main window really closed (not hidden): the app ends.</summary>
    public static void MainWindowClosed() => Quit();

    /// <summary>Quits for real (tray menu, Ctrl+Q, closing with the tray off).</summary>
    public static void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        PrepareOnce();
        try { _reminders?.ScheduleAhead(); } catch (Exception) { /* best effort */ }
        _desktop?.Shutdown();
    }

    /// <summary>How long quitting waits for signed-in writes already started to reach disk. The engine persists before a commit returns, so this is normally instant.</summary>
    static readonly TimeSpan SaveWait = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Everything the app must do before the process may end, whichever way it ends (tray Quit, Ctrl+Q, the window closing, Alt+F4, Windows shutdown or
    /// log-off): every open editor writes what is typed (nothing waits for the field to lose focus), signed-in writes still in flight are awaited,
    /// and what is still unsaved (or an unsent comment) is kept on this device. Safe to call more than once. False when a write did not finish in time.
    /// </summary>
    public static bool PrepareForExit()
    {
        ExitPasses++;
        var finished = true;
        try
        {
            TaskDetailView.FlushAll();
            finished = (_host ?? AppHost.Current)?.WaitForWrites(SaveWait) ?? true;
            TaskDetailView.CheckpointAll();
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Flush before exit failed: " + ex.Message); }
        try { _window?.PersistNow(); } catch (Exception) { }
        return finished;
    }

    static bool _exitPrepared, _exitFinished = true;

    /// <summary>How many times the exit work really ran (self tests).</summary>
    internal static int ExitPasses;

    /// <summary>Quit, the session ending and the window closing all lead here: the work (which may wait up to 3 s for writes) runs once per exit.</summary>
    internal static bool PrepareOnce()
    {
        if (_exitPrepared) return _exitFinished;
        _exitPrepared = true;
        return _exitFinished = PrepareForExit();
    }

    /// <summary>Forgets that the exit work ran (self tests only).</summary>
    internal static void ResetExitForTests() { _exitPrepared = false; _exitFinished = true; ExitPasses = 0; }

    /// <summary>The window is going to the tray (or away): editors write what is typed now, without waiting.</summary>
    public static void FlushEditors()
    {
        try { TaskDetailView.FlushAll(); } catch (Exception) { /* best effort: closing the window flushes again */ }
    }

    /// <summary>
    /// When the workspace file could not be read at launch and was set aside whole, says so under the title bar with a way to the Back up view (where the
    /// original can be exported and a recovery copy restored).
    /// </summary>
    static void ShowSetAsideNotice(AppHost host)
    {
        if (host.SetAsideFile is null || _window is not { } window) return;
        window.ShowBanner("setaside", "Taskfold could not read your saved workspace on this PC, so the original file was set aside untouched. Restore a recovery copy, or export the original for repair.",
            "Open back up and restore", () => Shell.Run("file.backup"));
    }

    static void Cleanup()
    {
        _quitting = true;
        try { DailyBackup.Stop(); } catch (Exception) { }
        try { _tray?.Dispose(); } catch (Exception) { /* closing anyway */ }
        try { _hotKey?.Dispose(); } catch (Exception) { }
        try { _hotKeyHost?.Close(); } catch (Exception) { }
        try { _reminders?.Dispose(); } catch (Exception) { }
        try { _widgets?.Dispose(); } catch (Exception) { }
        try { _badge?.Dispose(); } catch (Exception) { }
        try { _connectivity?.Dispose(); } catch (Exception) { }
        AgentServer.Stop();
    }
}
