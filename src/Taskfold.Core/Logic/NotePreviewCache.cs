namespace Taskfold.Core;

/// <summary>Scope of cached note previews; any difference clears the cache (account, generation, session, access, revision).</summary>
public readonly record struct NotePreviewContext(string Account, Guid Generation, Guid Session, Guid Access, Guid? Revision = null);

/// <summary>A cold full-text read request.</summary>
public readonly record struct NotePreviewRequest(string Id, NoteSource Source, NotePreviewContext Context);

/// <summary>
/// Reuses display text only. Source/result UTF-8 bytes are bounded in memory (least recently read entry evicted);
/// no preview is ever used to save a note or authorize access to its task. Not thread-safe: use from one
/// (UI) thread like the Swift main-actor original; <see cref="LoadAsync"/> prepares off-thread but publishes on the caller.
/// </summary>
public sealed class TaskNotePreviewReadCache
{
    readonly record struct Key(string Id, bool FullText);
    sealed class Entry { public string Source = ""; public string Result = ""; public int Bytes; public ulong Used; }

    readonly Dictionary<Key, Entry> entries = new();
    readonly int maximumEntries, maximumTextBytes;
    readonly Func<string, CancellationToken, Task<string>> prepare;
    NotePreviewContext? context;
    ulong clock;
    Guid epoch = Guid.NewGuid();

    /// <summary>Bytes of source plus result text currently retained.</summary>
    public int RetainedTextBytes { get; private set; }
    /// <summary>Number of computations performed (for tests and diagnostics).</summary>
    public int ComputationCount { get; private set; }
    /// <summary>Number of retained entries.</summary>
    public int Count => entries.Count;

    /// <summary>Creates a cache; <paramref name="prepare"/> replaces the default background plain-text reader.</summary>
    public TaskNotePreviewReadCache(int maximumEntries = 128, int maximumTextBytes = 8 * 1024 * 1024, Func<string, CancellationToken, Task<string>>? prepare = null)
    {
        this.maximumEntries = Math.Max(0, maximumEntries);
        this.maximumTextBytes = Math.Max(0, maximumTextBytes);
        this.prepare = prepare ?? ((source, ct) => Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var result = NoteText.TrimWhitespaceAndNewlines(NoteMarkup.PlainText(source, true));
            ct.ThrowIfCancellationRequested();
            return result;
        }, ct));
    }

    /// <summary>Drops every entry and invalidates in-flight loads.</summary>
    public void Clear()
    {
        epoch = Guid.NewGuid();
        context = null; entries.Clear(); RetainedTextBytes = 0; clock = 0;
    }

    /// <summary>Synchronous compact (<paramref name="fullText"/> false: summary) or full readable text of a note, cached by row id.</summary>
    public string Read(string source, string id, bool fullText, NotePreviewContext next)
    {
        if (context != next) { Clear(); context = next; }
        var key = new Key(id, fullText); clock++;
        if (entries.TryGetValue(key, out var entry) && string.Equals(source, entry.Source, StringComparison.Ordinal))
        {
            entry.Used = clock; return entry.Result;
        }
        Remove(key);
        if (source.Length == 0) return "";
        ComputationCount++;
        var result = fullText ? NoteText.TrimWhitespaceAndNewlines(NoteMarkup.PlainText(source, true)) : NoteMarkup.Summary(source, true);
        Retain(result, source, key);
        return result;
    }

    /// <summary>
    /// Full readable text prepared off-thread. A cancelled token, a changed boundary or <see cref="Clear"/>
    /// during preparation throws <see cref="OperationCanceledException"/> and retains nothing.
    /// </summary>
    public async Task<string> LoadAsync(NotePreviewRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context != request.Context) { Clear(); context = request.Context; }
        var key = new Key(request.Id, true);
        clock++;
        if (entries.TryGetValue(key, out var entry) && string.Equals(request.Source.Text, entry.Source, StringComparison.Ordinal))
        {
            entry.Used = clock; return entry.Result;
        }
        Remove(key);
        if (request.Source.Text.Length == 0) return "";
        var captured = epoch;
        ComputationCount++;
        var result = await prepare(request.Source.Text, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (epoch != captured || context != request.Context) throw new OperationCanceledException();
        Retain(result, request.Source.Text, key);
        return result;
    }

    void Remove(Key key)
    {
        if (entries.Remove(key, out var old)) RetainedTextBytes -= old.Bytes;
    }

    void Retain(string result, string source, Key key)
    {
        Remove(key);
        int bytes = NoteText.Utf8(source) + NoteText.Utf8(result);
        if (maximumEntries > 0 && bytes <= maximumTextBytes)
        {
            while (entries.Count >= maximumEntries || RetainedTextBytes + bytes > maximumTextBytes)
            {
                if (entries.Count == 0) break;
                var oldest = entries.MinBy(kv => kv.Value.Used).Key;
                Remove(oldest);
            }
            entries[key] = new Entry { Source = source, Result = result, Bytes = bytes, Used = clock };
            RetainedTextBytes += bytes;
        }
    }
}
