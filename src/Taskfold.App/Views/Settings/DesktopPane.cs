using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using FluentIcons.Common;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>Settings ? Desktop: the global Quick Add shortcut, the tray and starting with Windows.</summary>
public static class DesktopPane
{
    public static Control Build()
    {
        var settings = AppHost.Current.Settings;
        return Ui.TitledPage("Desktop", Ui.Card(
            QuickAddRow(settings),
            Ui.Row("Show in the notification area", "Keeps Taskfold in the tray when you close the window.", Ui.Switch(settings.Bool(AppSettings.ShowInTray, true), v => settings.Set(AppSettings.ShowInTray, v)), icon: Symbol.Window),
            Ui.Row("Show the current task in the tray tooltip", "The tooltip names the task you are working on.", Ui.Switch(settings.Bool(AppSettings.ShowTrayTitle, TrayTitle.ShowTaskByDefault), v => settings.Set(AppSettings.ShowTrayTitle, v)), icon: Symbol.TaskList),
            Ui.Row("Show today's count on the taskbar icon", "A small number on the taskbar button for tasks due today. The Mac app has no Dock badge, so this is off unless you want it.", Ui.Switch(settings.Bool(TaskbarBadge.SettingKey, TaskbarBadge.OnByDefault), v => settings.Set(TaskbarBadge.SettingKey, v)), icon: Symbol.Alert),
            Ui.Row("Hide task names in widgets", "Widgets on the Windows widgets board show counts and \"Private task\" instead of names.", Ui.Switch(settings.Bool(WidgetCatalog.HideTitlesSetting, false), v => settings.Set(WidgetCatalog.HideTitlesSetting, v)), icon: Symbol.EyeOff),
            OpenAtSignInRow(settings)));
    }

    /// <summary>The text column of a <see cref="Ui.Row"/>, so a status line can sit under its description.</summary>
    static StackPanel TextColumn(Grid row) => row.Children.OfType<StackPanel>().First();

    // ---- Quick Add shortcut ----

    static Control QuickAddRow(AppSettings settings)
    {
        QuickAddShortcut? Current() => settings.Has(AppSettings.QuickAddShortcut) ? QuickAddShortcutStore.FromJson(settings.Node(AppSettings.QuickAddShortcut)) : QuickAddShortcut.Default;
        var message = Ui.Note("");
        message.IsVisible = false;
        message.Res(TextBlock.ForegroundProperty, "Danger");
        var recorder = new Button { MinWidth = 120, HorizontalContentAlignment = HorizontalAlignment.Center, Focusable = true };
        recorder.Classes.Add("quiet");
        var recording = false;
        void Show() { recorder.Content = recording ? "Press a shortcut" : Current()?.DisplayString ?? "Not set"; }
        void Save(QuickAddShortcut? shortcut) { settings.Set(AppSettings.QuickAddShortcut, QuickAddShortcutStore.ToJson(shortcut)); Show(); }
        recorder.Click += (_, _) => { recording = true; message.IsVisible = false; Show(); recorder.Focus(); };
        recorder.LostFocus += (_, _) => { if (recording) { recording = false; Show(); } };
        recorder.KeyDown += (_, e) =>
        {
            if (!recording) return;
            e.Handled = true;
            if (e.Key == Key.Escape) { recording = false; Show(); return; }
            if (!AvaloniaShortcutMapper.TryFromKeyEvent(e.Key, e.KeyModifiers, out var shortcut)) return;
            if (shortcut.Problem is { } problem) { message.Text = problem.Message; message.IsVisible = true; return; }
            recording = false; message.IsVisible = false; Save(shortcut);
        };
        Show();
        var clear = Ui.Action("Clear", () => { message.IsVisible = false; Save(null); });
        var reset = Ui.Action("Reset", () => { message.IsVisible = false; Save(QuickAddShortcut.Default); });
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { recorder, clear, reset } };
        var row = Ui.Row("Quick Add shortcut", "Opens a small capture window over any app. Reset restores " + QuickAddShortcut.Default.DisplayString + ".", controls, icon: Symbol.Keyboard);
        TextColumn(row).Children.Add(message);
        return row;
    }

    // ---- Open at sign-in ----

    static Control OpenAtSignInRow(AppSettings settings)
    {
        var status = Ui.Note("");
        var startup = PlatformServices.CreateStartupRegistration();
        var exe = PlatformServices.ExecutablePath;
        var on = settings.Bool(AppSettings.OpenAtLogin, false);
        string Status(bool enabled)
        {
            if (!OperatingSystem.IsWindows()) return "Available on Windows.";
            if (enabled && !startup.IsApprovedByUser) return "Windows has turned this off in Task Manager under Startup apps. Turn it on there, or switch this off and on again.";
            return "";
        }
        status.Text = Status(on); status.IsVisible = status.Text.Length > 0;
        var toggle = Ui.Switch(on, v =>
        {
            try
            {
                if (v && exe is not null) startup.Enable(exe); else if (!v) startup.Disable();
                settings.Set(AppSettings.OpenAtLogin, v);
                status.Text = Status(v);
            }
            catch (Exception e) { status.Text = "Could not change this: " + e.Message; }
            status.IsVisible = status.Text.Length > 0;
        });
        var row = Ui.Row("Open at sign-in", "Starts Taskfold quietly in the tray when you sign in to Windows.", toggle, icon: Symbol.Power);
        TextColumn(row).Children.Add(status);
        return row;
    }
}
