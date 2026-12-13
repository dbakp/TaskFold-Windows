using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Input;
using Taskfold.App.Models;

namespace Taskfold.App.Services;

/// <summary>One thing the user can do from the menu bar, the command bar or a shortcut.</summary>
public sealed record AppCommand(string Id, string Title, string Menu, KeyGesture? Gesture, Action Run, Func<bool>? Enabled = null, bool SeparatorBefore = false);

/// <summary>
/// The seams between the main window and the feature screens. Screens register themselves here at startup
/// (see <c>Features.Register</c>) so the workspace does not need to know them.
/// </summary>
public static class Shell
{
    /// <summary>Content for the special sidebar sections (Calendar, Habits, Mentions).</summary>
    public static Dictionary<SectionKind, Func<Control>> Sections { get; } = new();
    /// <summary>Builds the task detail editor for a task id. Shown in the inspector column.</summary>
    public static Func<string, Control>? Detail { get; set; }
    /// <summary>Alternative content for a list scope (board, calendar layout); return null for the plain list.</summary>
    public static Func<ShellModel, Control?>? Layout { get; set; }
    /// <summary>Extra content above the Today list (day ring, now/next).</summary>
    public static Func<ShellModel, Control?>? TodayHeader { get; set; }
    /// <summary>Extra content under the title of a list section (the starter project's progress card); return null for none.</summary>
    public static Func<ShellSection, Control?>? SectionHeader { get; set; }
    public static List<AppCommand> Commands { get; } = new();

    public static ShellModel? Model { get; set; }
    public static Window? Window { get; set; }

    /// <summary>Navigate the main window.</summary>
    public static void Go(ShellSection section) => Model?.Navigate(section);
    /// <summary>Open the detail editor for a task.</summary>
    public static Action<string>? OpenTask { get; set; }
    /// <summary>Toggles the finder (global search) as an overlay in the main window, optionally with a query; returns false when no workspace is showing (the caller then uses a window).</summary>
    public static Func<string?, bool>? Finder { get; set; }
    /// <summary>Puts the keyboard in the toolbar search field (Ctrl+F); returns false when no workspace is showing.</summary>
    public static Func<bool>? FocusSearch { get; set; }
    /// <summary>Put the caret in the capture field (optionally with defaults).</summary>
    public static Action? FocusCapture { get; set; }
    /// <summary>Show a brief message at the bottom of the window.</summary>
    public static Action<string>? Toast { get; set; }

    public static void Add(string id, string title, string menu, string? gesture, Action run, Func<bool>? enabled = null, bool separator = false)
    {
        Commands.RemoveAll(c => c.Id == id);
        Commands.Add(new AppCommand(id, title, menu, gesture is null ? null : ParseGesture(gesture), run, enabled, separator));
    }

    /// <summary>Parses "Ctrl+1" style text; a bare digit means the number-row key (KeyGesture.Parse reads it as a key code).</summary>
    public static KeyGesture ParseGesture(string text)
        => KeyGesture.Parse(System.Text.RegularExpressions.Regex.Replace(text, @"(^|\+)([0-9])$", "$1D$2"));

    public static void Run(string id) => Commands.Find(c => c.Id == id)?.Run();

    /// <summary>Shows a view as a modal dialog over the main window.</summary>
    public static async System.Threading.Tasks.Task ShowDialogAsync(Control content, string title, double width = 560, double height = 620)
    {
        var dialog = new Window
        {
            Title = title, Content = content, Width = width, Height = height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = true, ShowInTaskbar = false,
        };
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape && !e.Handled) dialog.Close(); };
        if (Window is { } owner) await dialog.ShowDialog(owner); else dialog.Show();
    }

    /// <summary>Closes the dialog a control sits in.</summary>
    public static void CloseDialog(Control inside) => (TopLevel.GetTopLevel(inside) as Window)?.Close();
}
