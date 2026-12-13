using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// A saved request to prepare private copies of the stored files of a project transfer (the Mac's <c>ProjectFilePreparationRequest</c>). It is kept
/// before any network call and never holds file bytes or provider identities: only a request id, the transfer scope and the inspection proof.
/// </summary>
public sealed class ProjectFilePreparationRequest : IEquatable<ProjectFilePreparationRequest>
{
    public const string StoragePrefix = "project-file-preparation-v1.";
    public const int MaximumStoredBytes = 20_000;
    public const string InvalidMessage = "Review these project files again. Your originals are kept.";
    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, InvalidMessage);

    public string Account { get; }
    public string Origin { get; }
    public JsonObject Body { get; }
    public int ExpectedCount { get; }
    public TeamProjectAdoptionScope Scope { get; }
    public string Id => Body.StrOr("request_id");
    public string InspectionToken => Body.StrOr("inspection_token");

    public override string ToString() => "Private project file preparation";

    /// <summary>The request for an inspection whose files can be prepared: only stored files, none older or unavailable.</summary>
    public ProjectFilePreparationRequest(TeamProjectAdoptionInspection inspection, string? requestId = null)
        : this(inspection.Scope.Account, inspection.Scope.Origin, Build(inspection, requestId), inspection.FileInventory!.Stored) { }

    static JsonObject Build(TeamProjectAdoptionInspection inspection, string? requestId)
    {
        if (!inspection.FilePreparationSupported || inspection.FileInventory is not { Stored: > 0, Legacy: 0, Unavailable: 0 }) throw Invalid;
        return new JsonObject { ["request_id"] = (requestId ?? Rec.NewId()).ToLowerInvariant(), ["scope"] = inspection.Scope.Body, ["inspection_token"] = inspection.Token };
    }

    public ProjectFilePreparationRequest(string account, string origin, JsonObject body, int expectedCount)
    {
        if (!new HashSet<string> { "request_id", "scope", "inspection_token" }.SetEquals(body.Select(p => p.Key)) || !TeamValue.IsId(body.Str("request_id"))
            || body.Str("inspection_token") is not { } token || !TeamTaskMoveReview.ValidToken(token) || body["scope"] is not JsonObject fields
            || !new HashSet<string> { "team_id", "roots", "visibility", "folder_id", "parent_id" }.SetEquals(fields.Select(p => p.Key))
            || TeamProjectAdoptionVisibilities.Parse(fields.Str("visibility")) is not { } visibility || expectedCount is < 1 or > 10_000) throw Invalid;
        try
        {
            Scope = new TeamProjectAdoptionScope(account, origin, TeamOrganizationValue.Id(fields["team_id"]), TeamProjectAdoptionValue.Ids(fields["roots"], 100), visibility,
                TeamValue.OptionalId(fields, "folder_id"), TeamValue.OptionalId(fields, "parent_id"));
        }
        catch (BackendException) { throw Invalid; }
        if (!Rec.Same(fields, Scope.Body) || Encoding.UTF8.GetByteCount(body.ToJsonString(Rec.Compact)) > MaximumStoredBytes - 1024) throw Invalid;
        Account = account; Origin = origin; Body = body.Clone(); ExpectedCount = expectedCount;
    }

    public string ToJson() => new JsonObject { ["account"] = Account, ["origin"] = Origin, ["body"] = Body.Clone(), ["expectedCount"] = ExpectedCount }.ToJsonString(Rec.Compact);

    public static ProjectFilePreparationRequest FromJson(string json)
    {
        try { return FromObject(Rec.ParseObject(json)); }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException) { throw Invalid; }
    }

    internal static ProjectFilePreparationRequest FromObject(JsonObject o)
        => new(o.StrOr("account"), o.StrOr("origin"), o.Obj("body") ?? throw Invalid, SharedWire.Integer(o["expectedCount"]) is { } n && n <= int.MaxValue ? (int)n : throw Invalid);

    /// <summary>True when this request is for exactly this inspection: same scope, same proof, same count of stored files and nothing older or unavailable.</summary>
    public bool Matches(TeamProjectAdoptionInspection inspection)
        => Scope.Equals(inspection.Scope) && InspectionToken == inspection.Token && ExpectedCount == inspection.FileInventory?.Stored && inspection.FileInventory?.Legacy == 0 && inspection.FileInventory?.Unavailable == 0;

    public bool Equals(ProjectFilePreparationRequest? other) => other is not null && Account == other.Account && Origin == other.Origin && Rec.Same(Body, other.Body) && ExpectedCount == other.ExpectedCount;
    public override bool Equals(object? obj) => Equals(obj as ProjectFilePreparationRequest);
    public override int GetHashCode() => Id.GetHashCode();
}

