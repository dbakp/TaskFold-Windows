using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>Fixture runtimes and the preview screens of Settings ▸ Agents (the page, its sheets, the activity log and the two questions). Invented names only.</summary>
public static class AgentPreviews
{
    /// <summary>
    /// A runtime over in-memory stores with two paired connections and a short log whose rows point at real tasks of <paramref name="host"/>.
    /// Pass <paramref name="connected"/> false for the switch-on, nothing-connected state.
    /// </summary>
    public static AgentRuntime Fixture(AppHost host, bool connected = true, bool mainSwitch = true)
    {
        var now = DateTimeOffset.Now;
        var vault = new MemorySecretVault();
        var claude = new AgentConnection("7Q4-K2M", "Claude Desktop", AgentKind.ClaudeDesktop, createdAt: now.AddDays(-9), lastUsedAt: now.AddMinutes(-12));
        var script = new AgentConnection("B8N-3XP", "Evening scripts", AgentKind.Other, [AutomationScope.Read], AgentProjectLimit.All, createdAt: now.AddDays(-3), lastUsedAt: now.AddDays(-2));
        var paused = new AgentConnection("H2W-9RD", "Notebook helper", AgentKind.Other, createdAt: now.AddDays(-40), lastUsedAt: now.AddDays(-31), paused: true);
        var connections = connected ? new[] { claude, script, paused } : [];
        foreach (var c in connections) vault.Set(c.SecretReference, "fixture-secret-" + c.Id);

        var tasks = host.Rows("tasks").Where(t => t.StrOr("parent_id").Length == 0 && t.StrOr("title").Length > 0).Take(6).ToList();
        var space = new MemoryAgentWorkspace(host.Snapshot);
        AgentTaskSnapshot Snap(int i, string title) => tasks.Count > i ? space.Snapshot(tasks[i]) : new(Guid.NewGuid().ToString(), title);
        var log = new AgentActivityLog();
        if (connected)
        {
            log.Append(AgentActivityEntry.Read(claude, now.AddMinutes(-40), 24, ["Today", "Inbox"]));
            log.Append(AgentActivityEntry.Added(claude, now.AddMinutes(-31), Snap(0, "Draft the launch checklist")));
            log.Append(AgentActivityEntry.Added(claude, now.AddMinutes(-31), Snap(1, "Book the venue walk-through")));
            var before = Snap(2, "Plan the offsite") with { Priority = 4 };
            log.Append(AgentActivityEntry.Changed(claude, now.AddMinutes(-22), before, before with { Priority = 1, DueDay = DateOnly.FromDateTime(now.Date.AddDays(1)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) }));
            log.Append(AgentActivityEntry.Completed(claude, now.AddMinutes(-12), Snap(3, "Send the invoice")));
            log.Append(AgentActivityEntry.Read(script, now.AddDays(-2), 112, ["Work", "Home"]));
        }

        var runtime = new AgentRuntime(new MemoryAgentState(new AgentPersistedState(new AgentSettings { MainSwitch = mainSwitch }, connections, log)), vault, new ScriptedAgentPrompts())
        {
            Workspace = space,
        };
        runtime.Load();
        return runtime;
    }

    static (AppHost Host, AgentRuntime Runtime) Setup(bool connected = true, bool mainSwitch = true)
    {
        var host = Preview.Fixtures.Host(Path.Combine(Path.GetTempPath(), "taskfold-preview-agents-" + Environment.ProcessId));
        FeatureRegistry.Register();
        var runtime = Fixture(host, connected, mainSwitch);
        AgentServer.UseForPreview(runtime);
        return (host, runtime);
    }

    static Func<Window> Page(bool connected = true, bool mainSwitch = true) => () =>
    {
        Setup(connected, mainSwitch);
        return new Window { Width = 660, Height = 800, Title = "Settings", Content = new SettingsView(SettingsTab.Agents, null) };
    };

    static Func<Window> Sheet(Func<AgentRuntime, Control> make, double height) => () =>
    {
        var (_, runtime) = Setup();
        return new Window { Width = 520, Height = height, Content = make(runtime) };
    };

    static Func<Window> Question(AgentPromptContent content) => () =>
    {
        Setup();
        return new Window { Width = 440, Height = 300, Title = content.Title, Content = AgentViews.PromptView(content, _ => { }) };
    };

    /// <summary>The screens, appended to the preview list.</summary>
    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("agents-page", Page());
        yield return ("agents-empty", Page(connected: false));
        yield return ("agents-off", Page(mainSwitch: false));
        yield return ("agents-connect", Sheet(r => AgentViews.ConnectSheet(r, "R6T-4KE", @"C:\Users\sam\AppData\Local\Taskfold\Taskfold.exe", _ => { }, () => { }), 640));
        yield return ("agents-edit", Sheet(r => AgentViews.EditSheet(r, r.Connections[0], () => { }, _ => System.Threading.Tasks.Task.FromResult(false)), 640));
        yield return ("agents-log", Sheet(r => AgentViews.ActivityView(r), 470));
        yield return ("agents-prompt-pair", Question(AgentPromptContent.Pairing("Claude Desktop", "R6T-4KE", false)));
        yield return ("agents-prompt-bulk", Question(AgentPromptContent.Bulk("Claude", "Add 14 tasks to Work", 14)));
    }
}
