using System.Globalization;
using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

internal static class NoteTestHelpers
{
    public static NoteRange All(string text) => new(0, text.Length);
    public static NoteRange Range(string source, string sub) => new(source.IndexOf(sub, StringComparison.Ordinal), sub.Length);
    public static string Slice(string text, NoteRange r) => text.Substring(r.Location, r.Length);
    public static int Graphemes(string s) => new StringInfo(s).LengthInTextElements;
    public static byte[] Bytes(string s) => System.Text.Encoding.UTF8.GetBytes(s);
    public static bool IsNumbered(NoteBlock b) => b.Kind.Type == NoteBlockType.Numbered;
}

public class NoteMarkupTests
{
    [Fact]
    public void ParagraphsUnicodeAndOriginalTextRemainLossless()
    {
        var raw = "Résumé 🙂\r\nA second line\r\n\r\nFinal instruction.";
        Assert.Equal(raw, NoteMarkup.PlainText(raw));
        Assert.False(NoteMarkup.Document(raw).Formatted);
        Assert.Contains(NoteMarkup.Document(raw).Blocks, b => b.Text.Contains("Résumé 🙂\nA second line"));
    }

    [Fact]
    public void HeadingsListsQuotesCodeAndInlineStylesReadClearly()
    {
        var raw = "# Guide\n\n**Bold** and _italic_\n- First\n  - Nested\n2. Second\n> Quote\n\n```swift\nlet value = \"**literal**\"\n```";
        var value = NoteMarkup.Document(raw);
        Assert.True(value.Formatted); Assert.False(value.OriginalOnly);
        Assert.Equal(NoteBlockKind.Heading(1), value.Blocks[0].Kind);
        Assert.Contains(value.Blocks, b => b.Kind == NoteBlockKind.Bullet && b.Depth == 1 && b.Text == "Nested");
        Assert.Contains(value.Blocks, b => b.Kind == NoteBlockKind.Code("swift") && b.Text == "let value = \"**literal**\"");
        var readable = NoteMarkup.PlainText(raw);
        Assert.Contains("Bold and italic", readable); Assert.Contains("  • Nested", readable);
        Assert.Contains("2. Second", readable); Assert.Contains("**literal**", readable);
    }

    [Fact]
    public void OnlyWebLinksWithoutCredentialsCanBeOpened()
    {
        foreach (var raw in new[] { "javascript:alert(1)", "file:///private/note", "taskfold://auth", "mailto:a@example.com", "//example.com", "https://user:secret@example.com", "https:///", "https://example.com/\nprivate" })
        {
            Assert.Null(NoteMarkup.SafeUrl(raw));
            var source = $"[Read]({raw})";
            Assert.All(NoteMarkup.Inline(source).Spans, s => Assert.Null(s.Link));
        }
        var good = "[Read guide](https://example.com/guide?q=one#part)";
        var formatted = NoteMarkup.Inline(good);
        Assert.Equal("Read guide", formatted.Text);
        Assert.Equal("example.com", new Uri(formatted.Spans[0].Link!).Host);
    }

    [Fact]
    public void ImagesHtmlAndExtendedAttributesStayLiteralWithoutLoadingResources()
    {
        foreach (var source in new[] { "![Private image](https://example.com/image.png)", "<script>doSomething()</script>", "<b>Literal tags</b>", "^[words](foregroundColor: 'red')", "[Bad](javascript:alert%281%29)" })
        {
            var value = NoteMarkup.Inline(source);
            Assert.Equal(source, value.Text);
            Assert.All(value.Spans, s => Assert.Null(s.Link));
        }
    }

    [Fact]
    public void OversizedAndExcessivelyFragmentedNotesUseCompleteOriginalFallback()
    {
        foreach (var source in new[] { new string('a', NoteMarkup.MaximumBytes + 1), string.Join("\n", Enumerable.Repeat("- item", NoteMarkup.MaximumBlocks + 1)) })
        {
            var value = NoteMarkup.Document(source);
            Assert.True(value.OriginalOnly); Assert.Equal(source, value.Blocks[0].Text);
            Assert.Equal(source, NoteMarkup.PlainText(source));
        }
    }

