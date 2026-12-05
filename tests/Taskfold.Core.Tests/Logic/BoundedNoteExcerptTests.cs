using System.Globalization;
using System.Text;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class BoundedNoteExcerptTests
{
    // Reference implementation copied from the Swift test: full normalisation, then grapheme-by-grapheme.
    static (string, bool) OldExcerpt(string raw, int characters, int bytes)
    {
        var normalized = raw.Replace("\r\n", "\n").Replace("\r", "\n");
        var kept = new StringBuilder(); int count = 0, used = 0;
        var en = StringInfo.GetTextElementEnumerator(normalized);
        while (en.MoveNext())
        {
            var ch = (string)en.Current;
            if (count >= characters || used + Encoding.UTF8.GetByteCount(ch) > bytes) return (kept.ToString(), true);
            kept.Append(ch); used += Encoding.UTF8.GetByteCount(ch); count++;
        }
        return (kept.ToString(), false);
    }

    static string OldSummary(string raw)
    {
        var trimmed = NoteText.TrimWhitespaceAndNewlines(raw);
        var source = OldExcerpt(trimmed, 640, 3200);
        var result = OldExcerpt(NoteMarkup.PlainText(source.Item1, true), 320, 1600);
        return result.Item1 + (source.Item2 || result.Item2 ? "…" : "");
    }

    [Fact]
    public void NormalizedNewlinesKeepExactCharacterAndByteBudgets()
    {
        var samples = new[] { "", "\r\n", "\r\nx", "A\r\nB\rC", "\r\r\n\n", "A\r\r\nB", "\r\rX", "\r\r\r\nX", "\r\r\n\r\r\n", "é\r\n👩🏽‍💻\rend", "🇩🇰\r\n👨‍👩‍👧‍👦 suffix", "\r\ń tail", " ́\rnext" };
        foreach (var source in samples)
            foreach (var count in new[] { -1, 0, 1, 2, 4, 12, int.MaxValue })
                foreach (var limit in new[] { -1, 0, 1, 2, 4, 8, 25, 100, int.MaxValue })
                {
                    var expected = count <= 0 || limit <= 0 ? ("", source.Length > 0) : OldExcerpt(source, count, limit);
                    var actual = NoteMarkup.Excerpt(source, count, limit);
                    Assert.True(NoteTestHelpers.Bytes(actual.Text).SequenceEqual(NoteTestHelpers.Bytes(expected.Item1)), $"{source}, count={count}, bytes={limit}");
                    Assert.Equal(expected.Item2, actual.Truncated);
                }
        var end = NoteMarkup.Excerpt("\r\n", 1, 1);
        Assert.Equal("\n", end.Text); Assert.False(end.Truncated);
        var slice = "prefix\r\nbody\rnext".Substring(6);
        var all = NoteMarkup.Excerpt(slice, int.MaxValue, int.MaxValue);
        Assert.Equal(OldExcerpt(slice, int.MaxValue, int.MaxValue).Item1, all.Text); Assert.False(all.Truncated);
    }

    [Fact]
    public void SummaryKeepsFoundationScalarTrimmingAndMarkdownMeaning()
    {
        var bodies = new[] { "# Heading\r\n\r\n**Bold** and [Read](https://example.invalid/café)", "- One\r\n- Two\r\n", "```swift\r\nlet value = 1\r\n```", " ́# Not a heading", "# Header ́", "👩🏽‍💻 progress", string.Concat(Enumerable.Repeat("word ", 130)) };
        var edges = new[] { "", "\r\n\t", "  ", " ́", "\u0085 " };
        foreach (var body in bodies) foreach (var leading in edges) foreach (var trailing in edges)
        {
            var source = leading + body + trailing;
            Assert.True(NoteTestHelpers.Bytes(NoteMarkup.Summary(source, true)).SequenceEqual(NoteTestHelpers.Bytes(OldSummary(source))));
        }
    }

    [Fact]
    public void LongWhitespaceSuffixDoesNotIntroduceAnEllipsis()
    {
        var body = "# Brief\r\nKeep the instructions"; var padding = string.Concat(Enumerable.Repeat(" \r\n ", 2000));
        foreach (var source in new[] { body + padding, padding + body, padding + body + padding, padding })
        {
            var result = NoteMarkup.Summary(source, true);
            Assert.Equal(OldSummary(source), result); Assert.False(result.EndsWith("…"));
        }
    }

    [Fact]
    public void OversizedGraphemeRemainsWholeOrExcluded()
    {
        var source = "e" + new string('́', 10000) + " after";
        var result = NoteMarkup.Excerpt(source, 2, 10);
        Assert.Equal("", result.Text); Assert.True(result.Truncated);
    }

    [Fact]
    public void ColdCompactPreviewWithLongMeaningfulSuffixMatchesReferenceAndIsTruncated()
    {
        var source = "# Workshop\r\nReview **contrast** and [notes](https://example.invalid/brief).\r\n" + string.Concat(Enumerable.Repeat("Next workshop instruction with café and 👩🏽‍💻.\r\n", 12000)) + "END";
        var current = NoteMarkup.Summary(source, true);
        Assert.Equal(OldSummary(source), current); Assert.EndsWith("…", current);
    }
}
