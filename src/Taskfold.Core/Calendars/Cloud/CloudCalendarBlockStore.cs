namespace Taskfold.Core;

/// <summary>
/// <see cref="ICalendarBlockStore"/> over Google Calendar and Microsoft Graph. Writes only events that carry Taskfold's marker, inside the
/// chosen calendar: before a delete the event is read again and the marker checked.
/// </summary>
public sealed class CloudCalendarBlockStore(CloudAccounts accounts, ICloudCalendarApi api) : ICalendarBlockStore
{
    /// <summary>The span "remove all" looks through (a year either way).</summary>
    public static readonly TimeSpan RemoveSpan = TimeSpan.FromDays(366);

    static (CloudProvider Provider, string Remote) Split(string id)
    {
        var at = id.IndexOf(':');
        if (at <= 0 || CloudProviders.FromKey(id[..at]) is not { } p) throw BlockFailure.Unavailable();
        return (p, id[(at + 1)..]);
    }

    static CloudProvider Provider(string key) => CloudProviders.FromKey(key) ?? throw BlockFailure.AccessNeeded();

    /// <inheritdoc/>
    public Task<BlockAccess> AccessAsync(string provider, CancellationToken cancel = default)
    {
        var account = accounts.Account(Provider(provider));
        return Task.FromResult(account is null ? BlockAccess.NotConnected : account.WriteAccess ? BlockAccess.Full : BlockAccess.ReadOnly);
    }

    /// <inheritdoc/>
    public async Task<bool> RequestWriteAccessAsync(string provider, CancellationToken cancel = default)
        => (await accounts.ConnectAsync(Provider(provider), true, cancel).ConfigureAwait(false)).WriteAccess;

    /// <inheritdoc/>
    public async Task<IReadOnlyList<BlockCalendar>> WritableCalendarsAsync(CancellationToken cancel = default)
    {
        var result = new List<BlockCalendar>();
        foreach (var account in accounts.Connected.Where(a => a.WriteAccess && !a.NeedsReconnect))
        {
            var p = account.Provider;
            var list = await accounts.WithTokenAsync(p, t => api.ListCalendarsAsync(p, t, cancel), cancel).ConfigureAwait(false);
            result.AddRange(list.Where(c => c.Writable).Select(c => new BlockCalendar(c.Id, c.Title, account.Label)));
        }
        return result;
    }

    /// <inheritdoc/>
    public async Task<BlockCalendar> ResolveCalendarAsync(string preferredId, CancellationToken cancel = default)
    {
        var (p, remote) = Split(preferredId);
        var account = accounts.Account(p);
        if (account is null || !account.WriteAccess) throw BlockFailure.AccessNeeded();
        var list = await accounts.WithTokenAsync(p, t => api.ListCalendarsAsync(p, t, cancel), cancel).ConfigureAwait(false);
        if (remote.Length > 0)
        {
            var chosen = list.FirstOrDefault(c => c.RemoteId == remote);
            return chosen is { Writable: true } ? new BlockCalendar(chosen.Id, chosen.Title, account.Label) : throw BlockFailure.Unavailable();
        }
        var named = list.FirstOrDefault(c => c.Writable && c.Title == CalendarBlocks.CalendarTitle);
        if (named is not null) return new BlockCalendar(named.Id, named.Title, account.Label);
        if (p != CloudProvider.Microsoft) throw BlockFailure.CannotCreate();
        var made = await accounts.WithTokenAsync(p, t => api.CreateCalendarAsync(p, CalendarBlocks.CalendarTitle, t, cancel), cancel).ConfigureAwait(false);
        return new BlockCalendar(made.Id, made.Title, account.Label);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MarkedEvent>> MarkedEventsAsync(string calendarId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancel = default)
    {
        var (p, remote) = Split(calendarId);
        if (remote.Length == 0) throw BlockFailure.Unavailable();
        var events = await accounts.WithTokenAsync(p, t => api.ListMarkedEventsAsync(p, remote, from, to, t, cancel), cancel).ConfigureAwait(false);
        return events.Select(e => new MarkedEvent(e.Id, e.TaskId, e.Title, e.Start, e.End, e.Created)).ToList();
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, string>> ApplyAsync(BlockPlan plan, string calendarId, CancellationToken cancel = default)
    {
        var (p, remote) = Split(calendarId);
        if (remote.Length == 0) throw BlockFailure.Unavailable();
        var created = new Dictionary<string, string>();
        foreach (var identifier in plan.Deletes)
        {
            // Never delete what is not ours: read it again, in this calendar, and check the marker.
            if (await accounts.WithTokenAsync(p, t => api.GetMarkedEventAsync(p, remote, identifier, t, cancel), cancel).ConfigureAwait(false) is null) continue;
            await accounts.WithTokenAsync(p, async t => { await api.DeleteEventAsync(p, remote, identifier, t, cancel).ConfigureAwait(false); return 0; }, cancel).ConfigureAwait(false);
        }
        foreach (var update in plan.Updates)
        {
            var block = update.Block;
            await accounts.WithTokenAsync(p, async t => { await api.UpdateEventAsync(p, remote, update.Identifier, new CloudEventWrite(block.TaskId, block.Title, block.Start, block.End), t, cancel).ConfigureAwait(false); return 0; }, cancel).ConfigureAwait(false);
        }
        foreach (var block in plan.Creates)
        {
            var made = await accounts.WithTokenAsync(p, t => api.CreateEventAsync(p, remote, new CloudEventWrite(block.TaskId, block.Title, block.Start, block.End), t, cancel), cancel).ConfigureAwait(false);
            created[block.TaskId] = made.Id;
        }
        return created;
    }

    /// <inheritdoc/>
    public async Task<int> RemoveAllAsync(string calendarId, CancellationToken cancel = default)
    {
        var (p, remote) = Split(calendarId);
        if (remote.Length == 0) return 0;
        var now = DateTimeOffset.UtcNow;
        var events = await accounts.WithTokenAsync(p, t => api.ListMarkedEventsAsync(p, remote, now - RemoveSpan, now + RemoveSpan, t, cancel), cancel).ConfigureAwait(false);
        foreach (var e in events)
            await accounts.WithTokenAsync(p, async t => { await api.DeleteEventAsync(p, remote, e.Id, t, cancel).ConfigureAwait(false); return 0; }, cancel).ConfigureAwait(false);
        return events.Count;
    }
}
