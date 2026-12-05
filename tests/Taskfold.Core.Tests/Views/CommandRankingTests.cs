namespace Taskfold.Core.Tests;

/// <summary>Port of CommandRankingTests.swift plus global search behaviour.</summary>
public class CommandRankingTests
{
    static CommandRanking.Candidate C(string id, string title, string detail = "", string[]? keywords = null, int boost = 0) => new(id, title, detail, keywords, boost);
    static List<string> Ids(IReadOnlyList<CommandRanking.Candidate> list, string query) => CommandRanking.Rank(list, query).Select(m => m.Id).ToList();

    [Fact]
    public void EmptyQueryKeepsEverythingInInputOrderThenBoost()
        => Assert.Equal(["b", "a", "c"], Ids([C("a", "Alpha"), C("b", "Beta", boost: 5), C("c", "Gamma")], "  "));

    [Fact]
    public void ExactBeatsPrefixBeatsWordPrefixBeatsSubstring()
        => Assert.Equal(["exact", "prefix", "word", "sub"], Ids([C("sub", "Unreported"), C("word", "Write report"), C("prefix", "Report card"), C("exact", "Report")], "report"));

    [Fact]
    public void IsCaseAndDiacriticInsensitive() => Assert.Equal(["x"], Ids([C("x", "Café plans")], "CAFE"));

    [Fact]
    public void EveryTermMustMatchInAnyOrder()
    {
        var list = new[] { C("1", "Plan today"), C("2", "Plan quarter") };
        Assert.Equal(["1"], Ids(list, "today plan"));
        Assert.Empty(Ids(list, "plan zzz"));
    }

    [Fact]
    public void InitialsAndSubsequenceMatchButScatteredLettersRankLower()
    {
        Assert.Equal(["initials", "scattered"], Ids([C("scattered", "Pick up the tools"), C("initials", "Plan today")], "pt"));
        Assert.Equal(["w"], Ids([C("w", "Write report")], "wrpt"));
        Assert.Empty(Ids([C("w", "Write report")], "zq"));
    }

    [Fact]
    public void SingleLetterDoesNotFuzzyMatchEverything() => Assert.Empty(Ids([C("a", "Inbox")], "z"));

    [Fact]
    public void KeywordsAndDetailMatchBelowTitle()
        => Assert.Equal(["title", "key", "detail"], Ids([C("detail", "Zebra", "Go to calendar"), C("key", "Zulu", keywords: ["calendar"]), C("title", "Calendar")], "calendar"));

    [Fact]
    public void ShorterTitleWinsOnEqualMatchClassAndTiesKeepInputOrder()
    {
        Assert.Equal(["short", "long"], Ids([C("long", "Inbox review for the whole quarter and more"), C("short", "Inbox review")], "inbox"));
        Assert.Equal(["a", "b"], Ids([C("a", "Task"), C("b", "Task")], "task"));
    }

    [Fact]
    public void BoostLimitAndScoreAccessor()
    {
        var list = new[] { C("task", "New task"), C("cmd", "New project", boost: 50) };
        Assert.Equal(["cmd", "task"], Ids(list, "new"));
        Assert.Single(CommandRanking.Rank(list, "new", 1));
        Assert.Empty(CommandRanking.Rank(list, "new", 0));
        Assert.Null(CommandRanking.Score("q", list[0]));
    }

    [Fact]
    public void ExactScoreValues()
    {
        // exact title 1000 - min(40, 6/4)=1 ; prefix 800-1 ; word-start substring 600 ; mid substring 400
        Assert.Equal(999, CommandRanking.Score("report", C("x", "Report")));
        Assert.Equal(1000 - 0 - ("a".Length / 4), CommandRanking.Score("a", C("x", "A")));
        Assert.Equal(600 - "write report".Length / 4, CommandRanking.Score("report", C("x", "Write report")));
        Assert.Equal(400 - "unreported".Length / 4, CommandRanking.Score("report", C("x", "Unreported")));
        Assert.Equal(500 - "zulu".Length / 4, CommandRanking.Score("calendar", C("x", "Zulu", keywords: ["calendar"])));
        Assert.Equal(100 - "zebra".Length / 4, CommandRanking.Score("calendar", C("x", "Zebra", "go to calendar")));
    }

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
