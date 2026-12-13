using System.Globalization;
using System.Text.Json.Nodes;
using Taskfold.Core;
using static Taskfold.Core.Tests.QT;

namespace Taskfold.Core.Tests;

/// <summary>Data-safety guards: an edit never rewrites words that were already in a title, smart words need a clean start, attachments never launch code.</summary>
public class DataSafetyTests
{
    static JsonObject R(string id, string name) => J($$"""{"id":"{{id}}","name":"{{name}}"}""");
    static QuickEntryContext Ctx() => new() { Projects = [R("home", "Home")], Labels = [R("mail", "Mail")], CurrentUser = "me" };
    static Func<string, ISet<string>, QuickEntry> Parser(JsonObject task) => (text, disabled) => Quick(text, context: Ctx(), disabled: disabled, task: task);
    static JsonObject Edit(string baseline, string title, JsonObject? task = null)
    {
        task ??= NewTask(); task["title"] = baseline;
        return QuickEntryTitle.EditFields(baseline, title, task, QuickEntryTitle.Disabled(false), Parser(task));
    }

    // ---- 1. Existing words are never re-read ----

    [Theory]
    [InlineData("Prepare for Product Demo p1")]
    [InlineData("Review priority 2 items")]
    [InlineData("Call mom tomorrow")]
    [InlineData("Send report p2 @Mail tomorrow")]
    public void OpeningAndClosingAnUntouchedTitleChangesNothing(string title)
    {
        Assert.Empty(Edit(title, title));
        Assert.Empty(Edit(title, title + " "));      // typed a space
        Assert.Empty(Edit(title, " " + title + "  "));
    }

    [Fact]
    public void ExistingWordsStayInTheTitleWhenAnotherPartIsEdited()
    {
        var task = NewTask(); task["title"] = "Prepare for Product Demo p1";
        var fields = Edit("Prepare for Product Demo p1", "Prepare for Product Demos p1", task);
        Assert.Empty(fields); // no new words: the caller saves the typed text as the title, p1 included, priority untouched
    }

    [Fact]
    public void FixingATypoNextToAnExistingDateKeepsTheDueDate()
    {
        var task = NewTask(); task["title"] = "Call mon tomorrow"; task["due_date"] = "2026-10-16";
        var parse = Parser(task);
        var entry = QuickEntryTitle.ParseEdit("Call mon tomorrow", "Call mom tomorrow", QuickEntryTitle.Disabled(false), parse);
        Assert.Equal("Call mom tomorrow", entry.Title);
        Assert.False(entry.Updates.ContainsKey("due_date"));
        Assert.Empty(QuickEntryTitle.EditFields("Call mon tomorrow", "Call mom tomorrow", task, QuickEntryTitle.Disabled(false), parse));
    }

    [Fact]
    public void ANewlyTypedWordIsStillApplied()
    {
        var fields = Edit("Call mom", "Call mom p1");
        Assert.Equal("Call mom", fields["title"]!.GetValue<string>());
        Assert.Equal(1, Row.NumberOf(fields["priority"]));
    }

    [Fact]
    public void OnlyTheNewWordIsAppliedWhenOldOnesRemain()
    {
        var fields = Edit("Call mom p1", "Call mom p1 tomorrow");
        Assert.Equal("Call mom p1", fields["title"]!.GetValue<string>()); // the old p1 is neither stripped nor re-applied
        Assert.False(fields.ContainsKey("priority"));
        Assert.True(fields.ContainsKey("due_date"));
    }

    [Fact]
    public void ReplacingAnOldWordWithAnotherOfTheSameKindIsApplied()
    {
        var fields = Edit("Call mom tomorrow", "Call mom friday");
        Assert.True(fields.ContainsKey("due_date"));
        Assert.Equal("Call mom", fields["title"]!.GetValue<string>());
    }

    // ---- 2. Smart words need a clean start ----

