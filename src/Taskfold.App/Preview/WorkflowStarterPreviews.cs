using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Taskfold.App.Views.Templates;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>Preview screens for the bundled workflow starters in the template library: empty library, saved templates beside the starters, a search, and the review dialog.</summary>
public static class WorkflowStarterPreviews
{
    static string Dir(string name) => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-starters-" + name + Environment.ProcessId);

    static Window Frame(Control content, double width, double height)
    {
        var border = new Border { Child = content };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("Surface"));
        return new Window { Width = width, Height = height, Content = border, CanResize = false };
    }

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("workflow-starters", () => { Fixtures.Host(Dir("a")); return Frame(TemplateViews.BuildLibrary(() => { }), 620, 700); });
        yield return ("workflow-starters-saved", () =>
        {
            var host = Fixtures.Host(Dir("b"));
            var project = host.Rows("projects").First(p => p.StrOr("name") == "Website relaunch");
            TemplateService.SaveAsync("Website relaunch", TemplateService.Capture(ProjectTemplateKind.Project, project.Id())).GetAwaiter().GetResult();
            return Frame(TemplateViews.BuildLibrary(() => { }), 620, 820);
        });
        yield return ("workflow-starter-review", () => { Fixtures.Host(Dir("c")); return Frame(TemplateViews.BuildStarterReview(WorkflowStarter.WeeklyReset, () => { }), 560, 660); });
    }
}
