using System;
using System.IO;
using System.Linq;
using Taskfold.App.Platform;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The widget cards on the fixture workspace, the published snapshot file, and the taskbar badge image.</summary>
internal static class WidgetSelfTests
{
    public static void Run()
    {
        Group("widgets", Cards);
        Group("widgets", Publishing);
        Group("widgets", Badge);
    }

    static void Cards()
    {
        var host = Filled(Fixtures.AddDaily);
        var inputs = WidgetData.Read(host, DateTimeOffset.Now);
        var snapshot = WidgetCardBuilder.Snapshot(inputs);
        Check(snapshot.Cards.Count + snapshot.Choosable.Count == 12, "the snapshot covers all twelve widgets");
        Check(snapshot.Cards["TaskfoldToday"].Items.Count > 0, "the Today widget lists the fixture's tasks");
        Check(snapshot.Choosable["TaskfoldMyList"].Choices.Any(c => c.Title == "Website relaunch"), "My list offers the fixture's projects");
        var template = System.Text.Json.Nodes.JsonNode.Parse(WidgetTemplates.Template);
        Check(template?["version"]?.GetValue<string>() == "1.5", "the Adaptive Card template parses");
        foreach (var size in Enum.GetValues<WidgetSize>())
            Check(snapshot.Cards.Values.All(c => WidgetTemplates.Data(c, size)["title"] is not null), $"every card binds to the template at {size}");
    }

    static void Publishing()
    {
        var host = Filled(Fixtures.AddDaily);
        var publisher = new WidgetPublisher(host);
        try
        {
            var path = WidgetPublisher.PathFor(host.Paths);
            Check(publisher.Publish() && File.Exists(path), "the publisher writes the snapshot file");
            var read = WidgetSnapshot.FromJson(File.ReadAllText(path));
            Check(read.UpdatedAt is not null && read.Cards.ContainsKey("TaskfoldToday"), "the file reads back");
            Check(!publisher.Publish(), "an unchanged workspace is not rewritten");
            Check(read.CardFor("TaskfoldMyList", null, DateTimeOffset.Now).State == WidgetState.Choose, "a list widget with no choice asks for one");
        }
        finally { publisher.Dispose(); }
    }

    static void Badge()
    {
        var png = BadgeImage.Png(TaskbarBadge.Text(7));
        Check(png.Length > 100 && png[0] == 0x89 && png[1] == (byte)'P', "the badge draws a PNG");
        Check(BadgeImage.Png(TaskbarBadge.Text(120)).Length > 100, "the 99+ badge draws");
    }
}
