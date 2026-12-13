using System;
using Avalonia;
using Avalonia.Platform;

namespace Taskfold.App.Platform;

/// <summary>
/// Whether Windows is showing a contrast theme (Settings > Accessibility > Contrast themes). The theme layer reads <see cref="IsActive"/>
/// and listens to <see cref="Changed"/> to map its tokens to system colours and drop custom fills and the Mica backdrop.
/// </summary>
public static class ContrastMode
{
    static bool _started, _active;

    public static bool IsActive
    {
        get { Start(); return _active; }
    }

    /// <summary>Raised on the UI thread when the contrast setting flips.</summary>
    public static event Action<bool>? Changed;

    /// <summary>Begins listening (idempotent). Called by the real app at startup; headless runs report false.</summary>
    public static void Start()
    {
        if (_started) return;
        _started = true;
        try
        {
            if (Application.Current?.PlatformSettings is not { } settings) return;
            _active = Read(settings);
            settings.ColorValuesChanged += (_, _) =>
            {
                var now = Read(settings);
                if (now == _active) return;
                _active = now;
                Changed?.Invoke(now);
            };
        }
        catch (Exception) { /* no platform settings: not a contrast theme */ }
    }

    static bool Read(IPlatformSettings settings) => settings.GetColorValues().ContrastPreference == ColorContrastPreference.High;
}
