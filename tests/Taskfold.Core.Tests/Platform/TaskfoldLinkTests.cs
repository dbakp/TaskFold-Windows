using Taskfold.Core;

namespace Taskfold.Core.Tests.Platform;

public class TaskfoldLinkTests
{
    [Fact]
    public void AuthCallback_Code()
    {
        var l = TaskfoldLink.Parse("taskfold://auth/callback?code=abc123&state=xyz")!;
        Assert.Equal(TaskfoldLinkKind.AuthCallback, l.Kind);
        Assert.Equal("abc123", l.Code);
        Assert.Equal("xyz", l.State);
        Assert.Null(l.Error);
    }

    [Fact]
    public void AuthCallback_Error()
    {
        var l = TaskfoldLink.Parse("taskfold://auth/callback?error=access_denied&error_description=User+said%20no")!;
        Assert.Equal("access_denied", l.Error);
        Assert.Equal("User said no", l.ErrorDescription);
        Assert.Null(l.Code);
    }

    [Fact]
    public void AuthCallback_FragmentIsAlsoRead() =>
        Assert.Equal("tok", TaskfoldLink.Parse("taskfold://auth/callback#access_token=tok")!.Query["access_token"]);

    [Theory]
    [InlineData("taskfold://task/8f0c1e52-aaaa", TaskfoldLinkKind.Task, "8f0c1e52-aaaa")]
    [InlineData("taskfold://project/p%201", TaskfoldLinkKind.Project, "p 1")]
    [InlineData("TASKFOLD://Task/ABC/", TaskfoldLinkKind.Task, "ABC")]
    [InlineData("taskfold:task/xyz", TaskfoldLinkKind.Task, "xyz")]
    [InlineData("\"taskfold://task/q\"", TaskfoldLinkKind.Task, "q")]
    public void IdLinks(string url, TaskfoldLinkKind kind, string id)
    {
        var l = TaskfoldLink.Parse(url)!;
        Assert.Equal(kind, l.Kind);
        Assert.Equal(id, l.Id);
    }

    [Fact]
    public void PlusInPathIdIsKept() => Assert.Equal("a+b", TaskfoldLink.Parse("taskfold://task/a+b")!.Id);

    [Fact]
    public void Add_Title()
    {
        var l = TaskfoldLink.Parse("taskfold://add?title=Call+Sam%20tomorrow%203pm%20%23Work")!;
        Assert.Equal(TaskfoldLinkKind.Add, l.Kind);
        Assert.Equal("Call Sam tomorrow 3pm #Work", l.Title);
    }

    [Theory]
    [InlineData("taskfold://today", TaskfoldLinkKind.Today)]
    [InlineData("taskfold://today/", TaskfoldLinkKind.Today)]
    [InlineData("taskfold://inbox", TaskfoldLinkKind.Inbox)]
    [InlineData("taskfold://upcoming", TaskfoldLinkKind.Upcoming)]
    [InlineData("taskfold://settings", TaskfoldLinkKind.Settings)]
    [InlineData("taskfold://quick-add", TaskfoldLinkKind.QuickAdd)]
    [InlineData("taskfold://nonsense", TaskfoldLinkKind.Unknown)]
    [InlineData("taskfold://task", TaskfoldLinkKind.Unknown)]
    [InlineData("taskfold://auth", TaskfoldLinkKind.Unknown)]
    [InlineData("taskfold://", TaskfoldLinkKind.Unknown)]
    public void SimpleKinds(string url, TaskfoldLinkKind kind) => Assert.Equal(kind, TaskfoldLink.Parse(url)!.Kind);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://example.com/task/1")]
    [InlineData("--quick-add")]
    [InlineData("taskfoldx://today")]
    public void NotATaskfoldUrl(string? text) => Assert.Null(TaskfoldLink.Parse(text));

    [Fact]
    public void Notify_RoundTripsAction()
    {
        var action = new NotificationAction(NotificationActionKind.Snooze, "t1", "r1", 60);
        var l = TaskfoldLink.Parse("taskfold://notify?" + action.ToArguments())!;
        Assert.Equal(TaskfoldLinkKind.Notification, l.Kind);
        Assert.Equal(action, l.Notification);
    }

