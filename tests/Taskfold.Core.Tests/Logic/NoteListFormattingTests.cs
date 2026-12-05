using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class NoteListFormattingTests
{
    static NoteRange All(string t) => NoteTestHelpers.All(t);

    [Fact]
    public void SwitchBulletsAndNumbersWithoutStackedMarkers()
    {
        var text = "- Review\n  * Résumé 👩🏽‍💻\n+ Ship\n";
        var numbered = NoteFormatting.Apply(NoteStyle.Numbered, text, All(text));
        Assert.Equal("1. Review\n  2. Résumé 👩🏽‍💻\n3. Ship\n", numbered.Text);
        var bullets = NoteFormatting.Apply(NoteStyle.Bullet, numbered.Text, numbered.Selection);
        Assert.Equal("- Review\n  - Résumé 👩🏽‍💻\n- Ship\n", bullets.Text);
        Assert.Equal("Review\n  Résumé 👩🏽‍💻\nShip\n", NoteFormatting.Apply(NoteStyle.Bullet, bullets.Text, bullets.Selection).Text);
    }

    [Fact]
    public void AllSupportedMarkersToggleToPlainText()
    {
        var bullets = "* One\n+ Two\n- Three\n";
        Assert.Equal("One\nTwo\nThree\n", NoteFormatting.Apply(NoteStyle.Bullet, bullets, All(bullets)).Text);
        var numbers = "9) One\n002. Two\n123456789) Three\n";
        Assert.Equal("One\nTwo\nThree\n", NoteFormatting.Apply(NoteStyle.Numbered, numbers, All(numbers)).Text);
    }

    [Fact]
    public void MixedPlainAndListedLinesNormalizeAsOneList()
    {
        var text = "9) One\n\n\t* Two\nThree\n";
        Assert.Equal("1. One\n\n\t2. Two\n3. Three\n", NoteFormatting.Apply(NoteStyle.Numbered, text, All(text)).Text);
        Assert.Equal("- One\n\n\t- Two\n- Three\n", NoteFormatting.Apply(NoteStyle.Bullet, text, All(text)).Text);
    }

    [Fact]
    public void PreservesEverySupportedLineEndingAndBlankIndentation()
    {
        foreach (var separator in new[] { "\n", "\r", "\r\n", "\u2028", "\u2029" })
        {
            var text = "One" + separator + " \t" + separator + "\tTwo" + separator;
            foreach (var style in new[] { NoteStyle.Bullet, NoteStyle.Numbered, NoteStyle.Quote })
            {
                var edit = NoteFormatting.Apply(style, text, All(text));
                var p = style == NoteStyle.Bullet ? "- " : style == NoteStyle.Numbered ? "1. " : "> ";
                var q = style == NoteStyle.Numbered ? "2. " : p;
                Assert.Equal(NoteTestHelpers.Bytes(p + "One" + separator + " \t" + separator + "\t" + q + "Two" + separator), NoteTestHelpers.Bytes(edit.Text));
                Assert.True(edit.Selection.Location + edit.Selection.Length <= edit.Text.Length);
                Assert.Equal(NoteTestHelpers.Bytes(text), NoteTestHelpers.Bytes(NoteFormatting.Apply(style, edit.Text, edit.Selection).Text));
            }
        }
    }

    [Fact]
    public void PartialSelectionPreservesAdjacentExactUnicode()
    {
        var source = "Café\r\n  4) Résumé 👩🏽‍💻\r\nUnchanged\u2028";
        var edit = NoteFormatting.Apply(NoteStyle.Bullet, source, NoteTestHelpers.Range(source, "sumé"));
        Assert.Equal(NoteTestHelpers.Bytes("Café\r\n  - Résumé 👩🏽‍💻\r\nUnchanged\u2028"), NoteTestHelpers.Bytes(edit.Text));
        Assert.True(edit.Selection.Location + edit.Selection.Length <= edit.Text.Length);
    }

    [Fact]
    public void SelectionEndingAtNextLineDoesNotChangeThatLine()
    {
        var edit = NoteFormatting.Apply(NoteStyle.Bullet, "First\nSecond\n", new NoteRange(0, 6));
        Assert.Equal("- First\nSecond\n", edit.Text);
        Assert.Equal("- First", NoteTestHelpers.Slice(edit.Text, edit.Selection));
    }

    [Fact]
    public void BlankParagraphSelectsOnlyThePlaceholderAndKeepsEndings()
    {
        foreach (var style in new[] { NoteStyle.Bullet, NoteStyle.Numbered, NoteStyle.Quote })
        {
            var edit = NoteFormatting.Apply(style, "\t\r\n  \r\n", new NoteRange(0, 7));
            Assert.Equal(style == NoteStyle.Quote ? "Quote" : "List item", NoteTestHelpers.Slice(edit.Text, edit.Selection));
            Assert.EndsWith("\r\n  \r\n", edit.Text);
            Assert.StartsWith("\t", edit.Text);
        }
    }

    [Fact]
    public void QuoteWrapsAndUnwrapsListsWithoutConvertingTheirMarkers()
    {
        var source = "* One\n2) Two\n";
        var quote = NoteFormatting.Apply(NoteStyle.Quote, source, All(source));
        Assert.Equal("> * One\n> 2) Two\n", quote.Text);
        Assert.Equal(source, NoteFormatting.Apply(NoteStyle.Quote, quote.Text, quote.Selection).Text);
    }

    [Fact]
    public void LiteralNonMarkersAndOnlyOneStructuralPrefixArePreserved()
    {
        var source = "2026110610. Date\n١. Arabic\n-mail\n*star*\n1. - intentional nesting\n";
        Assert.Equal("- 2026110610. Date\n- ١. Arabic\n- -mail\n- *star*\n- - intentional nesting\n", NoteFormatting.Apply(NoteStyle.Bullet, source, All(source)).Text);
    }

    [Fact]
    public void ResultBudgetAndInvalidSelectionRefuseInsteadOfChangingText()
    {
        var full = new string('x', NoteMarkup.MaximumBytes);
        foreach (var style in new[] { NoteStyle.Bullet, NoteStyle.Numbered, NoteStyle.Quote })
        {
            Assert.Throws<NoteFormattingException>(() => NoteFormatting.Apply(style, full, All(full)));
            foreach (var range in new[] { new NoteRange(NoteRange.NotFound, 0), new NoteRange(1, 1), new NoteRange(0, 100) })
                Assert.Throws<NoteFormattingException>(() => NoteFormatting.Apply(style, "👩🏽‍💻", range));
        }
    }

    [Fact]
    public void PreviewAgreesWithConvertedListBodiesAndMarkers()
    {
        var source = "* **Review**\n+ [Ship](https://example.com)\n";
        var edit = NoteFormatting.Apply(NoteStyle.Numbered, source, All(source));
        var reading = new NotePrepared(edit.Text);
        Assert.Equal(new[] { "**Review**", "[Ship](https://example.com)" }, reading.Document.Blocks.Where(NoteTestHelpers.IsNumbered).Select(b => b.Text));
        Assert.DoesNotContain(reading.Document.Blocks, b => b.Text.StartsWith("* ") || b.Text.StartsWith("+ "));
    }
}
