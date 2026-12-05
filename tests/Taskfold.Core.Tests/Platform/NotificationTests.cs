using System.Xml.Linq;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Platform;

public class NotificationTests
{
    [Theory]
    [InlineData(1, "1 minute")]
    [InlineData(5, "5 minutes")]
    [InlineData(60, "1 hour")]
    [InlineData(120, "2 hours")]
    [InlineData(90, "90 minutes")]
    [InlineData(1440, "24 hours")]
    public void SnoozeLabel(int minutes, string label) => Assert.Equal(label, ToastXml.SnoozeLabel(minutes));

    [Fact]
    public void Arguments_RoundTrip()
    {
        foreach (var a in new[]
        {
            new NotificationAction(NotificationActionKind.Complete, "t 1&2", "r=1"),
            new NotificationAction(NotificationActionKind.Snooze, "t", "r", 15),
            new NotificationAction(NotificationActionKind.MoveToTomorrow, "t", null),
            new NotificationAction(NotificationActionKind.Open, "t"),
            new NotificationAction(NotificationActionKind.OpenFocus, "t"),
        })
            Assert.Equal(a, NotificationAction.Parse(a.ToArguments()));
    }

    [Fact]
    public void Arguments_Format() =>
        Assert.Equal("action=complete&task=abc&reminder=r1", new NotificationAction(NotificationActionKind.Complete, "abc", "r1").ToArguments());

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("task=1")]
    [InlineData("action=explode")]
    [InlineData("action=snooze&task=1")]
    [InlineData("action=snooze&task=1&minutes=0")]
    [InlineData("action=snooze&task=1&minutes=99999")]
    [InlineData("action=snooze&task=1&minutes=abc")]
    public void Arguments_Malformed(string? text) => Assert.Null(NotificationAction.Parse(text));

    private static XElement Parse(string xml) => XElement.Parse(xml);

    [Fact]
    public void Reminder_Foreground_HasThreeButtons()
    {
        var req = new ToastRequest(ToastKind.Reminder, "task-1", "rem-1", "Write report", "Due 14:00") { SnoozeMinutes = 120 };
        var toast = Parse(ToastXml.Build(req, scheduled: false));
        Assert.Equal("foreground", (string?)toast.Attribute("activationType"));
        Assert.Equal("reminder", (string?)toast.Attribute("scenario"));
        Assert.Equal("action=open&task=task-1&reminder=rem-1", (string?)toast.Attribute("launch"));
        var texts = toast.Descendants("text").Select(t => t.Value).ToArray();
        Assert.Equal(new[] { "Write report", "Due 14:00" }, texts);
        var actions = toast.Descendants("action").ToArray();
        Assert.Equal(new[] { "Complete", "Remind me in 2 hours", "Move to tomorrow" }, actions.Select(a => (string?)a.Attribute("content")).ToArray());
        Assert.All(actions, a => Assert.Equal("foreground", (string?)a.Attribute("activationType")));
        Assert.Equal("action=complete&task=task-1&reminder=rem-1", (string?)actions[0].Attribute("arguments"));
        Assert.Equal("action=snooze&task=task-1&reminder=rem-1&minutes=120", (string?)actions[1].Attribute("arguments"));
        Assert.Equal("action=tomorrow&task=task-1&reminder=rem-1", (string?)actions[2].Attribute("arguments"));
    }

    [Fact]
    public void Scheduled_UsesProtocolActivation()
    {
        var req = new ToastRequest(ToastKind.Reminder, "t", "r", "x");
        var toast = Parse(ToastXml.Build(req, scheduled: true));
        Assert.Equal("protocol", (string?)toast.Attribute("activationType"));
        Assert.StartsWith("taskfold://notify?action=open", (string?)toast.Attribute("launch"));
        var complete = toast.Descendants("action").First();
        Assert.Equal("protocol", (string?)complete.Attribute("activationType"));
        var link = TaskfoldLink.Parse((string?)complete.Attribute("arguments"));
        Assert.Equal(NotificationActionKind.Complete, link!.Notification!.Kind);
    }

    [Fact]
    public void ExplicitActivationOverridesAuto()
    {
        var req = new ToastRequest(ToastKind.Reminder, "t", "r", "x") { Activation = ToastActivation.Foreground };
        Assert.Equal("foreground", (string?)Parse(ToastXml.Build(req, scheduled: true)).Attribute("activationType"));
    }

    [Fact]
    public void FocusFinished_HasNoButtons()
    {
        var toast = Parse(ToastXml.Build(new ToastRequest(ToastKind.FocusFinished, "t", null, "Focus finished", "Write report"), false));
        Assert.Empty(toast.Descendants("actions"));
        Assert.Null(toast.Attribute("scenario"));
        Assert.Equal("action=focus&task=t", (string?)toast.Attribute("launch"));
    }

    [Fact]
    public void Silent_AddsAudioElement() =>
        Assert.Equal("true", (string?)Parse(ToastXml.Build(new ToastRequest(ToastKind.Reminder, "t", "r", "x") { Silent = true }, false)).Element("audio")!.Attribute("silent"));

    [Fact]
    public void Text_IsEscaped()
    {
        var req = new ToastRequest(ToastKind.Reminder, "t\"<1>", "r&", "Fish & <chips> \"quoted\" 'x'", "a < b && c > d");
        var xml = ToastXml.Build(req, false);
        var toast = Parse(xml); // throws if not well-formed
        Assert.Equal("Fish & <chips> \"quoted\" 'x'", toast.Descendants("text").First().Value);
        Assert.Equal("a < b && c > d", toast.Descendants("text").Last().Value);
        Assert.DoesNotContain("<chips>", xml);
        // Arguments with hostile characters still decode to the same ids.
        var action = NotificationAction.Parse((string?)toast.Descendants("action").First().Attribute("arguments"));
        Assert.Equal("t\"<1>", action!.TaskId);
        Assert.Equal("r&", action.ReminderId);
    }

    [Fact]
    public void InvalidXmlCharactersAreStripped()
    {
        var xml = ToastXml.Build(new ToastRequest(ToastKind.Reminder, "t", "r", "bad\u0001\u0008title\uFFFE ok \U0001F600"), false);
        Assert.Equal("badtitle ok \U0001F600", Parse(xml).Descendants("text").First().Value);
    }

    [Fact]
    public void Tags_AreStableAndWithinLimit()
    {
        var task = Guid.NewGuid().ToString();
        var rem = Guid.NewGuid().ToString();
        var a = ToastTags.Tag(task, rem);
        Assert.Equal(a, ToastTags.Tag(task, rem));
        Assert.True(a.Length <= ToastTags.MaxLength);
        Assert.NotEqual(a, ToastTags.Tag(task, Guid.NewGuid().ToString()));
        Assert.NotEqual(a, ToastTags.Tag(task, rem, ToastKind.FocusFinished));
        Assert.True(ToastTags.Group(task).Length <= ToastTags.MaxLength);
        Assert.Equal("short:rem", ToastTags.Tag("short", "rem"));
        Assert.Equal("short", ToastTags.Group("short"));
        Assert.Equal(new ToastRequest(ToastKind.Reminder, task, rem, "x").Tag, a);
    }

    [Fact]
    public void ConsoleNotifier_ScheduleReplacesByTag()
    {
        var log = new List<string>();
        var n = new ConsoleNotifier(log.Add);
        var r = new ToastRequest(ToastKind.Reminder, "t", "r", "Title");
        n.Schedule(r, DateTimeOffset.UtcNow.AddHours(1));
        n.Schedule(r, DateTimeOffset.UtcNow.AddHours(2));
        Assert.Single(n.Scheduled);
        n.Schedule(new ToastRequest(ToastKind.Reminder, "t", "r2", "Other"), DateTimeOffset.UtcNow.AddHours(3));
        n.Schedule(new ToastRequest(ToastKind.Reminder, "u", "r", "Else"), DateTimeOffset.UtcNow.AddHours(3));
        Assert.Equal(3, n.Scheduled.Count);
        n.CancelTask("t");
        Assert.Single(n.Scheduled);
        n.Cancel(new ToastRequest(ToastKind.Reminder, "u", "r", "").Tag);
        Assert.Empty(n.Scheduled);
        n.Show(r);
        Assert.Contains("[toast] Title", log);

        NotificationAction? seen = null;
        n.Activated += a => seen = a;
        n.Raise(new NotificationAction(NotificationActionKind.Complete, "t"));
        Assert.Equal(NotificationActionKind.Complete, seen!.Kind);
        n.Schedule(r, DateTimeOffset.UtcNow.AddHours(1));
        n.CancelAll();
        Assert.Empty(n.Scheduled);
    }
}