    [Fact]
    public void Notify_WithoutValidAction_IsUnknown() =>
        Assert.Equal(TaskfoldLinkKind.Unknown, TaskfoldLink.Parse("taskfold://notify?action=bogus")!.Kind);

    [Fact]
    public void Builders()
    {
        Assert.Equal("taskfold://task/a%20b", TaskfoldLink.ForTask("a b"));
        Assert.Equal("a b", TaskfoldLink.Parse(TaskfoldLink.ForTask("a b"))!.Id);
        Assert.Equal(TaskfoldLinkKind.Project, TaskfoldLink.Parse(TaskfoldLink.ForProject("p"))!.Kind);
    }

    [Fact]
    public void LaunchArguments_Combines()
    {
        var a = LaunchArguments.Parse(new[] { "--background", "taskfold://auth/callback?code=1" });
        Assert.True(a.Background);
        Assert.False(a.QuickAdd);
        Assert.Single(a.Links);
        Assert.False(a.JustActivate);

        var q = LaunchArguments.Parse(new[] { "--quick-add", "Buy milk" });
        Assert.True(q.QuickAdd);
        Assert.Equal("Buy milk", q.QuickAddTitle);

        var add = LaunchArguments.Parse(new[] { "taskfold://add?title=Hi" });
        Assert.True(add.QuickAdd);
        Assert.Equal("Hi", add.QuickAddTitle);

        Assert.True(LaunchArguments.Parse(Array.Empty<string>()).JustActivate);
        Assert.True(LaunchArguments.Parse(null).JustActivate);
    }

    // ---- Task links (the "Copy link" item): the Mac's format taskfold://task/<id>?account=<account> ----

    [Fact]
    public void ForTask_IsTheMacFormat()
    {
        Assert.Equal("taskfold://task/aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa?account=acct-1", TaskfoldLink.ForTask("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", "acct-1"));
        Assert.Equal("taskfold://task/abc", TaskfoldLink.ForTask("abc"));
    }

    [Fact]
    public void ForTask_RoundTripsThroughParse()
    {
        var url = TaskfoldLink.ForTask("id with space/and?odd#chars", "acct 1&x");
        var link = TaskfoldLink.Parse(url)!;
        Assert.Equal(TaskfoldLinkKind.Task, link.Kind);
        Assert.Equal("id with space/and?odd#chars", link.Id);
        Assert.Equal("acct 1&x", link.Account);
    }

    [Fact]
    public void ALinkWithoutAnAccountHasNone()
    {
        Assert.Null(TaskfoldLink.Parse("taskfold://task/abc")!.Account);
        Assert.Null(TaskfoldLink.Parse("taskfold://task/abc?account=")!.Account);
    }

    [Fact]
    public void LaunchPlan_OpensTheLinkedTask_WithItsAccount()
    {
        var plan = LaunchRouter.Plan([TaskfoldLink.ForTask("t-1", "acct-1")]);
        Assert.True(plan.ShowWindow);
        var action = Assert.Single(plan.Actions);
        Assert.Equal(LaunchActionKind.OpenTask, action.Kind);
        Assert.Equal("t-1", action.Value);
        Assert.Equal("acct-1", action.Account);
    }

    [Theory]
    [InlineData("acct-1", "acct-1", true, TaskLinkOutcome.Open)]
    [InlineData("ACCT-1", "acct-1", true, TaskLinkOutcome.Open)]
    [InlineData(null, "acct-1", true, TaskLinkOutcome.Open)]
    [InlineData("acct-2", "acct-1", true, TaskLinkOutcome.OtherAccount)]
    [InlineData("acct-1", "acct-1", false, TaskLinkOutcome.Missing)]
    [InlineData(null, "acct-1", false, TaskLinkOutcome.Missing)]
    public void TaskLinkAccess_Decides(string? link, string current, bool exists, TaskLinkOutcome expected)
        => Assert.Equal(expected, TaskLinkAccess.Decide(link, current, exists));
}
