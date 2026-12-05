using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Interactivity;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Organize;

/// <summary>Archived projects with their task counts: open one, restore it, or edit it.</summary>
public partial class ArchivedProjectsView : UserControl
{
    public ArchivedProjectsView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => AppHost.Current.DataChanged += Rebuild;
        DetachedFromVisualTree += (_, _) => AppHost.Current.DataChanged -= Rebuild;
        Rebuild();
    }

    void Rebuild()
    {
        var projects = OrganizeActions.Projects;
        var items = ProjectTree.Outline(projects, archived: true);
        var tasks = AppHost.Current.Rows("tasks");
        Rows.Children.Clear();
        foreach (var item in items)
        {
            var project = item.Project;
            var count = tasks.Count(t => t.StrOr("project_id") == item.Id);
            var own = project.Bool("is_archived");
            var owner = OrganizeActions.IsOwner(project);
            var line = new StackPanel { Margin = new Thickness(item.Depth * 14, 0, 0, 0), Spacing = 6 };
            var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 10 };
            head.Children.Add(new Ellipse { Width = 10, Height = 10, Fill = ShellModel.ProjectBrush(project), VerticalAlignment = VerticalAlignment.Center });
            var name = new TextBlock { Text = project.StrOr("name"), FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(name, 1); head.Children.Add(name);
            var open = new Button { Content = "Open", Classes = { "quiet" } };
            open.Click += (_, _) => { Shell.Go(ShellSection.Of(TaskScope.Project(item.Id))); Shell.CloseDialog(this); };
            Grid.SetColumn(open, 2); head.Children.Add(open);
            if (own && owner)
            {
                var restore = new Button { Content = "Restore", Classes = { "primary" } };
                restore.Click += async (_, _) => { await OrganizeActions.SetArchivedAsync(project, false); Rebuild(); };
                Grid.SetColumn(restore, 3); head.Children.Add(restore);
            }
            line.Children.Add(head);
            var detail = count == 0 ? "No tasks saved" : count == 1 ? "1 task saved" : $"{count} tasks saved";
            if (!own) detail += " · Restore its parent project first, or move this project to the top level.";
            else if (!owner) detail += " · The project owner manages archiving.";
            line.Children.Add(new TextBlock { Text = detail, Classes = { "note" }, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(20, 0, 0, 0) });
            Rows.Children.Add(new Border { Padding = new Thickness(0, 8), BorderBrush = OrganizeUi.Brush("Separator"), BorderThickness = new Thickness(0, 0, 0, 1), Child = line });
        }
        Empty.IsVisible = items.Count == 0;
    }

    void OnDone(object? sender, RoutedEventArgs e) => Shell.CloseDialog(this);
}
