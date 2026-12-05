using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Taskfold.App.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;
using Taskfold.App.Views.Settings;
using Taskfold.App.Views.Templates;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>Preview screens for the cloud-backed features. Every one runs against <see cref="PreviewCloudHandler"/>, never the hosted backend.</summary>
public static class CloudPreviews
{
    static string Dir(string name) => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-cloud-" + name + Environment.ProcessId);

    static void Pump(Window window)
    {
        window.Show();
        for (var i = 0; i < 12; i++) { Thread.Sleep(15); Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    }

    /// <summary>A workspace whose "Website relaunch" project is shared with two people, with a conversation on its first task.</summary>
    public static (AppHost Host, PreviewCloudHandler Cloud, JsonObject Task) Shared(string name)
    {
        var host = Fixtures.Host(Dir(name));
        FeatureRegistry.Register();
        var cloud = PreviewCloud.Install();
        var project = PreviewCloud.ShareWebsite(host);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs(); // let the posted account-changed handler run before data is loaded
        var task = host.Rows("tasks").First(t => t.StrOr("project_id") == project);
        var c1 = cloud.AddComment("f1781000-0000-4000-8000-0000000000c1", task.Id(), project, PreviewCloudHandler.Sam, "I moved the hero copy into the shared doc. Can you check the headline?", [host.UserId]);
        cloud.AddComment("f1781000-0000-4000-8000-0000000000c2", task.Id(), project, host.UserId, "Looks good. Changing the second line, then it is ready for Priya.", [PreviewCloudHandler.Priya]);
        cloud.AddComment("f1781000-0000-4000-8000-0000000000c3", task.Id(), project, PreviewCloudHandler.Priya, "Thanks. I will review it after lunch.");
        cloud.AddMention("f1781000-0000-4000-8000-0000000000d1", c1.StrOr("id"));
        ConversationService.Shared.RefreshAsync(task).GetAwaiter().GetResult();
        ConversationService.Shared.RefreshInboxAsync(false).GetAwaiter().GetResult();
        MentionState.Set(1);
        return (host, cloud, task);
    }

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        // Runs the cloud self tests on demand (TASKFOLD_CLOUD_SELFTEST=1 with --screen=cloud-selftest); otherwise an empty frame.
        yield return ("cloud-selftest", () =>
        {
            if (Environment.GetEnvironmentVariable("TASKFOLD_CLOUD_SELFTEST") == "1")
            {
                var failed = 0;
                SelfTests.CloudFeatures.Run((ok, what) => { Console.WriteLine((ok ? "ok   " : "FAIL ") + what); if (!ok) failed++; });
                Console.WriteLine(failed == 0 ? "CLOUD SELFTEST PASSED" : "CLOUD SELFTEST FAILED " + failed);
            }
            return new Window { Width = 10, Height = 10 };
        });

        // ---- Sharing, assignee and conversation ----
        yield return ("shared-detail", () => { var (_, _, t) = Shared("sd"); var w = DetailFixtures.Preview(t.Id(), null, false, 1250); Pump(w); return w; });
        yield return ("shared-detail-assignee", () => { var (_, _, t) = Shared("sa"); var w = DetailFixtures.Preview(t.Id(), "assignee", false, 1250); Pump(w); return w; });
        yield return ("shared-list", () =>
        {
            var (host, _, _) = Shared("sl");
            var project = host.Rows("projects").First(p => p.StrOr("name") == "Website relaunch");
            host.Settings.Set(AppSettings.Section, TaskScope.Project(project.Id()).PreferenceKey);
            var w = new MainWindow(); Pump(w); return w;
        });
        yield return ("share-signed-out", () =>
        {
            var h = Fixtures.Host(Dir("so"));
            return new Window { Width = 500, Height = 600, Content = new Views.Organize.ShareView(h.Rows("projects").First(p => p.StrOr("name") == "Website relaunch"), new SignedOutCollaboration()) };
        });
        yield return ("mentions", () => { Shared("mn"); var w = new Window { Width = 700, Height = 520, Content = new Views.Mentions.MentionsView() }; Pump(w); return w; });

        // ---- Templates ----
        yield return ("templates-save", () =>
        {
            var h = Fixtures.Host(Dir("ts"));
            var project = h.Rows("projects").First(p => p.StrOr("name") == "Website relaunch");
            return Frame(TemplateViews.BuildSave(ProjectTemplateKind.Project, project.Id(), "Website relaunch", () => { }), 520, 640);
        });
        yield return ("templates-library", () => { SeedTemplates(Fixtures.Host(Dir("tl"))); return Frame(TemplateViews.BuildLibrary(() => { }), 620, 520); });
        yield return ("templates-use", () => { var h = SeedTemplates(Fixtures.Host(Dir("tu"))); return Frame(TemplateViews.BuildUse(TemplateService.Library[0], () => { }), 460, 360); });
        yield return ("templates-empty", () => { Fixtures.Host(Dir("te")); return Frame(TemplateViews.BuildLibrary(() => { }), 620, 320); });

        // ---- Account deletion ----
        yield return ("account-delete-step1", () => Frame(AccountRemovalView.Build(Flow(), () => { }), 460, 480));
        yield return ("account-delete-step2", () => { var f = Flow(); f.ContinueAsync().GetAwaiter().GetResult(); return Frame(AccountRemovalView.Build(f, () => { }), 460, 380); });
        yield return ("account-delete-done", () => { var f = Flow(); f.ContinueAsync().GetAwaiter().GetResult(); f.DeleteAsync().GetAwaiter().GetResult(); return Frame(AccountRemovalView.Build(f, () => { }), 460, 260); });
        yield return ("account-cloud", () =>
        {
            Fixtures.Host(Dir("ac"));
            return new Window { Width = 620, Height = 820, Content = new SettingsView(SettingsTab.Account, new AccountInfo(AccountMode.Cloud, "you@example.com", "Sam Rivera", "", 0, DateTimeOffset.Now, false, null)) };
        });

        // ---- Agents ----
        yield return ("agents", () =>
        {
            Fixtures.Host(Dir("ag"));
            var cloud = PreviewCloud.Install();
            cloud.AddKey("Home script", "tasks:read", "tasks:create"); cloud.AddKey("Zapier", "tasks:read");
            cloud.AddHook("Team channel", "https://hooks.example.com", "task.created", "task.completed");
            cloud.AddRoute("Receipts");
            var w = new Window { Width = 620, Height = 1000, Content = new SettingsView(SettingsTab.Agents, new AccountInfo(AccountMode.Cloud, "you@example.com", "Sam Rivera", "", 0, DateTimeOffset.Now, false, null)) };
            Pump(w); return w;
        });
        yield return ("agents-signed-out", () => { Fixtures.Host(Dir("ao")); CloudServices.UseFake(null); return new Window { Width = 620, Height = 560, Content = new SettingsView(SettingsTab.Agents) }; });

        // ---- Imports ----
        yield return ("ticktick-import", () =>
        {
            var h = Fixtures.Host(Dir("tt"));
            var view = new Views.Data.TickTickImportView(h.UserId, () => System.Threading.Tasks.Task.FromResult<(string, string)?>(null), () => ImportWriter.Existing.Of(h.Snapshot), m => TaskActions.Current.SendAsync(m));
            view.Load("TickTick-backup.csv", TickTickSample.Csv);
            return Frame(view, 560, 760);
        });

        // ---- Quick entry completion ----
        foreach (var (name, text, caret) in new[] { ("completion-project", "Call Sam tomorrow #We", 21), ("completion-label", "Buy milk @er", 12), ("completion-date", "Send invoice fri", 16), ("completion-person", "Review copy +Pri", 16) })
            yield return (name, () => CompletionScreen(name, text, caret));
        yield return ("quick-add-completion", () =>
        {
            Shared("qc");
            var w = new Views.QuickAddWindow(); w.PreviewText("Call Sam tomorrow #We"); return w;
        });
    }

