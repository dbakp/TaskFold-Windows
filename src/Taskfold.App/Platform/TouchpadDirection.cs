using Microsoft.Win32;

namespace Taskfold.App.Platform;

/// <summary>Reads whether Windows scrolls precision-touchpad content with the fingers ("Down motion scrolls up"), which decides which way a two-finger swipe moves a row.</summary>
public static class TouchpadDirection
{
    /// <summary>True when the touchpad is set to natural scrolling; false when it is set to the traditional direction or the setting cannot be read.</summary>
    public static bool IsNatural()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad");
            return key?.GetValue("ScrollDirection") is int value && value == 0;
        }
        catch { return false; }
    }
}
