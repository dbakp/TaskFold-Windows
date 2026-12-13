using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Input;
using Taskfold.App.Models;

namespace Taskfold.App.Services;

/// <summary>One thing the user can do from the menu bar, the command bar or a shortcut.</summary>
public sealed record AppCommand(string Id, string Title, string Menu, KeyGesture? Gesture, Action Run, Func<bool>? Enabled = null, bool SeparatorBefore = false, Func<string>? DynamicTitle = null);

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

    public static void Add(string id, string title, string menu, string? gesture, Action run, Func<bool>? enabled = null, bool separator = false, Func<string>? dynamicTitle = null)
    {
        Commands.RemoveAll(c => c.Id == id);
        Commands.Add(new AppCommand(id, title, menu, gesture is null ? null : ParseGesture(gesture), run, enabled, separator, dynamicTitle));
    }

    /// <summary>Parses "Ctrl+1" style text; a bare digit means the number-row key (KeyGesture.Parse reads it as a key code).</summary>
    public static KeyGesture ParseGesture(string text)
        => KeyGesture.Parse(System.Text.RegularExpressions.Regex.Replace(text, @"(^|\+)([0-9])$", "$1D$2"));

    public static void Run(string id) => Commands.Find(c => c.Id == id)?.Run();

    /// <summary>
    /// Builds the window every dialog lives in. Content in a <see cref="Views.DialogParts.DialogFrame"/> sizes to its content (the height
    /// argument becomes the cap); other content keeps the requested size. Either way the window has a minimum, never exceeds the screen,
    /// and Escape closes it.
    /// </summary>
    public static Window CreateDialog(Control content, string title, double width = 560, double height = 620, bool? fitContent = null)
    {
        var framed = fitContent ?? content is Views.DialogParts.DialogFrame or UserControl { Content: Views.DialogParts.DialogFrame };
        var dialog = new Window
        {
            Title = title, Content = content, Width = width, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = true, ShowInTaskbar = false,
            MinWidth = Math.Min(width, 360), MinHeight = framed ? 0 : Math.Min(height, 260),
        };
        if (framed) { dialog.SizeToContent = SizeToContent.Height; dialog.MaxHeight = height; }
        else dialog.Height = height;
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape && !e.Handled) { e.Handled = true; dialog.Close(); } };
        dialog.Opened += (_, _) =>
        {
            FitToScreen(dialog);
            // Something in the dialog always holds the keyboard: the first field, else its default button.
            if (dialog.FocusManager?.GetFocusedElement() is not { } focused || focused == dialog)
                FirstFocusable(content)?.Focus();
        };
        return dialog;
    }

    static void FitToScreen(Window dialog)
    {
        if (dialog.Screens?.ScreenFromWindow(dialog) is not { } screen) return;
        var area = screen.WorkingArea;
        var scale = screen.Scaling <= 0 ? 1 : screen.Scaling;
        dialog.MaxWidth = Math.Max(dialog.MinWidth, area.Width / scale - 32);
        dialog.MaxHeight = Math.Min(double.IsInfinity(dialog.MaxHeight) ? double.MaxValue : dialog.MaxHeight, Math.Max(240, area.Height / scale - 32));
    }

    static InputElement? FirstFocusable(Control content)
    {
        InputElement? button = null;
        foreach (var d in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(content))
        {
            if (d is not InputElement { Focusable: true, IsEnabled: true, IsEffectivelyVisible: true } input) continue;
            if (input is TextBox) return input;
            if (input is Button { IsDefault: true }) button ??= input;
        }
        return button;
    }

    /// <summary>Shows a view as a modal dialog over the main window; the keyboard returns to where it was when the dialog closes.</summary>
    public static async System.Threading.Tasks.Task ShowDialogAsync(Control content, string title, double width = 560, double height = 620)
    {
        await ShowModalAsync(CreateDialog(content, title, width, height));
    }

    /// <summary>Shows a dialog window modally over the main window (or on its own when there is none) and hands the keyboard back to where it was.</summary>
    public static async System.Threading.Tasks.Task ShowModalAsync(Window dialog)
    {
        if (Window is { IsVisible: true } owner)
        {
            var previous = owner.FocusManager?.GetFocusedElement() as Control;
            await dialog.ShowDialog(owner);
            owner.Activate();
            if (previous is { IsEffectivelyVisible: true } && TopLevel.GetTopLevel(previous) is not null) previous.Focus();
        }
        else dialog.Show();
    }

    /// <summary>Closes the dialog a control sits in.</summary>
    public static void CloseDialog(Control inside) => (TopLevel.GetTopLevel(inside) as Window)?.Close();
}
