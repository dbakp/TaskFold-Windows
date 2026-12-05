using Avalonia;
using Avalonia.Controls;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>
/// Settings ▸ Agents. On the Mac, AI agents (Claude Desktop, Claude Code, other MCP apps) can read and add tasks through a local
/// connection the user approves. The Windows app has no agent runtime yet (nothing in Core serves agent connections), so this
/// tab shows what the feature is, keeps its controls switched off, and says so plainly.
/// </summary>
public static class AgentsPane
{
    public static Control Build()
    {
        var banner = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(14, 12), Child = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                Ui.Text("Not available on Windows yet", "sectionHeader"),
                Ui.Text("Connecting AI agents to Taskfold is not part of the Windows app today. Nothing on this PC listens for agents, and no task data is shared with them. Your account and your other devices are not affected: agent connections made on a Mac stay on that Mac.", "note"),
            },
        } }.Res(Border.BackgroundProperty, "AccentTint");

        var main = Ui.Card(
            Ui.Row("Let AI agents use Taskfold on this PC", "Off, and cannot be turned on in this version.", Ui.Switch(false, null, enabled: false), disabled: true),
            Ui.Row("Ask me before an agent changes more than", "On the Mac: 10 tasks.", Ui.Text("10 tasks", "secondary"), disabled: true),
            Ui.Row("Show “added by” on tasks for", "On the Mac: 24 hours.", Ui.Text("24 hours", "secondary"), disabled: true),
            Ui.Row("Activity log", "On the Mac: kept for 30 days.", Ui.Text("30 days", "secondary"), disabled: true));

        var safety = Ui.Card(Ui.Body(new StackPanel
        {
            Spacing = 6,
            Children =
            {
                Ui.Text("What it will do when it arrives", "sectionHeader"),
                Ui.Text("Agents can list and read tasks, add up to 25 at a time, edit details, and complete or reopen tasks. They can never delete tasks, change sharing, or see your account. Removing a connection stops its helper at once.", "note"),
            },
        }));
        return Ui.Page(banner, Ui.Heading("Connections"), main, safety);
    }
}
