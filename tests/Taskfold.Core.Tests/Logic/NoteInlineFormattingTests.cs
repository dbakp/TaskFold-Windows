using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class NoteInlineFormattingTests
{
    static readonly NoteStyle[] Inline = { NoteStyle.Bold, NoteStyle.Italic, NoteStyle.Strikethrough, NoteStyle.Code, NoteStyle.Link };

    [Fact]
    public void InlineToolsRefuseGrowthPastReaderLimit()
    {
        var source = new string('x', NoteMarkup.MaximumBytes);
        foreach (var style in new[] { NoteStyle.Bold, NoteStyle.Italic, NoteStyle.Code, NoteStyle.Link })
            Assert.Throws<NoteFormattingException>(() => NoteFormatting.Apply(style, source, new NoteRange(0, 1), "https://example.com/guide"));
        Assert.Equal(NoteMarkup.MaximumBytes, source.Length);
    }

    [Fact]
    public void StrikethroughSelectionRoundTripKeepsUnicodeAndSurroundings()
    {
        var source = "👩🏽‍💻 Keep Café 🪴 unchanged.";
        var range = NoteTestHelpers.Range(source, "Café 🪴");
        var edit = NoteFormatting.Apply(NoteStyle.Strikethrough, source, range);
        Assert.Equal("👩🏽‍💻 Keep ~~Café 🪴~~ unchanged.", edit.Text);
        Assert.Equal("Café 🪴", NoteTestHelpers.Slice(edit.Text, edit.Selection));
        Assert.Equal(NoteTestHelpers.Bytes(source), NoteTestHelpers.Bytes(NoteFormatting.Apply(NoteStyle.Strikethrough, edit.Text, edit.Selection).Text));
        var marked = NoteTestHelpers.Range(edit.Text, "~~Café 🪴~~");
        Assert.Equal(NoteTestHelpers.Bytes(source), NoteTestHelpers.Bytes(NoteFormatting.Apply(NoteStyle.Strikethrough, edit.Text, marked).Text));
    }

    [Fact]
    public void StrikethroughPreviewAndPlainTextKeepContentsAndSafeLinks()
    {
        var source = "~~Old draft~~ and [guide](https://example.com/guide)";
        var value = NoteMarkup.Inline(source);
        Assert.Equal("Old draft and guide", value.Text);
        Assert.Contains(value.Spans, s => s.Style.HasFlag(NoteSpanStyle.Strikethrough));
        Assert.Equal("Old draft and guide (https://example.com/guide)", NoteMarkup.PlainText(source, true));
        var unsafeSource = "~~Old~~ [blocked](file:///private/test)";
        Assert.Equal(unsafeSource, NoteMarkup.Inline(unsafeSource).Text);
    }

    [Fact]
    public void StrikethroughAtCaretSelectsPlaceholderAndRejectsBrokenGraphemes()
    {
        var edit = NoteFormatting.Apply(NoteStyle.Strikethrough, "", new NoteRange(0, 0));
        Assert.Equal("~~struck text~~", edit.Text); Assert.Equal("struck text", NoteTestHelpers.Slice(edit.Text, edit.Selection));
        foreach (var range in new[] { new NoteRange(1, 1), new NoteRange(NoteRange.NotFound, 0) })
            Assert.Throws<NoteFormattingException>(() => NoteFormatting.Apply(NoteStyle.Strikethrough, "🙂 keep", range));
    }

    [Fact]
    public void EveryInlineStyleAcceptsExactBoundaryButRejectsOneExtraByte()
    {
        foreach (var style in Inline)
        {
            var sample = NoteFormatting.Apply(style, "x", new NoteRange(0, 1), "https://example.com");
            int growth = sample.Text.Length - 1;
            var exact = new string('x', NoteMarkup.MaximumBytes - growth);
            var edit = NoteFormatting.Apply(style, exact, new NoteRange(0, 1), "https://example.com");
            Assert.Equal(NoteMarkup.MaximumBytes, edit.Text.Length);
            Assert.True(edit.Selection.Location + edit.Selection.Length <= edit.Text.Length);
            Assert.Throws<NoteFormattingException>(() => NoteFormatting.Apply(style, exact + "x", new NoteRange(0, 1), "https://example.com"));
        }
    }

    [Fact]
    public void RemovingInlineStyleCanShrinkAnExactlyFullNote()
    {
        foreach (var (style, marker) in new[] { (NoteStyle.Bold, "**"), (NoteStyle.Italic, "_"), (NoteStyle.Strikethrough, "~~"), (NoteStyle.Code, "`") })
        {
            var source = marker + "a" + marker + new string('x', NoteMarkup.MaximumBytes - marker.Length * 2 - 1);
            var edit = NoteFormatting.Apply(style, source, new NoteRange(marker.Length, 1));
            Assert.Equal(NoteMarkup.MaximumBytes - marker.Length * 2, edit.Text.Length);
            Assert.Equal("a", NoteTestHelpers.Slice(edit.Text, edit.Selection));
        }
    }

    [Fact]
    public void FencedCodeAndEscapedLinkExpansionAreBounded()
    {
        var multiline = "line\n" + new string('x', NoteMarkup.MaximumBytes - 5);
        Assert.Throws<NoteFormattingException>(() => NoteFormatting.Apply(NoteStyle.Code, multiline, NoteTestHelpers.All(multiline)));
        var brackets = new string('[', NoteMarkup.MaximumBytes / 2);
        Assert.Throws<NoteFormattingException>(() => NoteFormatting.Apply(NoteStyle.Link, brackets, NoteTestHelpers.All(brackets), "https://example.com"));
    }
}
