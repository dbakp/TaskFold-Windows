namespace Taskfold.Core;

/// <summary>The texts of the notification-area icon: the tooltip (at most 127 characters, what Windows allows) and the line under the flyout's date.</summary>
public static class TrayTitle
{
    /// <summary>Windows shows at most 127 characters of a notification-icon tooltip and drops the rest.</summary>
    public const int TooltipLimit = 127;

    /// <summary>
    /// Whether the tooltip names the current task by default. The Mac keeps its (always visible) menu bar title off by default; a tooltip is
    /// only seen on hover, so on Windows it is on unless the person turns it off in Settings ▸ General.
    /// </summary>
    public const bool ShowTaskByDefault = true;

    /// <summary>
    /// "Taskfold · ▸ Write report · 18m · 3 left today": the app name, then the focused or next task (with the focus time left) when
    /// <paramref name="showTask"/> is on and there is one, then the count line. Always within <see cref="TooltipLimit"/>: the task title gives way first.
    /// </summary>
    public static string Tooltip(NowNextItem item, string countLine, bool showTask)
    {
        var tail = countLine.Length > 0 ? " · " + countLine : "";
        if (!showTask || item.Kind == NowNextItem.ItemKind.Clear) return Fit("Taskfold" + tail);
        for (var limit = 40; limit >= 8; limit -= 4)
        {
            var text = "Taskfold · " + NowNext.CompactTitle(item, limit) + tail;
            if (text.Length <= TooltipLimit) return text;
        }
        // Even a short title does not fit beside a long count line: drop the count line, then cut.
        return Fit("Taskfold · " + NowNext.CompactTitle(item, 8));
    }

    /// <summary>
    /// The line in the flyout header: "Focusing on Write report, 18m left", "Now: Standup at 09:30", "Next: Call Sam at 15:00"; null when
    /// nothing is due (the header then shows the date alone).
    /// </summary>
    public static string? Header(NowNextItem item) => item.Kind == NowNextItem.ItemKind.Clear ? null : NowNext.Summary(item);

    /// <summary>Cuts <paramref name="text"/> to <see cref="TooltipLimit"/> UTF-16 units with an ellipsis, never splitting a surrogate pair.</summary>
    public static string Fit(string text)
    {
        if (text.Length <= TooltipLimit) return text;
        var cut = TooltipLimit - 1;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut].TrimEnd() + "…";
    }
}
