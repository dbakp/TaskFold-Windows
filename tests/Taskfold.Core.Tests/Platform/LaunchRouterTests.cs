namespace Taskfold.Core.Tests.Platform;

public class LaunchRouterTests
{
    static LaunchPlan Plan(params string[] args) => LaunchRouter.Plan(args);

    [Fact]
    public void NoArgumentsJustShowsTheWindow()
    {
        var plan = Plan();
        Assert.True(plan.ShowWindow);
        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void BackgroundStartStaysHidden()
    {
        var plan = Plan("--background");
        Assert.False(plan.ShowWindow);
        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void QuickAddFlagOpensQuickAddWithoutTheMainWindow()
    {
        var plan = Plan("--quick-add");
        Assert.False(plan.ShowWindow);
        Assert.Equal(new LaunchAction(LaunchActionKind.QuickAdd, null), Assert.Single(plan.Actions));
    }

    [Fact]
    public void QuickAddCarriesATitle()
    {
        var plan = Plan("--quick-add", "Call Sam tomorrow");
        Assert.Equal("Call Sam tomorrow", Assert.Single(plan.Actions).Value);
    }

    [Fact]
    public void AddLinkPrefillsQuickAdd()
    {
        var plan = Plan("taskfold://add?title=Buy%20milk");
        var action = Assert.Single(plan.Actions);
        Assert.Equal(LaunchActionKind.QuickAdd, action.Kind);
        Assert.Equal("Buy milk", action.Value);
    }

    [Fact]
    public void GoogleCallbackKeepsTheFullUrlAndShowsTheWindow()
    {
        const string url = "taskfold://auth/callback?code=abc123&state=xyz";
        var plan = Plan(url);
        Assert.True(plan.ShowWindow);
        var action = Assert.Single(plan.Actions);
        Assert.Equal(LaunchActionKind.CompleteGoogleSignIn, action.Kind);
        Assert.Equal(url, action.Value);
    }

    [Fact]
    public void QuotedCallbackUrlIsCleaned()
    {
        var plan = Plan("\"taskfold://auth/callback?code=abc\"");
        Assert.Equal("taskfold://auth/callback?code=abc", Assert.Single(plan.Actions).Value);
    }

    [Fact]
    public void ErrorCallbackIsStillRoutedSoTheAuthViewCanShowIt()
        => Assert.Equal(LaunchActionKind.CompleteGoogleSignIn, Assert.Single(Plan("taskfold://auth/callback?error=access_denied").Actions).Kind);

    [Theory]
    [InlineData("taskfold://task/abc-1", LaunchActionKind.OpenTask, "abc-1")]
    [InlineData("taskfold://project/p9", LaunchActionKind.OpenProject, "p9")]
    [InlineData("taskfold://today", LaunchActionKind.GoToday, null)]
    [InlineData("taskfold://inbox", LaunchActionKind.GoInbox, null)]
    [InlineData("taskfold://upcoming", LaunchActionKind.GoUpcoming, null)]
    [InlineData("taskfold://settings", LaunchActionKind.OpenSettings, null)]
    public void NavigationLinksShowTheWindow(string url, LaunchActionKind kind, string? value)
    {
        var plan = Plan(url);
        Assert.True(plan.ShowWindow);
        Assert.Equal(new LaunchAction(kind, value), Assert.Single(plan.Actions));
    }

    [Fact]
    public void NotificationCompleteDoesNotRaiseTheWindow()
    {
        var plan = Plan("taskfold://notify?action=complete&task=t1&reminder=s~sig~1");
        Assert.False(plan.ShowWindow);
        var action = Assert.Single(plan.Actions);
        Assert.Equal(NotificationActionKind.Complete, action.Notification!.Kind);
        Assert.Equal("t1", action.Notification.TaskId);
    }

    [Fact]
    public void NotificationOpenShowsTheWindow()
        => Assert.True(Plan("taskfold://notify?action=open&task=t1").ShowWindow);

    [Fact]
    public void SnoozeWithoutMinutesIsNotAnActionButStillBringsTheAppForward()
    {
        var plan = Plan("taskfold://notify?action=snooze&task=t1");
        Assert.Empty(plan.Actions);
        Assert.True(plan.ShowWindow);
    }

    [Fact]
    public void UnknownLinkBringsTheAppForward()
    {
        var plan = Plan("taskfold://nonsense");
        Assert.True(plan.ShowWindow);
        Assert.Empty(plan.Actions);
    }

    [Fact]
    public void UnknownPlainArgumentBringsTheAppForward()
        => Assert.True(Plan("somefile.txt").ShowWindow);

    [Fact]
    public void SeveralArgumentsGiveSeveralActionsInOrder()
    {
        var plan = Plan("--quick-add", "taskfold://task/a", "taskfold://today");
        Assert.Equal([LaunchActionKind.QuickAdd, LaunchActionKind.OpenTask, LaunchActionKind.GoToday], plan.Actions.Select(a => a.Kind).ToArray());
        Assert.True(plan.ShowWindow);
    }

    [Fact]
    public void BackgroundPlusLinkStillActsOnTheLink()
    {
        var plan = Plan("--background", "taskfold://task/a");
        Assert.True(plan.ShowWindow);
        Assert.Single(plan.Actions);
    }

    [Fact]
    public void QuitFlagAsksTheRunningAppToEnd()
    {
        var plan = Plan("--quit");
        Assert.True(plan.Quit);
        Assert.False(plan.ShowWindow);
        Assert.Empty(plan.Actions);
        Assert.False(Plan("--background").Quit);
    }
}