/// <summary>What the service reports for a file preparation: counts and a page of labels only.</summary>
public enum ProjectFilePreparationState { Preparing, Ready, Cancelled, Expired, Committed }

public enum ProjectFileItemPhase { Waiting, Reserved, Ready }

/// <summary>One page of a preparation plan (the Mac's <c>ProjectFilePreparationPage</c>). Everything is validated; a foreign, malformed or over-exposed answer is refused.</summary>
public sealed class ProjectFilePreparationPage
{
    public sealed record Item(string Id, string Label, int Bytes, string Type, ProjectFileItemPhase Phase);

    public ProjectFilePreparationRequest Request { get; }
    public string Id { get; }
    public ProjectFilePreparationState State { get; }
    public int Total { get; }
    public int Prepared { get; }
    public DateTimeOffset Expires { get; }
    public IReadOnlyList<Item> Items { get; }
    public string? Next { get; }
    public string? After { get; }

    public override string ToString() => "Private project file progress";

    static bool TryState(string? s, out ProjectFilePreparationState state)
    {
        state = default;
        switch (s)
        {
            case "preparing": state = ProjectFilePreparationState.Preparing; return true;
            case "ready": state = ProjectFilePreparationState.Ready; return true;
            case "cancelled": state = ProjectFilePreparationState.Cancelled; return true;
            case "expired": state = ProjectFilePreparationState.Expired; return true;
            case "committed": state = ProjectFilePreparationState.Committed; return true;
            default: return false;
        }
    }

    static bool TryPhase(string? s, out ProjectFileItemPhase phase)
    {
        phase = default;
        switch (s)
        {
            case "waiting": phase = ProjectFileItemPhase.Waiting; return true;
            case "reserved": phase = ProjectFileItemPhase.Reserved; return true;
            case "ready": phase = ProjectFileItemPhase.Ready; return true;
            default: return false;
        }
    }

    public ProjectFilePreparationPage(JsonObject raw, ProjectFilePreparationRequest request, string? plan = null, string? after = null)
    {
        var invalid = ProjectFilePreparationRequest.Invalid;
        if (!new HashSet<string> { "protocol", "plan_id", "request_id", "scope", "state", "total", "prepared", "expires_at", "items", "next", "project_transferred" }.SetEquals(raw.Select(p => p.Key))
            || !TeamProjectAdoptionValue.IsNumber(raw["protocol"], 1) || !Rec.Same(raw["request_id"], request.Body["request_id"]) || !Rec.Same(raw["scope"], request.Scope.Body)
            || !TryState(raw.Str("state"), out var state) || !TeamProjectAdoptionValue.Is(raw, "project_transferred", state == ProjectFilePreparationState.Committed)) throw invalid;
        Id = TeamOrganizationValue.Id(raw["plan_id"]);
        if (plan is not null && plan != Id || after is not null && !TeamValue.IsId(after)) throw invalid;
        Total = TeamProjectAdoptionValue.Count(raw["total"], 10_000); Prepared = TeamProjectAdoptionValue.Count(raw["prepared"], Total);
        if (!(Total == request.ExpectedCount || (state == ProjectFilePreparationState.Cancelled && Total == 0))
            || (state is ProjectFilePreparationState.Ready or ProjectFilePreparationState.Committed && Prepared != Total)) throw invalid;
        Expires = TeamProjectAdoptionValue.Date(raw["expires_at"]);
        var items = new List<Item>();
        foreach (var row in TeamOrganizationValue.Rows(raw["items"], 100))
        {
            if (!new HashSet<string> { "operation_id", "label", "byte_count", "type", "state" }.SetEquals(row.Select(p => p.Key))
                || row["label"] is not JsonValue lv || !lv.TryGetValue<string>(out var label) || label.Length == 0 || new StringInfo(label).LengthInTextElements > 240 || Encoding.UTF8.GetByteCount(label) > 960 || CloudText.HasControl(label)
                || row["type"] is not JsonValue tv || !tv.TryGetValue<string>(out var type) || !TaskFileRules.Types.Contains(type)
                || !TryPhase(row.Str("state"), out var phase) || (state is ProjectFilePreparationState.Ready or ProjectFilePreparationState.Committed && phase != ProjectFileItemPhase.Ready)) throw invalid;
            var bytes = TeamProjectAdoptionValue.Count(row["byte_count"], TaskFileRules.MaximumBytes);
            if (bytes <= 0) throw invalid;
            items.Add(new Item(TeamOrganizationValue.Id(row["operation_id"]), label, bytes, type, phase));
        }
        Items = items;
        Next = TeamValue.OptionalId(raw["next"]);
        var ids = items.Select(i => i.Id).ToList();
        if (items.Count > Total || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count || !ids.SequenceEqual(ids.OrderBy(i => i, StringComparer.Ordinal))
            || !items.All(i => after is null || string.CompareOrdinal(i.Id, after) > 0) || (Next is not null && !(items.Count == 100 && Next == items.LastOrDefault()?.Id))
            || Prepared < items.Count(i => i.Phase == ProjectFileItemPhase.Ready) || Total - Prepared < items.Count(i => i.Phase != ProjectFileItemPhase.Ready)
            || (Total == 0 && !(items.Count == 0 && Next is null))) throw invalid;
        Request = request; State = state; After = after;
    }
}

