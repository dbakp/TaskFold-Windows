using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views.Daily;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>Preview screens for the goals review (goals edited on two devices): the editor with its notice, and the review itself.</summary>
public static class GoalsReviewPreviews
{
    /// <summary>An editor opened on the stored goals, after another device saved different ones.</summary>
    public static GoalsEditor EditorAfterOtherDeviceEdit(AppHost host)
    {
        var editor = new GoalsEditor(host, DailyServices.Goals(host), () => { });
        var elsewhere = DailyServices.Goals(host);
        elsewhere.DailyTarget = 6; elsewhere.WeeklyTarget = 30; elsewhere.WeekStart = 1;
        TaskActions.Current.SendAsync([MutationCapture.ProductivityGoals(host.UserId, elsewhere.Validated().Document(), host.Find("view_preferences", "insights"))]).GetAwaiter().GetResult();
        return editor;
    }

    static Window Frame(Control view, double width, double height)
    {
        var frame = new Border { Child = view, Padding = new Avalonia.Thickness(16) };
        frame.Bind(Border.BackgroundProperty, frame.GetResourceObservable("Ground"));
        return new Window { Width = width, Height = height, Content = frame };
    }

    static AppHost Host(string name) => Fixtures.DailyHost(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + name + Environment.ProcessId));

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("goals-changed-elsewhere", () =>
        {
            var host = Host("goals-changed");
            var editor = EditorAfterOtherDeviceEdit(host);
            FeatureRegistry.Register();
            return Frame(editor, 640, 1000);
        });
        yield return ("goals-review", () =>
        {
            var host = Host("goals-review");
            var editor = EditorAfterOtherDeviceEdit(host);
            editor.ShowReview();
            FeatureRegistry.Register();
            return Frame(editor, 640, 440);
        });
    }
}