    static Window Frame(Control content, double width, double height)
    {
        var border = new Border { Child = content };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("Surface"));
        return new Window { Width = width, Height = height, Content = border, CanResize = false };
    }

    static JsonObject SeedTemplates(AppHost host)
    {
        var project = host.Rows("projects").First(p => p.StrOr("name") == "Website relaunch");
        TemplateService.SaveAsync("Website relaunch", TemplateService.Capture(ProjectTemplateKind.Project, project.Id())).GetAwaiter().GetResult();
        var trip = host.Rows("projects").First(p => p.StrOr("name") == "Lisbon trip");
        TemplateService.SaveAsync("Trip checklist", TemplateService.Capture(ProjectTemplateKind.Project, trip.Id())).GetAwaiter().GetResult();
        return project;
    }

    static AccountRemovalFlow Flow() => new("Sam Rivera", "you@example.com", () => System.Threading.Tasks.Task.CompletedTask, () => System.Threading.Tasks.Task.CompletedTask, () => System.Threading.Tasks.Task.CompletedTask);

    /// <summary>The completion list shown under a text box (the real menu, built from the real parser), without a popup window.</summary>
    static Window CompletionScreen(string name, string text, int caret)
    {
        var (host, _, _) = Shared("c" + name);
        var box = new TextBox { Text = text, CaretIndex = caret, Margin = new Thickness(0, 0, 0, 6) };
        var stack = new StackPanel { Margin = new Thickness(24), Spacing = 6, Width = 420 };
        stack.Children.Add(new TextBlock { Text = "New task", FontWeight = Avalonia.Media.FontWeight.SemiBold });
        stack.Children.Add(box);
        var menu = QuickCompletionAdapter.Menu(host, text, caret, host.Rows("projects").First(p => p.StrOr("name") == "Website relaunch").Id(), planning: true);
        if (menu.Options.Count > 0)
        {
            var list = new Border { Child = QuickCompletionPopup.BuildList(menu, 0, _ => { }), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(4) };
            list.Bind(Border.BackgroundProperty, list.GetResourceObservable("Surface")); list.Bind(Border.BorderBrushProperty, list.GetResourceObservable("Separator"));
            stack.Children.Add(list);
        }
        else stack.Children.Add(new TextBlock { Text = "(no suggestions for this text)" });
        return Frame(stack, 470, 360);
    }

    /// <summary>A collaboration service that says what local mode says.</summary>
    sealed class SignedOutCollaboration : Views.Organize.UnavailableCollaboration
    {
        public override string UnavailableReason => Views.Organize.CoreCollaboration.SignedOutReason;
    }
}

