namespace Taskfold.Core;

/// <summary>Pure geometry for auto-scrolling a horizontal board while a card is dragged near its left or right edge.</summary>
public static class BoardEdgeScroll
{
    /// <summary>Width of the active strip at each edge, in DIPs (capped to a third of the viewport so a narrow board keeps a dead centre).</summary>
    public const double ZoneWidth = 80;
    /// <summary>Scroll speed at the very edge, in DIPs per second.</summary>
    public const double MaxSpeed = 1100;

    /// <summary>Signed scroll velocity (DIPs per second, negative scrolls left) for a pointer at <paramref name="pointerX"/> (0 is the viewport's left edge).
    /// Zero outside the edge zones and outside the viewport; linear in the depth into the zone, up to <paramref name="maxSpeed"/> at the edge.</summary>
    public static double Velocity(double pointerX, double viewportWidth, double zone = ZoneWidth, double maxSpeed = MaxSpeed)
    {
        if (viewportWidth <= 0 || pointerX < 0 || pointerX > viewportWidth) return 0;
        zone = Math.Min(zone, viewportWidth / 3);
        if (zone <= 0) return 0;
        if (pointerX < zone) return -maxSpeed * Math.Min(1, (zone - pointerX) / zone);
        if (pointerX > viewportWidth - zone) return maxSpeed * Math.Min(1, (pointerX - (viewportWidth - zone)) / zone);
        return 0;
    }

    /// <summary>The horizontal offset after moving <paramref name="delta"/>, kept inside the scrollable range.</summary>
    public static double Offset(double current, double delta, double contentWidth, double viewportWidth) =>
        Math.Min(Math.Max(0, current + delta), Math.Max(0, contentWidth - viewportWidth));
}