    [Theory]
    [InlineData("See docs/p1-notes.md")]
    [InlineData("Review Q3-p2")]
    [InlineData("Release v1.p2 build")]
    [InlineData("Read https://example.com/docs/p1")]
    [InlineData("Mail me@p1.example")]
    [InlineData("Open a/p3/b")]
    [InlineData("Plan docs/tomorrow.txt")]
    [InlineData("Plan report-friday.pdf")]
    [InlineData("Plan notes-2026-10-09.pdf")]
    [InlineData("Plan version p1.5")]
    [InlineData("Learn C# basics")]
    public void WordsInsideNamesStayInTheTitle(string text)
    {
        var entry = Quick(text, context: Ctx());
        Assert.Empty(entry.Tokens);
        Assert.Empty(entry.Updates);
        Assert.Equal(text, entry.Title);
    }

    [Theory]
    [InlineData("Call Sam p1", "Call Sam", 1)]
    [InlineData("p2 Call Sam", "Call Sam", 2)]
    [InlineData("Call Sam p3.", "Call Sam .", 3)]
    [InlineData("Call Sam priority 2", "Call Sam", 2)]
    public void SmartWordsStillWorkAfterWhitespaceOrAtTheStart(string text, string title, int priority)
    {
        var entry = Quick(text, context: Ctx());
        Assert.Equal(priority, Row.NumberOf(entry.Updates["priority"]));
        Assert.Equal(title, entry.Title);
    }

    [Fact]
    public void ATokenInsideAFileNameIsNotStrippedInsteadOfTheRealOne()
    {
        var entry = Quick("Fix docs/p1-notes p1", context: Ctx());
        Assert.Equal(1, Row.NumberOf(entry.Updates["priority"]));
        Assert.Equal("Fix docs/p1-notes", entry.Title);
    }

    [Fact]
    public void ACityLikeCSharpTitleStillTakesADate()
    {
        var entry = Quick("Learn C# tomorrow", context: Ctx());
        Assert.True(entry.Updates.ContainsKey("due_date"));
        Assert.Equal("Learn C#", entry.Title);
    }

    [Fact]
    public void HighlightsSkipWordsInsideNames()
    {
        Assert.Empty(QuickEntryHighlight.Spans("docs/p1-notes", [new QuickEntryToken("priority", "p1", "P1")]));
        Assert.Empty(QuickEntryHighlight.Spans("Q3-p2", [new QuickEntryToken("priority", "p2", "P2")]));
        Assert.Single(QuickEntryHighlight.Spans("Call p1", [new QuickEntryToken("priority", "p1", "P1")]));
    }

    // ---- 3. Attachments never launch code ----

    [Theory]
    [InlineData(@"C:\Users\me\Files\report.pdf", true)]
    [InlineData(@"C:\Users\me\Files\Photo.JPG", true)]
    [InlineData(@"C:\Users\me\notes.txt", true)]
    [InlineData(@"\\server\share\deck.pptx", true)]
    [InlineData(@"D:\clip.mp4", true)]
    [InlineData(@"C:\x\bundle.zip", true)]
    [InlineData(@"C:\x\data.JSON", true)]
    [InlineData(@"C:\x\feed.xml", true)]
    [InlineData(@"C:\x\app.log", true)]
    [InlineData(@"C:\x\mail.eml", true)]
    [InlineData(@"C:\x\mail.msg", true)]
    [InlineData(@"C:\x\subs.srt", true)]
    [InlineData(@"C:\x\clip.mpg", true)]
    [InlineData(@"C:\x\sound.aif", true)]
    [InlineData(@"C:\x\clip.3gp", true)]
    [InlineData(@"C:\x\setup.exe", false)]
    [InlineData(@"C:\x\setup.exe.zip.exe", false)]
    [InlineData(@"C:\x\run.bat", false)]
    [InlineData(@"C:\x\run.cmd", false)]
    [InlineData(@"C:\x\run.ps1", false)]
    [InlineData(@"C:\x\link.lnk", false)]
    [InlineData(@"C:\x\a.vbs", false)]
    [InlineData(@"C:\x\a.js", false)]
    [InlineData(@"C:\x\a.msi", false)]
    [InlineData(@"C:\x\a.scr", false)]
    [InlineData(@"C:\x\a.com", false)]
    [InlineData(@"C:\x\a.hta", false)]
    [InlineData(@"C:\x\a.jar", false)]
    [InlineData(@"C:\x\invoice.pdf.exe", false)]
    [InlineData(@"C:\x\invoice.pdf.", false)]
    [InlineData(@"C:\x\invoice.txt:evil.exe", false)]
    [InlineData(@"C:\x\macro.docm", false)]
    [InlineData(@"C:\x\noextension", false)]
    [InlineData("", false)]
    public void OnlyDocumentImageAndMediaFilesOpen(string path, bool safe) => Assert.Equal(safe, AttachmentSafety.IsSafeToOpen(path));