    [Fact]
    public void UnclosedCodeFenceAndTabbedListDoNotLoseContent()
    {
        var value = NoteMarkup.Document("~~~text\n**literal**\nlast line");
        Assert.Equal("**literal**\nlast line", value.Blocks[0].Text);
        Assert.Equal(NoteBlockKind.Code("text"), value.Blocks[0].Kind);
        Assert.Equal(2, NoteMarkup.Document("\t- Child").Blocks[0].Depth);
        Assert.Equal("package_name_here", NoteMarkup.Inline("package_name_here").Text);
    }

    // Additional checks of the C# span/source model (not in the Swift suite).
    [Fact]
    public void InlineSpansCarryStylesLinksAndSourceRanges()
    {
        var raw = "a **b _c_** `d` [e](https://x.io) \\* ~~f~~";
        var v = NoteMarkup.Inline(raw);
        Assert.Equal("a b c d e * f", v.Text);
        var b = v.Spans.Single(s => s.Text == "b ");
        Assert.Equal(NoteSpanStyle.Bold, b.Style);
        Assert.Equal(NoteSpanStyle.Bold | NoteSpanStyle.Italic, v.Spans.Single(s => s.Text == "c").Style);
        Assert.Equal(NoteSpanStyle.Code, v.Spans.Single(s => s.Text == "d").Style);
        var link = v.Spans.Single(s => s.Text == "e");
        Assert.Equal("https://x.io", link.Link);
        Assert.Equal("e", raw.Substring(link.SourceStart + 0, 1));
        Assert.Equal(NoteSpanStyle.Strikethrough, v.Spans.Single(s => s.Text == "f").Style);
        Assert.Equal("*", v.Spans.Single(s => s.Text.Contains('*')).Text.Trim()[0].ToString());
    }

    [Fact]
    public void BlockSourceOffsetsMapBackToTheOriginal()
    {
        var raw = "# Title\r\n- item **x**\r\npara one\r\npara two";
        var doc = NoteMarkup.Document(raw);
        var heading = doc.Blocks[0];
        Assert.Equal("Title", raw.Substring(heading.SourceStart, heading.SourceLength));
        var item = doc.Blocks[1];
        Assert.Equal("item **x**", raw.Substring(item.SourceStart, item.SourceLength));
        var para = doc.Blocks[2];
        Assert.Equal("para one\npara two", para.Text);
        Assert.Equal(raw.IndexOf("para two", StringComparison.Ordinal), para.SourceOffset(raw, "para one\n".Length));
    }
}

public class NoteFormattingTests
{
    [Fact]
    public void UnicodeSelectionAndRepeatedBoldToggleKeepSurroundingText()
    {
        var raw = "👩🏽‍💻 Review résumé tomorrow";
        var span = NoteTestHelpers.Range(raw, "résumé");
        var result = NoteFormatting.Apply(NoteStyle.Bold, raw, span);
        Assert.Equal("👩🏽‍💻 Review **résumé** tomorrow", result.Text);
        Assert.Equal("résumé", NoteTestHelpers.Slice(result.Text, result.Selection));
        Assert.Equal(raw, NoteFormatting.Apply(NoteStyle.Bold, result.Text, result.Selection).Text);
    }

    [Fact]
    public void InvalidAndStaleUtf16SelectionsAreRejectedWithoutChangingText()
    {
        foreach (var span in new[] { new NoteRange(NoteRange.NotFound, 0), new NoteRange(-1, 0), new NoteRange(2, 99), new NoteRange(1, 1) })
            Assert.Throws<NoteFormattingException>(() => NoteFormatting.Apply(NoteStyle.Bold, "🙂 word", span));
    }

