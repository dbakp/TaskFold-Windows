using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

// No Swift test covers Linkify (NSDataDetector); these document the regex approximation.
public class LinkifyTests
{
    [Fact]
    public void FindsSchemeWwwAndBareDomainLinksWithOffsets()
    {
        var text = "See https://example.com/a-b, www.apple.com and docs.github.io/x. Done";
        var links = Linkify.Links(text);
        Assert.Equal(new[] { "https://example.com/a-b", "https://www.apple.com", "https://docs.github.io/x" }, links.Select(l => l.Url));
        Assert.Equal("https://example.com/a-b", text.Substring(links[0].Start, links[0].Length));
        Assert.Equal("www.apple.com", text.Substring(links[1].Start, links[1].Length));
    }

    [Fact]
    public void IgnoresEmailVersionsFilenamesAndUnsafeSchemes()
    {
        Assert.Empty(Linkify.Links("write to a@example.com"));
        Assert.Empty(Linkify.Links("version 1.2.3 of file.txt"));
        Assert.Empty(Linkify.Links("ftp://example.com and javascript:alert(1)"));
        Assert.Empty(Linkify.Links("no dots here"));
    }

    [Fact]
    public void TrimsTrailingPunctuationAndUnbalancedBrackets()
    {
        Assert.Equal("https://x.com/a", Linkify.Links("(see https://x.com/a)").Single().Url);
        Assert.Equal("https://x.com/a_(b)", Linkify.Links("https://x.com/a_(b)").Single().Url);
        Assert.Equal("https://x.com/a", Linkify.Links("link: https://x.com/a!").Single().Url);
    }

    [Fact]
    public void UrlsAreDistinctAndHostAndShortLabelMatchTheMacHelpers()
    {
        Assert.Equal(new[] { "https://a.com/x" }, Linkify.Urls("https://a.com/x https://a.com/x"));
        Assert.Equal("apple.com", Linkify.Host("https://www.apple.com/design"));
        Assert.Equal("apple.com › design resources", Linkify.ShortLabel("https://www.apple.com/design-resources"));
        Assert.Equal("apple.com", Linkify.ShortLabel("https://www.apple.com/"));
        Assert.Equal("apple.com", Linkify.ShortLabel("https://www.apple.com/this-last-piece-is-far-too-long"));
    }
}
