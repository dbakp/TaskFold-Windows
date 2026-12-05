using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core.Tests;

/// <summary>A stand-in for the quick-entry parser: just enough grammar for the menus to be exercised without the real parser.</summary>
static class FakeQuick
{
    static readonly string[] Days = ["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"];
    static readonly Regex Phrase = new("^(?:" + string.Join("|", new[] {
        @"at (?:\d{1,2}(?:am|pm)|\d\d:\d\d|noon|midnight)",
        @"today|tomorrow|yesterday|next week|this weekend|next weekend|next month|next year|end of month|end of year",
        $"(?:next )?(?:{string.Join("|", Days)})",
        @"\d+ days? (?:before|after) (?:today|tomorrow|this weekend|\w+day)",
        @"in \d+ (?:days?|weeks?|months?|hours?|minutes?)",
        @"(?:in the )?(?:morning|afternoon|evening|night)",
        $@"every (?:day|week|month|year|weekdays|weekends|{string.Join("|", Days)}|\d+ (?:days|weeks|months|years)|month on (?:first monday|last friday|15)|year on january 1|\d+ weeks on (?:{string.Join("|", Days)}))",
        @"!(?:\d+(?:m|mb|ma|h|hb|ha)|later|midnight|tomorrow (?:9am|noon|morning|evening)|every .+)",
    }.Select(p => "(?:" + p + ")")) + ")$", RegexOptions.IgnoreCase);

    static string GroupOf(string phrase) =>
        phrase.StartsWith('!') ? "reminder_specs"
        : phrase.StartsWith("every", StringComparison.Ordinal) ? "recurrence"
        : phrase.StartsWith("at ", StringComparison.Ordinal) || Regex.IsMatch(phrase, "^(in the )?(morning|afternoon|evening|night)$") ? "due_time"
        : "due_date";

    public static QuickParseResult Planning(string input, IReadOnlySet<string> disabled, QuickCompletionContext context)
    {
        var tokens = new List<QuickParseToken>();
        var updates = new Dictionary<string, JsonNode?>();
        var words = Regex.Matches(input, @"\S+").ToList();
        for (var i = 0; i < words.Count; i++)
        {
            for (var take = Math.Min(8, words.Count - i); take >= 1; take--)
            {
                var text = input[words[i].Index..(words[i + take - 1].Index + words[i + take - 1].Length)];
                var m = Phrase.Match(text.ToLowerInvariant());
                if (!m.Success) continue;
                var group = GroupOf(text.ToLowerInvariant());
                tokens.Add(new QuickParseToken(group, text, text.TrimStart('!')));
                if (group == "due_time" || group == "recurrence") updates["due_date"] = "2026-10-06";
                if (group == "recurrence") updates["recurrence_pattern"] = new JsonObject { ["summary"] = text };
                i += take - 1;
                break;
            }
        }
        return new QuickParseResult { Title = input, Tokens = tokens, Updates = updates };
    }

    /// <summary>Reads a quoted project reference, and models the declined-project block.</summary>
    public static QuickParseResult Reference(string input, IReadOnlySet<string> disabled, QuickCompletionContext context)
    {
        var updates = new Dictionary<string, JsonNode?>();
        var blocked = false;
        var m = Regex.Match(input, "#project:\"([^\"]*)\"");
        if (m.Success)
        {
            var named = context.Projects.Where(p => p.StrOr("name") == m.Groups[1].Value && !p.Bool("is_archived")).ToList();
            blocked = named.Count > 1;
            if (named.Count == 1)
            {
                if (disabled.Contains("project_id")) blocked = named[0].Id() != context.CurrentProject;
                else updates["project_id"] = named[0].Id();
            }
        }
        return new QuickParseResult { Title = input, Updates = updates, ReferenceProjectBlocked = blocked };
    }

    public static string Summary(JsonObject pattern) => "Repeats: " + pattern.StrOr("summary");

    public static QuickCompletionParser Both => (i, d, c) => Planning(i, d, c) is { Tokens.Count: > 0 } p ? p : Reference(i, d, c);
}

public class QuickReferenceCompletionTests
{
    static JsonObject Row(string id, string name, params (string Key, JsonNode? Value)[] more)
    {
        var o = new JsonObject { ["id"] = id, ["name"] = name };
        foreach (var (k, v) in more) o[k] = v;
        return o;
    }

