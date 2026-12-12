using System.Net;
using System.Text;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class LinkTitlesTests
{
    sealed class FakeFetcher : ILinkPageFetcher
    {
        public int Calls;
        public Dictionary<string, string?> Pages = new();
        public TaskCompletionSource? Gate;
        public async Task<LinkPage?> FetchAsync(string url, CancellationToken cancellation)
        {
            Interlocked.Increment(ref Calls);
            if (Gate is not null) await Gate.Task;
            return Pages.TryGetValue(url, out var t) && t is not null ? new LinkPage(t) : null;
        }
    }

    sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { Interlocked.Increment(ref Calls); return Task.FromResult(respond(request)); }
    }

    static HttpResponseMessage Html(string body, string type = "text/html; charset=utf-8", string? finalUrl = null, HttpRequestMessage? request = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) };
        response.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(type);
        response.RequestMessage = finalUrl is null ? request : new HttpRequestMessage(HttpMethod.Get, finalUrl);
        return response;
    }

    static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 4000 && !condition(); i++) await Task.Delay(5);
        Assert.True(condition());
    }

    // ---- rules ----

    [Theory]
    [InlineData("https://example.com/a", true)]
    [InlineData("http://www.example.org", true)]
    [InlineData("https://8.8.8.8/x", true)]
    [InlineData("ftp://example.com", false)]
    [InlineData("file:///c:/secret.txt", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("https://user:pw@example.com", false)]
    [InlineData("http://localhost:3000", false)]
    [InlineData("http://intranet/wiki", false)]
    [InlineData("http://printer.local/", false)]
    [InlineData("http://127.0.0.1/", false)]
    [InlineData("http://10.1.2.3/", false)]
    [InlineData("http://172.20.0.1/", false)]
    [InlineData("http://192.168.1.5/", false)]
    [InlineData("http://169.254.169.254/latest", false)]
    [InlineData("http://[::1]/", false)]
    [InlineData("http://[fd00::1]/", false)]
    [InlineData("not a url", false)]
    public void OnlyPublicWebAddressesAreFetchable(string url, bool expected) => Assert.Equal(expected, LinkTitleRules.IsFetchable(url));

    [Fact]
    public void TitlesAreCleaned()
    {
        Assert.Equal("Hello world", LinkTitleRules.SanitizeTitle("  Hello\n\t world \u202E"));
        Assert.Null(LinkTitleRules.SanitizeTitle("\u200E\u202A  \r\n"));
        Assert.Null(LinkTitleRules.SanitizeTitle(null));
        Assert.Equal(LinkTitleRules.MaximumStoredTitle - 2, LinkTitleRules.Stored(new string('x', 200))!.Length);
        Assert.EndsWith("…", LinkTitleRules.Stored(new string('x', 200)));
    }

    [Fact]
    public void LabelsAlwaysCarryTheHost()
    {
        Assert.Equal("Design resources · apple.com", LinkTitleRules.Label("apple.com", "Design resources", "apple.com"));
        Assert.Equal("apple.com", LinkTitleRules.Label("apple.com", "Apple.com", "x"));
        Assert.Equal("apple.com › a b", LinkTitleRules.Label("apple.com", null, "apple.com › a b"));
        Assert.Equal("apple.com", LinkTitleRules.Label("apple.com", " \n", ""));
        var long60 = LinkTitleRules.Label("e.com", new string('a', 90), "e.com");
        Assert.Equal(new string('a', 57) + "… · e.com", long60);
    }

    [Fact]
    public void AutoFetchOnlyForOwnTasksInPrivateProjects()
    {
        Assert.True(LinkTitleRules.MayAutoFetch("me", "me", false));
        Assert.False(LinkTitleRules.MayAutoFetch("me", "me", true));
        Assert.False(LinkTitleRules.MayAutoFetch("you", "me", false));
        Assert.False(LinkTitleRules.MayAutoFetch("", "", false));
        Assert.True(LinkTitleRules.ProjectIsShared("p", false, false));
        Assert.True(LinkTitleRules.ProjectIsShared("p", true, true));
        Assert.False(LinkTitleRules.ProjectIsShared("", false, false));
        Assert.False(LinkTitleRules.ProjectIsShared("p", true, false));
    }

    [Fact]
    public void ExtractsTheTitleOnly()
    {
        Assert.Equal("Docs & more", LinkTitleRules.ExtractTitle("<html><head><TITLE>\n Docs &amp; more </TITLE><script>alert(1)</script></head></html>"));
        Assert.Equal("Shared title", LinkTitleRules.ExtractTitle("<head><title>Plain</title><meta property=\"og:title\" content=\"Shared title\"></head>"));
        Assert.Equal("Plain", LinkTitleRules.ExtractTitle("<head><meta name='description' content='x'><title lang=en>Plain</title>"));
        Assert.Null(LinkTitleRules.ExtractTitle("<html><body>no title</body></html>"));
    }

    // ---- fetcher (stub handler, no network) ----

    [Fact]
    public async Task FetcherReadsTheTitleOfAnHtmlPage()
    {
        var handler = new StubHandler(r => Html("<title>Quarterly plan</title>", request: r));
        var page = await new HttpLinkPageFetcher(handler).FetchAsync("https://example.com/plan", default);
        Assert.Equal("Quarterly plan", page?.Title);
    }

    [Fact]
    public async Task FetcherRefusesWithoutAnyRequest()
    {
        var handler = new StubHandler(r => Html("<title>x</title>", request: r));
        var fetcher = new HttpLinkPageFetcher(handler);
        Assert.Null(await fetcher.FetchAsync("ftp://example.com/a", default));
        Assert.Null(await fetcher.FetchAsync("http://127.0.0.1/a", default));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task FetcherSkipsNonHtmlAndErrors()
    {
        Assert.Null(await new HttpLinkPageFetcher(new StubHandler(r => Html("<title>x</title>", "application/pdf", request: r))).FetchAsync("https://example.com/a.pdf", default));
        Assert.Null(await new HttpLinkPageFetcher(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))).FetchAsync("https://example.com/a", default));
        Assert.Null(await new HttpLinkPageFetcher(new StubHandler(_ => throw new HttpRequestException("down"))).FetchAsync("https://example.com/a", default));
    }

    [Fact]
    public async Task FetcherRefusesARedirectIntoThePrivateNetwork()
    {
        var handler = new StubHandler(r => Html("<title>Router</title>", finalUrl: "http://192.168.0.1/login"));
        Assert.Null(await new HttpLinkPageFetcher(handler).FetchAsync("https://example.com/go", default));
    }

    [Fact]
    public async Task FetcherReadsOnlyTheFirstPartOfAPage()
    {
        var late = new string(' ', HttpLinkPageFetcher.MaximumBytes + 10) + "<title>Too late</title>";
        Assert.Null(await new HttpLinkPageFetcher(new StubHandler(r => Html(late, request: r))).FetchAsync("https://example.com/big", default));
        var early = "<title>Early</title>" + new string(' ', HttpLinkPageFetcher.MaximumBytes * 2);
        Assert.Equal("Early", (await new HttpLinkPageFetcher(new StubHandler(r => Html(early, request: r))).FetchAsync("https://example.com/big", default))?.Title);
    }

    // ---- cache ----

    [Fact]
    public async Task CacheFetchesOnceAndRemembers()
    {
        var fake = new FakeFetcher { Pages = { ["https://example.com/a"] = "Page A" } };
        var cache = new LinkTitleCache(fake);
        Assert.Null(cache.TitleFor("https://example.com/a"));
        Assert.Equal("example.com › a", cache.LabelFor("https://example.com/a"));
        Assert.Equal("Page A", await cache.RequestAsync("https://example.com/a"));
        Assert.Equal("Page A", await cache.RequestAsync("https://example.com/a"));
        cache.Prefetch("https://example.com/a");
        Assert.Equal(1, fake.Calls);
        Assert.Equal("Page A · example.com", cache.LabelFor("https://example.com/a"));
    }

    [Fact]
    public async Task ConcurrentRequestsShareOneFetchAndRaiseChanged()
    {
        var fake = new FakeFetcher { Gate = new TaskCompletionSource(), Pages = { ["https://example.com/a"] = "A" } };
        var cache = new LinkTitleCache(fake);
        var changed = new List<string>();
        cache.Changed += changed.Add;
        var first = cache.RequestAsync("https://example.com/a");
        var second = cache.RequestAsync("https://example.com/a");
        cache.Prefetch("https://example.com/a");
        await Until(() => fake.Calls == 1);
        Assert.True(cache.Loading("https://example.com/a"));
        fake.Gate.SetResult();
        Assert.Equal("A", await first); Assert.Equal("A", await second);
        Assert.Equal(1, fake.Calls);
        Assert.Equal(new[] { "https://example.com/a" }, changed);
        Assert.False(cache.Loading("https://example.com/a"));
    }

    [Fact]
    public async Task AFailedFetchIsNotRetriedOnItsOwnButAnExplicitRequestRetries()
    {
        var fake = new FakeFetcher();
        var cache = new LinkTitleCache(fake);
        cache.Prefetch("https://example.com/x");
        await Until(() => cache.HasFailed("https://example.com/x"));
        cache.Prefetch("https://example.com/x");
        Assert.Equal(1, fake.Calls);
        fake.Pages["https://example.com/x"] = "Back up";
        Assert.Equal("Back up", await cache.RequestAsync("https://example.com/x"));
        Assert.Equal(2, fake.Calls);
        Assert.False(cache.HasFailed("https://example.com/x"));
    }

    [Fact]
    public async Task UnsafeAddressesNeverReachTheFetcher()
    {
        var fake = new FakeFetcher { Pages = { ["http://localhost/a"] = "Nope" } };
        var cache = new LinkTitleCache(fake);
        Assert.Null(await cache.RequestAsync("http://localhost/a"));
        Assert.Equal(0, fake.Calls);
    }

    [Fact]
    public async Task TitlesSurviveARestartAndAreCapped()
    {
        string? saved = null;
        var fake = new FakeFetcher();
        for (var i = 0; i < 12; i++) fake.Pages[$"https://example.com/{i}"] = "T" + i;
        var cache = new LinkTitleCache(fake, null, text => saved = text, maximum: 10);
        for (var i = 0; i < 12; i++) await cache.RequestAsync($"https://example.com/{i}");
        Assert.NotNull(saved);
        Assert.Null(cache.TitleFor("https://example.com/0"));
        Assert.Equal("T11", cache.TitleFor("https://example.com/11"));
        var again = new LinkTitleCache(new FakeFetcher(), saved);
        Assert.Equal("T11", again.TitleFor("https://example.com/11"));
        Assert.Equal("T11 · example.com", again.LabelFor("https://example.com/11"));
        Assert.Null(new LinkTitleCache(new FakeFetcher(), "{not json").TitleFor("https://example.com/11"));
    }
}
