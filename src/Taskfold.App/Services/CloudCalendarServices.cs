using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Taskfold.App.Platform;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>Everything the cloud calendars touch outside the process, so previews and self tests can swap it for fakes (no network, no browser).</summary>
public sealed record CloudSeams(ICloudHttp Http, ICloudCalendarApi Api, ISecretVault Vault, Func<CloudProvider, CloudClient?> Clients, ILoopbackFactory Loopback, IBrowserLauncher Browser);

/// <summary>Opens the sign-in address in the system browser. Only https addresses.</summary>
public sealed class SystemBrowserLauncher : IBrowserLauncher
{
    /// <inheritdoc/>
    public void Open(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) throw new CloudCalendarException(CloudFailure.InvalidResponse);
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { throw new CloudCalendarException(CloudFailure.Unavailable, "Taskfold could not open your browser."); }
    }
}

/// <summary>Device-local settings over <c>settings.json</c>: strings only (the cloud choices and the time-block state). Never synced.</summary>
public sealed class AppDeviceSettings(AppSettings settings) : IDeviceSettings
{
    /// <inheritdoc/>
    public string? Get(string key) => settings.Has(key) ? settings.String(key, "") is { Length: > 0 } s ? s : null : null;
    /// <inheritdoc/>
    public void Set(string key, string? value) { if (value is null) settings.Remove(key); else settings.Set(key, value); }
}

/// <summary>
/// The app's Google and Outlook calendars: sign-in, reading (merged into the hub beside the .ics subscriptions) and the opt-in time blocks.
/// Client ids come from configuration (environment or <c>oauth-clients.json</c>), never from source. Previews and self tests install fakes with
/// <see cref="Attach"/>; the real startup is <see cref="Start"/>.
/// </summary>
public static class CloudCalendarServices
{
    /// <summary>How often time blocks are read back from the calendar (there is no change notification from the cloud).</summary>
    public static readonly TimeSpan ReadBackEvery = TimeSpan.FromMinutes(3);

    static Timer? _timer;
    static AppHost? _host;
    static CancellationTokenSource? _signIn;
    static CancellationTokenSource? _debounce;
    static bool _queued;
    static readonly Dictionary<CloudProvider, string> _messages = new();

    /// <summary>The signed-in accounts, or null before <see cref="Attach"/>.</summary>
    public static CloudAccounts? Accounts { get; private set; }
    /// <summary>The cloud calendar source (also in <see cref="CalendarServices.Hub"/>).</summary>
    public static CloudCalendarSource? Source { get; private set; }
    /// <summary>The time-blocks controller.</summary>
    public static CalendarBlocksController? Blocks { get; private set; }

    /// <summary>Raised on the UI thread when accounts, calendars, status or the time-block state changed.</summary>
    public static event Action? Changed;

    /// <summary>The real seams: real transport, DPAPI vault, loopback listener, system browser, client ids from the environment or the data folder.</summary>
    public static CloudSeams RealSeams(AppHost host)
    {
        var http = new CloudHttp();
        var root = host.Paths.Root;
        var clients = new Dictionary<CloudProvider, CloudClient?>();
        foreach (var p in CloudProviders.All) clients[p] = CloudClientConfig.Resolve(p, root);
        return new CloudSeams(http, new CloudCalendarApi(http), PlatformServices.CreateSecretVault(host.Paths), p => clients[p], new TcpLoopbackFactory(), new SystemBrowserLauncher());
    }

    /// <summary>Builds the source and the time-blocks controller on <paramref name="hub"/>. No timer and no network until <see cref="Start"/> or a refresh.</summary>
    public static void Attach(AppHost host, CalendarEventsHub hub, CloudSeams? seams = null)
    {
        Detach();
        _host = host;
        seams ??= RealSeams(host);
        var accounts = new CloudAccounts(seams.Http, seams.Api, seams.Vault, seams.Clients, seams.Loopback, seams.Browser);
        var settings = new AppDeviceSettings(host.Settings);
        Accounts = accounts;
        Source = new CloudCalendarSource(accounts, seams.Api, settings, () => host.Zone);
        hub.Add(Source);
        Blocks = new CalendarBlocksController(new CloudCalendarBlockStore(accounts, seams.Api), settings, () => host.Zone);
        Blocks.ConfigureLink(() => host.Rows("tasks").ToList(), ApplyLinkAsync);
        Blocks.Bind(host.UserId);
        Blocks.Changed += Raise;
        accounts.Changed += Raise;
        Source.Changed += Raise;
    }

    /// <summary>Real startup: after <see cref="CalendarServices.Initialize"/>, keep time blocks in step with the plan while the app runs.</summary>
    public static void Start(AppHost host)
    {
        if (Blocks is null) return;
        host.AccountChanged += () => { Blocks?.Bind(host.UserId); _ = SyncBlocksAsync(); };
        host.DataChanged += () => ScheduleSync();
        _timer = new Timer(_ => _ = ReadBackAsync(), null, TimeSpan.FromSeconds(20), ReadBackEvery);
    }

