namespace Taskfold.Core.Tests.Platform;

public class JumpListPlanTests
{
    static LaunchPlan Route(JumpListItem item) => LaunchRouter.Plan(CommandLine(item.Arguments));

    /// <summary>What Windows hands the app for a shell link's argument string (split on spaces outside quotes).</summary>
    static string[] CommandLine(string arguments)
    {
        var parts = new List<string>(); var current = new System.Text.StringBuilder(); var quoted = false;
        foreach (var c in arguments)
        {
            if (c == '"') quoted = !quoted;
            else if (c == ' ' && !quoted) { if (current.Length > 0) parts.Add(current.ToString()); current.Clear(); }
            else current.Append(c);
        }
        if (current.Length > 0) parts.Add(current.ToString());
        return parts.ToArray();
    }

    [Fact]
    public void FixedTasksCoverTheCommonEntryPoints()
    {
        var plan = JumpListPlan.Build();
        Assert.Equal(["New Task", "Today", "Inbox", "Upcoming", "Search", "Focus"], plan.Tasks.Select(t => t.Title));
        Assert.Empty(plan.Groups);
    }

    [Fact]
    public void EveryTaskRoutesToTheRightAction()
    {
        var plan = JumpListPlan.Build();
        var kinds = plan.Tasks.ToDictionary(t => t.Title, t => Assert.Single(Route(t).Actions).Kind);
        Assert.Equal(LaunchActionKind.QuickAdd, kinds["New Task"]);
        Assert.Equal(LaunchActionKind.GoToday, kinds["Today"]);
        Assert.Equal(LaunchActionKind.GoInbox, kinds["Inbox"]);
        Assert.Equal(LaunchActionKind.GoUpcoming, kinds["Upcoming"]);
        Assert.Equal(LaunchActionKind.Search, kinds["Search"]);
        Assert.Equal(LaunchActionKind.OpenFocus, kinds["Focus"]);
    }

    [Fact]
    public void NewTaskDoesNotShowTheMainWindowButLinksDo()
    {
        var plan = JumpListPlan.Build();
        Assert.False(Route(plan.Tasks[0]).ShowWindow);
        Assert.All(plan.Tasks.Skip(1), t => Assert.True(Route(t).ShowWindow));
    }

    [Fact]
    public void ProjectsGroupListsAtMostFiveInGivenOrderWithoutDuplicates()
    {
        var projects = Enumerable.Range(1, 8).Select(i => ($"p{i}", $"Project {i}")).Prepend(("p1", "Again")).ToArray();
        var group = Assert.Single(JumpListPlan.Build(projects).Groups);
        Assert.Equal("Projects", group.Title);
        Assert.Equal(["Again", "Project 2", "Project 3", "Project 4", "Project 5"], group.Items.Select(i => i.Title));
    }

    [Fact]
    public void ProjectEntriesRouteToTheirProject()
    {
        var item = Assert.Single(Assert.Single(JumpListPlan.Build([("8f2c-aa", "Garden")]).Groups).Items);
        var action = Assert.Single(Route(item).Actions);
        Assert.Equal(new LaunchAction(LaunchActionKind.OpenProject, "8f2c-aa"), action);
    }

    [Fact]
    public void BlankProjectsAreSkippedAndLongNamesCut()
    {
        var long_ = new string('x', 80);
        var group = Assert.Single(JumpListPlan.Build([("a", "  "), ("", "No id"), ("b", "  Spaced   out  "), ("c", long_)]).Groups);
        Assert.Equal("Spaced out", group.Items[0].Title);
        Assert.Equal(JumpListPlan.MaxTitle, group.Items[1].Title.Length);
        Assert.EndsWith("…", group.Items[1].Title);
        Assert.Equal(2, group.Items.Count);
    }

    [Fact]
    public void QuoteOnlyWrapsWhenNeeded()
    {
        Assert.Equal("taskfold://today", JumpListPlan.Quote("taskfold://today"));
        Assert.Equal("\"a b\"", JumpListPlan.Quote("a b"));
        Assert.Equal("\"say \\\"hi\\\"\"", JumpListPlan.Quote("say \"hi\""));
    }

    [Fact]
    public void SignatureChangesWithTheProjectsOnly()
    {
        var a = JumpListPlan.Build([("a", "One")]).Signature;
        Assert.Equal(a, JumpListPlan.Build([("a", "One")]).Signature);
        Assert.NotEqual(a, JumpListPlan.Build([("a", "Two")]).Signature);
        Assert.NotEqual(a, JumpListPlan.Build().Signature);
    }

    [Theory]
    [InlineData("taskfold://search", TaskfoldLinkKind.Search)]
    [InlineData("taskfold://all", TaskfoldLinkKind.All)]
    [InlineData("taskfold://calendar", TaskfoldLinkKind.Calendar)]
    [InlineData("taskfold://focus", TaskfoldLinkKind.Focus)]
    [InlineData("taskfold://invitations", TaskfoldLinkKind.Invitations)]
    public void NewLinksParse(string url, TaskfoldLinkKind kind) => Assert.Equal(kind, TaskfoldLink.Parse(url)!.Kind);

    [Fact]
    public void LabelAndViewLinksCarryTheirId()
    {
        Assert.Equal(new LaunchAction(LaunchActionKind.OpenLabel, "l-1"), Assert.Single(LaunchRouter.Plan([TaskfoldLink.ForLabel("l-1")]).Actions));
        Assert.Equal(new LaunchAction(LaunchActionKind.OpenView, "v 2"), Assert.Single(LaunchRouter.Plan([TaskfoldLink.ForView("v 2")]).Actions));
        Assert.Equal(TaskfoldLinkKind.Unknown, TaskfoldLink.Parse("taskfold://label")!.Kind);
    }
}