/// <summary>
/// The reviewed choice to share prepared private copies with a transfer (the Mac's <c>ProjectFileConsent</c>): which plan, how many copies and bytes.
/// Only a complete, ready, single-plan set of pages can produce one; inventory, preparation or an unrequested receipt never stand in for it.
/// </summary>
public sealed class ProjectFileConsent : IEquatable<ProjectFileConsent>
{
    public const string Action = "share_copies_keep_originals";

    public string Plan { get; }
    public int Count { get; }
    public int Bytes { get; }
    public ProjectFilePreparationRequest Request { get; }

    public override string ToString() => "Reviewed private-copy file policy";

    /// <summary>The policy a review request carries.</summary>
    public JsonObject Policy => new() { ["protocol"] = 1, ["plan_id"] = Plan, ["action"] = Action };

    /// <summary>What a review and a confirmed transfer must report back.</summary>
    public JsonObject Receipt => new() { ["protocol"] = 1, ["plan_id"] = Plan, ["action"] = Action, ["count"] = Count, ["byte_count"] = Bytes, ["originals_kept_private"] = true };

    public ProjectFileConsent(string plan, int count, int bytes, ProjectFilePreparationRequest request)
    {
        if (count != request.ExpectedCount || !TeamValue.IsId(plan) || count is < 1 or > 10_000 || bytes < count || bytes > Math.Min(1_073_741_824L, (long)count * TaskFileRules.MaximumBytes)) throw ProjectFilePreparationRequest.Invalid;
        Plan = plan; Count = count; Bytes = bytes; Request = request;
    }

    /// <summary>The consent of a ready plan read in full: first page without a cursor, every following page chained to the one before.</summary>
    public static ProjectFileConsent FromPages(IReadOnlyList<ProjectFilePreparationPage> pages)
    {
        var invalid = ProjectFilePreparationRequest.Invalid;
        if (pages.Count == 0 || pages[0].State != ProjectFilePreparationState.Ready || pages[0].After is not null) throw invalid;
        var first = pages[0]; string? previous = null; var seen = new HashSet<string>(); var count = 0; var bytes = 0;
        for (var index = 0; index < pages.Count; index++)
        {
            var page = pages[index];
            if (!(index == 0 || previous is not null) || !page.Request.Equals(first.Request) || page.Id != first.Id || page.State != ProjectFilePreparationState.Ready || page.Total != first.Total
                || page.Prepared != first.Prepared || page.Expires != first.Expires || page.After != previous) throw invalid;
            foreach (var item in page.Items) { if (!seen.Add(item.Id)) throw invalid; count++; bytes += item.Bytes; }
            previous = page.Next;
        }
        if (previous is not null || count != first.Total || pages.Count > 100) throw invalid;
        return new ProjectFileConsent(first.Id, count, bytes, first.Request);
    }