    static QuickCompletionContext Context(string currentProject = "", IEnumerable<JsonObject>? extraProjects = null, IEnumerable<JsonObject>? extraLabels = null) => new()
    {
        Projects = [Row("work", "Client Work"), Row("home", "Home"), Row("archived", "Client archive", ("is_archived", true)), .. extraProjects ?? []],
        Sections = [Row("next", "Next steps", ("project_id", "work")), Row("other", "Next steps", ("project_id", "home"))],
        Labels = [Row("notes", "Client notes"), Row("home-label", "Home"), .. extraLabels ?? []],
        Members = new Dictionary<string, IReadOnlyList<JsonObject>>
        {
            ["work"] = [new JsonObject { ["id"] = "alex", ["display_name"] = "Alex Morgan", ["status"] = "accepted" }, new JsonObject { ["id"] = "pending", ["display_name"] = "Alex Pending", ["status"] = "pending" }],
        },
        CurrentProject = currentProject,
    };

    static QuickReferenceCompletion Menu(string input, QuickCompletionContext? c = null, int? caret = null, params string[] disabled)
        => new(input, FakeQuick.Reference, caret, c ?? Context(), disabled.ToHashSet());

    [Fact]
    public void ProjectAndLabelCollisionShowsExplicitChoices()
    {
        var result = Menu("Plan #ho");
        Assert.Equal(["labels", "project_id"], result.Options.Select(o => o.Group));
        Assert.Equal(new HashSet<string> { "@\"Home\"", "#project:\"Home\"" }, result.Options.Select(o => o.Reference).ToHashSet());
        var option = result.Options.First(o => o.Group == "project_id");
        Assert.Equal("Plan #project:\"Home\" ", result.Choosing(option, "Plan #ho")!.Value.Text);
        Assert.Equal("Projects and labels", result.Prompt);
        Assert.Equal(new HashSet<string> { "project_id", "labels" }, result.LiteralGroups);
        Assert.Equal("Project", option.Detail);
    }

    [Fact]
    public void UnknownLabelOffersCreateAndInsertsQuotedReference()
    {
        var result = Menu("Call mum @Family");
        var option = Assert.Single(result.Options);
        Assert.True(option.CreatesLabel);
        Assert.Equal("\uFF0B Create label \u201CFamily\u201D", option.Name);
        Assert.Equal("@\"Family\"", option.Reference);
        Assert.Equal("labels:new:\uFF0B create label \u201Cfamily\u201D", option.Id);
        Assert.Equal("Create a label", result.Prompt);
        Assert.Equal("Call mum @\"Family\" ", result.Choosing(option, "Call mum @Family")!.Value.Text);
        Assert.True(Menu("Call #Family").Options[0].CreatesLabel);
    }

    [Fact]
    public void CreateLabelIsNotOfferedWhenAnythingMatchesOrNameIsUnusable()
    {
        Assert.DoesNotContain(Menu("Plan @Client").Options, o => o.CreatesLabel);
        Assert.All(Menu("Plan @").Options, o => Assert.False(o.CreatesLabel));
        Assert.Empty(Menu("Plan #project:Nope").Options);
        Assert.Null(QuickReferenceCompletion.NewLabelName("  "));
        Assert.Null(QuickReferenceCompletion.NewLabelName(new string('x', 61)));
        Assert.Equal("Family", QuickReferenceCompletion.NewLabelName(" Family "));
        Assert.Null(QuickReferenceCompletion.NewLabelName("a\"b"));
        // A shared project already has labels to pick from, so nothing is created on the fly.
        var shared = Menu("Plan #project:\"Client Work\" @Zed", Context("work"));
        Assert.DoesNotContain(shared.Options, o => o.CreatesLabel);
    }

    [Fact]
    public void PartialQuotedNamesAndUnicodeCursorPreserveSuffix()
    {
        const string input = "\u260E\uFE0F Review #\"Client W\" tomorrow p1";
        var caret = input.IndexOf("W\"", StringComparison.Ordinal) + 1;
        var result = Menu(input, null, caret);
        var chosen = result.Choosing(result.Options[0], input)!.Value;
        Assert.Equal("\u260E\uFE0F Review #project:\"Client Work\" tomorrow p1", chosen.Text);
        Assert.Equal(" tomorrow p1", chosen.Text[chosen.CaretUtf16..]);
    }

