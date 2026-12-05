using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Platform;

/// <summary>
/// The local agent server: the runtime behind Settings ▸ Agents, the per-user named pipe the helper talks to, and the helper entry point
/// (<c>Taskfold.exe --mcp --connection CODE</c>). The logic is in Core (<see cref="AgentRuntime"/>); this class connects it to the window,
/// the data and the pipe. Windows-only pieces (the pipe's access control, DPAPI) are in the services it is given.
/// </summary>
public static class AgentServer
{
    static AgentPipeServer? _pipe;
    static string _attributionKey = "";

    /// <summary>The runtime (null until <see cref="Start"/> ran, or in a process that never starts the app).</summary>
    public static AgentRuntime? Runtime { get; private set; }

    /// <summary>Raised on the UI thread after any change to settings, connections or the log.</summary>
    public static event Action? Changed;

    /// <summary>Creates the runtime on the app's data and starts listening for helpers. Once.</summary>
    public static void Start(AppHost host)
    {
        if (Runtime is not null) return;
        var runtime = new AgentRuntime(new FileAgentState(Path.Combine(host.Paths.Root, "agents.json")), PlatformServices.CreateSecretVault(host.Paths), new WindowsAgentPrompts())
        {
            Workspace = new AppAgentWorkspace(host),
            // Every tool call reads and writes on the UI thread, exactly like a click would.
            Marshal = async work => await Dispatcher.UIThread.InvokeAsync<JsonObject>(work),
        };
        runtime.Load();
        runtime.Changed += () => Dispatcher.UIThread.Post(() => OnChanged(host));
        Runtime = runtime;
        _attributionKey = AttributionKey(runtime);
        try { _pipe = new AgentPipeServer(runtime); _pipe.Start(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Debug.WriteLine("Agent pipe unavailable: " + ex.Message); }
    }

    /// <summary>Stops listening (the app is closing).</summary>
    public static void Stop() { try { _pipe?.Dispose(); } catch (Exception) { /* closing anyway */ } _pipe = null; }

    /// <summary>Previews and self tests show the page on a runtime of their own.</summary>
    public static void UseForPreview(AgentRuntime? runtime) => Runtime = runtime;

    static string AttributionKey(AgentRuntime runtime) => string.Join(",", runtime.AttributionByTask.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + ":" + p.Value.Kind));

    static void OnChanged(AppHost host)
    {
        Changed?.Invoke();
        // A task row shows "Added by Claude" for a day: when that set changes, the lists re-read.
        if (Runtime is { } runtime && AttributionKey(runtime) is var key && key != _attributionKey) { _attributionKey = key; host.NotifyDataChanged(); }
    }

    /// <summary>"Added by Claude", "Changed by Claude"… for a task row, or empty.</summary>
    public static string RowMark(string taskId)
        => Runtime?.Attribution(taskId) is { } a ? AgentLabels.Attribution(a) : "";

    // ---- The helper process ----

    /// <summary>
    /// <c>Taskfold.exe --mcp --connection CODE</c>: speaks MCP over stdio to the agent and forwards each call to the running app over the
    /// pipe, starting the app in the background when it is not running. Returns before Avalonia, a window or the single-instance guard exist.
    /// </summary>
    public static int RunHelper(string[] args)
    {
        var vault = PlatformServices.CreateSecretVault(AppPaths.Current);
        var env = new NamedPipeHelperEnvironment(AgentPipe.CurrentName(), LaunchApp, vault);
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        var version = typeof(AgentServer).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        return AgentHelper.RunAsync(input, output, env, args, version).GetAwaiter().GetResult();
    }

    static void LaunchApp()
    {
        if (PlatformServices.ExecutablePath is not { } exe) return;
        // The shell starts it, so the app does not inherit the pipes the agent gave this helper (which would keep them open after the helper ends).
        Process.Start(new ProcessStartInfo(exe, "--background") { UseShellExecute = true });
    }
}

/// <summary>The workspace an agent works in: the open account's rows, written through <see cref="TaskActions"/> so an agent's change syncs and Ctrl+Z takes it back.</summary>
sealed class AppAgentWorkspace(AppHost host) : IAgentWorkspace
{
    string? _failure;

    public string UserId => host.UserId;
    public TimeZoneInfo Zone => host.Zone;
    public DateTimeOffset Now => DateTimeOffset.Now;
    public IReadOnlyList<PlannerEvent> Events(DateOnly day) => Taskfold.App.Services.CalendarServices.Hub.PlannerEventsBetween(day, day, host.Zone);
    public bool CalendarConnected => Taskfold.App.Services.CalendarServices.Hub.AnyConnected;
    public bool Ready => host.Mode != AccountMode.SignedOut && host.UserId.Length > 0;
    public string? LastError => _failure;
    public IReadOnlyList<JsonObject> Rows(string table) => host.Rows(table);

    public async Task<bool> RunAsync(IReadOnlyList<RowEdit> edits, string label)
    {
        _failure = null;
        var actions = TaskActions.Current;
        void Remember(string message) => _failure = message;
        actions.Failed += Remember;
        try { return await actions.RunUndoableAsync(edits, label); }
        finally { actions.Failed -= Remember; }
    }
}

/// <summary>Asks the person with real windows. They are not modal: the helper that asked waits on the answer, the rest of Taskfold stays usable.</summary>
sealed class WindowsAgentPrompts : IAgentPrompts
{
    public Task<bool> AllowPairingAsync(string client, string code, bool isRepair) => Ask(AgentPromptContent.Pairing(client, code, isRepair), null);

    public Task<bool> AllowBulkAsync(string name, string summary, int count) => Ask(AgentPromptContent.Bulk(name, summary, count), TimeSpan.FromSeconds(45));

    static Task<bool> Ask(AgentPromptContent content, TimeSpan? timeout)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = Dialogs.Make(content.Title, new Border(), 440);
        window.ShowInTaskbar = true; window.Topmost = true; window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.Content = AgentViews.PromptView(content, allowed => { answer.TrySetResult(allowed); window.Close(); });
        window.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) window.Close(); };
        window.Closed += (_, _) => answer.TrySetResult(false);
        window.Show();
        window.Activate();
        if (timeout is { } wait)
        {
            var timer = new DispatcherTimer { Interval = wait };
            timer.Tick += (_, _) => { timer.Stop(); window.Close(); };
            timer.Start();
            window.Closed += (_, _) => timer.Stop();
        }
        return answer.Task;
    }
}