    /// <summary>Stops timers and forgets the instances (previews, self tests).</summary>
    public static void Detach()
    {
        _timer?.Dispose(); _timer = null;
        _signIn?.Cancel(); _signIn = null; _debounce?.Cancel(); _debounce = null;
        if (Blocks is not null) Blocks.Changed -= Raise;
        if (Accounts is not null) Accounts.Changed -= Raise;
        if (Source is not null) Source.Changed -= Raise;
        Accounts = null; Source = null; Blocks = null; _messages.Clear();
    }

    static void Raise()
    {
        if (Dispatcher.UIThread.CheckAccess()) { Changed?.Invoke(); return; }
        if (_queued) return;
        _queued = true;
        Dispatcher.UIThread.Post(() => { _queued = false; Changed?.Invoke(); }, DispatcherPriority.Background);
    }

    // ---- Sign-in and calendars ----

    /// <summary>True when this build has a client id for the provider.</summary>
    public static bool IsConfigured(CloudProvider provider) => Accounts?.IsConfigured(provider) ?? false;

    /// <summary>The last sign-in problem for the provider (a plain sentence), or null.</summary>
    public static string? MessageFor(CloudProvider provider) => _messages.GetValueOrDefault(provider);

    /// <summary>Opens the browser to sign in (read-only), then reads the calendars. Failures become <see cref="MessageFor"/>.</summary>
    public static async Task ConnectAsync(CloudProvider provider)
    {
        if (Accounts is not { } accounts || Source is not { } source) return;
        _messages.Remove(provider);
        _signIn?.Cancel();
        var cts = _signIn = new CancellationTokenSource();
        try
        {
            await accounts.ConnectAsync(provider, false, cts.Token).ConfigureAwait(false);
            await source.RefreshAsync(provider).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (CloudCalendarException e) { if (e.Kind != CloudFailure.Cancelled || !cts.IsCancellationRequested) _messages[provider] = e.Message; }
        finally { if (ReferenceEquals(_signIn, cts)) _signIn = null; Raise(); }
    }

    /// <summary>Gives up on a sign-in that waits in the browser.</summary>
    public static void CancelSignIn() { _signIn?.Cancel(); }

    /// <summary>Signs out on this device: tokens removed, calendars and events forgotten. Time blocks that used this account stop.</summary>
    public static void Disconnect(CloudProvider provider)
    {
        if (Accounts is not { } accounts || Source is not { } source) return;
        if (Blocks is { Active: true } blocks && blocks.Provider == provider.Key()) _ = blocks.DisableAsync(false);
        accounts.Disconnect(provider); source.Forget(provider);
        _messages.Remove(provider); Raise();
    }

    /// <summary>Shows or hides one calendar and reads the events of a calendar that was turned on.</summary>
    public static void SetSelected(CloudProvider provider, string remoteId, bool on)
    {
        if (Source is not { } source) return;
        source.SetSelected(provider, remoteId, on);
        if (on) _ = source.RefreshAsync(provider);
    }

    /// <summary>Reads one account's calendars again.</summary>
    public static Task RefreshAsync(CloudProvider? provider = null) => Source?.RefreshAsync(provider) ?? Task.CompletedTask;

    // ---- Time blocks ----

    static async Task<bool> ApplyLinkAsync(IReadOnlyList<LinkAction> actions)
    {
        if (_host is not { } host || TaskActions.Current is not { } tasks) return false;
        var edits = new List<RowEdit>();
        foreach (var action in actions)
        {
            if (host.Find("tasks", action.TaskId) is not { } task) continue;
            edits.Add(RowEdit.Patch(task, action.Fields.Clone()));
        }
        var message = new LinkReconciliation(actions, LinkLedger.Empty).Message ?? "Updated from Calendar";
        return edits.Count == 0 || await Dispatcher.UIThread.InvokeAsync(() => tasks.RunUndoableAsync(edits, message)).ConfigureAwait(false);
    }

    /// <summary>One pass: read back what changed in the calendar, then write. A no-op unless the person turned time blocks on.</summary>
    public static Task SyncBlocksAsync()
        => Blocks is { Active: true } blocks && _host is { } host ? blocks.SyncAsync(host.Rows("tasks").ToList()) : Task.CompletedTask;

    static Task ReadBackAsync() => SyncBlocksAsync();

    static void ScheduleSync()
    {
        if (Blocks is not { Active: true }) return;
        _debounce?.Cancel();
        var cts = _debounce = new CancellationTokenSource();
        _ = Task.Delay(TimeSpan.FromSeconds(2), cts.Token).ContinueWith(t => { if (!t.IsCanceled) _ = SyncBlocksAsync(); }, TaskScheduler.Default);
    }
}
