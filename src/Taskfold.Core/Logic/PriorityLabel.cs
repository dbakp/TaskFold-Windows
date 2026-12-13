namespace Taskfold.Core;

/// <summary>One label set for task priority (1 = highest, 4 = none): short for chips, long for menus and review lines.</summary>
public static class PriorityLabel
{
    /// <summary>"P1", "P2", "P3" for chips; "" for no priority (4 or out of range) so callers can omit the chip.</summary>
    public static string Short(int priority) => priority is >= 1 and <= 3 ? "P" + priority : "";

    /// <summary>"Priority 1".."Priority 3" for menus and detail lines; "No priority" for 4 or out of range.</summary>
    public static string Long(int priority) => priority is >= 1 and <= 3 ? "Priority " + priority : "No priority";

    /// <summary>True when the priority is one that gets a chip (1 to 3).</summary>
    public static bool HasChip(int priority) => priority is >= 1 and <= 3;
}
