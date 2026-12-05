using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class NoteParagraphTests
{
    static NoteRange All(string t) => NoteTestHelpers.All(t);

    [Fact]
    public void ChangeHierarchyWithoutStackingAndReturnToOriginalBody()
    {
        var original = "Résumé 👩🏽‍💻\n  Release notes\n";
        var text = original;
        foreach (var style in new[] { NoteParagraphStyle.Heading1, NoteParagraphStyle.Heading2, NoteParagraphStyle.Heading3 })
        {
            var edit = NoteFormatting.Paragraph(style, text, All(text));
            var h = new string('#', style.Level()!.Value);
            Assert.Equal(h + " Résumé 👩🏽‍💻\n  " + h + " Release notes\n", edit.Text);
            Assert.True(edit.Selection.Location + edit.Selection.Length <= edit.Text.Length);
            Assert.Equal(edit, NoteFormatting.Paragraph(style, edit.Text, edit.Selection));
            text = edit.Text;
        }
        Assert.Equal(NoteTestHelpers.Bytes(original), NoteTestHelpers.Bytes(NoteFormatting.Paragraph(NoteParagraphStyle.Body, text, All(text)).Text));
    }

    [Fact]
    public void MixedExistingLevelsAndBodyBecomeOneChosenLevel()
    {
        var original = "# One\n### Three\nBody\n";
        var edit = NoteFormatting.Paragraph(NoteParagraphStyle.Heading2, original, All(original));
        Assert.Equal("## One\n## Three\n## Body\n", edit.Text);
        Assert.Equal("One\nThree\nBody\n", NoteFormatting.Paragraph(NoteParagraphStyle.Body, edit.Text, edit.Selection).Text);
        var headings = new NotePrepared(edit.Text).Headings;
        Assert.Equal(new[] { 2, 2, 2 }, headings.Select(h => h.Level)); Assert.Equal(new[] { "One", "Three", "Body" }, headings.Select(h => h.Title));
    }

    [Fact]
    public void PartialSelectionChangesOnlyItsLineAndLeavesAdjacentUtf8Exact()
    {
        var source = "Café\n  ### Résumé 🙂\nhttps://example.com/Café\n";
        var edit = NoteFormatting.Paragraph(NoteParagraphStyle.Heading1, source, NoteTestHelpers.Range(source, "Résumé"));
        Assert.Equal(NoteTestHelpers.Bytes("Café\n  # Résumé 🙂\nhttps://example.com/Café\n"), NoteTestHelpers.Bytes(edit.Text));
        var single = NoteFormatting.Paragraph(NoteParagraphStyle.Heading3, "first\nsecond\n", new NoteRange(0, 6));
        Assert.Equal("### first\nsecond\n", single.Text);
    }

    [Fact]
    public void LineEndingsBlankLinesAndIndentationRoundTripExactly()
    {
        foreach (var ending in new[] { "\n", "\r", "\r\n", "\u2028", "\u2029" })
        {
            var source = "first" + ending + "" + ending + "\tsecond" + ending;
            var edit = NoteFormatting.Paragraph(NoteParagraphStyle.Heading3, source, All(source));
            Assert.Equal("### first" + ending + "" + ending + "\t### second" + ending, edit.Text);
            Assert.True(edit.Selection.Location + edit.Selection.Length <= edit.Text.Length);
            Assert.Equal(NoteTestHelpers.Bytes(source), NoteTestHelpers.Bytes(NoteFormatting.Paragraph(NoteParagraphStyle.Body, edit.Text, edit.Selection).Text));
        }
    }

    [Fact]
    public void NonHeadingHashesAndOtherMarkupStayLiteral()
    {
        foreach (var source in new[] { "#tag", "####### literal", "\\# escaped", "**bold**", "- item", "> quote" })
        {
            Assert.Equal(source, NoteFormatting.Paragraph(NoteParagraphStyle.Body, source, All(source)).Text);
            var edit = NoteFormatting.Paragraph(NoteParagraphStyle.Heading1, source, All(source));
            Assert.Equal("# " + source, edit.Text);
            Assert.Equal(source, NoteFormatting.Paragraph(NoteParagraphStyle.Body, edit.Text, edit.Selection).Text);
        }
    }

    [Fact]
    public void EmptyHeadingHasSelectedPlaceholderAndBodyDoesNotInventText()
    {
        foreach (var style in new[] { NoteParagraphStyle.Heading1, NoteParagraphStyle.Heading2, NoteParagraphStyle.Heading3 })
        {
            var edit = NoteFormatting.Paragraph(style, "", All(""));
            Assert.Equal("Heading", NoteTestHelpers.Slice(edit.Text, edit.Selection));
            Assert.Equal(new string('#', style.Level()!.Value) + " Heading", edit.Text);
        }
        Assert.Equal(new NoteEdit("", All("")), NoteFormatting.Paragraph(NoteParagraphStyle.Body, "", All("")));
        var source = "first\n";
        var e = NoteFormatting.Paragraph(NoteParagraphStyle.Heading2, source, new NoteRange(source.Length, 0));
        Assert.Equal("first\n## Heading", e.Text);
    }

    [Fact]
    public void LegacyHeadingShortcutStillTogglesAndNormalizesExistingLevels()
    {
        var raw = "# One\n### Three\n";
        var edit = NoteFormatting.Apply(NoteStyle.Heading, raw, All(raw));
        Assert.Equal("## One\n## Three\n", edit.Text);
        Assert.Equal("One\nThree\n", NoteFormatting.Apply(NoteStyle.Heading, edit.Text, edit.Selection).Text);
    }

    [Fact]
    public void InvalidSelectionAndOversizedResultAreRefused()
    {
        foreach (var selection in new[] { new NoteRange(NoteRange.NotFound, 0), new NoteRange(-1, 0), new NoteRange(1, 1), new NoteRange(int.MaxValue, 1) })
            Assert.Throws<NoteFormattingException>(() => NoteFormatting.Paragraph(NoteParagraphStyle.Heading1, "🙂 text", selection));
        var source = new string('a', NoteMarkup.MaximumBytes);
        Assert.Throws<NoteFormattingException>(() => NoteFormatting.Paragraph(NoteParagraphStyle.Heading1, source, All(source)));
        Assert.Equal(source, NoteFormatting.Paragraph(NoteParagraphStyle.Body, source, All(source)).Text);
    }
}
