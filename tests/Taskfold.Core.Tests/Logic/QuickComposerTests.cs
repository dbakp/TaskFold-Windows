using System.Text.Json.Nodes;
using Taskfold.Core;
using static Taskfold.Core.Tests.QT;

namespace Taskfold.Core.Tests;

public class QuickComposerTests
{
    static JsonObject R(string id, string name) => J($$"""{"id":"{{id}}","name":"{{name}}"}""");
    static QuickEntryContext Ctx() => new() { Projects = [R("home", "Home"), R("work", "Work")], Sections = [J("""{"id":"design","name":"Design","project_id":"home"}""")], Labels = [R("mail", "Mail")], CurrentUser = "me" };
    static readonly DateOnly Today = new(2026, 10, 6);

    static (QuickEntry Entry, List<ComposerChip> Chips) Run(QuickComposer composer, string text, JsonObject? defaults = null)
    {
        var task = composer.Defaults(defaults ?? new JsonObject());
        var entry = Quick(text, disabled: composer.Disabled(), context: Ctx(), task: task);
        var effective = entry.FieldPreview(task);
        return (entry, InEnglish(() => QuickComposerChips.Build(entry, effective, composer, Ctx().Labels, Today, Ctx().Projects.ToList(), Ctx().Sections.ToList())));
    }