    [Fact]
    public void EmptyEditorOffersSelectedPlaceholders()
    {
        foreach (var style in Enum.GetValues<NoteStyle>().Where(s => s != NoteStyle.Link))
        {
            var result = NoteFormatting.Apply(style, "", new NoteRange(0, 0));
            Assert.False(string.IsNullOrEmpty(result.Text), style.ToString());
            Assert.True(result.Selection.Length > 0);
            Assert.True(result.Selection.Location + result.Selection.Length <= result.Text.Length);
        }
    }

    [Fact]
    public void LineFormattingPreservesBlankLinesIndentationAndFinalNewline()
    {
        var raw = "first\n\n  second\n";
        var result = NoteFormatting.Apply(NoteStyle.Bullet, raw, NoteTestHelpers.All(raw));
        Assert.Equal("- first\n\n  - second\n", result.Text);
        Assert.Equal(raw, NoteFormatting.Apply(NoteStyle.Bullet, result.Text, result.Selection).Text);
        var numbered = NoteFormatting.Apply(NoteStyle.Numbered, raw, NoteTestHelpers.All(raw));
        Assert.Equal("1. first\n\n  2. second\n", numbered.Text);
        Assert.Equal(raw, NoteFormatting.Apply(NoteStyle.Numbered, numbered.Text, numbered.Selection).Text);
    }

    [Fact]
    public void WindowsLineEndingsRemainSelectable()
    {
        var raw = "first\r\nsecond\r\n";
        var result = NoteFormatting.Apply(NoteStyle.Quote, raw, NoteTestHelpers.All(raw));
        Assert.Equal("> first\r\n> second\r\n", result.Text);
        Assert.True(result.Selection.Location + result.Selection.Length <= result.Text.Length);
    }

    [Fact]
    public void CodeEscapesItsOwnDelimitersAndPreservesMultilineContent()
    {
        foreach (var raw in new[] { "code", "a`b", "`quoted`" })
        {
            var result = NoteFormatting.Apply(NoteStyle.Code, raw, NoteTestHelpers.All(raw));
            Assert.Equal(raw, NoteMarkup.Inline(result.Text).Text);
            Assert.Equal(raw, NoteFormatting.Apply(NoteStyle.Code, result.Text, result.Selection).Text);
        }
        var multi = "first\n```\n**literal**";
        var edit = NoteFormatting.Apply(NoteStyle.Code, multi, NoteTestHelpers.All(multi));
        Assert.StartsWith("````\n", edit.Text);
        Assert.Equal(multi, NoteMarkup.Document(edit.Text).Blocks[0].Text);
    }

    [Fact]
    public void LinkCreationEscapesBracketsAndUrlParentheses()
    {
        var raw = "Review [draft]";
        var result = NoteFormatting.Apply(NoteStyle.Link, raw, NoteTestHelpers.All(raw), "https://example.com/a(b)?q=one");
        var value = NoteMarkup.Inline(result.Text);
        Assert.Equal(raw, value.Text);
        Assert.Equal("https://example.com/a%28b%29?q=one", value.Spans[0].Link);
        Assert.Throws<NoteFormattingException>(() => NoteFormatting.Apply(NoteStyle.Link, raw, new NoteRange(0, 0), "file:///private/note"));
        Assert.Throws<NoteFormattingException>(() => NoteFormatting.Apply(NoteStyle.Link, raw, new NoteRange(0, 0), "https://user:secret@example.com"));
    }

    [Fact]
    public void SelectingOnlyMarkersNeverDeletesThem()
    {
        var result = NoteFormatting.Apply(NoteStyle.Bold, "****", new NoteRange(0, 4));
        Assert.Contains("****", result.Text); Assert.True(result.Text.Length >= 4);
    }