    [Theory]
    [InlineData("https://site.test/#ho")]
    [InlineData("name@exa")]
    [InlineData("work/path")]
    [InlineData("2+al")]
    [InlineData("\\#ho")]
    [InlineData("Say \"#ho")]
    [InlineData("Say \"@Client\"")]
    [InlineData("\\@Client")]
    [InlineData("\\/Ne")]
    [InlineData("\\+Al")]
    public void LiteralUrlMailArithmeticAndEscapesNeverOfferReferences(string text) => Assert.Null(Menu(text).Range);

    [Fact]
    public void InvalidCursorAndUnrelatedWordsAreIgnored()
    {
        foreach (var caret in new[] { -1, 500 }) Assert.Null(Menu("Plan #", null, caret).Range);
        Assert.Null(Menu("Plan ordinary").Range);
        Assert.Null(Menu("Plan @\"Client notes\" ").Range);
        Assert.Null(Menu("\U0001F600 #ho", null, 1).Range); // inside a surrogate pair
    }

    [Fact]
    public void ScopedSectionsAndMembersFollowAcceptedProject()
    {
        Assert.Equal(["next"], Menu("Plan #project:\"Client Work\" /Ne").Options.Select(o => o.RecordId));
        Assert.Equal(["alex"], Menu("Plan #project:\"Client Work\" +Al").Options.Select(o => o.RecordId));
        Assert.Empty(Menu("Plan /Ne").Options);
        Assert.Equal("Choose a project before a section", Menu("Plan /Ne").Prompt);
        Assert.Empty(Menu("Plan +Al").Options);
        Assert.Equal("Choose a project before assigning", Menu("Plan +Al").Prompt);
        Assert.Empty(Menu("Plan #project:\"Client Work\" /Ne", null, null, "project_id").Options);
        Assert.Equal("Project member", Menu("Plan #project:\"Client Work\" +Al").Options[0].Detail);
    }

    [Fact]
    public void AmbiguousProjectDoesNotLeakScope()
    {
        var c = Context("home", [Row("second-work", "Client Work")]);
        Assert.Empty(Menu("Plan #project:\"Client Work\" /Ne", c).Options);
    }

    [Fact]
    public void DuplicateNamesKeepSeparateIdentities()
    {
        var c = Context("", [Row("second-work", "Client Work", ("description", "Archived client's new work"))]);
        var result = Menu("Plan #Cli", c);
        Assert.Equal(2, result.Options.Count(o => o.Group == "project_id"));
        Assert.Contains(result.Options, o => o.RecordId == "second-work" && o.Detail == "Project \u00B7 Archived client's new work");
        Assert.DoesNotContain(result.Options, o => o.RecordId == "archived");
    }

    [Fact]
    public void SearchRankingAndBlankPrefixesRemainDeterministic()
    {
        var c = Context("", null, [Row("client", "Notes Client")]);
        Assert.Equal(["notes", "client"], Menu("Plan @cli", c).Options.Select(o => o.RecordId));
        Assert.Equal(5, Menu("Plan #", c).Options.Count); // work, home, and three labels; the archived project is hidden
        Assert.DoesNotContain(Menu("Plan @unknown", c).Options, o => o.Name == "unknown");
        Assert.Equal("\u00E9", Menu("@e", Context("", null, [Row("e", "\u00E9")])).Options[0].Name); // folds diacritics, and a prefix match ranks first
    }

    [Fact]
    public void StaleCompletionCannotReplaceNewText()
    {
        var result = Menu("Plan #Ho");
        Assert.Null(result.Choosing(result.Options[0], "Changed #Ho"));
        Assert.Null(result.Choosing(new QuickCompletionOption("labels", "x", "X", "Label", "@\"X\""), "Plan #Ho"));
    }

    [Fact]
    public void DismissingKeepsTheFragmentLiteralGroups()
    {
        var active = Menu("Plan #Ho");
        Assert.Equal(new HashSet<string> { "project_id", "labels" }, active.LiteralGroups);
        Assert.Null(Menu("Plan #Home/path tomorrow", null, "Plan #Home".Length).Range); // cursor inside a path
    }

    [Fact]
    public void DeclinedDifferentProjectBlocksDependentSuggestions()
    {
        var c = Context("home");
        Assert.Empty(Menu("Plan #project:\"Client Work\" /Ne", c, null, "project_id").Options);
        Assert.Equal(["other"], Menu("Plan #project:\"Home\" /Ne", c, null, "project_id").Options.Select(o => o.RecordId));
    }

