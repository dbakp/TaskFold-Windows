using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>The short list shown by the tray flyout: today's open tasks (overdue first), limited, with an overflow count.</summary>
public sealed record TrayDigest(IReadOnlyList<JsonObject> Shown, int More, int Total, int Overdue)
{
    /// <summary>Default number of rows the flyout shows (as on the Mac).</summary>
    public const int Limit = 8;

    /// <summary>Builds the digest from the rows of the Today list (already ordered; completed rows are dropped).</summary>
    public static TrayDigest Build(IEnumerable<JsonObject> todayRows, string today, string timeZone, int limit = Limit)
    {
        var open = todayRows.Where(t => !Row.Completed(t)).ToList();
        var overdue = open.Count(t => CivilDay.PlannedDay(t, timeZone) is { Length: > 0 } d && string.CompareOrdinal(d, today) < 0);
        var shown = open.Take(Math.Max(0, limit)).ToList();
        return new TrayDigest(shown, open.Count - shown.Count, open.Count, overdue);
    }

    /// <summary>"3 tasks today", "1 task today", "All clear for today".</summary>
    public string CountLine => Total switch { 0 => "All clear for today", 1 => "1 task today", _ => $"{Total} tasks today" };
}