    [Fact]
    public void LargeSourceIsRefusedByToolsWithoutTruncatingIt()
    {
        var raw = new string('a', NoteMarkup.MaximumBytes + 1);
        Assert.Throws<NoteFormattingException>(() => NoteFormatting.Apply(NoteStyle.Bold, raw, new NoteRange(0, 1)));
        Assert.Equal(NoteMarkup.MaximumBytes + 1, raw.Length);
    }
}

public class FormattedNoteWidgetTests
{
    [Fact]
    public void WidgetExcerptIsReadableWhileCanonicalNoteRemainsUnchanged()
    {
        var source = "## Review\n\n**Check contrast**\n- Verify keyboard focus\n[Guide](https://example.com/guide)";
        var task = new JsonObject { ["id"] = "note-task", ["user_id"] = "owner", ["title"] = "Design guide", ["description"] = source };
        var pin = new JsonObject { ["id"] = PinnedNotes.Key("note-task"), ["user_id"] = "owner", ["ids"] = new JsonArray("note-task") };
        var value = PinnedNotes.Payload(new[] { task }, new[] { pin }, "owner").Single();
        Assert.Equal("Review\n\nCheck contrast\n• Verify keyboard focus\nGuide", value.Str("text"));
        Assert.Equal(source, task.Str("description"));
        Assert.False(value.Bool("truncated"));
        Assert.Empty(PinnedNotes.Payload(new[] { task }, new[] { pin }, "other"));
    }
}

public class CompactNotePreviewTests
{
    [Fact]
    public void SummariesKeepUsefulLinkDestinationsWithoutFormattingMarkers()
    {
        var source = "## Guide\nRead [the **full** guide](https://example.com/guide) today.";
        Assert.Equal("Guide\nRead the full guide (https://example.com/guide) today.", NoteMarkup.Summary(source, true));
        Assert.Equal("Guide\nRead the full guide today.", NoteMarkup.Summary(source));
    }

    [Fact]
    public void CompactWorkIsBoundedAndTruncationRemainsExplicit()
    {
        var raw = string.Concat(Enumerable.Repeat("Résumé 👩🏽‍💻 ", 100_000));
        var value = NoteMarkup.Preview(raw, 1200, 6000);
        Assert.True(NoteTestHelpers.Graphemes(value.Text) <= 1200); Assert.True(NoteTestHelpers.Bytes(value.Text).Length <= 6000);
        Assert.True(value.Truncated); Assert.DoesNotContain("�", value.Text);
        Assert.EndsWith("…", NoteMarkup.Summary(raw));
        Assert.Equal("", NoteMarkup.Preview(raw, 0, 6000).Text);
    }
}

public class PreparedNoteMarkupTests
{
    [Fact]
    public void PreparedBlocksPreserveExistingFormattingAndLinkPolicy()
    {
        var source = "# Résumé 🙂\n**Bold** and _italic_\n- [Guide](https://example.com/guide)\n> Quote\n```text\n**literal**\n```";
        var reading = new NotePrepared(source);
        Assert.Equal(source, reading.Source);
        Assert.Equal(NoteMarkup.Document(source), reading.Document);
        foreach (var block in reading.Document.Blocks)
        {
            if (block.Kind.Type is NoteBlockType.Code or NoteBlockType.Space or NoteBlockType.Divider) Assert.False(reading.InlineText.ContainsKey(block.Id));
            else Assert.Equal(NoteMarkup.Inline(block.Text), reading.InlineText[block.Id]);
        }
        Assert.Contains(reading.InlineText.Values, v => v.Spans.Any(s => s.Link is not null && new Uri(s.Link).Host == "example.com"));
    }

    [Fact]
    public void OriginalFallbackRemainsCompleteAndDoesNotParseOversizeInlineText()
    {
        foreach (var source in new[] { string.Concat(Enumerable.Repeat("**Résumé** ", 60_000)), string.Join("\n", Enumerable.Repeat("- item", NoteMarkup.MaximumBlocks + 1)) })
        {
            var reading = new NotePrepared(source);
            Assert.True(reading.Document.OriginalOnly);
            Assert.Equal(source, reading.Document.Blocks[0].Text);
            Assert.Empty(reading.InlineText);
        }
    }

