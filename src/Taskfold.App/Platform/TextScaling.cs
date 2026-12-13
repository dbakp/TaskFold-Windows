using System;
using Avalonia.Threading;

namespace Taskfold.App.Platform;

/// <summary>
/// The Windows "Text size" accessibility factor (100% to 225%). Avalonia does not scale text by itself, so the theme layer multiplies its
/// font-size tokens by <see cref="Factor"/> and re-reads them on <see cref="Changed"/>. Fixed heights around text should be MinHeight.
/// </summary>
public static class TextScaling
{
    static double _factor = 1;
    static bool _started;

    public static double Factor { get { Start(); return _factor; } }

    public static event Action<double>? Changed;

    /// <summary>Clamps a raw factor to what Windows allows.</summary>
    public static double Clamp(double raw) => double.IsNaN(raw) || raw < 1 ? 1 : Math.Min(raw, 2.25);

    public static void Start()
    {
        if (_started) return;
        _started = true;
        if (!OperatingSystem.IsWindows() || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) return;
        try
        {
            var ui = new Windows.UI.ViewManagement.UISettings();
            _factor = Clamp(ui.TextScaleFactor);
            ui.TextScaleFactorChanged += (s, _) =>
            {
                var now = Clamp(s.TextScaleFactor);
                Dispatcher.UIThread.Post(() => { if (Math.Abs(now - _factor) < 0.001) return; _factor = now; Changed?.Invoke(now); });
            };
            _keepAlive = ui;
        }
        catch (Exception) { /* keep 100% */ }
    }

    static object? _keepAlive;
}