    // ---- 4. One id-less item is never every id-less item ----

    static JsonArray Items(params string[] ids) => new(ids.Select((id, i) => (JsonNode?)(id.Length == 0 ? new JsonObject { ["text"] = "n" + i } : new JsonObject { ["id"] = id, ["text"] = "n" + i })).ToArray());

    [Fact]
    public void RemovingAnIdLessItemRemovesOnlyThatOne()
    {
        var list = Items("", "", "a", "");
        var after = ItemList.Without(list, "", 1);
        Assert.Equal(3, after.Count);
        Assert.Equal(["n0", "n2", "n3"], after.Select(n => n!["text"]!.GetValue<string>()).ToArray());
    }

    [Fact]
    public void RemovingByIdRemovesThatIdOnly()
    {
        var after = ItemList.Without(Items("", "a", "b"), "a", -1);
        Assert.Equal(["n0", "n2"], after.Select(n => n!["text"]!.GetValue<string>()).ToArray());
    }

    [Fact]
    public void AnEmptyIdWithNoValidPositionRemovesNothing()
    {
        Assert.Equal(3, ItemList.Without(Items("", "", "a"), "", -1).Count);
        Assert.Equal(3, ItemList.Without(Items("", "", "a"), "", 2).Count); // position 2 has an id: not the id-less item asked for
    }

    [Fact]
    public void EditingAnIdLessItemEditsOnlyThatOne()
    {
        var after = ItemList.Edit(Items("", "", "a"), "", 1, o => o["text"] = "edited");
        Assert.Equal(["n0", "edited", "n2"], after.Select(n => n!["text"]!.GetValue<string>()).ToArray());
    }

    [Fact]
    public void ItemKeysRoundTrip()
    {
        Assert.Equal(("abc", -1), ItemList.Split(ItemList.Key("abc", 3)));
        Assert.Equal(("", 3), ItemList.Split(ItemList.Key("", 3)));
        Assert.NotEqual(ItemList.Key("", 1), ItemList.Key("", 2));
    }

    // ---- 5. Composer chip time follows the culture ----

    [Fact]
    public void TheComposerDateChipShowsTheTimeInTheAppCulture()
    {
        var old = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("da-DK");
            var composer = new QuickComposer();
            var task = composer.Defaults(new JsonObject());
            var entry = Quick("Call Sam tomorrow at 15:00", disabled: composer.Disabled(), context: Ctx(), task: task);
            var chips = QuickComposerChips.Build(entry, entry.FieldPreview(task), composer, Ctx().Labels, new DateOnly(2026, 10, 6));
            var text = chips.Single(c => c.Kind == "date").Text;
            Assert.Contains(TimeFormat.Short(new TimeOnly(15, 0)), text);
            Assert.DoesNotContain("PM", text);
        }
        finally { CultureInfo.CurrentCulture = old; }
    }
}
