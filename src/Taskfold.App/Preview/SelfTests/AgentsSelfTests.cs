using System.Linq;
using Avalonia.Controls;
using Taskfold.App.Platform;
using Taskfold.App.Views.Settings;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Settings ▸ Agents: the page on a fixture runtime, its sheets, the activity log with Undo, the two questions, and the "added by" mark.</summary>
internal static class AgentsSelfTests
{
    public static void Run()
    {
        Group("agents", PageStates);
        Group("agents", Sheets);
        Group("agents", Log);
        Group("agents", Questions);
        Group("agents", Marks);
        AgentServer.UseForPreview(null);
    }

    static (AgentRuntime Runtime, Window Window) Page(bool connected = true, bool mainSwitch = true)
    {
        var host = Filled();
        var runtime = AgentPreviews.Fixture(host, connected, mainSwitch);
        AgentServer.UseForPreview(runtime);
        var window = Show(new SettingsView(SettingsTab.Agents), 700, 800);
        Pump(6);
        return (runtime, window);
    }

    static void PageStates()
    {
        var (_, off) = Page(mainSwitch: false);
        Check(HasText(off, "Let AI agents use Taskfold on this PC"), "the page shows the main switch");
        Check(!HasText(off, "Connections"), "with the switch off nothing else is offered");
        Close(off);

        var (runtime, on) = Page();
        Avalonia.Visual root = on;
        Check(HasText(root, "Connections") && HasText(root, "Safety"), "with the switch on the connections and the safety settings show");
        foreach (var connection in runtime.Connections) Check(HasText(root, connection.DisplayName), $"{connection.DisplayName} is listed");
        Check(HasText(root, "Paused"), "a paused connection says so");
        Check(ButtonNamed(root, "Open activity log") is not null && ButtonNamed(root, "Connect an agent") is not null, "Open activity log and Connect an agent are offered");
        Close(on);

        var (_, empty) = Page(connected: false);
        Check(HasText(empty, "No agents connected"), "an empty list says no agents are connected");
        Close(empty);
    }

    static void Sheets()
    {
        var host = Filled();
        var runtime = AgentPreviews.Fixture(host);
        var connect = Show(AgentViews.ConnectSheet(runtime, "R6T-4KE", @"C:\Taskfold\Taskfold.exe", _ => { }, () => { }), 540, 680);
        Check(HasText(connect, "R6T-4KE") && HasText(connect, "--mcp"), "the connect sheet shows the code and the helper line");
        Check(HasText(connect, "Not available to agents"), "Delete is shown as unavailable");
        Close(connect);

        var edit = Show(AgentViews.EditSheet(runtime, runtime.Connections[0], () => { }, _ => System.Threading.Tasks.Task.FromResult(false)), 540, 680);
        Check(HasText(edit, "Edit connection") && HasText(edit, "Code " + runtime.Connections[0].Id), "the edit sheet names the connection");
        var pause = ButtonNamed(edit, "Pause");
        Check(pause is not null, "an active connection can be paused");
        if (pause is not null) { Click(pause); Check(runtime.Connections[0].Paused, "Pause pauses it"); }
        Close(edit);
    }

    static void Log()
    {
        var host = Filled();
        var runtime = AgentPreviews.Fixture(host);
        var window = Show(AgentViews.ActivityView(runtime), 560, 520);
        Check(HasText(window, "Agent activity") && HasText(window, "Claude Desktop"), "the log lists the sessions");
        var undo = All<Button>(window).FirstOrDefault(b => b.IsVisible && FirstText(b) == "Undo");
        Check(undo is not null, "an added task offers Undo");
        var before = runtime.Log.Entries.Count(e => e.UndoneAt is not null);
        if (undo is not null) { Click(undo); Until(() => runtime.Log.Entries.Count(e => e.UndoneAt is not null) > before); }
        Check(runtime.Log.Entries.Count(e => e.UndoneAt is not null) > before, "Undo marks the entry undone");
        Close(window);
    }

    static void Questions()
    {
        bool? answer = null;
        var window = Show(AgentViews.PromptView(AgentPromptContent.Pairing("Claude Desktop", "R6T-4KE", false), a => answer = a), 460, 320);
        Check(HasText(window, "R6T-4KE"), "the pairing question shows the code");
        var deny = ButtonNamed(window, "Don’t Allow");
        Check(deny?.IsDefault == true, "Don’t Allow is the default button");
        var allow = ButtonNamed(window, "Allow");
        Check(allow is not null && allow.IsDefault == false, "Allow is not the default");
        if (allow is not null) Click(allow);
        Check(answer == true, "Allow answers yes");
        Close(window);
    }

    static void Marks()
    {
        var host = Filled();
        var runtime = AgentPreviews.Fixture(host);
        AgentServer.UseForPreview(runtime);
        var added = runtime.Log.Entries.First(e => e.Kind == AgentActivityKind.Added);
        Check(AgentServer.RowMark(added.TaskId!).StartsWith("Added by", System.StringComparison.Ordinal), "a task an agent added carries an “Added by” mark");
        Check(AgentServer.RowMark("not-a-task") == "", "other tasks carry none");
        runtime.Now = () => System.DateTimeOffset.UtcNow.AddHours(2);
        runtime.UpdateSettings(s => s with { AttributionHours = 1 });
        Check(AgentServer.RowMark(added.TaskId!) == "", "the mark expires after the chosen hours");
        AgentServer.UseForPreview(null);
        Check(AgentServer.RowMark(added.TaskId!) == "", "without a runtime no mark shows");
    }
}
