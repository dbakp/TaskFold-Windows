namespace Taskfold.Core.Tests;

/// <summary>Global search behaviour (command ranking itself is covered in Logic/CommandRankingTests).</summary>
public class GlobalSearchTests
{
    // ---- Global search ----

    static GlobalSearch.Catalog Catalog() => new()
    {
        Tasks = [R.Task("t1", ("title", "Write report"), ("project_id", "p1"), ("description", "quarterly")), R.Task("t2", ("title", "Write report"), ("completed", true)), R.Task("h", ("title", "Report heading"), ("is_heading", true))],
        Projects = [R.Named("p1", "Reports")], Labels = [R.Named("l1", "Waiting")], SavedViews = [R.Named("v1", "Hot list")],
    };

    [Fact]
    public void HeadingsAreNotSearchableAndCompletedTasksRankLower()
    {
        var results = GlobalSearch.Results(Catalog(), "report");
        Assert.DoesNotContain(results, r => r.Id == "task-h");
        Assert.True(results.FindIndex(r => r.Id == "task-t1") < results.FindIndex(r => r.Id == "task-t2"));
        var t2 = results.First(r => r.Id == "task-t2");
        Assert.Equal("Completed · Inbox", t2.Detail);
        Assert.Equal("Task · Reports", results.First(r => r.Id == "task-t1").Detail);
        Assert.Equal("destination-project:p1", results[0].Id);
    }

    [Fact]
    public void CommandsAnswerToKeywordsAndRespectAccountState()
    {
        Assert.Contains(GlobalSearch.Results(Catalog(), "pomodoro"), r => r.Id == "command-focus");
        var signedOut = Catalog(); signedOut.SignedIn = false;
        Assert.DoesNotContain(GlobalSearch.Results(signedOut, "pomodoro"), r => r.Id == "command-focus");
        Assert.DoesNotContain(GlobalSearch.Commands(true, true), r => r.Id == "command-filter");
        Assert.Equal(5, GlobalSearch.Commands(true, false).Count);
    }

    [Fact]
    public void EmptyQueryListsRecentThenDestinationsThenCommands()
    {
        var c = Catalog(); c.RecentSearches = ["milk"]; c.RecentDestinations = ["project:p1", "unknown"];
        var results = GlobalSearch.Results(c, "");
        Assert.Equal("search-milk", results[0].Id);
        Assert.Equal("destination-project:p1", results[1].Id);
        Assert.Equal("Recent", results[1].Detail);
        Assert.Equal(1, results.Count(r => r.Id == "destination-project:p1"));
        Assert.Equal("command-new", results.First(r => r.Kind == SearchTargetKind.Command).Id);
        Assert.Equal(1 + 1 + 10 + 5, results.Count); // 11 destinations, one of them already listed as recent
    }

    [Fact]
    public void TaskRowsAreCappedAfterRanking()
    {
        var c = new GlobalSearch.Catalog { Tasks = Enumerable.Range(0, 100).Select(i => R.Task("t" + i, ("title", "Item " + i))).ToList() };
        Assert.Equal(80, GlobalSearch.Results(c, "item").Count(r => r.Kind == SearchTargetKind.Task));
    }

    [Fact]
    public void ListSearchMatchesTitleOrNotesIgnoringCase()
    {
        Assert.True(GlobalSearch.MatchesTask(R.Task("a", ("title", "Buy MILK")), "milk"));
        Assert.True(GlobalSearch.MatchesTask(R.Task("a", ("description", "ask about milk")), "MILK"));
        Assert.False(GlobalSearch.MatchesTask(R.Task("a"), "milk"));
    }

    [Fact]
    public void RecentSearchesDedupeCaseInsensitivelyAndCap()
    {
        var list = GlobalSearch.RememberSearch(["b", "Milk", "c"], " milk ");
        Assert.Equal(["milk", "b", "c"], list);
        Assert.Equal(["x"], GlobalSearch.RememberSearch([], "x"));
        Assert.Equal(["a"], GlobalSearch.RememberSearch(["a"], "   "));
        Assert.Equal(6, GlobalSearch.RememberSearch(["1", "2", "3", "4", "5", "6"], "7").Count);
    }
}
