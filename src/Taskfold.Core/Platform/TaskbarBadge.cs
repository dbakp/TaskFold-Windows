namespace Taskfold.Core;

/// <summary>
/// The count on the taskbar button. The Mac app sets no Dock badge, so on Windows this is an extra, off by default
/// (Settings ▸ Desktop). The count is the one the tray flyout header and the Today sidebar row show: the open tasks due today or overdue.
/// </summary>
public static class TaskbarBadge
{
    /// <summary>Settings key of the switch.</summary>
    public const string SettingKey = "showTaskbarBadge";
    /// <summary>The switch's default: off, because the Mac shows no badge.</summary>
    public const bool OnByDefault = false;
    /// <summary>The largest number printed; more reads "99+".</summary>
    public const int Largest = 99;

    /// <summary>The count to show for today's digest.</summary>
    public static int Count(TrayDigest digest) => digest.Total;

    /// <summary>The badge text: "" (no badge) for none, "7", or "99+".</summary>
    public static string Text(int count) => count <= 0 ? "" : count > Largest ? Largest + "+" : count.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>What a screen reader says for the overlay ("" when there is none).</summary>
    public static string Description(int count) => count <= 0 ? "" : count == 1 ? "1 task today" : $"{count} tasks today";
}
