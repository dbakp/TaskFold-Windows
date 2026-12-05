using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class TaskNotePreviewReadTests
{
    static NotePreviewContext Context(string account = "A", Guid? generation = null, Guid? session = null, Guid? access = null)
        => new(account, generation ?? Guid.NewGuid(), session ?? Guid.NewGuid(), access ?? Guid.NewGuid());

    static string Expected(string text, bool full)
        => full ? NoteText.TrimWhitespaceAndNewlines(NoteMarkup.PlainText(text, true)) : NoteMarkup.Summary(text, true);

    [Fact]
    public void CompactAndAccessibilityTextMatchExistingFormattingAndDestinations()
    {
        var cache = new TaskNotePreviewReadCache(); var c = Context();
        var examples = new[] { "", " \n\t ", "\n# Review\n\n**Approve** the [brief](https://example.invalid/brief).\n", "  Café 👨‍👩‍👧‍👦\r\nSecond line ", "```swift\nlet task = 1\n```", string.Concat(Enumerable.Repeat("Long **note** with https://example.invalid/section\n", 100)), "![unsupported](file:///private)\nKeep exact <tag> text" };
        for (int n = 0; n < examples.Length; n++)
            foreach (var full in new[] { false, true })
                Assert.Equal(Expected(examples[n], full), cache.Read(examples[n], n.ToString(), full, c));
        Assert.Contains("https://example.invalid/brief", cache.Read(examples[2], "2", true, c));
    }

    [Fact]
    public void RedrawsReuseOneResultAndChangedSameIdReadsFreshText()
    {
        var cache = new TaskNotePreviewReadCache(); var c = Context(); var source = string.Concat(Enumerable.Repeat("**Prepare** the workshop.\n", 30));
        var first = cache.Read(source, "task", false, c);
        for (int i = 0; i < 100; i++) Assert.Equal(first, cache.Read(source, "task", false, c));
        Assert.Equal(1, cache.ComputationCount);
        Assert.Equal("New note", cache.Read("New note", "task", false, c));
        Assert.Equal(2, cache.ComputationCount);
        Assert.Equal("", cache.Read("", "task", false, c)); Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void ModesDoNotReplaceFullAccessibilityTextWithCompactSummary()
    {
        var cache = new TaskNotePreviewReadCache(); var c = Context(); var source = string.Concat(Enumerable.Repeat("Readable full note. ", 100));
        var compact = cache.Read(source, "task", false, c); var full = cache.Read(source, "task", true, c);
        Assert.EndsWith("…", compact); Assert.Equal(source.Trim(), full); Assert.True(full.Length > compact.Length);
        cache.Read(source, "task", false, c); cache.Read(source, "task", true, c);
        Assert.Equal(2, cache.ComputationCount); Assert.Equal(2, cache.Count);
    }

    [Fact]
    public void CanonicalUnicodeAndEqualLengthReplacementsRemainExact()
    {
        var cache = new TaskNotePreviewReadCache(); var c = Context();
        foreach (var (a, b) in new[] { ("Café", "Café"), ("abcdefghi", "abcxyzghi"), (new string('a', 1000), new string('b', 1000)) })
        {
            int before = cache.ComputationCount;
            Assert.Equal(a, cache.Read(a, "task", true, c));
            Assert.Equal(b, cache.Read(b, "task", true, c));
            Assert.Equal(before + 2, cache.ComputationCount);
        }
    }

    [Fact]
    public void EqualTextFromIndependentStorageIsSafeToReuse()
    {
        var cache = new TaskNotePreviewReadCache(); var c = Context(); var a = string.Concat(Enumerable.Repeat("Note **content** café. ", 30));
        var b = new string(a.ToCharArray());
        var first = cache.Read(a, "task", false, c);
        Assert.Equal(first, cache.Read(b, "task", false, c)); Assert.Equal(1, cache.ComputationCount);
    }

    [Fact]
    public void AccountGenerationSessionAndAccessChangesClearOldEntries()
    {
        var cache = new TaskNotePreviewReadCache(); var c = Context(); var source = "Private **preview**";
        var scopes = new[] { c, Context("B", c.Generation, c.Session, c.Access), Context(generation: Guid.NewGuid(), session: c.Session, access: c.Access), Context(generation: c.Generation, session: Guid.NewGuid(), access: c.Access), Context(generation: c.Generation, session: c.Session, access: Guid.NewGuid()) };
        foreach (var scope in scopes) { cache.Read(source, "task", false, scope); Assert.Equal(1, cache.Count); }
        Assert.Equal(5, cache.ComputationCount); cache.Clear(); Assert.Equal(0, cache.Count); Assert.Equal(0, cache.RetainedTextBytes);
    }

    [Fact]
    public void EntryAndTextByteLimitsEvictLeastRecentlyReadText()
    {
        var cache = new TaskNotePreviewReadCache(2, 12); var c = Context();
        cache.Read("one", "A", false, c); cache.Read("two", "B", false, c); cache.Read("one", "A", false, c);
        cache.Read("six", "C", false, c); Assert.Equal(2, cache.Count); Assert.Equal(12, cache.RetainedTextBytes);
        cache.Read("one", "A", false, c); Assert.Equal(3, cache.ComputationCount);
        cache.Read("two", "B", false, c); Assert.Equal(4, cache.ComputationCount);
        Assert.Equal("A note too large", cache.Read("A note too large", "large", true, c)); Assert.Equal(2, cache.Count); Assert.Equal(12, cache.RetainedTextBytes);
    }

    [Fact]
    public void DisabledCachePreservesResultsWithoutRetainingText()
    {
        var cache = new TaskNotePreviewReadCache(0); var c = Context();
        for (int i = 0; i < 2; i++) Assert.Equal("Text", cache.Read("Text", "task", false, c));
        Assert.Equal(2, cache.ComputationCount); Assert.Equal(0, cache.Count); Assert.Equal(0, cache.RetainedTextBytes);
    }

    [Fact]
    public async Task BackgroundFullReadingPreservesCompleteTextAndCompactCache()
    {
        var cache = new TaskNotePreviewReadCache(); var c = Context();
        var source = "# Workshop\r\n" + string.Concat(Enumerable.Repeat("Review **contrast** and [the brief](https://example.invalid/brief).\n", 300));
        var request = new NotePreviewRequest("task", new NoteSource(source), c);
        var compact = cache.Read(source, "task", false, c);
        var result = await cache.LoadAsync(request);
        Assert.Equal(Expected(source, true), result);
        Assert.True(result.Length > 10_000); Assert.Contains("https://example.invalid/brief", result);
        Assert.Equal(result, await cache.LoadAsync(request));
        Assert.Equal(compact, cache.Read(source, "task", false, c));
        Assert.Equal(2, cache.ComputationCount); Assert.Equal(2, cache.Count);
    }

    [Fact]
    public async Task BackgroundReadingKeepsExactUnicodeReplacementsAndFallbacks()
    {
        var cache = new TaskNotePreviewReadCache(); var c = Context();
        foreach (var source in new[] { "[Café](https://example.invalid/Café)", "[Café](https://example.invalid/Café)", "![literal](file:///private)", "  \r\n ", string.Concat(Enumerable.Repeat("**word** ", 60_000)) })
        {
            var result = await cache.LoadAsync(new NotePreviewRequest("same", new NoteSource(source), c));
            Assert.Equal(Expected(source, true), result);
        }
        Assert.Equal(5, cache.ComputationCount);
    }

    [Fact]
    public async Task BackgroundReadingHonorsEntryAndByteBudgets()
    {
        var cache = new TaskNotePreviewReadCache(2, 12); var c = Context();
        foreach (var (id, source) in new[] { ("A", "one"), ("B", "two"), ("A", "one"), ("C", "six") })
            Assert.Equal(source, await cache.LoadAsync(new NotePreviewRequest(id, new NoteSource(source), c)));
        Assert.Equal(2, cache.Count); Assert.Equal(12, cache.RetainedTextBytes); Assert.Equal(3, cache.ComputationCount);
        var large = "An uncached full note";
        Assert.Equal(large, await cache.LoadAsync(new NotePreviewRequest("large", new NoteSource(large), c)));
        Assert.Equal(2, cache.Count); Assert.Equal(12, cache.RetainedTextBytes);
    }

    [Fact]
    public async Task EmptyBackgroundReadingReleasesThePreviousFullText()
    {
        var cache = new TaskNotePreviewReadCache(); var c = Context();
        await cache.LoadAsync(new NotePreviewRequest("task", new NoteSource("Private full note"), c));
        Assert.Equal(1, cache.Count); Assert.True(cache.RetainedTextBytes > 0);
        Assert.Equal("", await cache.LoadAsync(new NotePreviewRequest("task", new NoteSource(""), c)));
        Assert.Equal(0, cache.Count); Assert.Equal(0, cache.RetainedTextBytes); Assert.Equal(1, cache.ComputationCount);
    }

    [Fact]
    public async Task CancellationBeforeBackgroundReadingDoesNotStartOrRetainWork()
    {
        var cache = new TaskNotePreviewReadCache(); var c = Context();
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.LoadAsync(new NotePreviewRequest("task", new NoteSource("Private text"), c), cts.Token));
        Assert.Equal(0, cache.ComputationCount); Assert.Equal(0, cache.Count);
    }

    /// <summary>Ignores cancellation until released, like an in-progress parse; the cache must fence the result itself.</summary>
    sealed class Gate
    {
        readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource<string> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string> Read(string source, CancellationToken _) { started.TrySetResult(); return release.Task; }
        public Task WaitUntilStarted() => started.Task;
        public void Release(string text) => release.TrySetResult(text);
    }

    [Fact]
    public async Task CancelledRowCannotPublishOrRetainLateBackgroundResult()
    {
        var gate = new Gate(); var cache = new TaskNotePreviewReadCache(prepare: gate.Read); var c = Context();
        using var cts = new CancellationTokenSource();
        var job = cache.LoadAsync(new NotePreviewRequest("task", new NoteSource("Private text"), c), cts.Token);
        await gate.WaitUntilStarted(); cts.Cancel(); gate.Release("Late private text");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job);
        Assert.Equal(0, cache.Count); Assert.Equal(0, cache.RetainedTextBytes);
    }

    [Fact]
    public async Task BoundaryChangesRefuseLateReadingAndPreserveCurrentCache()
    {
        var c = Context();
        var scopes = new[] { Context("B", c.Generation, c.Session, c.Access), Context(generation: Guid.NewGuid(), session: c.Session, access: c.Access), Context(generation: c.Generation, session: Guid.NewGuid(), access: c.Access), Context(generation: c.Generation, session: c.Session, access: Guid.NewGuid()), c with { Revision = Guid.NewGuid() } };
        foreach (var next in scopes)
        {
            var gate = new Gate(); var cache = new TaskNotePreviewReadCache(prepare: gate.Read);
            var job = cache.LoadAsync(new NotePreviewRequest("same", new NoteSource("Old private text"), c));
            await gate.WaitUntilStarted();
            Assert.Equal("New current text", cache.Read("New current text", "same", false, next));
            gate.Release("Old private result");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job);
            Assert.Equal(1, cache.Count); Assert.Equal("New current text", cache.Read("New current text", "same", false, next));
            Assert.Equal(2, cache.ComputationCount);
        }
    }

    [Fact]
    public async Task ExplicitInvalidationRefusesLateReadingThenAllowsFreshPreparation()
    {
        var gate = new Gate(); var cache = new TaskNotePreviewReadCache(prepare: gate.Read); var c = Context();
        var request = new NotePreviewRequest("task", new NoteSource("Same source"), c);
        var first = cache.LoadAsync(request);
        await gate.WaitUntilStarted(); cache.Clear(); gate.Release("Late result");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(0, cache.Count);
        var fresh = new TaskNotePreviewReadCache(); // default preparation, the gated one is spent
        Assert.Equal("Same source", await fresh.LoadAsync(request)); Assert.Equal(1, fresh.Count);
    }
}
