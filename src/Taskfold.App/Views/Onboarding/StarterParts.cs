using System;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views.Organize;
using Taskfold.App.Views.Settings;
using Taskfold.Core;
using Starter = Taskfold.Core.Onboarding;

namespace Taskfold.App.Views.Onboarding;

/// <summary>Six segments, one per starter task; the done ones take the starter project's own colour.</summary>
public sealed class StarterProgressBar : Grid
{
    public StarterProgressBar(int count, int total = 6)
    {
        ColumnSpacing = 6; Height = 5; VerticalAlignment = VerticalAlignment.Center;
        var fill = ShellModel.ProjectBrush(new JsonObject { ["id"] = "starter", ["color"] = Starter.ProjectColor });
        for (var i = 0; i < total; i++)
        {
            ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            var segment = new Border { CornerRadius = new CornerRadius(2.5) };
            if (i < count) segment.Background = fill; else segment.Res(Border.BackgroundProperty, "ChipFill");
            SetColumn(segment, i);
            Children.Add(segment);
        }
        AutomationProperties.SetName(this, $"{count} of {total} done");
    }

    /// <summary>"2 of 6 done" with the number in primary ink.</summary>
    public static Control CountText(int count, int total = 6)
    {
        var number = new TextBlock { Text = count.ToString(), FontSize = 13, FontWeight = FontWeight.SemiBold }.Res(TextBlock.ForegroundProperty, "TextPrimary");
        var rest = new TextBlock { Text = $" of {total} done", FontSize = 13 }.Res(TextBlock.ForegroundProperty, "TextSecondary");
        return new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { number, rest } };
    }

    /// <summary>The bar with its count beside it.</summary>
    public static Control Line(int count, int total = 6)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 14 };
        var bar = new StarterProgressBar(count, total);
        var text = CountText(count, total);
        SetColumn(text, 1);
        grid.Children.Add(bar); grid.Children.Add(text);
        return grid;
    }
}

/// <summary>Sits at the top of the starter project's list: the one-line promise, the progress and the "…" menu (Hide, Delete).</summary>
public sealed class StarterHeaderCard : Border
{
    public StarterHeaderCard(Starter.Progress progress, Action hide, Action delete)
    {
        var finished = progress.Finished;
        var line = new StackPanel
        {
            Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = finished ? "You're all set." : "Learn Taskfold by doing.", FontSize = 14, FontWeight = FontWeight.SemiBold }.Res(TextBlock.ForegroundProperty, "TextPrimary"),
                Ui.Note(finished ? "Delete this project whenever you like." : "Each task checks itself off when you do it."),
            },
        };

        var more = new Button { Content = new SymbolIcon { Symbol = Symbol.MoreHorizontal, FontSize = 16 }, Padding = new Thickness(6, 4), VerticalAlignment = VerticalAlignment.Center };
        more.Classes.Add("ghost");
        AutomationProperties.SetName(more, "Starter project options");
        ToolTip.SetTip(more, "Starter project options");
        var hideItem = new MenuItem { Header = "Hide project" };
        hideItem.Click += (_, _) => hide();
        var deleteItem = new MenuItem { Header = "Delete project" };
        deleteItem.Click += (_, _) => delete();
        more.Flyout = new MenuFlyout { Items = { hideItem, deleteItem } };

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (finished) right.Children.Add(Ui.Action("Delete project", delete, "danger"));
        right.Children.Add(more);

        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        top.Children.Add(line);
        Grid.SetColumn(right, 1);
        top.Children.Add(right);

        Child = new StackPanel { Spacing = 12, Children = { top, StarterProgressBar.Line(progress.Count, progress.Total) } };
        Padding = new Thickness(16, 12);
        Margin = new Thickness(0, 8, 0, 4);
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        this.Res(BackgroundProperty, "Surface");
        this.Res(BorderBrushProperty, "Separator");
    }
}

/// <summary>The starter header kept in step with the data: shown for the starter project's list, rebuilt when a task is done.</summary>
public sealed class StarterHeader : ContentControl
{
    AppHost? _host;

    public StarterHeader()
    {
        AttachedToVisualTree += (_, _) => { _host = AppHost.Current; _host.DataChanged += Rebuild; Rebuild(); };
        DetachedFromVisualTree += (_, _) => { if (_host is not null) _host.DataChanged -= Rebuild; };
    }

    /// <summary>The header for a section, or null when it is not the starter project (or the project is gone).</summary>
    public static Control? For(ShellSection section)
    {
        var host = AppHost.Current;
        return section.Scope is { Kind: TaskScopeKind.Project } scope && scope.Id.Equals(Starter.ProjectId(host.UserId), StringComparison.OrdinalIgnoreCase) && host.Find("projects", scope.Id) is not null
            ? new StarterHeader() : null;
    }

    void Rebuild()
    {
        var host = _host ?? AppHost.Current;
        Content = new StarterHeaderCard(Starter.ProgressOf(host.Rows("tasks"), host.UserId),
            () => _ = OnboardingController.HideAsync(host), () => _ = OnboardingController.ConfirmDeleteAsync(host));
    }
}
