using System.Text.Json.Nodes;
using Taskfold.Core;
using static Taskfold.Core.Tests.QT;

namespace Taskfold.Core.Tests;

public class QuickEntryHighlightTests
{
    static JsonObject R(string id, string name) => J($$"""{"id":"{{id}}","name":"{{name}}"}""");
    static QuickEntryContext Ctx() => new() { Projects = [R("home", "Home")], Labels = [R("mail", "Mail")], CurrentUser = "me" };

    [Theory]
    [InlineData("Call Sam p1", "p1", "priority", 1)]
    [InlineData("Call Sam p3 tomorrow", "p3", "priority", 3)]
    [InlineData("Buy milk @errands", "@errands", "label", 0)]
    [InlineData("Buy milk @Mail", "@Mail", "label", 0)]
    [InlineData("Pay rent #Home", "#Home", "project", 0)]
    [InlineData("Pay rent tomorrow", "tomorrow", "date", 0)]
    [InlineData("Pay rent next week", "next week", "date", 0)]
    [InlineData("Pay rent at 3pm", "at 3pm", "date", 0)]
    public void SpansLandOnTheWordsAndTakeTheirRole(string text, string word, string role, int priority)
    {
        var entry = Quick(text, context: Ctx());
        var spans = QuickEntryHighlight.Spans(text, entry.Tokens);
        var span = Assert.Single(spans, s => text.Substring(s.Start, s.Length) == word);
        Assert.Equal(role, span.Role);
        Assert.Equal(priority, span.Priority);
    }

    [Fact]
    public void EscapedAndQuotedWordsAreNotHighlighted()
    {
        var text = "Write \\p1 and \"call tomorrow\"";
        var entry = Quick(text, context: Ctx());
        Assert.Empty(entry.Updates);
        Assert.Empty(QuickEntryHighlight.Spans(text, entry.Tokens));
    }

    [Fact]
    public void WordsInsideOtherWordsAreNotHighlighted()
    {
        var spans = QuickEntryHighlight.Spans("Fix cap1 now", [new QuickEntryToken("priority", "p1", "Priority 1")]);
        Assert.Empty(spans);
    }

    [Fact]
    public void SpansDoNotOverlapAndAreOrdered()
    {
        var text = "Send report p2 @Mail tomorrow";
        var spans = QuickEntryHighlight.Spans(text, Quick(text, context: Ctx()).Tokens);
        Assert.Equal(3, spans.Count);
        for (var i = 1; i < spans.Count; i++) Assert.True(spans[i].Start >= spans[i - 1].Start + spans[i - 1].Length);
    }

    [Fact]
    public void LabelMatchingIgnoresCaseAndNeverDuplicates()
    {
        var task = NewTask(); task["title"] = "Old @MAIL @mail"; task["labels"] = new JsonArray("mail");
        var entry = Quick("Old @MAIL @mail", context: Ctx(), task: task);
        var fields = QuickEntryTitle.Fields(entry, task);
        Assert.Equal("Old", fields["title"]!.GetValue<string>());
        var labels = (fields.ContainsKey("labels") ? (JsonArray)fields["labels"]! : (JsonArray)task["labels"]!).Select(Row.TextOf).ToList();
        Assert.Single(labels);
    }

    [Fact]
    public void CommittingATitleMovesTheWordsIntoFields()
    {
        var task = NewTask(); task["title"] = "Call Sam p1 tomorrow @Mail";
        var entry = Quick("Call Sam p1 tomorrow @Mail", day: "2026-10-06", context: Ctx(), disabled: QuickEntryTitle.Disabled(false), task: task);
        var fields = QuickEntryTitle.Fields(entry, task);
        Assert.Equal("Call Sam", fields["title"]!.GetValue<string>());
        Assert.Equal(1, Row.NumberOf(fields["priority"]));
        Assert.Equal("2026-10-07", fields["due_date"]!.GetValue<string>());
        Assert.Equal("mail", Row.TextOf(((JsonArray)fields["labels"]!)[0]));
    }

    [Fact]
    public void PlainTitleChangesNothing()
    {
        var task = NewTask(); task["title"] = "Call Sam";
        Assert.Empty(QuickEntryTitle.Fields(Quick("Call Sam", context: Ctx(), task: task), task));
    }

    [Fact]
    public void ATitleThatWouldBecomeEmptyIsKept()
    {
        var task = NewTask(); task["title"] = "p1";
        Assert.Empty(QuickEntryTitle.Fields(Quick("p1", context: Ctx(), task: task), task));
    }

    [Fact]
    public void SharedTasksIgnoreTeamOwnedWordsAndPlanningIsAlwaysOff()
    {
        var disabled = QuickEntryTitle.Disabled(true);
        Assert.Contains("labels", disabled); Assert.Contains("planning", disabled);
        Assert.DoesNotContain("labels", QuickEntryTitle.Disabled(false));
        var task = NewTask();
        var entry = Quick("Plan @Mail p2", context: Ctx(), disabled: disabled, task: task);
        Assert.DoesNotContain(entry.Tokens, t => t.Group == "labels");
        Assert.Contains(entry.Tokens, t => t.Group == "priority");
        Assert.Contains("project_id", QuickEntryTitle.DisabledForSubtask(false));
    }

    [Fact]
    public void DeclinedGroupsKeepTheirWordsInTheTitle()
    {
        var task = NewTask();
        var entry = Quick("Read p1 chapter", context: Ctx(), disabled: QuickEntryTitle.Disabled(false, ["priority"]), task: task);
        Assert.Equal("Read p1 chapter", entry.Title);
    }
}
