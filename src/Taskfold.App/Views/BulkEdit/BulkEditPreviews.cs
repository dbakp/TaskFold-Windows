using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Taskfold.App.Preview;
using Taskfold.App.Services;
using Taskfold.App.Views.Links;
using Taskfold.Core;

namespace Taskfold.App.Views.BulkEdit;

/// <summary>A fetcher over invented pages: no network. Tests and previews use it.</summary>
internal sealed class FakeLinkFetcher : ILinkPageFetcher
{
    public readonly Dictionary<string, string?> Pages = new(StringComparer.Ordinal)
    {
        ["https://example.com/launch-brief"] = "Launch brief: relaunch checklist",
        ["https://example.org/design-resources"] = "Design resources",
    };
    public int Calls;
    public Task<LinkPage?> FetchAsync(string url, CancellationToken cancellation)
    {
        Interlocked.Increment(ref Calls);
        return Task.FromResult(Pages.TryGetValue(url, out var title) && title is not null ? new LinkPage(title) : null);
    }
}

/// <summary>Preview screens (fixture data only) for Edit deadlines / estimates, Add multiple tasks and link previews.</summary>
public static class BulkEditPreviews
{
    static AppHost Host()
    {
        var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-bulk-" + Environment.ProcessId));
        FeatureRegistry.Register();
        return host;
    }

    static Window Frame(Control content, double width, double height) => new() { Width = width, Height = height, Content = content, CanResize = false };

    /// <summary>Three open tasks of the fixture workspace with some deadlines and estimates in place.</summary>
    internal static List<JsonObject> Selection(AppHost host)
    {
        var tasks = host.Rows("tasks").Where(t => !t.Bool("completed") && t.StrOr("parent_id").Length == 0 && t.StrOr("title").Length > 0).Take(3).Select(t => t.Clone().AsObject()).ToList();
        tasks[0]["deadline_date"] = Wire.Day(host.Today.AddDays(5)); tasks[0]["duration_minutes"] = 30;
        tasks[1]["deadline_date"] = Wire.Day(host.Today.AddDays(9)); tasks[1]["duration_minutes"] = 30;
        return tasks;
    }

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("bulk-deadlines", () => { var h = Host(); return Frame(new BulkPlanningView(BulkPlanningField.Deadline, Selection(h), h.Today), 520, 780); });
        yield return ("bulk-estimates", () => { var h = Host(); return Frame(new BulkPlanningView(BulkPlanningField.Estimate, Selection(h), h.Today), 520, 640); });
        yield return ("add-multiple", () =>
        {
            Host();
            var view = new AddMultipleTasksView();
            view.Input.Text = "- Book the venue\n- Email the caterer tomorrow p2\n[ ] Print the programme #Home";
            return Frame(view, 560, 560);
        });
        yield return ("add-multiple-review", () =>
        {
            Host();
            var view = new AddMultipleTasksView();
            view.Input.Text = "- Book the venue\n- Email the caterer tomorrow p2\n[ ] Print the programme #Home @errand\n\n3. Ask Sam about the budget by 12/20";
            view.Review();
            return Frame(view, 560, 640);
        });
        yield return ("link-preview", () => Links(true));
        yield return ("link-preview-hint", () => Links(false));
        yield return ("detail-links", () =>
        {
            LinkService.Install(Loaded());
            var window = Views.Detail.DetailFixtures.Screen(false, null, 1500)();
            return window;
        });
    }

    /// <summary>A cache over the fake fetcher with the pages already read.</summary>
    internal static LinkTitleCache Loaded()
    {
        var cache = new LinkTitleCache(new FakeLinkFetcher());
        foreach (var url in new FakeLinkFetcher().Pages.Keys) cache.RequestAsync(url).GetAwaiter().GetResult();
        return cache;
    }

    static Window Links(bool loaded)
    {
        Host();
        LinkService.Install(loaded ? Loaded() : new LinkTitleCache(new FakeLinkFetcher()));
        var stack = new StackPanel { Spacing = 14, Margin = new Thickness(20), HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var url in new[] { "https://example.org/design-resources", "https://example.com/launch-brief" })
            stack.Children.Add(new Border { Classes = { "panel" }, Padding = new Thickness(10), Child = new LinkPreviewCard(url, () => false) });
        stack.Children.Add(new Border { Classes = { "panel" }, Padding = new Thickness(10), Child = new LinkPreviewCard("http://192.168.0.1/admin", () => false) });
        return Frame(stack, 420, 330);
    }
}