    [Fact]
    public void SingleReturnIsDistinctFromMultilinePasteOrOrdinaryTyping()
    {
        Assert.Equal(8, QuickReferenceCompletion.ReturnInsertion("Plan #Ho", "Plan #Ho\n"));
        Assert.Equal("\u260E\uFE0F Plan #Ho".Length, QuickReferenceCompletion.ReturnInsertion("\u260E\uFE0F Plan #Ho tomorrow", "\u260E\uFE0F Plan #Ho\n tomorrow"));
        Assert.Null(QuickReferenceCompletion.ReturnInsertion("Plan", "Plan\nAnother task"));
        Assert.Null(QuickReferenceCompletion.ReturnInsertion("Plan", "Plans"));
        Assert.Null(QuickReferenceCompletion.ReturnInsertion("Plan", "Plan\r\n"));
        Assert.Equal(4, QuickReferenceCompletion.ReturnInsertion("Plan", "Plan\r"));
    }
}

public class QuickPlanningCompletionTests
{
    static QuickPlanningCompletion Planning(string text, string[]? places = null, int? caret = null, params string[] disabled)
        => new(text, FakeQuick.Planning, FakeQuick.Summary, caret, disabled.ToHashSet(), new QuickCompletionContext { Places = places ?? [] });

    // MARK: Bounded work

    [Fact]
    public void EveryHotFragmentParsesAtMostTenTimesAndShowsAtMostEightOptions()
    {
        foreach (var input in new[] { "Buy milk at", "Buy milk at ", "Buy milk at 1", "Buy milk at 0", "Review every ", "Review every 2 ", "Call !", "Call !1", "Call !every ", "Call in the ", "Call 3 days after " })
        {
            var result = Planning(input);
            Assert.True(result.ParseCount <= 10, input);
            Assert.True(result.Options.Count <= QuickPlanningCompletion.OptionLimit, input);
        }
        // Eleven date phrases share the prefix "next ", so that group may show more, still within one spare parse.
        var next = Planning("Call next ");
        Assert.True(next.ParseCount <= QuickPlanningCompletion.DateOptionLimit + 2);
        Assert.Equal(11, next.Options.Count);
    }

    [Fact]
    public void NoParseRunsWhenNothingMatchesTheTypedPrefix()
    {
        foreach (var input in new[] { "Call at zzz", "Call at 25", "Call every xyz", "Call !zzz" }) Assert.Equal(0, Planning(input).ParseCount);
    }

    [Fact]
    public void AtStillOffersTheUsualTimesFirstAndChoosingOneWorks()
    {
        var result = Planning("Buy milk at");
        var phrases = result.Options.Select(o => o.Reference).ToList();
        Assert.Equal(["at 9am", "at noon", "at 3pm"], phrases.Take(3));
        Assert.Equal(QuickPlanningCompletion.OptionLimit, phrases.Count);
        Assert.Equal("Choose a planned time", result.Prompt);
        Assert.Equal(new HashSet<string> { "due_time" }, result.LiteralGroups);
        foreach (var option in result.Options)
        {
            var chosen = result.Choosing(option, "Buy milk at")!.Value;
            Assert.StartsWith("Buy milk " + option.Reference + " ", chosen.Text);
            Assert.NotEmpty(FakeQuick.Planning(chosen.Text, new HashSet<string>(), new QuickCompletionContext()).Tokens);
        }
        var nine = result.Options.First(o => o.Reference == "at 9am");
        Assert.Equal("Buy milk at 9am ", result.Choosing(nine, "Buy milk at")!.Value.Text);
        Assert.Equal("at 9am \u00B7 2026-10-06", nine.Detail);
        Assert.Contains(Planning("Buy milk at 1").Options, o => o.Reference == "at 1pm");
        Assert.Contains(Planning("Buy milk at 17:").Options, o => o.Reference == "at 17:30");
    }

    [Fact]
    public void RepeatReminderAndDateChoicesUseTheParser()
    {
        var every = Planning("Review every ");
        Assert.Equal("Choose a repeat rule", every.Prompt);
        Assert.Equal("Repeats: every day", every.Options[0].Name);
        Assert.Equal("every day \u00B7 starts 2026-10-06", every.Options[0].Detail);
        Assert.Equal(new HashSet<string> { "recurrence" }, every.LiteralGroups);
        Assert.Contains(Planning("Review every 2").Options, o => o.Reference == "every 2 weeks");
        Assert.Contains(Planning("Review every 2 w").Options, o => o.Reference == "every 2 weeks");
        var reminder = Planning("Call !1");
        Assert.Contains(reminder.Options, o => o.Reference == "!1h");
        Assert.Contains(reminder.Options, o => o.Reference == "!1m");
        Assert.Equal("reminder_specs", reminder.Options[0].Group);
        var date = Planning("Call in 3");
        Assert.Equal(["in 3 days", "in 3 weeks", "in 3 months", "in 3 hours", "in 3 minutes"], date.Options.Select(o => o.Reference));
        Assert.Equal("Choose a planned date", date.Prompt);
        Assert.Equal(["3 days after today", "3 days after tomorrow"], Planning("Call 3 days after t").Options.Select(o => o.Reference).Take(2));
    }

