using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A rectangle in physical pixels.</summary>
public readonly record struct PixelBox(int X, int Y, int Width, int Height)
{
    /// <summary>X of the right edge.</summary>
    public int Right => X + Width;
    /// <summary>Y of the bottom edge.</summary>
    public int Bottom => Y + Height;

    /// <summary>The overlap with another box (empty, 0x0, when they do not touch).</summary>
    public PixelBox Intersect(PixelBox other)
    {
        var x = Math.Max(X, other.X);
        var y = Math.Max(Y, other.Y);
        var r = Math.Min(Right, other.Right);
        var b = Math.Min(Bottom, other.Bottom);
        return r <= x || b <= y ? new PixelBox(x, y, 0, 0) : new PixelBox(x, y, r - x, b - y);
    }
}

/// <summary>A monitor: its usable area (without the taskbar) in pixels and its display scale (1.0 = 100 %).</summary>
public sealed record ScreenArea(PixelBox WorkArea, double Scale);

/// <summary>Where the main window was when it last closed. Width/Height are device-independent units, X/Y pixels.</summary>
public sealed record WindowPlacement(int X, int Y, double Width, double Height, bool Maximized, double Scale = 1);

/// <summary>What to do with a saved placement on this machine right now.</summary>
public sealed record PlacementResult(int? X, int? Y, double Width, double Height, bool Maximized)
{
    /// <summary>False means "let Windows centre the window".</summary>
    public bool HasPosition => X is not null && Y is not null;
}

/// <summary>Validates a saved window placement against the monitors that exist now (a monitor may have been unplugged).</summary>
public static class WindowPlacementLogic
{
    /// <summary>Height of the strip at the top of the window (the title bar) that must stay reachable, in device-independent units.</summary>
    public const double TitleStrip = 32;
    /// <summary>Smallest visible part of the title strip, in pixels.</summary>
    public const int MinVisibleWidth = 100, MinVisibleHeight = 24;

    /// <summary>
    /// Returns the size and (when still sensible) position to open the window with. A saved position is kept only when
    /// enough of the title bar is on some monitor; otherwise the window opens centred at its saved (clamped) size.
    /// </summary>
    public static PlacementResult Resolve(WindowPlacement? saved, IReadOnlyList<ScreenArea> screens,
        double defaultWidth, double defaultHeight, double minWidth, double minHeight)
    {
        if (saved is null) return Fit(defaultWidth, defaultHeight, false, null, screens, minWidth, minHeight);

        var width = Usable(saved.Width, minWidth) ? saved.Width : defaultWidth;
        var height = Usable(saved.Height, minHeight) ? saved.Height : defaultHeight;
        var scale = saved.Scale > 0 && double.IsFinite(saved.Scale) ? saved.Scale : 1;
        if (screens.Count == 0) return new PlacementResult(saved.X, saved.Y, width, height, saved.Maximized);

        var strip = new PixelBox(saved.X, saved.Y, Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(TitleStrip * scale)));
        ScreenArea? home = null;
        var best = 0L;
        foreach (var screen in screens)
        {
            var overlap = strip.Intersect(screen.WorkArea);
            if (overlap.Width < MinVisibleWidth || overlap.Height < MinVisibleHeight) continue;
            var area = (long)overlap.Width * overlap.Height;
            if (area > best) { best = area; home = screen; }
        }
        return home is null
            ? Fit(width, height, saved.Maximized, null, screens, minWidth, minHeight)
            : Fit(width, height, saved.Maximized, (saved.X, saved.Y, home), screens, minWidth, minHeight);
    }

    static bool Usable(double value, double min) => double.IsFinite(value) && value >= min && value < 20000;

    static PlacementResult Fit(double width, double height, bool maximized, (int X, int Y, ScreenArea Screen)? at,
        IReadOnlyList<ScreenArea> screens, double minWidth, double minHeight)
    {
        var screen = at?.Screen ?? (screens.Count > 0 ? screens[0] : null);
        if (screen is not null)
        {
            var scale = screen.Scale > 0 ? screen.Scale : 1;
            width = Math.Max(minWidth, Math.Min(width, screen.WorkArea.Width / scale));
            height = Math.Max(minHeight, Math.Min(height, screen.WorkArea.Height / scale));
        }
        return at is { } p ? new PlacementResult(p.X, p.Y, width, height, maximized) : new PlacementResult(null, null, width, height, maximized);
    }
}

/// <summary>The stored (settings.json) form of a window placement.</summary>
public static class WindowPlacementStore
{
    /// <summary>The AppSettings key.</summary>
    public const string SettingsKey = "windowPlacement";

    /// <summary>JSON for the settings file.</summary>
    public static JsonObject ToJson(WindowPlacement p) => new()
    {
        ["x"] = p.X, ["y"] = p.Y, ["width"] = p.Width, ["height"] = p.Height, ["maximized"] = p.Maximized, ["scale"] = p.Scale,
    };

    /// <summary>Reads a stored placement; null when missing or malformed.</summary>
    public static WindowPlacement? FromJson(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        try
        {
            if (!Num(o["x"], out var x) || !Num(o["y"], out var y) || !Num(o["width"], out var w) || !Num(o["height"], out var h)) return null;
            if (Math.Abs(x) > 1_000_000 || Math.Abs(y) > 1_000_000) return null;
            var maximized = o["maximized"] is JsonValue m && m.TryGetValue<bool>(out var b) && b;
            var scale = Num(o["scale"], out var s) && s > 0 ? s : 1;
            return new WindowPlacement((int)Math.Round(x), (int)Math.Round(y), w, h, maximized, scale);
        }
        catch (InvalidOperationException) { return null; }
    }

    static bool Num(JsonNode? node, out double value)
    {
        value = 0;
        return node is JsonValue v && v.TryGetValue<double>(out value) && double.IsFinite(value);
    }
}

/// <summary>Places a small pop-up (the tray flyout) next to the point the user clicked.</summary>
public static class FlyoutPlacement
{
    /// <summary>
    /// Top-left pixel of a flyout of <paramref name="width"/> x <paramref name="height"/> pixels anchored at
    /// (<paramref name="anchorX"/>, <paramref name="anchorY"/>): above the anchor when it is in the lower half of the
    /// work area (taskbar at the bottom), below it otherwise, always fully inside the work area.
    /// </summary>
    public static (int X, int Y) Place(int anchorX, int anchorY, int width, int height, PixelBox work, int gap = 12)
    {
        var x = anchorX - width / 2;
        var above = anchorY > work.Y + work.Height / 2;
        var y = above ? anchorY - height - gap : anchorY + gap;
        x = Math.Clamp(x, work.X + gap, Math.Max(work.X + gap, work.Right - width - gap));
        y = Math.Clamp(y, work.Y + gap, Math.Max(work.Y + gap, work.Bottom - height - gap));
        return (x, y);
    }
}