    // Chip day names follow the user's culture; these expectations are written in British English (the suite also runs under th-TH, ar-SA and de-DE).
    static T InEnglish<T>(Func<T> run)
    {
        var old = System.Globalization.CultureInfo.CurrentCulture;
        try { System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-GB"); return run(); }
        finally { System.Globalization.CultureInfo.CurrentCulture = old; }
    }

    [Fact]
    public void ParsedWordsBecomeChips()
    {
        var (_, chips) = Run(new QuickComposer(), "Call Sam tomorrow p1 #Home @Mail");
        Assert.Equal("Tomorrow", chips.Single(c => c.Kind == "date").Text);
        Assert.Equal("P1", chips.Single(c => c.Kind == "priority").Text);
        var project = chips.Single(c => c.Kind == "project");
        Assert.Equal("Home", project.Text);
        Assert.True(project.IsSet && project.Parsed && project.CanRemove);
        Assert.Equal(["project_id"], project.DeclineGroups);
        Assert.Equal("Mail", chips.Single(c => c.Kind == "label" && c.IsSet).Text);
        Assert.All(chips.Where(c => c.IsSet && c.Kind != "reminder"), c => Assert.True(c.Parsed && c.CanRemove));
    }

    [Fact]
    public void NothingTypedLeavesQuietButtons()
    {
        var (_, chips) = Run(new QuickComposer(), "Call Sam");
        Assert.All(chips, c => Assert.False(c.IsSet));
        Assert.Equal(["date", "priority", "label", "reminder"], chips.Select(c => c.Kind).ToArray());
    }

    [Fact]
    public void DecliningATokenKeepsItsWordsInTheTitle()
    {
        var composer = new QuickComposer();
        var (entry, chips) = Run(composer, "Call Sam tomorrow p1");
        Assert.Equal("Call Sam", entry.Title.Trim());
        composer.Decline(chips.Single(c => c.Kind == "date").DeclineGroups);
        (entry, chips) = Run(composer, "Call Sam tomorrow p1");
        Assert.Equal("Call Sam tomorrow", entry.Title.Trim());
        Assert.False(entry.Updates.ContainsKey("due_date"));
        Assert.Equal(1, entry.Updates.Int("priority"));
        Assert.False(chips.Single(c => c.Kind == "date").IsSet);
        Assert.True(chips.Single(c => c.Kind == "priority").IsSet);
    }

    [Fact]
    public void ADeclinedPhraseDeclinesTheWholeDate()
    {
        var composer = new QuickComposer();
        var (_, chips) = Run(composer, "Call Sam tomorrow at 4pm");
        Assert.Contains("due_date", chips.Single(c => c.Kind == "date").DeclineGroups);
        Assert.Contains("due_time", chips.Single(c => c.Kind == "date").DeclineGroups);
        composer.Decline(chips.Single(c => c.Kind == "date").DeclineGroups);
        var (entry, _) = Run(composer, "Call Sam tomorrow at 4pm");
        Assert.Equal("Call Sam tomorrow at 4pm", entry.Title.Trim());
    }

    [Fact]
    public void AHandPickedValueBeatsTheParsedOne()
    {
        var composer = new QuickComposer();
        composer.Set(new JsonObject { ["priority"] = 2, ["due_date"] = "2026-10-09" });
        Assert.Contains("priority", composer.Disabled());
        Assert.Contains("due_date", composer.Disabled());
        var (entry, chips) = Run(composer, "Call Sam tomorrow p1");
        // The typed words stay as plain title text; the picked values show.
        Assert.Equal("Call Sam tomorrow p1", entry.Title.Trim());
        var date = chips.Single(c => c.Kind == "date");
        Assert.Equal("Friday", date.Text);
        Assert.False(date.Parsed);
        Assert.Equal(["due_date"], date.ClearFields);
        Assert.Equal("P2", chips.Single(c => c.Kind == "priority").Text);
        var saved = entry.Applying(composer.Defaults(new JsonObject()));
        Assert.Equal(2, saved.Int("priority"));
        Assert.Equal("2026-10-09", saved.Str("due_date"));
    }

    [Fact]
    public void ClearingAPickedValueReadsTheWordsAgain()
    {
        var composer = new QuickComposer();
        composer.Set(new JsonObject { ["priority"] = 3 });
        composer.Clear(["priority"]);
        Assert.DoesNotContain("priority", composer.Disabled());
        var (entry, _) = Run(composer, "Call Sam p1");
        Assert.Equal(1, entry.Updates.Int("priority"));
    }

    [Fact]
    public void NoDateIsAPickedValueToo()
    {
        var composer = new QuickComposer();
        composer.Set(new JsonObject { ["due_date"] = null });
        var (entry, chips) = Run(composer, "Call Sam tomorrow", new JsonObject { ["due_date"] = "2026-10-06" });
        Assert.Equal("Call Sam tomorrow", entry.Title.Trim());
        Assert.False(chips.Single(c => c.Kind == "date").IsSet);
    }

    [Fact]
    public void PickedLabelsAndTypedLabelsAreBothShown()
    {
        var composer = new QuickComposer();
        composer.Set(new JsonObject { ["labels"] = new JsonArray("mail") });
        var (_, chips) = Run(composer, "Call Sam @errands");
        var labels = chips.Where(c => c.Kind == "label" && c.IsSet).ToList();
        Assert.Equal(2, labels.Count);
        Assert.Contains(labels, c => c.Text == "Mail" && !c.Parsed);
        Assert.Contains(labels, c => c.Text == "errands" && c.Parsed);
    }

    [Fact]
    public void PickedFieldsOutsideTheListAreIgnoredAndResetForgetsEverything()
    {
        var composer = new QuickComposer();
        var changes = 0;
        composer.Changed += () => changes++;
        composer.Set(new JsonObject { ["title"] = "x", ["priority"] = 1 });
        Assert.False(composer.Manual.ContainsKey("title"));
        composer.Decline(["labels"]);
        composer.Decline(["labels"]);
        Assert.Equal(2, changes);
        composer.Reset();
        Assert.True(composer.IsEmpty);
        Assert.Equal(3, changes);
    }

    [Fact]
    public void PickedReminderIsCounted()
    {
        var composer = new QuickComposer();
        var task = new JsonObject();
        Assert.Null(ReminderDraft.Apply(ReminderSpec.Relative(-10), task, null));
        composer.Set(new JsonObject { ["reminder_specs"] = task["reminder_specs"]!.DeepClone() });
        var (_, chips) = Run(composer, "Call Sam");
        Assert.Equal("1 reminder", chips.Single(c => c.Kind == "reminder").Text);
    }

    [Theory]
    [InlineData("2026-10-06", "Today")]
    [InlineData("2026-10-07", "Tomorrow")]
    [InlineData("2026-10-09", "Friday")]
    [InlineData("2026-10-20", "20 Oct")]
    [InlineData("2027-01-02", "2 Jan 2027")]
    public void DayText(string day, string text) => Assert.Equal(text, InEnglish(() => QuickComposerChips.DayText(Wire.ParseDay(day)!.Value, Today)));

    [Fact]
    public void ATypedSectionIsAChipToo()
    {
        var (_, chips) = Run(new QuickComposer(), "Draw logo #Home /Design");
        Assert.Equal("Home", chips.Single(c => c.Kind == "project").Text);
        var section = chips.Single(c => c.Kind == "section");
        Assert.Equal("Design", section.Text);
        Assert.Equal(["section_id"], section.DeclineGroups);
        Assert.Equal("/Design", section.Words);
    }

    [Fact]
    public void DecliningTheProjectChipKeepsItsWordsLiteral()
    {
        var composer = new QuickComposer();
        var (_, chips) = Run(composer, "Draw logo #Home");
        composer.Decline(chips.Single(c => c.Kind == "project").DeclineGroups);
        var (entry, after) = Run(composer, "Draw logo #Home");
        Assert.Contains("#Home", entry.Title);
        Assert.False(entry.Updates.ContainsKey("project_id"));
        Assert.DoesNotContain(after, c => c.Kind == "project");
    }

    [Fact]
    public void AHandPickedProjectIsAChipAndItsXTakesItBack()
    {
        var composer = new QuickComposer();
        composer.Set(new JsonObject { ["project_id"] = "work", ["section_id"] = null });
        var (_, chips) = Run(composer, "Draw logo");
        var project = chips.Single(c => c.Kind == "project");
        Assert.Equal("Work", project.Text);
        Assert.False(project.Parsed);
        Assert.Contains("project_id", project.ClearFields);
        composer.Clear(project.ClearFields);
        Assert.DoesNotContain(Run(composer, "Draw logo").Chips, c => c.Kind == "project");
    }

    [Fact]
    public void NoProjectChipForTheInbox()
    {
        var composer = new QuickComposer();
        composer.Set(new JsonObject { ["project_id"] = null });
        Assert.DoesNotContain(Run(composer, "Draw logo").Chips, c => c.Kind == "project");
    }

    [Fact]
    public void ATypedLabelIsAChip()
    {
        var (_, chips) = Run(new QuickComposer(), "Reply @Mail");
        Assert.Equal("Mail", chips.Single(c => c.Kind == "label" && c.IsSet).Text);
    }
}
