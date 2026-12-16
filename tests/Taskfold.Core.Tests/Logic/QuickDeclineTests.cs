using System.Text.Json.Nodes;
using Taskfold.Core;
using static Taskfold.Core.Tests.QT;

namespace Taskfold.Core.Tests;

/// <summary>Keeping a smart word as plain text: Esc on its suggestion (the menu's literal groups) and a click on its mark (the token's group).</summary>
public class QuickDeclineTests
{
    static QuickEntryContext Ctx() => new()
    {
        Projects = [J("""{"id":"home","name":"Home"}""")], Labels = [J("""{"id":"mail","name":"Mail"}""")], CurrentUser = "me", CurrentProject = "",
    };

    static QuickCompletionParser Parser() => (input, disabled, context) =>
    {
        var entry = Quick(input, disabled: new HashSet<string>(disabled), context: Ctx());
        return new QuickParseResult
        {
            Title = entry.Title, Updates = entry.Updates.ToDictionary(p => p.Key, p => p.Value),
            Tokens = entry.Tokens.Select(t => new QuickParseToken(t.Group, t.Text, t.Label)).ToList(), Warnings = entry.Warnings,
        };
    };

    static QuickCompletionMenu Menu(string input, QuickComposer? composer = null)
        => new(input, Parser(), _ => "repeat", input.Length, new QuickCompletionContext { Projects = Ctx().Projects, Labels = Ctx().Labels }, composer?.Declined.ToHashSet());

    [Theory]
    [InlineData("Call about tomorrow", "due_date")]
    [InlineData("Call about every day", "recurrence")]
    [InlineData("Call about at 3pm", "due_time")]
    [InlineData("Call about in the evening", "due_time")]
    [InlineData("Plan #Ho", "project_id")]
    [InlineData("Plan @Ma", "labels")]
    public void TheOpenSuggestionNamesTheGroupsEscKeepsAsText(string text, string group)
    {
        var menu = Menu(text);
        Assert.NotEmpty(menu.Options);
        Assert.Contains(group, menu.LiteralGroups);
        // Declining those groups leaves the typed words in the title and sets nothing from them.
        var composer = new QuickComposer();
        composer.Decline(menu.LiteralGroups);
        var entry = Quick(text, disabled: composer.Disabled(), context: Ctx());
        Assert.DoesNotContain(entry.Tokens, t => menu.LiteralGroups.Contains(t.Group));
        Assert.Equal(text, entry.Title);
    }

    [Fact]
    public void EscOnTomorrowKeepsTheWordAndSetsNoDate()
    {
        var plain = Quick("Call about tomorrow", context: Ctx());
        Assert.Equal("Call about", plain.Title);
        Assert.Contains("due_date", plain.Updates.Select(p => p.Key));
        var composer = new QuickComposer();
        composer.Decline(Menu("Call about tomorrow").LiteralGroups);
        var kept = Quick("Call about tomorrow", disabled: composer.Disabled(), context: Ctx());
        Assert.Equal("Call about tomorrow", kept.Title);
        Assert.DoesNotContain("due_date", kept.Updates.Select(p => p.Key));
        Assert.Empty(kept.Tokens);
    }

    [Fact]
    public void ClickingAMarkedWordDeclinesThatTokensGroup()
    {
        const string text = "Read tomorrow p1";
        var entry = Quick(text, context: Ctx());
        var spans = QuickEntryHighlight.Spans(text, entry.Tokens);
        var at = text.IndexOf("tomorrow", StringComparison.Ordinal) + 3;
        var hit = QuickEntryHighlight.SpanAt(spans, at);
        Assert.True(hit >= 0);
        Assert.Equal("tomorrow", text.Substring(spans[hit].Start, spans[hit].Length));
        Assert.Equal(-1, QuickEntryHighlight.SpanAt(spans, 1)); // "Read" is plain
        Assert.Equal(-1, QuickEntryHighlight.SpanAt(spans, spans[hit].Start + spans[hit].Length)); // the space after the word is not part of it

        var composer = new QuickComposer();
        var changes = 0; composer.Changed += () => changes++;
        composer.Decline(spans[hit]);
        Assert.Equal(1, changes);
        Assert.Equal(["due_date"], composer.Declined.ToArray());
        var after = Quick(text, disabled: composer.Disabled(), context: Ctx());
        Assert.Contains("tomorrow", after.Title);
        Assert.DoesNotContain(after.Tokens, t => t.Group == "due_date");
        Assert.Contains(after.Tokens, t => t.Group == "priority"); // the other words are still read
        composer.Decline(spans[hit]);
        Assert.Equal(1, changes); // declining twice changes nothing
    }

    [Fact]
    public void ADeclinedWordIsNotReadAgainWhileTypingOn()
    {
        var composer = new QuickComposer();
        composer.Decline(["due_date"]);
        foreach (var typed in new[] { "Read tomorrow", "Read tomorrow ", "Read tomorrow now", "Read tomorrow now p2" })
            Assert.DoesNotContain(Quick(typed, disabled: composer.Disabled(), context: Ctx()).Tokens, t => t.Group == "due_date");
        // A suggestion for the same group is not offered either way round: the menu stays, but a host that sees every literal group declined hides it.
        var menu = Menu("Read tomorrow", composer);
        Assert.True(menu.LiteralGroups.Count == 0 || menu.LiteralGroups.All(composer.Declined.Contains));
    }

    [Fact]
    public void EmptyingTheFieldForgetsWhatWasKeptAsText()
    {
        var composer = new QuickComposer();
        composer.Decline(["due_date", "priority"]);
        composer.Set(new JsonObject { ["priority"] = 2 });
        composer.ClearDeclined();
        Assert.Empty(composer.Declined);
        Assert.Equal(2, composer.Manual["priority"]!.GetValue<int>()); // a value picked by hand stays
        Assert.False(composer.Disabled().Contains("due_date"));
    }
}
