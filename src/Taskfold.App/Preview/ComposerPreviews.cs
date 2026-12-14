using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>Preview screens of the quick-add composer: interactive chips (one declined), the destination footer, the inline capture.</summary>
public static class ComposerPreviews
{
    public const string Text = "Call Sam tomorrow 3pm p1 #Home @errand";

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        // Quick add window: date, priority and project recognised; the label is declined, so "@errand" stays in the title.
        yield return ("composer-quick-add", () =>
        {
            Prepare("cqa", "today");
            var window = new QuickAddWindow();
            window.Show();
            window.PreviewText(Text);
            window.Composer.State.Decline(["labels"]);
            Pump();
            return window;
        });
        // A value picked by hand beats the typed one: the date is Friday although the words say tomorrow.
        yield return ("composer-quick-add-picked", () =>
        {
            var host = Prepare("cqp", "today");
            var window = new QuickAddWindow();
            window.Show();
            window.PreviewText("Call Sam tomorrow p1");
            window.Composer.State.Set(new JsonObject { ["due_date"] = Wire.Day(host.Today.AddDays(3)), ["labels"] = new JsonArray(host.Rows("labels").First().Id()) });
            Pump();
            return window;
        });
        // Deadline, estimate and repeat picked from the more menu, each with its own chip, and the more button after them.
        yield return ("composer-quick-add-more", () =>
        {
            var host = Prepare("cqm", "today");
            var window = new QuickAddWindow();
            window.Show();
            window.PreviewText("Write the launch note #Home");
            window.Composer.State.Set(new JsonObject
            {
                ["deadline_date"] = Wire.Day(host.Today.AddDays(5)), ["duration_minutes"] = 45,
                ["is_recurring"] = true, ["recurrence_pattern"] = new JsonObject { ["type"] = "weekly", ["interval"] = 1, ["daysOfWeek"] = new JsonArray(1) }, ["due_date"] = Wire.Day(host.Today.AddDays(1)),
            });
            Pump();
            return window;
        });
        // Inline capture in Today: chips, then "Adds to Inbox · Today".
        yield return ("composer-capture", () => Capture("today", "Call Sam 3pm p1 @errand"));
        yield return ("composer-capture-project", () => Capture("inbox", "Send the invoice tomorrow #Home"));
    }

    static AppHost Prepare(string name, string section)
    {
        var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + name + Environment.ProcessId));
        Fixtures.AddPlanning(host);
        host.Settings.Set(AppSettings.Section, section);
        FeatureRegistry.Register();
        return host;
    }

    static Window Capture(string section, string text)
    {
        Prepare("cc" + section, section);
        var window = new MainWindow { Width = 1100, Height = 700 };
        window.Show();
        Pump();
        var ws = window.GetVisualDescendants().OfType<WorkspaceView>().First();
        ws.NewTask(); Pump();
        ws.FindControl<TextBox>("CaptureBox")!.Text = text;
        Pump();
        return window;
    }

    static void Pump() { for (var i = 0; i < 8; i++) { Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); } }
}
