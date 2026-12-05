using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

/// <summary>Port of CommandRankingTests.swift.</summary>
public class CommandRankingTests
{
    static CommandCandidate C(string id, string title, string detail = "", string[]? keywords = null, int boost = 0) => new(id, title, detail, keywords, boost);
    static List<string> Ids(IReadOnlyList<CommandCandidate> list, string query) => CommandRanking.Rank(list, query).Select(m => m.Id).ToList();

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
}