    /// <summary>Checks a review's <c>file_transfer</c>: exactly the receipt plus a proof token.</summary>
    public void ValidateReview(JsonNode? raw)
    {
        if (raw is not JsonObject fields || !fields.Select(p => p.Key).ToHashSet().SetEquals(Receipt.Select(p => p.Key).Append("inventory_token"))
            || fields["inventory_token"] is not JsonValue tv || !tv.TryGetValue<string>(out var token) || !TeamTaskMoveReview.ValidToken(token)) throw ProjectFilePreparationRequest.Invalid;
        var copy = fields.Clone(); copy.Remove("inventory_token");
        if (!Rec.Same(copy, Receipt)) throw ProjectFilePreparationRequest.Invalid;
    }

    public JsonObject ToJson() => new() { ["plan"] = Plan, ["count"] = Count, ["bytes"] = Bytes, ["request"] = JsonNode.Parse(Request.ToJson()) };

    public static ProjectFileConsent FromJson(JsonNode? node)
    {
        try
        {
            if (node is not JsonObject o || !new HashSet<string> { "plan", "count", "bytes", "request" }.SetEquals(o.Select(p => p.Key)) || o["request"] is not JsonObject request) throw ProjectFilePreparationRequest.Invalid;
            return new ProjectFileConsent(o.StrOr("plan"), Whole(o["count"]), Whole(o["bytes"]), ProjectFilePreparationRequest.FromObject(request));
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException) { throw ProjectFilePreparationRequest.Invalid; }
    }

    static int Whole(JsonNode? node) => SharedWire.Integer(node) is { } n && n <= int.MaxValue ? (int)n : throw ProjectFilePreparationRequest.Invalid;

    public bool Equals(ProjectFileConsent? other) => other is not null && Plan == other.Plan && Count == other.Count && Bytes == other.Bytes && Request.Equals(other.Request);
    public override bool Equals(object? obj) => Equals(obj as ProjectFileConsent);
    public override int GetHashCode() => HashCode.Combine(Plan, Count, Bytes);
}

/// <summary>One call of the <c>project-files</c> gateway: what the model asks and the exact body each carries.</summary>
public sealed record ProjectFilePreparationAction(string Name, string? Plan = null, string? Operation = null, string? After = null)
{
    public static readonly ProjectFilePreparationAction Prepare = new("prepare");
    public static readonly ProjectFilePreparationAction Resolve = new("resolve");
    public static readonly ProjectFilePreparationAction CancelRequest = new("cancel_request");
    public static ProjectFilePreparationAction Copy(string plan, string operation) => new("copy", plan, operation);
    public static ProjectFilePreparationAction Check(string plan, string? after) => new("check", plan, null, after);

    public bool IsCopy => Name == "copy";
    public bool IsCheck => Name == "check";

    public JsonObject BodyFor(ProjectFilePreparationRequest request)
    {
        switch (Name)
        {
            case "prepare": case "resolve": case "cancel_request": return request.Body.Clone();
            case "copy":
                if (!TeamValue.IsId(Plan) || !TeamValue.IsId(Operation)) throw ProjectFilePreparationRequest.Invalid;
                return new JsonObject { ["plan_id"] = Plan, ["operation_id"] = Operation };
            default:
                if (!TeamValue.IsId(Plan) || After is not null && !TeamValue.IsId(After)) throw ProjectFilePreparationRequest.Invalid;
                return new JsonObject { ["plan_id"] = Plan, ["after"] = After };
        }
    }
}

/// <summary>The network side of file preparation, behind an interface so screens, previews and tests never reach the hosted service.</summary>
public interface IProjectFilePreparationService
{
    /// <summary>Sends one action. Returns null only for <c>resolve</c> when the service has no such request.</summary>
    Task<ProjectFilePreparationPage?> SendAsync(ProjectFilePreparationRequest request, ProjectFilePreparationAction action, CancellationToken ct = default);
}