    [Fact]
    public void PreparationCannotIntroduceExecutableOrPrivateLinks()
    {
        foreach (var source in new[] { "[Bad](file:///private/data)", "![Image](https://example.com/photo)", "<b>Literal</b>", "[Bad](javascript:alert%281%29)" })
        {
            var reading = new NotePrepared(source);
            Assert.Equal(source, reading.Source);
            foreach (var value in reading.InlineText.Values)
            {
                Assert.All(value.Spans, s => Assert.Null(s.Link));
                Assert.Equal(source, value.Text);
            }
        }
    }

    [Fact]
    public void CancelledPreparationDoesNotReturnPartialBlocks()
    {
        int checks = 0;
        Assert.Throws<OperationCanceledException>(() => new NotePrepared("# Heading\n- One\n- Two", () => { checks++; if (checks == 4) throw new OperationCanceledException(); }));
        Assert.Equal(4, checks);
    }

    [Fact]
    public async Task AsyncPreparationPreservesUnicodeAndRevisedSource()
    {
        var original = "## First\nRésumé 👩🏽‍💻";
        var first = await NotePrepared.LoadAsync(original);
        var second = await NotePrepared.LoadAsync("## Revised\nKeep **new words**");
        Assert.Equal(original, first.Source);
        Assert.Equal("## Revised\nKeep **new words**", second.Source);
        Assert.NotEqual(first.Document, second.Document);
        Assert.Equal("Keep new words", second.InlineText[1].Text);
    }

    [Fact]
    public async Task CancelledAsyncReadCannotPublishAStaleResult()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NotePrepared.LoadAsync(string.Concat(Enumerable.Repeat("**word** ", 50_000)), cts.Token));
    }

    [Fact]
    public void HeadingContentsKeepOrderLevelAndDistinctTargets()
    {
        var reading = new NotePrepared("# **Start**\n\nBody.\n\n### Café\n\n## **Start**");
        Assert.Equal(new[] { "Start", "Café", "Start" }, reading.Headings.Select(h => h.Title));
        Assert.Equal(new[] { 1, 3, 2 }, reading.Headings.Select(h => h.Level));
        Assert.Equal(3, reading.Headings.Select(h => h.Id).Distinct().Count());
        foreach (var h in reading.Headings) Assert.Contains(reading.Document.Blocks, b => b.Id == h.Id && b.Kind == NoteBlockKind.Heading(h.Level));
    }

    [Fact]
    public void HeadingContentsExcludeQuotedAndFencedExamplesAndPlainText()
    {
        var reading = new NotePrepared("## Actual\n\n> # Quote\n\n```markdown\n# Example\n```\n\nInline # text\n\n## ");
        Assert.Equal(new[] { "Actual" }, reading.Headings.Select(h => h.Title));
        Assert.Empty(new NotePrepared("Plain text only").Headings);
    }

    [Fact]
    public void OriginalOnlyNotesHaveNoInexactHeadingTargets()
    {
        var text = "# Original\n" + new string('x', NoteMarkup.MaximumBytes);
        var reading = new NotePrepared(text);
        Assert.Equal(text, reading.Source); Assert.True(reading.Document.OriginalOnly); Assert.Empty(reading.Headings);
    }

    [Fact]
    public void HeadingContentsPreserveUnsafeLinkSpellingAndSafeLabels()
    {
        var reading = new NotePrepared("## [Guide](https://example.com)\n\n## [Unsafe](file:///private/example)");
        Assert.Equal(new[] { "Guide", "[Unsafe](file:///private/example)" }, reading.Headings.Select(h => h.Title));
        Assert.Equal(reading.Document.Blocks.Where(b => b.Kind.Type == NoteBlockType.Heading).Select(b => b.Id), reading.Headings.Select(h => h.Id));
    }
}
