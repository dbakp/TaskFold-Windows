namespace Taskfold.App.Views.Settings;

/// <summary>The third-party packages Taskfold.App references, as listed in its project file. Versions are those pinned there.</summary>
public static class Licences
{
    public sealed record Entry(string Package, string Version, string Licence, string Url);

    public static readonly Entry[] All =
    [
        new("Avalonia (Avalonia, Desktop, Headless, Themes.Fluent2, Fonts.Inter)", "12.2.1", "MIT", "https://github.com/AvaloniaUI/Avalonia"),
        new("AvaloniaUI.DiagnosticsSupport", "2.2.3", "Avalonia developer tools terms (debug builds only)", "https://github.com/AvaloniaUI/Avalonia"),
        new("CommunityToolkit.Mvvm", "8.4.2", "MIT", "https://github.com/CommunityToolkit/dotnet"),
        new("FluentIcons.Avalonia", "2.1.345", "MIT (icons: Microsoft Fluent UI System Icons, MIT)", "https://github.com/davidxuang/FluentIcons"),
        new("Inter typeface (via Avalonia.Fonts.Inter)", "", "SIL Open Font License 1.1", "https://rsms.me/inter/"),
        new("Fraunces typeface (bundled font file)", "", "SIL Open Font License 1.1", "https://github.com/undercasetype/Fraunces"),
        new("Microsoft.WindowsAppSDK (widget provider)", "1.8.260921001", "Microsoft Software License Terms", "https://github.com/microsoft/WindowsAppSDK"),
    ];
}