    [Fact]
    public void LiteralReferencesProseAndExistingPhrasesAreNeverHijacked()
    {
        foreach (var input in new[] { "Read \"at 9", "See https://a.test/at", "Mail @at", "Path a/at", "Call \\at 9" }) Assert.Null(Planning(input).Range);
        Assert.Null(Planning("Buy milk at 9am ").Range); // a completed choice plus whitespace closes the menu
        Assert.Null(Planning("Buy milk and").Range);
        // An already recognised longer phrase is not overwritten by a shorter completion.
        Assert.Null(Planning("Call every day at 9am", null, "Call every day at 9a".Length).Range);
    }

    [Fact]
    public void UnicodeMiddleCursorPreservesLaterTitleAndMetadata()
    {
        const string input = "\u260E\uFE0F Call at tomorrow p1";
        var result = Planning(input, null, "\u260E\uFE0F Call at".Length);
        Assert.NotEmpty(result.Options);
        var chosen = result.Choosing(result.Options[0], input)!.Value;
        Assert.Equal("\u260E\uFE0F Call at 9am tomorrow p1", chosen.Text);
        Assert.EndsWith(" p1", chosen.Text);
        Assert.Equal(" tomorrow p1", chosen.Text[chosen.CaretUtf16..]);
        Assert.Null(Planning("\U0001F600 at", null, 1).Range);
    }

    [Fact]
    public void ReminderLiteralGroupsFollowTheFragmentOnly()
    {
        var result = Planning("Call !15m !3");
        Assert.NotEmpty(result.Options);
        Assert.Empty(result.LiteralGroups); // the typed fragment is no accepted reminder, so no earlier choice is disabled
    }

    // MARK: Saved places

    [Fact]
    public void SavedPlaceOptionsComeFirstAndTimesStayAvailable()
    {
        string[] places = ["Home", "Gym"];
        var result = Planning("Call mum at Ho", places);
        Assert.Equal(["Arrive at Home", "Leave Home"], result.Options.Select(o => o.Name));
        Assert.Equal(["at Home", "leave Home"], result.Options.Select(o => o.Reference));
        Assert.Equal(new HashSet<string> { "place" }, result.LiteralGroups);
        Assert.Equal("Choose a place", result.Prompt);
        Assert.Empty(Planning("Call mum at Ho").Options); // no saved places, nothing new
        // Times still come after a place when both match the same words.
        var both = Planning("Call mum at no", ["Nora's Cafe"]);
        Assert.Equal(["Arrive at Nora's Cafe", "Leave Nora's Cafe"], both.Options.Select(o => o.Name).Take(2));
        Assert.Contains(both.Options, o => o.Reference == "at noon");
        Assert.Contains("place", both.LiteralGroups);
        // Times are still offered for "at 9", and for a bare "at" even when places exist.
        Assert.Equal(["at 9am", "at 9pm"], Planning("Call mum at 9", places).Options.Select(o => o.Reference));
        var bare = Planning("Call mum at", places);
        Assert.All(bare.Options, o => Assert.Equal("due_time", o.Group));
        Assert.Equal("at 9am", bare.Options.First().Reference);
    }

    [Fact]
    public void UnknownWordsOfferNoPlaceAndNoTime()
    {
        Assert.Null(Planning("Call mum at Zed", ["Home"]).Range);
        Assert.Null(Planning("Call mum at home", []).Range);
        Assert.Equal(0, Planning("Call mum at home", []).ParseCount);
        Assert.Null(Planning("Call at Home ", ["Home"]).Range); // a finished name closes the menu
    }

