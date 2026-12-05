using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Taskfold.App.Views.Organize;

/// <summary>Small shared pieces of the organize dialogs.</summary>
static class OrganizeUi
{
    /// <summary>Shows an error line (crimson) under a field, or hides it.</summary>
    public static void Error(TextBlock block, string? message)
    {
        block.Text = message ?? "";
        block.IsVisible = !string.IsNullOrEmpty(message);
    }

    /// <summary>A theme brush by token name (for the current theme); null when missing.</summary>
    public static IBrush? Brush(string key)
        => Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value) ? value as IBrush : null;

    /// <summary>An indented name for a project in a picker: two spaces per level.</summary>
    public static string Indented(string name, int depth) => new string(' ', Math.Min(depth, 6)) + name;
}
