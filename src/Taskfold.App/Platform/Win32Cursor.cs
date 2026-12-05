using System;

namespace Taskfold.App.Platform;

/// <summary>Where the pointer is, in screen pixels (Windows only; null elsewhere).</summary>
internal static class Win32Cursor
{
    internal static (int X, int Y)? TryGet()
    {
        if (!OperatingSystem.IsWindows()) return null;
        return Win32.GetCursorPos(out var p) ? (p.X, p.Y) : null;
    }
}
