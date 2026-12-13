using System;
using System.Runtime.InteropServices;
using Avalonia.Media;

namespace Taskfold.App.Services;

/// <summary>Windows system colours and the "animation effects" setting, read through user32. Everything degrades to normal values elsewhere.</summary>
public static class WindowsAppearance
{
    [DllImport("user32.dll")] static extern uint GetSysColor(int index);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")] static extern bool SystemParametersInfo(uint action, uint param, out int value, uint winIni);

    const int ColorWindow = 5, ColorWindowText = 8, ColorHighlight = 13, ColorHighlightText = 14, ColorGrayText = 17, ColorButtonFace = 15, ColorHotlight = 26;
    const uint SpiGetClientAreaAnimation = 0x1042;

    public readonly record struct Palette(Color Window, Color WindowText, Color Highlight, Color HighlightText, Color GrayText, Color ButtonFace, Color Hotlight);

    static Color Sys(int index)
    {
        var v = OperatingSystem.IsWindows() ? GetSysColor(index) : 0u;
        return Color.FromRgb((byte)(v & 0xFF), (byte)((v >> 8) & 0xFF), (byte)((v >> 16) & 0xFF));
    }

    /// <summary>The active Windows palette (the contrast theme's colours when one is on).</summary>
    public static Palette Current() => OperatingSystem.IsWindows()
        ? new(Sys(ColorWindow), Sys(ColorWindowText), Sys(ColorHighlight), Sys(ColorHighlightText), Sys(ColorGrayText), Sys(ColorButtonFace), Sys(ColorHotlight))
        : new(Colors.White, Colors.Black, Color.FromRgb(0, 0x78, 0xD4), Colors.White, Color.FromRgb(0x60, 0x60, 0x60), Colors.White, Color.FromRgb(0, 0, 0xFF));

    /// <summary>False when Windows "Animation effects" is off.</summary>
    public static bool AnimationsEnabled()
    {
        if (!OperatingSystem.IsWindows()) return true;
        try { return !SystemParametersInfo(SpiGetClientAreaAnimation, 0, out var on, 0) || on != 0; }
        catch (Exception) { return true; }
    }
}