/// <summary>
/// The hosted gateway, as the Mac's <c>Backend.projectFilePreparation</c>: <c>POST /functions/v1/project-files?action=…</c> with the frozen body (at most
/// 20,000 bytes), an answer of at most 262,144 bytes, no caching. A well-formed rate-limit notice is raised as a rate-limited <see cref="BackendException"/>
/// whose <see cref="BackendException.ServerMessage"/> holds the whole seconds to wait.
/// </summary>
public sealed class ProjectFilePreparationClient(Backend backend, CloudTransport transport) : IProjectFilePreparationService
{
    public const int MaximumAnswerBytes = 262_144;
    public const int MaximumBodyBytes = 20_000;

    public async Task<ProjectFilePreparationPage?> SendAsync(ProjectFilePreparationRequest request, ProjectFilePreparationAction action, CancellationToken ct = default)
    {
        if (backend.Session is not { } session || session.User.Id != request.Account || TeamRpc.Origin(backend) != request.Origin) throw new OperationCanceledException("The account or server changed.");
        var body = Encoding.UTF8.GetBytes(action.BodyFor(request).ToJsonString(Rec.Compact));
        if (body.Length > MaximumBodyBytes) throw ProjectFilePreparationRequest.Invalid;
        var r = await transport.SendAsync(HttpMethod.Post, "/functions/v1/project-files?action=" + action.Name, body, CloudWire.NoStore, MaximumAnswerBytes, null, ct).ConfigureAwait(false);
        if (r.Status == 429 && FileServiceRetryDelay.TryParse(r.Header("Retry-After"), r.Body) is { } delay)
            throw new BackendException(BackendErrorKind.RateLimited, "The file service is busy. Try again shortly.", 429, "rate_limited", delay.Seconds.ToString(CultureInfo.InvariantCulture));
        if (backend.Session?.User.Id != request.Account) throw new OperationCanceledException("The account changed.");
        if (r.Status is < 200 or >= 300) throw ProjectFilePreparationRequest.Invalid;
        JsonObject raw;
        try { raw = Rec.Parse(r.Text) as JsonObject ?? throw new FormatException(); }
        catch (Exception e) when (e is FormatException or JsonException) { throw ProjectFilePreparationRequest.Invalid; }
        if (action.Name == "resolve" && Rec.Same(raw, new JsonObject { ["absent"] = true })) return null;
        if (raw.Count != 1 || raw.Obj("plan") is not { } fields) throw ProjectFilePreparationRequest.Invalid;
        return action.Name switch
        {
            "check" => new ProjectFilePreparationPage(fields, request, action.Plan, action.After),
            "copy" => new ProjectFilePreparationPage(fields, request, action.Plan),
            _ => new ProjectFilePreparationPage(fields, request),
        };
    }
}

