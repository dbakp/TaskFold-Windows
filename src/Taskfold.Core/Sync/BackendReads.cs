using System.Text.Json.Nodes;

namespace Taskfold.Core;

public sealed partial class Backend
{
    /// <summary>Rows per page of a whole-table read.</summary>
    public const int PageSize = 500;
    /// <summary>Hard cap on rows read from one table.</summary>
    public const int MaximumRowsPerTable = 100_000;
    /// <summary>How many times a read restarts when the access boundary changes underneath it.</summary>
    public const int MaximumBoundaryAttempts = 3;

    /// <summary>
    /// Tables read on every sync. The activity ledgers and the other optional history tables are not read by this client.
    /// </summary>
    public static readonly IReadOnlyList<string> WorkspaceTables =
    [
        "projects", "sections", "labels", "tasks", "profiles", "project_collaborators", "saved_views",
        "favorites", "view_preferences", "view_orders", "project_templates", "reminder_preferences", "focus_sessions",
    ];

    /// <summary>Read after the required tables; a failure keeps whatever rows are already held.</summary>
    public static readonly IReadOnlyList<string> OptionalWorkspaceTables = ["task_dependencies"];

    /// <summary>
    /// Reads a whole table: <c>GET /rest/v1/{table}?select=*&amp;order=id&amp;offset=N&amp;limit=500</c>
    /// (<c>order=user_id</c> for profiles), paging until a page has fewer than 500 rows.
    /// </summary>
    public async Task<List<JsonObject>> ReadTableAsync(string table, CancellationToken ct = default, int maximumRows = MaximumRowsPerTable)
    {
        var order = table == "profiles" ? "user_id" : "id";
        var result = new List<JsonObject>();
        var offset = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var text = await RequestAsync(HttpMethod.Get, $"/rest/v1/{table}?select=*&order={order}&offset={offset}&limit={PageSize}", null, true, null, ct).ConfigureAwait(false);
            JsonArray page;
            try { page = Rec.ParseArray(text); }
            catch (Exception e) when (e is FormatException or System.Text.Json.JsonException)
            { throw new BackendException(BackendErrorKind.Rejected, "The server sent an unreadable answer.", inner: e); }
            var received = page.Count;
            if (page.Any(item => item is not JsonObject)) throw new BackendException(BackendErrorKind.Rejected, "The server sent an unreadable row.");
            result.AddRange(Detach(page));
            if (result.Count > maximumRows) throw new BackendException(BackendErrorKind.Rejected, "This table is larger than the supported limit.");
            if (received < PageSize) return result;
            offset += received;
        }
    }

    /// <summary>
    /// Reads the server-written activity ledger (never written by this client): <c>task_activity</c> paged by strictly
    /// increasing <c>sequence</c> (<see cref="TaskActivityPage"/>), then the one-row <c>task_activity_epoch</c>.
    /// Read separately from the workspace tables so a server without the ledger costs nothing else.
    /// </summary>
    public async Task<(List<JsonObject> Rows, List<JsonObject> Epoch)> ReadActivityAsync(CancellationToken ct = default, int maximumRows = MaximumRowsPerTable)
    {
        var rows = new List<JsonObject>();
        long cursor = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var text = await RequestAsync(HttpMethod.Get, TaskActivityPage.Query(cursor), null, true, null, ct).ConfigureAwait(false);
            JsonArray page;
            try { page = Rec.ParseArray(text); }
            catch (Exception e) when (e is FormatException or System.Text.Json.JsonException)
            { throw new BackendException(BackendErrorKind.Rejected, "The server sent an unreadable answer.", inner: e); }
            if (page.Any(item => item is not JsonObject)) throw new BackendException(BackendErrorKind.Rejected, "The server sent an unreadable row.");
            var received = page.Count;
            var detached = Detach(page);
            cursor = TaskActivityPage.Cursor(detached, cursor);
            rows.AddRange(detached);
            if (rows.Count > maximumRows) throw new BackendException(BackendErrorKind.Rejected, "This table is larger than the supported limit.");
            if (received < PageSize) break;
        }
        var epoch = await ReadTableAsync(TaskActivity.EpochTable, ct).ConfigureAwait(false);
        return (rows, epoch);
    }

    /// <summary>
    /// <c>POST /rest/v1/rpc/taskfold_workspace_boundary {}</c>. A server without the function throws
    /// <see cref="BackendErrorKind.WorkspaceUnavailable"/> (legacy); one with only part of the team service
    /// throws <see cref="BackendErrorKind.WorkspaceServiceIncomplete"/>.
    /// </summary>
    public async Task<WorkspaceBoundary> GetBoundaryAsync(CancellationToken ct = default)
    {
        var account = (Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.")).User.Id;
        string text;
        try
        {
            text = await RequestAsync(HttpMethod.Post, "/rest/v1/rpc/taskfold_workspace_boundary", new JsonObject(), true, NoStore, ct, timeout: TimeSpan.FromSeconds(25)).ConfigureAwait(false);
        }
        catch (BackendException e) when (e.Code == "PGRST202")
        {
            // Only a genuinely legacy service may fall back. A half-installed team service must not lose its boundary.
            try
            {
                await RequestAsync(HttpMethod.Post, "/rest/v1/rpc/taskfold_teams", new JsonObject { ["_action"] = "list", ["_body"] = new JsonObject() }, true, NoStore, ct, timeout: TimeSpan.FromSeconds(25)).ConfigureAwait(false);
            }
            catch (BackendException probe) when (probe.Code == "PGRST202")
            {
                throw new BackendException(BackendErrorKind.WorkspaceUnavailable, "This workspace needs a supported service to refresh team access.", e.StatusCode, e.Code, e.ServerMessage, e);
            }
            throw new BackendException(BackendErrorKind.WorkspaceServiceIncomplete, "The team service needs its access-refresh update.", e.StatusCode, e.Code, e.ServerMessage, e);
        }
        try { return WorkspaceBoundary.Parse(Rec.ParseObject(text), account); }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException)
        { throw new BackendException(BackendErrorKind.Rejected, "The workspace boundary was not understood.", inner: e); }
    }

    /// <summary>Reads one row by id: <c>GET /rest/v1/{table}?id=eq.{id}&amp;select=*</c>. Null when it does not exist (or is not visible).</summary>
    public async Task<JsonObject?> GetRowAsync(string table, string id, CancellationToken ct = default)
    {
        var text = await RequestAsync(HttpMethod.Get, $"/rest/v1/{table}?id=eq.{Escape(id)}&select=*", null, true, null, ct).ConfigureAwait(false);
        return Detach(Rec.ParseArray(text)).FirstOrDefault();
    }

    static readonly IReadOnlyDictionary<string, string> NoStore = new Dictionary<string, string> { ["Cache-Control"] = "no-store" };

    /// <summary>
    /// Reads every workspace table consistently. The boundary is read first (or supplied), the tables are
    /// paged, and the boundary is read again; if its token changed the partial read is discarded and
    /// restarted (at most 3 attempts, then <see cref="BackendErrorKind.WorkspaceChanged"/>). With no boundary
    /// function on the server and <paramref name="allowLegacy"/>, the read is unfiltered.
    /// </summary>
    public async Task<WorkspaceRead> ReadWorkspaceAsync(WorkspaceBoundary? initial = null, bool allowLegacy = true, IReadOnlyList<string>? tables = null, CancellationToken ct = default)
    {
        tables ??= WorkspaceTables;
        var before = initial;
        for (var attempt = 0; attempt < MaximumBoundaryAttempts; attempt++)
        {
            if (before is null)
            {
                try { before = await GetBoundaryAsync(ct).ConfigureAwait(false); }
                catch (BackendException e) when (e.Kind == BackendErrorKind.WorkspaceUnavailable && allowLegacy) { }
            }
            var remote = new Dictionary<string, List<JsonObject>>();
            foreach (var table in tables) remote[table] = await ReadTableAsync(table, ct).ConfigureAwait(false);
            foreach (var table in OptionalWorkspaceTables)
            {
                try { remote[table] = await ReadTableAsync(table, ct).ConfigureAwait(false); }
                catch (BackendException e) when (e.Kind is not (BackendErrorKind.AuthRequired or BackendErrorKind.Offline)) { }
            }
            if (before is null) return new WorkspaceRead { Tables = remote, Raw = remote, Boundary = null };
            var after = await GetBoundaryAsync(ct).ConfigureAwait(false);
            if (after.Token == before.Token) return new WorkspaceRead { Tables = after.FilterPersonal(remote), Raw = remote, Boundary = after };
            // Access changed while reading: discard the partial read and start over.
            before = after;
        }
        throw new BackendException(BackendErrorKind.WorkspaceChanged, "Project access changed during refresh. Try again.");
    }
}
