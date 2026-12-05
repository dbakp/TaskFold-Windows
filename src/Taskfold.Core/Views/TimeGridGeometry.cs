namespace Taskfold.Core;

/// <summary>
/// The arithmetic behind the calendar's hour grid: pixels to minutes, snapping, move and resize by a pointer delta,
/// choosing the day column under a pointer. Pure so it can be tested without a window.
/// </summary>
public static class TimeGridGeometry
{
    /// <summary>Drag and resize snap to this many minutes.</summary>
    public const int Step = 15;
    /// <summary>The smallest estimate a resize can produce.</summary>
    public const int MinLength = 15;
    /// <summary>Estimate given to a task made by a single click or double-click on an empty slot.</summary>
    public const int DefaultLength = 30;
    /// <summary>Minutes in a grid day.</summary>
    public const int DayMinutes = 1440;

    /// <summary>Rounds a minute to the nearest step.</summary>
    public static int Snap(double minute, int step = Step) => (int)(Math.Round(minute / step, MidpointRounding.AwayFromZero) * step);

    /// <summary>Rounds a minute down to the step (where an empty slot click lands).</summary>
    public static int SnapDown(double minute, int step = Step) => (int)(Math.Floor(minute / step) * step);

    /// <summary>Minutes past midnight at a vertical offset, clamped to the day.</summary>
    public static double MinuteAt(double y, double hourHeight) => Math.Clamp(y / hourHeight * 60.0, 0, DayMinutes);

    /// <summary>Vertical offset of a minute.</summary>
    public static double YOf(double minute, double hourHeight) => minute / 60.0 * hourHeight;

    /// <summary>The start minute after dragging a block that began at <paramref name="startMinute"/> by <paramref name="deltaY"/> pixels. Snaps, and keeps the whole block inside the day.</summary>
    public static int MovedStart(double startMinute, double lengthMinutes, double deltaY, double hourHeight)
    {
        var raw = startMinute + deltaY / hourHeight * 60.0;
        var latest = Math.Max(0, DayMinutes - Math.Max(lengthMinutes, MinLength));
        return (int)Math.Clamp(Snap(raw), 0, latest);
    }

    /// <summary>The estimate in minutes after dragging the bottom edge by <paramref name="deltaY"/>. Snaps, at least <see cref="MinLength"/>, never past midnight.</summary>
    public static int ResizedLength(double startMinute, double lengthMinutes, double deltaY, double hourHeight)
    {
        var raw = lengthMinutes + deltaY / hourHeight * 60.0;
        var most = Math.Max(MinLength, DayMinutes - (int)startMinute);
        return Math.Clamp(Snap(raw), MinLength, most);
    }

    /// <summary>Start and estimate of a slot dragged out from <paramref name="y1"/> to <paramref name="y2"/> (either order). A bare click gives <see cref="DefaultLength"/>.</summary>
    public static (int Start, int Minutes) DraggedSlot(double y1, double y2, double hourHeight)
    {
        var a = Math.Min(y1, y2); var b = Math.Max(y1, y2);
        var start = Math.Clamp(SnapDown(MinuteAt(a, hourHeight)), 0, DayMinutes - MinLength);
        if (b - a < 6) return (start, Math.Min(DefaultLength, DayMinutes - start));
        var end = Math.Clamp(Snap(MinuteAt(b, hourHeight)), start + MinLength, DayMinutes);
        return (start, end - start);
    }

    /// <summary>Index of the day column at a horizontal offset, clamped to 0..days-1.</summary>
    public static int DayIndexAt(double x, double gutter, double totalWidth, int days)
    {
        if (days <= 1) return 0;
        var width = (totalWidth - gutter) / days;
        if (width <= 0) return 0;
        return Math.Clamp((int)Math.Floor((x - gutter) / width), 0, days - 1);
    }

    /// <summary>Left offset and width of a lane inside a day column of <paramref name="columnWidth"/>.</summary>
    public static (double X, double Width) LaneRect(int lane, int laneCount, double columnWidth, double inset = 3)
    {
        laneCount = Math.Max(1, laneCount);
        var inner = Math.Max(1, columnWidth - inset * 2);
        var w = inner / laneCount;
        return (inset + lane * w, Math.Max(1, w - 2));
    }

    /// <summary>The instant of a grid minute on a civil day (a minute inside a clock change moves forward by the gap).</summary>
    public static DateTimeOffset InstantOf(DateOnly day, int minute, TimeZoneInfo zone)
        => PlannerClock.WallPreserving(day, Math.Min(23, minute / 60), minute >= DayMinutes ? 59 : minute % 60, zone);

    /// <summary>Load level 0..4 for a year-view day: none, one, two, three to five, six or more open tasks.</summary>
    public static int LoadLevel(int openTasks) => openTasks <= 0 ? 0 : openTasks <= 2 ? openTasks : openTasks < 6 ? 3 : 4;

    /// <summary>"9:00" or "9:00 – 10:30" label of a block.</summary>
    public static string Span(int startMinute, int? minutes)
    {
        static string T(int m) => $"{m / 60}:{m % 60:00}";
        return minutes is { } l ? $"{T(startMinute)} – {T(Math.Min(DayMinutes, startMinute + l))}" : T(startMinute);
    }
}