/// <summary>
/// Prepares private copies of a transfer's stored files and keeps the exact request until the person confirms or cancels it (the Mac's
/// <c>ProjectFilePreparationModel</c>). The request is saved before any network call; a lost reply is resolved by asking, never by starting again;
/// Stop pauses without losing the saved request; a late reply from a stopped or closed run is ignored. Drive it from one context (the UI thread).
/// </summary>
public sealed class ProjectFilePreparationModel(string account, string origin, TeamCommandVault vault, IProjectFilePreparationService service, Func<bool> current,
    Func<TimeSpan, CancellationToken, Task>? sleep = null, Func<DateTimeOffset>? now = null)
{
    readonly CancellationTokenSource _lease = new();
    readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);
    bool _closed;
    long _run;
    List<ProjectFilePreparationPage> _pages = [];

    public string Account { get; } = account;
    public string Origin { get; } = origin;
    public ProjectFilePreparationRequest? Request { get; private set; }
    public IReadOnlyList<ProjectFilePreparationPage> Pages => _pages;
    public bool Busy { get; private set; }
    public bool Paused { get; private set; }
    public bool RecoveryLoaded { get; private set; }
    public string? Message { get; private set; }
    public ProjectFilePreparationPage? Page => _pages.Count > 0 ? _pages[0] : null;
    /// <summary>Raised after every state change (the screen re-renders).</summary>
    public event Action? Changed;

    /// <summary>The consent to share the prepared copies, only while the plan is complete, ready, unexpired and nothing is running.</summary>
    public ProjectFileConsent? Consent
    {
        get
        {
            if (_closed || !current() || Busy || Paused || Request is null || !Request.Equals(Page?.Request) || Page is not { } p || p.Expires <= _now()) return null;
            try { return ProjectFileConsent.FromPages(_pages); } catch (BackendException) { return null; }
        }
    }

    public ProjectFileConsent? ConsentFor(TeamProjectAdoptionInspection inspection) => inspection.FilePreparationSupported && Request?.Matches(inspection) == true ? Consent : null;

    void Touch() => Changed?.Invoke();

    public void Close()
    {
        _closed = true; _run++; Busy = false; Paused = true; _lease.Cancel(); Request = null; _pages = []; Message = null; RecoveryLoaded = false; Touch();
    }

    /// <summary>
    /// Pauses a running preparation. A request may still finish on the server; its identity is kept for reconciliation but it no longer owns this screen.
    /// </summary>
    public void Stop()
    {
        if (_closed || !Busy) return;
        _run++; Busy = false; Paused = true;
        Message = "Preparation paused. Files remain private; continue when you’re ready.";
        Touch();
    }

    void Check(long id)
    {
        if (_lease.IsCancellationRequested || _closed || !current() || _run != id) throw new OperationCanceledException();
    }

    void Recover(long id)
    {
        RecoveryLoaded = false;
        var text = vault.Pending(Account, Origin); Check(id);
        var saved = text is null ? null : ProjectFilePreparationRequest.FromJson(text);
        if (!Equals(Request, saved)) _pages = [];
        Request = saved; RecoveryLoaded = true;
    }

    /// <summary>Reads this device's saved request, then asks the service what became of it. Never starts a new preparation.</summary>
    public Task LoadAsync() => PerformAsync(async id => { Recover(id); if (Request is { } r) await ResolveAsync(r, id).ConfigureAwait(false); });

    public Task PrepareAsync(TeamProjectAdoptionInspection inspection) => PerformAsync(async id =>
    {
        Recover(id);
        if (Request is not null || inspection.Scope.Account != Account || inspection.Scope.Origin != Origin) throw ProjectFilePreparationRequest.Invalid;
        var request = new ProjectFilePreparationRequest(inspection);
        vault.Begin(Account, Origin, request.ToJson()); Check(id);
        Request = request; Touch();
        await CopyAsync(request, id).ConfigureAwait(false);
    });

    /// <summary>Continues the saved preparation with the exact same request.</summary>
    public Task ResumeAsync() => PerformAsync(async id => { Recover(id); if (Request is { } r) await CopyAsync(r, id).ConfigureAwait(false); });

    /// <summary>Cancels the saved request on the service, then forgets it here. Original files are unchanged.</summary>
    public Task CancelAsync() => PerformAsync(async id =>
    {
        Recover(id);
        if (Request is not { } request) return;
        var knownPlan = Page?.Id;
        var page = await RequestPageAsync(request, ProjectFilePreparationAction.CancelRequest, id).ConfigureAwait(false);
        if (page is null || !page.Request.Equals(request) || page.State != ProjectFilePreparationState.Cancelled || (knownPlan is not null && knownPlan != page.Id)) throw ProjectFilePreparationRequest.Invalid;
        Check(id); vault.Clear(Account, Origin, request.ToJson()); Check(id);
        Request = null; _pages = []; Message = "Preparation cancelled. Original files are unchanged."; Touch();
    });

    /// <summary>Forgets the saved request once the service reports the transfer committed.</summary>
    public Task ClearCommittedAsync() => PerformAsync(async id =>
    {
        Recover(id);
        if (Request is not { } request) return;
        await ResolveAsync(request, id).ConfigureAwait(false);
        if (Page?.State != ProjectFilePreparationState.Committed) throw ProjectFilePreparationRequest.Invalid;
        vault.Clear(Account, Origin, request.ToJson()); Check(id);
        Request = null; _pages = []; Touch();
    });

    async Task ResolveAsync(ProjectFilePreparationRequest request, long id)
    {
        var first = await RequestPageAsync(request, ProjectFilePreparationAction.Resolve, id).ConfigureAwait(false); Check(id);
        if (first is null) { _pages = []; Touch(); return; }
        await CollectAsync(first, id).ConfigureAwait(false);
    }

    async Task CollectAsync(ProjectFilePreparationPage first, long id)
    {
        if (!first.Request.Equals(Request) || first.After is not null) throw ProjectFilePreparationRequest.Invalid;
        var result = new List<ProjectFilePreparationPage> { first }; var next = first.Next;
        while (next is { } cursor)
        {
            if (result.Count >= 100 || await RequestPageAsync(first.Request, ProjectFilePreparationAction.Check(first.Id, cursor), id).ConfigureAwait(false) is not { } page) throw ProjectFilePreparationRequest.Invalid;
            Check(id);
            if (page.Id != first.Id || !page.Request.Equals(first.Request) || page.After != cursor || page.Total != first.Total || page.State != first.State) throw ProjectFilePreparationRequest.Invalid;
            result.Add(page); next = page.Next;
        }
        var items = result.SelectMany(p => p.Items).ToList();
        if (items.Count != first.Total || items.Select(i => i.Id).Distinct().Count() != first.Total) throw ProjectFilePreparationRequest.Invalid;
        _pages = result; Touch();
    }

    async Task CopyAsync(ProjectFilePreparationRequest request, long id)
    {
        var first = await RequestPageAsync(request, ProjectFilePreparationAction.Prepare, id).ConfigureAwait(false) ?? throw ProjectFilePreparationRequest.Invalid;
        Check(id); await CollectAsync(first, id).ConfigureAwait(false);
        if (first.State != ProjectFilePreparationState.Preparing) return;
        var work = _pages.SelectMany(p => p.Items).Where(i => i.Phase != ProjectFileItemPhase.Ready).ToList();
        foreach (var item in work)
        {
            Check(id);
            var page = await RequestPageAsync(request, ProjectFilePreparationAction.Copy(first.Id, item.Id), id).ConfigureAwait(false) ?? throw ProjectFilePreparationRequest.Invalid;
            Check(id);
            if (page.Id != first.Id || !page.Request.Equals(request)) throw ProjectFilePreparationRequest.Invalid;
            if (page.State != ProjectFilePreparationState.Preparing) { await CollectAsync(page, id).ConfigureAwait(false); return; }
            // Progress replies carry the first page. A large manifest is not reloaded for every file: the first and last reads are enough.
            _pages = [page]; Touch();
        }
        await ResolveAsync(request, id).ConfigureAwait(false);
    }

    async Task<ProjectFilePreparationPage?> RequestPageAsync(ProjectFilePreparationRequest request, ProjectFilePreparationAction action, long id)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            Check(id);
            try { return await service.SendAsync(request, action, _lease.Token).ConfigureAwait(false); }
            catch (BackendException e) when (e.Kind == BackendErrorKind.RateLimited && int.TryParse(e.ServerMessage, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds is >= 1 and <= 60)
            {
                if (attempt >= 2) throw;
                Message = "Preparation will continue shortly. Your original files are safe."; Touch();
                await new FileServiceRetryDelay(seconds).WaitAsync(() => { Check(id); return Task.CompletedTask; }, sleep, _lease.Token).ConfigureAwait(false);
                Check(id); Message = null; Touch();
            }
        }
        throw ProjectFilePreparationRequest.Invalid;
    }

    async Task PerformAsync(Func<long, Task> action)
    {
        if (_closed || !current() || Busy) return;
        var id = ++_run; Busy = true; Paused = false; Message = null; Touch();
        try { Check(id); await action(id).ConfigureAwait(false); Check(id); }
        catch (Exception)
        {
            if (_closed || !current() || _run != id) return;
            _pages = [];
            Message = Request is null ? "File preparation couldn’t start. Check this device’s saved request storage and try again. Original files remain unchanged."
                : "File preparation couldn’t be confirmed. Your exact request is saved; retry or cancel it. Original files remain unchanged.";
        }
        finally { if (_run == id) Busy = false; Touch(); }
    }
}