    [Fact]
    public void ChoosingAPlaceInsertsTheReferenceAndCaret()
    {
        string[] places = ["Home", "Home Depot"];
        var result = Planning("Call mum at Ho", places);
        Assert.Equal(["Arrive at Home", "Leave Home", "Arrive at Home Depot", "Leave Home Depot"], result.Options.Select(o => o.Name));
        var chosen = result.Choosing(result.Options.First(o => o.Name == "Arrive at Home"), "Call mum at Ho")!.Value;
        Assert.Equal("Call mum at Home ", chosen.Text);
        Assert.Equal("Call mum leave Home Depot ", result.Choosing(result.Options.First(o => o.Name == "Leave Home Depot"), "Call mum at Ho")!.Value.Text);
        Assert.All(result.Options, o => Assert.Equal("Place reminder", o.Detail));
    }

    [Fact]
    public void ArriveAndLeaveTriggersOfferOnlyTheirOwnDirection()
    {
        Assert.Equal(["Leave Home"], Planning("Pack and leave Ho", ["Home"]).Options.Select(o => o.Name));
        Assert.Equal(["leave at Home"], Planning("Pack and leave at Ho", ["Home"]).Options.Select(o => o.Reference));
        Assert.Equal(["Arrive at Home"], Planning("Text when I arrive at Ho", ["Home"]).Options.Select(o => o.Name));
        Assert.Equal(["arrive Home"], Planning("Text arrive Ho", ["Home"]).Options.Select(o => o.Reference));
        Assert.Equal(["AT Home", "leave Home"], Planning("Call AT ho", ["Home"]).Options.Select(o => o.Reference)); // the typed trigger keeps its spelling
    }

    [Fact]
    public void ArticlesAreIgnoredAndNamesFoldDiacritics()
    {
        Assert.Equal(["Arrive at Gym", "Leave Gym"], Planning("Call at the gy", ["Gym"]).Options.Select(o => o.Name));
        Assert.Equal(["Arrive at Caf\u00E9", "Leave Caf\u00E9"], Planning("Call at my cafe", ["Caf\u00E9"]).Options.Select(o => o.Name));
        Assert.Equal(3, Planning("Call at a", ["Ann", "Al", "Amy", "Abe"]).Options.Count(o => o.Name.StartsWith("Arrive", StringComparison.Ordinal))); // at most three names
    }

    [Fact]
    public void PlaceInsideQuotesLinksOrEscapesIsLeftAlone()
    {
        foreach (var input in new[] { "Read \"notes at Ho", "See https://a.test/at Ho", "Call \\at Ho", "Call a/at Ho", "Mail me@at Ho" })
            Assert.Null(Planning(input, ["Home"]).Range);
        foreach (var input in new[] { "Call at home", "Call at hom", "Call leave home", "Call arrive at h" }) Assert.Null(Planning(input).Range);
    }

    [Fact]
    public void PlaceOptionsSurviveTheCombinedMenuAndDecliningTheGroup()
    {
        var context = new QuickCompletionContext { Places = ["Home"] };
        var menu = new QuickCompletionMenu("Call mum at Ho", FakeQuick.Planning, FakeQuick.Summary, null, context);
        Assert.Equal(["Arrive at Home", "Leave Home"], menu.Options.Select(o => o.Name));
        Assert.Equal(new HashSet<string> { "place" }, menu.LiteralGroups);
        Assert.Empty(new QuickCompletionMenu("Call mum at Ho", FakeQuick.Planning, FakeQuick.Summary, null, context, new HashSet<string> { "place" }).Options);
        var chosen = menu.Choosing(menu.Options[1], "Call mum at Ho")!.Value;
        Assert.Equal("Call mum leave Home ", chosen.Text);
        Assert.Equal(chosen.Text.Length, chosen.CaretUtf16);
    }

    [Fact]
    public void CombinedMenuPrefersDirectoryAndKeepsPlanningChoicesSeparate()
    {
        var context = new QuickCompletionContext { Projects = [new JsonObject { ["id"] = "home", ["name"] = "Home" }] };
        var directory = new QuickCompletionMenu("Plan #Ho", FakeQuick.Both, FakeQuick.Summary, null, context);
        Assert.Equal("Projects and labels", directory.Prompt);
        Assert.Equal(["project_id"], directory.Options.Select(o => o.Group).Distinct());
        var time = new QuickCompletionMenu("Plan at", FakeQuick.Both, FakeQuick.Summary, null, context);
        Assert.Equal("Choose a planned time", time.Prompt);
        Assert.All(time.Options, o => Assert.Equal("due_time", o.Group));
        time.SetOptions(time.Options.Take(1));
        Assert.Single(time.Options);
        Assert.Null(new QuickCompletionMenu("Plan ordinary", FakeQuick.Both, FakeQuick.Summary, null, context).Range);
    }
}
