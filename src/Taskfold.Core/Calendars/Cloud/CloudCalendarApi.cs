using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A calendar of a connected account. <see cref="Id"/> is <c>google:…</c> or <c>microsoft:…</c>, unique across accounts.</summary>
public sealed record CloudCalendarInfo(CloudProvider Provider, string RemoteId, string Title, string? Color, bool Primary, bool Writable, string? Owner = null)
{
    /// <summary>The composite id used everywhere inside Taskfold.</summary>
    public string Id => Provider.Key() + ":" + RemoteId;
}

/// <summary>One of Taskfold's own time-block events found in a calendar.</summary>
public sealed record CloudMarkedEvent(string Id, string TaskId, string Title, DateTimeOffset Start, DateTimeOffset End, DateTimeOffset? Created);

/// <summary>What to write for a time block.</summary>
public sealed record CloudEventWrite(string TaskId, string Title, DateTimeOffset Start, DateTimeOffset End);

/// <summary>The event a create call made.</summary>
public sealed record CloudCreated(string Id, DateTimeOffset? Created);

/// <summary>The calendar APIs, behind one interface. The real one is <see cref="CloudCalendarApi"/>; tests use fakes.</summary>
public interface ICloudCalendarApi
{
    /// <summary>The calendars of the account.</summary>
    Task<IReadOnlyList<CloudCalendarInfo>> ListCalendarsAsync(CloudProvider provider, string token, CancellationToken cancel);
    /// <summary>Events overlapping the window, as planner source events (Taskfold's own time blocks are left out).</summary>
    Task<IReadOnlyList<CalendarEvent>> ListEventsAsync(CloudCalendarInfo calendar, DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone, string token, CancellationToken cancel);
    /// <summary>Only the events that carry Taskfold's marker, over the window.</summary>
    Task<IReadOnlyList<CloudMarkedEvent>> ListMarkedEventsAsync(CloudProvider provider, string calendarId, DateTimeOffset from, DateTimeOffset to, string token, CancellationToken cancel);
    /// <summary>One event, or null when it is not in that calendar. Used to re-check the marker before a delete.</summary>
    Task<CloudMarkedEvent?> GetMarkedEventAsync(CloudProvider provider, string calendarId, string eventId, string token, CancellationToken cancel);
    /// <summary>Adds a time block.</summary>
    Task<CloudCreated> CreateEventAsync(CloudProvider provider, string calendarId, CloudEventWrite block, string token, CancellationToken cancel);
    /// <summary>Changes a time block.</summary>
    Task UpdateEventAsync(CloudProvider provider, string calendarId, string eventId, CloudEventWrite block, string token, CancellationToken cancel);
    /// <summary>Removes an event. Already gone is fine.</summary>
    Task DeleteEventAsync(CloudProvider provider, string calendarId, string eventId, string token, CancellationToken cancel);
    /// <summary>Creates a calendar (Outlook only: Google's events scope cannot).</summary>
    Task<CloudCalendarInfo> CreateCalendarAsync(CloudProvider provider, string title, string token, CancellationToken cancel);
}

/// <summary>
/// Google Calendar API v3 and Microsoft Graph, over <see cref="ICloudHttp"/>. Reads use the read-only scopes; the write calls need the
/// write scopes, which the person grants only when they turn time blocks on. Paging links must stay on the API host and path, so a bearer
/// token never goes anywhere else.
/// </summary>
public sealed class CloudCalendarApi(ICloudHttp http) : ICloudCalendarApi
{
    /// <summary>The most pages followed for one list.</summary>
    public const int MaxPages = 40;
    /// <summary>The most items read for one list.</summary>
    public const int MaxItems = 5000;

