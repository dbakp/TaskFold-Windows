using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Views;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>Preview screens for the sidebar profile row and the Upcoming day "+".</summary>
public static class ProfilePreviews
{
    static void Pump(Window window)
    {
        window.Show();
        for (var i = 0; i < 12; i++) { Thread.Sleep(15); Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    }

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        // The account row in each state, at the sidebar's width: a name and email, an email only, a long address, a sync problem, and this PC.
        yield return ("profile-row", () =>
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            ShellModel Model(string name, string email, bool issue = false, bool local = false)
            {
                var model = new ShellModel(host);
                model.RefreshAccount();
                model.IsLocal = local; model.AccountName = name; model.AccountEmail = email;
                model.SyncIssue = issue;
                if (issue) model.SyncLine = "Offline · 3 waiting";
                if (!local) { model.AccountLine = email; if (!issue) model.SyncLine = "Up to date"; }
                return model;
            }
            Control Frame(ShellModel model, string caption)
            {
                var row = new ProfileRow(model);
                var button = new Button { Classes = { "side" }, Content = row, Padding = new Thickness(6), Margin = new Thickness(12, 0, 8, 0) };
                return new StackPanel { Spacing = 2, Children = { new TextBlock { Text = caption, Classes = { "meta" }, Margin = new Thickness(14, 0, 0, 0) }, new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { button } } } };
            }
            var stack = new StackPanel
            {
                Spacing = 14, Margin = new Thickness(0, 16),
                Children =
                {
                    Frame(Model("Sam Rivera", "sam.rivera@example.com"), "Name and email"),
                    Frame(Model("", "grace.hopper@example.com"), "Email only"),
                    Frame(Model("Augusta Ada King-Noel Lovelace", "augusta.ada.lovelace.countess@analytical-engine.example"), "Long name and email"),
                    Frame(Model("Sam Rivera", "sam.rivera@example.com", issue: true), "Sync problem"),
                    Frame(Model("", "", local: true), "On this PC"),
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(14, 4, 0, 0),
                        Children = { new AvatarCircle { Name = "Sam Rivera" }, new AvatarCircle { Name = "Ada" }, new AvatarCircle { Email = "grace.hopper@example.com" },
                            new AvatarCircle { Name = "山田 太郎" }, new AvatarCircle { Name = "Émile Zola" }, new AvatarCircle() },
                    },
                    new AvatarCircle { Name = "Sam Rivera", Size = 48, Margin = new Thickness(14, 0, 0, 0), HorizontalAlignment = HorizontalAlignment.Left },
                },
            };
            var frame = new Border { Width = 248, Child = stack };
            frame.Bind(Border.BackgroundProperty, frame.GetResourceObservable("Sidebar"));
            return new Window { Width = 248, Height = 520, Content = frame };
        });

        // New task with one Upcoming task selected: capture opens on that task's day.
        yield return ("upcoming-new-task", () =>
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            host.Settings.Set(Services.AppSettings.Section, "upcoming");
            FeatureRegistry.Register();
            var window = new MainWindow();
            Pump(window);
            var ws = window.GetVisualDescendants().OfType<WorkspaceView>().First();
            var list = ws.FindControl<ListBox>("TaskList")!;
            var row = ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == "Call the dentist");
            list.SelectedItems!.Add(row);
            Pump(window);
            ws.NewTask();
            Pump(window);
            return window;
        });
    }
}
