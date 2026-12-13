using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Input.Platform;
using Taskfold.App.Services;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using FluentIcons.Common;

namespace Taskfold.App.Views.Settings;

/// <summary>
/// Help ▸ About Taskfold, and the About page of Settings. Left-aligned like the rest of Settings: the app identity in a card,
/// then its links. As a dialog it carries its own margin; inside the page (<c>embedded</c>) the page supplies it.
/// </summary>
public sealed class AboutView : UserControl
{
    public const string HelpUrl = "https://github.com/dbakp/TaskFold-Windows";
    public const string ReleasesUrl = "https://github.com/dbakp/TaskFold-Windows/releases";
    public const string SupportUrl = "https://github.com/dbakp/TaskFold-Windows/issues";

    public static string Version
    {
        get
        {
            var info = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.1.0";
            var plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
    }

    public AboutView(Action? close = null, bool embedded = false)
    {
        var identity = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        try
        {
            var mark = new Image { Source = new Bitmap(AssetLoader.Open(new Uri("avares://Taskfold/Assets/Icon/taskfold-256.png"))), Width = 56, Height = 56, Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Center };
            identity.Children.Add(mark);
        }
        catch { /* no icon in this build */ }
        var name = new TextBlock { Text = "Taskfold", FontSize = 20, FontWeight = FontWeight.SemiBold }.Res(TextBlock.ForegroundProperty, "TextPrimary");
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { name, Ui.Note("A little clarity for your day."), Ui.Note($"Version {Version} for Windows") } };
        Grid.SetColumn(text, 1);
        identity.Children.Add(text);

        var status = Ui.Note("");
        status.IsVisible = false;
        var check = Ui.Action("Check for updates", () => { }, "quiet", icon: Symbol.ArrowSync);
        check.Click += async (_, _) => await RunCheckAsync(check, status);
        var updateRow = Ui.Row("Updates", "Look for a newer version of Taskfold.", check, icon: Symbol.ArrowDownload);
        updateRow.Children.OfType<StackPanel>().First().Children.Add(status);
        var settings = AppHost.Current?.Settings;
        Control autoRow = Ui.Row("Check for updates automatically", "Once a day, quietly. Nothing installs by itself.",
            Ui.Switch(settings?.Bool(Taskfold.App.Platform.UpdateService.AutoCheckSetting, true) ?? true, v => settings?.Set(Taskfold.App.Platform.UpdateService.AutoCheckSetting, v), enabled: settings is not null), icon: Symbol.ArrowClockwise);

        var links = new System.Collections.Generic.List<Control?>
        {
            Ui.LinkRow("Taskfold help", () => Open(HelpUrl), icon: Symbol.QuestionCircle),
            Ui.LinkRow("What\u2019s new", () => Open(ReleasesUrl), icon: Symbol.DocumentText),
            Ui.LinkRow("Contact support", () => Open(SupportUrl), icon: Symbol.Chat),
            Ui.LinkRow("Copy version info", () => CopyVersionInfo(this), icon: Symbol.Copy),
            Ui.LinkRow("Open log folder", OpenLogFolder, "Crash logs, if Taskfold ever closes unexpectedly.", icon: Symbol.FolderOpen),
        };
        if (!embedded)
        {
            links.Add(Ui.LinkRow("Open source licences", () => { close?.Invoke(); SettingsWindow.Open(SettingsTab.About); }, icon: Symbol.Library));
            links.Add(Ui.LinkRow("Privacy", () => { close?.Invoke(); SettingsWindow.Open(SettingsTab.Privacy); }, icon: Symbol.ShieldLock));
        }

        var stack = new StackPanel { Spacing = 12, Margin = embedded ? new Thickness(0) : new Thickness(24) };
        stack.Children.Add(Ui.Card(Ui.Body(identity), updateRow, autoRow));
        stack.Children.Add(Ui.Card(links.ToArray()));
        if (embedded)
        {
            stack.Children.Add(Ui.Heading("Open source licences"));
            stack.Children.Add(Ui.Note("Taskfold is built with these third-party components."));
            stack.Children.Add(Ui.Card(Licences.All.Select(l => (Control)LicenceRow(l)).ToArray()));
        }
        var rights = Ui.Note("Your tasks stay on this PC unless you sign in to sync. Your account and data are shared with Taskfold on other devices where it is available.");
        rights.Margin = new Thickness(2, 0);
        stack.Children.Add(rights);
        Content = stack;
    }

    static Control LicenceRow(Licences.Entry entry)
    {
        var name = entry.Version.Length > 0 ? entry.Package + " " + entry.Version : entry.Package;
        var licence = Ui.Text(entry.Licence, "secondary", wrap: true);
        licence.MaxWidth = 240; licence.TextAlignment = TextAlignment.Right;
        var row = Ui.Row(name, null, licence);
        row.IsHitTestVisible = true;
        ToolTip.SetTip(row, entry.Url);
        AutomationProperties.SetName(row, name + ", " + entry.Licence);
        return row;
    }

    /// <summary>Version, runtime and OS as plain text for a bug report.</summary>
    public static string VersionInfo()
        => $"Taskfold {Version} for Windows{Environment.NewLine}.NET {Environment.Version}{Environment.NewLine}{System.Runtime.InteropServices.RuntimeInformation.OSDescription}";

    static void CopyVersionInfo(Control anchor)
    {
        if (TopLevel.GetTopLevel(anchor)?.Clipboard is { } clipboard) _ = clipboard.SetTextAsync(VersionInfo());
        Shell.Toast?.Invoke("Version info copied");
    }

    /// <summary>Runs the update check and reports the result in <paramref name="status"/>. Never throws.</summary>
    static async System.Threading.Tasks.Task RunCheckAsync(Button button, TextBlock status)
    {
        status.IsVisible = true;
        status.Res(TextBlock.ForegroundProperty, "TextSecondary");
        var checker = UpdateCheckers.Current;
        if (checker is null) { status.Text = "Updates aren\u2019t available in this build."; return; }
        button.IsEnabled = false; status.Text = "Checking\u2026";
        try
        {
            var update = await checker.CheckAsync(default);
            if (update is null) status.Text = "You\u2019re up to date.";
            else { status.Text = $"Taskfold {update.Version} is available."; Open(update.Url); }
        }
        catch { status.Text = "Couldn\u2019t check for updates. Try again later."; }
        finally { button.IsEnabled = true; }
    }

    static void OpenLogFolder()
    {
        try { if (!string.IsNullOrEmpty(Taskfold.App.Platform.CrashHandler.LogFolder)) System.IO.Directory.CreateDirectory(Taskfold.App.Platform.CrashHandler.LogFolder); } catch { /* opened below if it exists */ }
        Taskfold.App.Platform.CrashHandler.OpenLogFolder();
    }

    internal static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { /* no browser */ }
    }
}