    static string Seg(string id) => Uri.EscapeDataString(id);
    static string Utc(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    static string GraphUtc(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture);

    // ---- Requests ----

    async Task<JsonObject?> Send(string method, string url, string token, JsonNode? body, CancellationToken cancel, IReadOnlyDictionary<string, string>? extra = null, bool allowEmpty = false)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 32768 || token.Any(char.IsControl)) throw new CloudCalendarException(CloudFailure.SignIn);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Authorization"] = "Bearer " + token };
        if (extra is not null) foreach (var (k, v) in extra) headers[k] = v;
        var response = await http.SendAsync(new CloudHttpRequest(method, url, headers, body?.ToJsonString()), cancel).ConfigureAwait(false);
        switch (response.Status)
        {
            case >= 200 and < 300: break;
            case 401: throw new CloudCalendarException(CloudFailure.SignIn);
            case 403: throw new CloudCalendarException(CloudFailure.Permission);
            case 404 or 410: throw new CloudCalendarException(CloudFailure.NotFound);
            case 429: throw new CloudCalendarException(CloudFailure.Throttled);
            default: throw new CloudCalendarException(CloudFailure.Unavailable);
        }
        if (string.IsNullOrWhiteSpace(response.Body)) return allowEmpty ? null : throw new CloudCalendarException(CloudFailure.InvalidResponse);
        try { return JsonNode.Parse(response.Body) as JsonObject ?? throw new CloudCalendarException(CloudFailure.InvalidResponse); }
        catch (System.Text.Json.JsonException) { throw new CloudCalendarException(CloudFailure.InvalidResponse); }
    }

    async Task<List<JsonObject>> Pages(CloudProvider provider, string first, string token, CancellationToken cancel, IReadOnlyDictionary<string, string>? extra = null)
    {
        var rows = new List<JsonObject>();
        var url = first;
        var firstUri = new Uri(first);
        for (var page = 0; page < MaxPages; page++)
        {
            var json = await Send("GET", url, token, null, cancel, extra).ConfigureAwait(false) ?? throw new CloudCalendarException(CloudFailure.InvalidResponse);
            if (json[provider == CloudProvider.Google ? "items" : "value"] is JsonArray items)
                foreach (var item in items)
                {
                    if (item is not JsonObject row) throw new CloudCalendarException(CloudFailure.InvalidResponse);
                    rows.Add(row);
                    if (rows.Count > MaxItems) throw new CloudCalendarException(CloudFailure.TooMany);
                }
            var next = Text(json[provider == CloudProvider.Google ? "nextPageToken" : "@odata.nextLink"]);
            if (string.IsNullOrEmpty(next)) return rows;
            if (provider == CloudProvider.Google)
            {
                var query = firstUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Where(p => !p.StartsWith("pageToken=", StringComparison.Ordinal));
                url = firstUri.GetLeftPart(UriPartial.Path) + "?" + string.Join('&', query.Append("pageToken=" + Uri.EscapeDataString(next)));
            }
            else
            {
                if (!ValidContinuation(next, firstUri, provider)) throw new CloudCalendarException(CloudFailure.InvalidResponse);
                url = next;
            }
        }
        throw new CloudCalendarException(CloudFailure.TooMany);
    }

    /// <summary>True when a server-provided paging link is https, on the API host, on the same path and carries no credentials.</summary>
    public static bool ValidContinuation(string next, Uri original, CloudProvider provider)
        => next.Length <= 16384 && Uri.TryCreate(next, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
           && string.Equals(uri.Host, provider.ApiHost(), StringComparison.OrdinalIgnoreCase) && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
           && uri.AbsolutePath == original.AbsolutePath;

    static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    static bool Flag(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    static IReadOnlyDictionary<string, string> Prefer(TimeZoneInfo zone) => new Dictionary<string, string> { ["Prefer"] = "outlook.timezone=\"" + zone.Id.Replace("\"", "") + "\"" };
    static readonly IReadOnlyDictionary<string, string> PreferUtc = new Dictionary<string, string> { ["Prefer"] = "outlook.timezone=\"UTC\"" };

    // ---- Calendars ----

    /// <inheritdoc/>
    public async Task<IReadOnlyList<CloudCalendarInfo>> ListCalendarsAsync(CloudProvider provider, string token, CancellationToken cancel)
    {
        var url = provider == CloudProvider.Google
            ? "https://www.googleapis.com/calendar/v3/users/me/calendarList?maxResults=250&showHidden=true&fields=" + Uri.EscapeDataString("items(id,summary,summaryOverride,primary,deleted,accessRole,backgroundColor),nextPageToken")
            : "https://graph.microsoft.com/v1.0/me/calendars?$top=100&$select=" + Uri.EscapeDataString("id,name,hexColor,isDefaultCalendar,canEdit,owner");
        return DecodeCalendars(provider, await Pages(provider, url, token, cancel).ConfigureAwait(false));
    }

    /// <summary>Reads the calendar list rows. Rows without a usable id are skipped; duplicates keep the first.</summary>
    public static List<CloudCalendarInfo> DecodeCalendars(CloudProvider provider, IEnumerable<JsonObject> rows)
    {
        var result = new List<CloudCalendarInfo>(); var seen = new HashSet<string>();
        foreach (var row in rows)
        {
            if (Flag(row["deleted"])) continue;
            var id = Text(row["id"]);
            if (string.IsNullOrEmpty(id) || id.Length > 4096 || id is "." or ".." || id.Any(char.IsControl) || !seen.Add(id)) continue;
            string name; bool primary, writable; string? color, owner = null;
            if (provider == CloudProvider.Google)
            {
                name = Text(row["summaryOverride"]) is { Length: > 0 } o ? o : Text(row["summary"]) ?? "";
                primary = Flag(row["primary"]);
                writable = Text(row["accessRole"]) is "owner" or "writer";
                color = Text(row["backgroundColor"]);
                owner = primary ? id : null;
            }
            else
            {
                name = Text(row["name"]) ?? "";
                primary = Flag(row["isDefaultCalendar"]);
                writable = Flag(row["canEdit"]);
                color = Text(row["hexColor"]);
                owner = row["owner"] is JsonObject ow ? Text(ow["address"]) ?? Text(ow["name"]) : null;
            }
            name = name.Trim();
            if (color is not null && !(color.Length == 7 && color[0] == '#' && color[1..].All(Uri.IsHexDigit))) color = null;
            result.Add(new CloudCalendarInfo(provider, id, name.Length == 0 ? "Calendar" : name.Length > 200 ? name[..200] : name, color, primary, writable, owner));
        }
        return result.OrderBy(c => c.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(c => c.RemoteId, StringComparer.Ordinal).ToList();
    }

    /// <summary>The label that names the connected account: the default calendar's owner (Google: its id, the address).</summary>
    public static string? AccountLabel(IEnumerable<CloudCalendarInfo> calendars)
    {
        var list = calendars.ToList();
        var primary = list.FirstOrDefault(c => c.Primary);
        if (primary is null) return null;
        return primary.Owner is { Length: > 0 } o ? o : primary.Provider == CloudProvider.Google ? primary.RemoteId : primary.Title;
    }

    /// <inheritdoc/>
    public async Task<CloudCalendarInfo> CreateCalendarAsync(CloudProvider provider, string title, string token, CancellationToken cancel)
    {
        if (provider != CloudProvider.Microsoft) throw new CloudCalendarException(CloudFailure.Permission, "Google calendars cannot be created with event access. Choose an existing calendar.");
        var json = await Send("POST", "https://graph.microsoft.com/v1.0/me/calendars", token, new JsonObject { ["name"] = title }, cancel).ConfigureAwait(false);
        return DecodeCalendars(provider, [json!]).FirstOrDefault() is { } made ? made with { Writable = true } : throw new CloudCalendarException(CloudFailure.InvalidResponse);
    }

    // ---- Events (read) ----

    /// <inheritdoc/>
    public async Task<IReadOnlyList<CalendarEvent>> ListEventsAsync(CloudCalendarInfo calendar, DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone, string token, CancellationToken cancel)
    {
        if (to <= from || to - from > TimeSpan.FromDays(800)) throw new CloudCalendarException(CloudFailure.InvalidResponse);
        string url; IReadOnlyDictionary<string, string>? extra = null;
        if (calendar.Provider == CloudProvider.Google)
            url = $"https://www.googleapis.com/calendar/v3/calendars/{Seg(calendar.RemoteId)}/events?singleEvents=true&showDeleted=false&maxResults=250&orderBy=startTime&timeMin={Uri.EscapeDataString(Utc(from))}&timeMax={Uri.EscapeDataString(Utc(to))}&fields="
                + Uri.EscapeDataString("items(id,status,transparency,visibility,summary,description,start,end,attendees(self,responseStatus)),nextPageToken");
        else
        {
            url = $"https://graph.microsoft.com/v1.0/me/calendars/{Seg(calendar.RemoteId)}/calendarView?startDateTime={Uri.EscapeDataString(Utc(from))}&endDateTime={Uri.EscapeDataString(Utc(to))}&$top=100&$select="
                + Uri.EscapeDataString("id,subject,start,end,isAllDay,isCancelled,showAs,sensitivity,responseStatus,type,bodyPreview");
            extra = Prefer(zone);
        }
        var rows = await Pages(calendar.Provider, url, token, cancel, extra).ConfigureAwait(false);
        var events = new Dictionary<string, CalendarEvent>();
        foreach (var row in rows)
            if (DecodeEvent(calendar, row, zone) is { } e && e.Start < to && e.End > from) events.TryAdd(e.Id, e);
        return events.Values.OrderBy(e => e.Start).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// One event row as a planner source event, or null when it should not count or cannot be read (a bad event never blanks a calendar).
    /// Taskfold's own time blocks are left out: the planner already knows those tasks.
    /// </summary>
    public static CalendarEvent? DecodeEvent(CloudCalendarInfo calendar, JsonObject row, TimeZoneInfo zone)
    {
        var google = calendar.Provider == CloudProvider.Google;
        var id = Text(row["id"]);
        if (string.IsNullOrEmpty(id) || id.Length > 4096 || id.Any(char.IsControl)) return null;
        if (CalendarBlocks.TaskIdIn(Text(row[google ? "description" : "bodyPreview"])) is not null) return null;
        bool cancelled, busy, declined, isPrivate;
        if (google)
        {
            cancelled = Text(row["status"]) == "cancelled";
            busy = Text(row["transparency"]) != "transparent";
            declined = row["attendees"] is JsonArray people && people.OfType<JsonObject>().Any(a => Flag(a["self"]) && Text(a["responseStatus"]) == "declined");
            isPrivate = Text(row["visibility"]) is "private" or "confidential";
        }
        else
        {
            cancelled = Flag(row["isCancelled"]) || Text(row["type"]) == "seriesMaster";
            busy = Text(row["showAs"]) != "free";
            declined = row["responseStatus"] is JsonObject rs && Text(rs["response"]) == "declined";
            isPrivate = Text(row["sensitivity"]) is "private" or "confidential" or "personal";
        }
        if (!Boundary(row["start"], google, zone, out var start, out var allDay) || !Boundary(row["end"], google, zone, out var end, out var endAllDay) || allDay != endAllDay || end <= start) return null;
        var title = (Text(row[google ? "summary" : "subject"]) ?? "").Trim();
        return new CalendarEvent(calendar.Id + ":" + Seg(id) + ":" + start.UtcTicks.ToString(CultureInfo.InvariantCulture), calendar.Id, calendar.Title,
            title.Length > 500 ? title[..500] : title, start, end, allDay, calendar.Color, busy, isPrivate, cancelled, declined);
    }

    static bool Boundary(JsonNode? node, bool google, TimeZoneInfo zone, out DateTimeOffset instant, out bool allDay)
    {
        instant = default; allDay = false;
        if (node is not JsonObject o) return false;
        if (google && Text(o["date"]) is { Length: > 0 } date)
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return false;
            instant = PlannerClock.StartOfDay(day, zone); allDay = true; return true;
        }
        var text = Text(o["dateTime"]);
        if (string.IsNullOrEmpty(text)) return false;
        if (google) return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out instant);
        // Graph: a wall-clock time in the zone named beside it (we asked for the device zone, or UTC for marked reads).
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var wall)) return false;
        if (wall.Kind == DateTimeKind.Utc) { instant = new DateTimeOffset(wall); return true; }
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        var named = Text(o["timeZone"]);
        var source = named is "UTC" or "Etc/UTC" ? TimeZoneInfo.Utc : TryZone(named) ?? zone;
        if (source.IsInvalidTime(wall)) wall = wall.AddHours(1);
        instant = new DateTimeOffset(wall, source.GetUtcOffset(wall));
        return true;
    }

    static TimeZoneInfo? TryZone(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { return null; }
    }

    // ---- Time blocks (read and write) ----

    static string MarkedFields(CloudProvider p) => p == CloudProvider.Google
        ? Uri.EscapeDataString("items(id,status,summary,description,start,end,created),nextPageToken")
        : Uri.EscapeDataString("id,subject,start,end,bodyPreview,createdDateTime");

    /// <inheritdoc/>
    public async Task<IReadOnlyList<CloudMarkedEvent>> ListMarkedEventsAsync(CloudProvider provider, string calendarId, DateTimeOffset from, DateTimeOffset to, string token, CancellationToken cancel)
    {
        var url = provider == CloudProvider.Google
            ? $"https://www.googleapis.com/calendar/v3/calendars/{Seg(calendarId)}/events?singleEvents=true&showDeleted=false&maxResults=250&timeMin={Uri.EscapeDataString(Utc(from))}&timeMax={Uri.EscapeDataString(Utc(to))}&fields={MarkedFields(provider)}"
            : $"https://graph.microsoft.com/v1.0/me/calendars/{Seg(calendarId)}/calendarView?startDateTime={Uri.EscapeDataString(Utc(from))}&endDateTime={Uri.EscapeDataString(Utc(to))}&$top=100&$select={MarkedFields(provider)}";
        var rows = await Pages(provider, url, token, cancel, provider == CloudProvider.Microsoft ? PreferUtc : null).ConfigureAwait(false);
        return rows.Select(r => DecodeMarked(provider, r)).OfType<CloudMarkedEvent>().ToList();
    }

    /// <summary>An event row that carries Taskfold's marker, or null.</summary>
    public static CloudMarkedEvent? DecodeMarked(CloudProvider provider, JsonObject row)
    {
        var google = provider == CloudProvider.Google;
        var id = Text(row["id"]);
        if (string.IsNullOrEmpty(id) || id.Length > 4096 || id.Any(char.IsControl) || Text(row["status"]) == "cancelled") return null;
        if (CalendarBlocks.TaskIdIn(Text(row[google ? "description" : "bodyPreview"])) is not { } taskId) return null;
        if (!Boundary(row["start"], google, TimeZoneInfo.Utc, out var start, out var a) || !Boundary(row["end"], google, TimeZoneInfo.Utc, out var end, out var b) || a || b || end <= start) return null;
        DateTimeOffset? created = DateTimeOffset.TryParse(Text(row[google ? "created" : "createdDateTime"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var c) ? c : null;
        return new CloudMarkedEvent(id, taskId, (Text(row[google ? "summary" : "subject"]) ?? "").Trim(), start, end, created);
    }

    /// <inheritdoc/>
    public async Task<CloudMarkedEvent?> GetMarkedEventAsync(CloudProvider provider, string calendarId, string eventId, string token, CancellationToken cancel)
    {
        var url = provider == CloudProvider.Google
            ? $"https://www.googleapis.com/calendar/v3/calendars/{Seg(calendarId)}/events/{Seg(eventId)}?fields={Uri.EscapeDataString("id,status,summary,description,start,end,created")}"
            : $"https://graph.microsoft.com/v1.0/me/calendars/{Seg(calendarId)}/events/{Seg(eventId)}?$select={MarkedFields(provider)}";
        try { return DecodeMarked(provider, await Send("GET", url, token, null, cancel, provider == CloudProvider.Microsoft ? PreferUtc : null).ConfigureAwait(false) ?? new JsonObject()); }
        catch (CloudCalendarException e) when (e.Kind == CloudFailure.NotFound) { return null; }
    }

    static JsonObject Payload(CloudProvider provider, CloudEventWrite block, bool creating)
    {
        var title = block.Title.Length > 500 ? block.Title[..500] : block.Title;
        var marker = CalendarBlocks.Marker(block.TaskId);
        if (provider == CloudProvider.Google)
        {
            var o = new JsonObject
            {
                ["summary"] = title, ["description"] = marker,
                ["start"] = new JsonObject { ["dateTime"] = Utc(block.Start), ["timeZone"] = "UTC" },
                ["end"] = new JsonObject { ["dateTime"] = Utc(block.End), ["timeZone"] = "UTC" },
            };
            if (creating) { o["reminders"] = new JsonObject { ["useDefault"] = false }; o["transparency"] = "opaque"; o["extendedProperties"] = new JsonObject { ["private"] = new JsonObject { ["taskfoldTask"] = block.TaskId } }; }
            return o;
        }
        var g = new JsonObject
        {
            ["subject"] = title, ["body"] = new JsonObject { ["contentType"] = "text", ["content"] = marker },
            ["start"] = new JsonObject { ["dateTime"] = GraphUtc(block.Start), ["timeZone"] = "UTC" },
            ["end"] = new JsonObject { ["dateTime"] = GraphUtc(block.End), ["timeZone"] = "UTC" },
        };
        if (creating) { g["isReminderOn"] = false; g["showAs"] = "busy"; }
        return g;
    }

    /// <inheritdoc/>
    public async Task<CloudCreated> CreateEventAsync(CloudProvider provider, string calendarId, CloudEventWrite block, string token, CancellationToken cancel)
    {
        var url = provider == CloudProvider.Google
            ? $"https://www.googleapis.com/calendar/v3/calendars/{Seg(calendarId)}/events"
            : $"https://graph.microsoft.com/v1.0/me/calendars/{Seg(calendarId)}/events";
        var json = await Send("POST", url, token, Payload(provider, block, true), cancel).ConfigureAwait(false);
        var id = Text(json?["id"]);
        if (string.IsNullOrEmpty(id)) throw new CloudCalendarException(CloudFailure.InvalidResponse);
        DateTimeOffset? created = DateTimeOffset.TryParse(Text(json![provider == CloudProvider.Google ? "created" : "createdDateTime"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var c) ? c : null;
        return new CloudCreated(id, created);
    }

    /// <inheritdoc/>
    public async Task UpdateEventAsync(CloudProvider provider, string calendarId, string eventId, CloudEventWrite block, string token, CancellationToken cancel)
    {
        var url = provider == CloudProvider.Google
            ? $"https://www.googleapis.com/calendar/v3/calendars/{Seg(calendarId)}/events/{Seg(eventId)}"
            : $"https://graph.microsoft.com/v1.0/me/calendars/{Seg(calendarId)}/events/{Seg(eventId)}";
        await Send("PATCH", url, token, Payload(provider, block, false), cancel).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task DeleteEventAsync(CloudProvider provider, string calendarId, string eventId, string token, CancellationToken cancel)
    {
        var url = provider == CloudProvider.Google
            ? $"https://www.googleapis.com/calendar/v3/calendars/{Seg(calendarId)}/events/{Seg(eventId)}"
            : $"https://graph.microsoft.com/v1.0/me/calendars/{Seg(calendarId)}/events/{Seg(eventId)}";
        try { await Send("DELETE", url, token, null, cancel, allowEmpty: true).ConfigureAwait(false); }
        catch (CloudCalendarException e) when (e.Kind == CloudFailure.NotFound) { }
    }
}