/// <summary>A small invented TickTick backup for previews and self tests.</summary>
public static class TickTickSample
{
    public const string Csv = """"
"Date: 2026-11-30+0000"
"Version: 7.1"
"Status:
0 Normal
1 Completed
2 Archived"
"Folder Name","List Name","Title","Kind","Tags","Content","Is Check list","Start Date","Due Date","Reminder","Repeat","Priority","Status","Created Time","Completed Time","Order","Timezone","Is All Day","Is Floating","Column Name","Column Order","View Mode","taskId","parentId","Mystery Column"
"Work","Launch","Write the ""launch"" post","TEXT","blog, #writing","First line, with a comma
second line","N","2026-12-04T08:00:00+0000","2026-12-04T08:00:00+0000","TRIGGER:-PT30M","","5","0","2026-11-01T10:00:00+0000","","1024","Europe/Copenhagen","false","false","Doing","1","list","t1","","x"
"Work","Launch","Review copy","TEXT","","","N","","2026-12-05T23:00:00+0000","","","3","0","2026-11-02T10:00:00+0000","","2048","Europe/Copenhagen","true","false","Doing","1","list","t2","t1","x"
"Work","Launch","Old task","TEXT","","","N","","","","","0","2","2026-10-01T10:00:00+0000","2026-10-02T10:00:00+0000","3072","Europe/Copenhagen","true","false","","","list","t3","","x"
"","Personal","Pack for trip","CHECKLIST","","▫Passport
▪Charger
▫Socks","Y","","2026-12-10T00:00:00+0000","","RRULE:FREQ=WEEKLY;INTERVAL=1;BYDAY=MO,WE","1","0","2026-11-03T10:00:00+0000","","4096","Europe/Copenhagen","true","false","","","list","t4","","x"
"","Inbox","Call the dentist","TEXT","","","N","","","","","0","0","2026-11-04T10:00:00+0000","","5120","Europe/Copenhagen","true","false","","","list","t5","","x"
"","Personal","Water the plants","TEXT","","","N","","2026-12-02T23:00:00+0000","","RRULE:FREQ=DAILY;INTERVAL=3;BYDAY=MO,TU,WE,TH,FR","0","0","2026-11-05T10:00:00+0000","","6144","Europe/Copenhagen","true","false","","","list","t6","","x"
"""";
}
