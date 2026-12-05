using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class NoteSourceBindingTests
{
    static IEnumerable<string> Urls(NotePrepared r) => r.InlineText.Values.SelectMany(v => v.Spans.Where(s => s.Link is not null).Select(s => s.Link!));

    [Fact]
    public void CanonicalUnicodeUrlSourcesAreDistinctEvenWhenTheyRenderTheSame()
    {
        // Swift compares these two strings equal (canonical equivalence); C# string equality is ordinal,
        // so the contract that Source stays exact is stronger and still holds.
        var a = "[Brief](https://example.invalid/café)";
        var b = "[Brief](https://example.invalid/café)";
        Assert.NotEqual(new NoteSource(a), new NoteSource(b));
        var first = new NotePrepared(a); var second = new NotePrepared(b);
        Assert.False(Urls(first).SequenceEqual(Urls(second)));
        Assert.NotEqual(new NoteSource(first.Source), new NoteSource(second.Source));
    }

    [Fact]
    public void CopiedAndIndependentExactSourcesRemainEqual()
    {
        var a = string.Concat(Enumerable.Repeat("# Café 👩🏽‍💻\n", 100));
        var b = System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(a));
        Assert.Equal(new NoteSource(a), new NoteSource(a));
        Assert.Equal(new NoteSource(a), new NoteSource(b));
        Assert.Equal(new NoteSource(""), new NoteSource(""));
    }

    [Fact]
    public void EqualLengthRevisionsAndLineEndingsInvalidateRetainedTargets()
    {
        foreach (var (a, b) in new[] { ("# First", "# Other"), ("# A\nParagraph", "# A\r\nParagraph"), ("# A ", "# A\t") })
            Assert.NotEqual(new NoteSource(a), new NoteSource(b));
    }

    [Fact]
    public async Task AsyncRevisedPreparationDoesNotMatchTheRetainedSource()
    {
        var a = "# First\n\n[Read](https://example.invalid/a)"; var b = "# Last\n\n[Read](https://example.invalid/b)";
        var first = await NotePrepared.LoadAsync(a); var second = await NotePrepared.LoadAsync(b);
        Assert.Equal(new NoteSource(a), new NoteSource(first.Source));
        Assert.Equal(new NoteSource(b), new NoteSource(second.Source));
        Assert.NotEqual(new NoteSource(first.Source), new NoteSource(b));
        Assert.Equal(new[] { "Last" }, second.Headings.Select(h => h.Title));
    }
}
