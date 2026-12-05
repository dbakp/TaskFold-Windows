using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Taskfold.Core;

/// <summary>How a fetch ended.</summary>
public enum IcsFetchOutcome { Updated, NotModified, Failed }

/// <summary>The result of reading a subscription. <see cref="Problem"/> is a plain sentence that never contains the address.</summary>
public sealed record IcsFetchResult(IcsFetchOutcome Outcome, string? Text = null, string? ETag = null, string? LastModified = null, string? Problem = null);

/// <summary>Reads a subscription's iCalendar text. Tests and previews use a fake; the app uses <see cref="IcsFetcher"/>.</summary>
public interface IIcsFetcher
{
    /// <summary>Fetches the calendar, sending the validators from the last successful fetch so an unchanged calendar costs almost nothing.</summary>
    Task<IcsFetchResult> FetchAsync(CalendarSubscription subscription, string? etag, string? lastModified, CancellationToken cancel);
}

/// <summary>
/// The real fetcher: HTTP(S) with <c>If-None-Match</c> / <c>If-Modified-Since</c>, a size limit and a timeout, or a local file.
/// Addresses are never written to a log or to a message.
/// </summary>
public sealed class IcsFetcher : IIcsFetcher
{
    /// <summary>The largest calendar read (bytes).</summary>
    public const int MaxBytes = 10 * 1024 * 1024;

    readonly HttpClient http;

    /// <summary>Creates a fetcher; <paramref name="handler"/> lets a test supply a fake transport.</summary>
    public IcsFetcher(HttpMessageHandler? handler = null)
    {
        http = handler is null ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5, AutomaticDecompression = DecompressionMethods.All }) : new HttpClient(handler);
        http.Timeout = TimeSpan.FromSeconds(30);
    }

    /// <inheritdoc/>
    public async Task<IcsFetchResult> FetchAsync(CalendarSubscription subscription, string? etag, string? lastModified, CancellationToken cancel)
    {
        try { return subscription.IsWeb ? await Web(subscription, etag, lastModified, cancel).ConfigureAwait(false) : await File(subscription, cancel).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException or UriFormatException or ArgumentException or NotSupportedException)
        {
            return new IcsFetchResult(IcsFetchOutcome.Failed, Problem: subscription.IsWeb ? "The calendar could not be reached." : "The file could not be read.");
        }
    }

    async Task<IcsFetchResult> Web(CalendarSubscription subscription, string? etag, string? lastModified, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, subscription.Location);
        request.Headers.Accept.ParseAdd("text/calendar, text/plain;q=0.8, */*;q=0.5");
        request.Headers.UserAgent.ParseAdd("Taskfold");
        if (!string.IsNullOrEmpty(etag)) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        if (!string.IsNullOrEmpty(lastModified)) request.Headers.TryAddWithoutValidation("If-Modified-Since", lastModified);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotModified) return new IcsFetchResult(IcsFetchOutcome.NotModified, ETag: etag, LastModified: lastModified);
        if (!response.IsSuccessStatusCode)
            return new IcsFetchResult(IcsFetchOutcome.Failed, Problem: response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                ? "The calendar address no longer works. Subscribe again with a new address."
                : "The calendar could not be reached.");
        if (response.Content.Headers.ContentLength is > MaxBytes) return new IcsFetchResult(IcsFetchOutcome.Failed, Problem: "The calendar is too large.");
        var bytes = await Read(await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false), cancel).ConfigureAwait(false);
        if (bytes is null) return new IcsFetchResult(IcsFetchOutcome.Failed, Problem: "The calendar is too large.");
        var text = Decode(bytes);
        if (!Looks(text)) return new IcsFetchResult(IcsFetchOutcome.Failed, Problem: "That address did not return a calendar.");
        var tag = response.Headers.ETag?.ToString();
        var modified = response.Content.Headers.LastModified is { } m ? m.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : null;
        return new IcsFetchResult(IcsFetchOutcome.Updated, text, tag, modified);
    }

    static async Task<IcsFetchResult> File(CalendarSubscription subscription, CancellationToken cancel)
    {
        var info = new FileInfo(subscription.Location);
        if (!info.Exists) return new IcsFetchResult(IcsFetchOutcome.Failed, Problem: "The file could not be found.");
        if (info.Length > MaxBytes) return new IcsFetchResult(IcsFetchOutcome.Failed, Problem: "The calendar is too large.");
        var text = Decode(await System.IO.File.ReadAllBytesAsync(subscription.Location, cancel).ConfigureAwait(false));
        return Looks(text) ? new IcsFetchResult(IcsFetchOutcome.Updated, text) : new IcsFetchResult(IcsFetchOutcome.Failed, Problem: "That file is not a calendar.");
    }

    static async Task<byte[]?> Read(Stream stream, CancellationToken cancel)
    {
        await using var _ = stream.ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancel).ConfigureAwait(false)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxBytes) return null;
        }
        return buffer.ToArray();
    }

    static string Decode(byte[] bytes)
    {
        var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        return Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
    }

    static bool Looks(string text) => text.Contains("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase);
}
