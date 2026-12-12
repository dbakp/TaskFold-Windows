using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>
/// Ported from the Mac's ProjectFilePreparationTests, TeamProjectFileInventoryTests and CombinedProjectCustodyTests: the real service fixtures,
/// the preparation model (saved request, rate waits, Stop, Close, paging), the consent and the review and command rules that carry it.
/// Fake service and fake HTTP only.
/// </summary>
public class ProjectFilePreparationTests
{
    static JsonObject Load(string name) => TeamFixtures.Load(name);
    static JsonObject With(JsonObject o, Action<JsonObject> change) { var c = o.Clone(); change(c); return c; }
    static string Stamp(int minutes = 1440) => DateTimeOffset.UtcNow.AddMinutes(minutes).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    sealed class FlakyVault : ISecretVault
    {
        readonly MemorySecretVault _inner = new();
        public bool FailSet;
        public string? Get(string key) => _inner.Get(key);
        public void Set(string key, string value) { if (FailSet) throw new IOException("write"); _inner.Set(key, value); }
        public bool Remove(string key) => _inner.Remove(key);
    }

    static TeamCommandVault Vault(ISecretVault? io = null) => new(io ?? new MemorySecretVault(), ProjectFilePreparationRequest.StoragePrefix, ProjectFilePreparationRequest.MaximumStoredBytes);

    sealed record Fix(JsonObject Raw, TeamProjectAdoptionInspection Inspection, ProjectFilePreparationRequest Request, ProjectFilePreparationPage Ready);

    static Fix Fixture()
    {
        var raw = Load("project-file-preparation-native-v1");
        Assert.True(raw.Bool("syntheticOnly")); Assert.True(raw.Bool("containerRemoved"));
        var request = new ProjectFilePreparationRequest(raw.Str("account")!, raw.Str("origin")!, raw.Obj("request")!, (int)raw.Long("expectedCount")!.Value);
        return new Fix(raw, new TeamProjectAdoptionInspection(raw.Obj("inspection")!, request.Scope), request, new ProjectFilePreparationPage(raw.Obj("ready")!, request));
    }

    static List<TeamProjectAdoptionDecision> Decisions(JsonObject raw) => raw.Obj("command")!.Arr("decisions")!.Select(n => new TeamProjectAdoptionDecision(n!.AsObject())).ToList();

    /// <summary>A service that answers from the fixture pages and can lose, hold or rate-limit calls.</summary>
    sealed class Peer(JsonObject raw) : IProjectFilePreparationService
    {
        public readonly List<(ProjectFilePreparationRequest Request, ProjectFilePreparationAction Action)> Calls = [];
        public ProjectFilePreparationRequest? Stored;
        public int LimitedCopies;
        public bool Ready, LosePrepare, Cancelled, Foreign;
        public readonly Queue<(TaskCompletionSource Started, TaskCompletionSource Release)> Holds = new();

        public int CopyCount => Calls.Count(c => c.Action.IsCopy);

        public (TaskCompletionSource Started, TaskCompletionSource Release) HoldNext()
        {
            var gate = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            Holds.Enqueue(gate); return gate;
        }

        public async Task<ProjectFilePreparationPage?> SendAsync(ProjectFilePreparationRequest request, ProjectFilePreparationAction action, CancellationToken ct = default)
        {
            Calls.Add((request, action));
            if (action.IsCopy && LimitedCopies > 0) { LimitedCopies--; throw new BackendException(BackendErrorKind.RateLimited, "busy", 429, "rate_limited", "1"); }
            if (action.Name == "resolve" && Stored is null) return null;
            var hadPlan = Stored is not null;
            Stored ??= request;
            if (!Stored.Equals(request)) throw ProjectFilePreparationRequest.Invalid;
            switch (action.Name)
            {
                case "prepare": if (LosePrepare) { LosePrepare = false; throw new BackendException(BackendErrorKind.Offline, "lost"); } break;
                case "copy":
                    if (Holds.TryDequeue(out var gate)) { gate.Started.SetResult(); await gate.Release.Task.ConfigureAwait(false); }
                    Ready = true; break;
                case "cancel_request": Cancelled = true; break;
            }
            var value = raw.Obj(Cancelled && !hadPlan ? "cancelledEmpty" : Ready ? "ready" : "prepared")!.Clone();
            if (Cancelled) { value["state"] = "cancelled"; value["project_transferred"] = false; }
            value["expires_at"] = Stamp(); value["request_id"] = request.Body["request_id"]!.DeepClone(); value["scope"] = request.Scope.Body;
            var expected = Foreign ? new ProjectFilePreparationRequest(Rec.NewId(), request.Origin, request.Body, request.ExpectedCount) : request;
            return new ProjectFilePreparationPage(value, expected);
        }
    }

    /// <summary>101 files in two pages, completed one copy at a time.</summary>
    sealed class PagedPeer : IProjectFilePreparationService
    {
        public readonly List<ProjectFilePreparationAction> Actions = [];
        public readonly HashSet<string> Completed = [];
        readonly string _plan = Rec.NewId();
        readonly List<string> _ids = Enumerable.Range(1, 101).Select(n => $"11111111-1111-4111-8111-{n:D12}").ToList();
        readonly string _expiry = Stamp();

        public Task<ProjectFilePreparationPage?> SendAsync(ProjectFilePreparationRequest request, ProjectFilePreparationAction action, CancellationToken ct = default)
        {
            Actions.Add(action); string? cursor = null;
            if (action.IsCopy) Completed.Add(action.Operation!); else if (action.IsCheck) cursor = action.After;
            var offset = cursor is null ? 0 : _ids.IndexOf(cursor) + 1;
            var batch = _ids.Skip(offset).Take(100).ToList();
            var next = offset + batch.Count < _ids.Count ? batch.Last() : null;
            var items = new JsonArray(batch.Select(id => (JsonNode?)new JsonObject { ["operation_id"] = id, ["label"] = "Prepared file", ["byte_count"] = 1, ["type"] = "application/pdf", ["state"] = Completed.Contains(id) ? "ready" : "waiting" }).ToArray());
            var raw = new JsonObject
            {
                ["protocol"] = 1, ["plan_id"] = _plan, ["request_id"] = request.Body["request_id"]!.DeepClone(), ["scope"] = request.Scope.Body, ["state"] = Completed.Count == _ids.Count ? "ready" : "preparing",
                ["total"] = 101, ["prepared"] = Completed.Count, ["expires_at"] = _expiry, ["items"] = items, ["next"] = next, ["project_transferred"] = false,
            };
            return Task.FromResult<ProjectFilePreparationPage?>(new ProjectFilePreparationPage(raw, request, _plan, cursor));
        }
    }

    static ProjectFilePreparationModel Model(Fix f, IProjectFilePreparationService peer, TeamCommandVault? vault = null, Func<bool>? current = null, Func<TimeSpan, CancellationToken, Task>? sleep = null)
        => new(f.Inspection.Scope.Account, f.Inspection.Scope.Origin, vault ?? Vault(), peer, current ?? (() => true), sleep ?? ((_, _) => Task.CompletedTask));

    // ---- the rate notice and its waits

    [Fact]
    public void RateNoticeRequiresBoundedCanonicalDelayAndExactBody()
    {
        var valid = "{\"code\":\"rate_limited\"}"u8.ToArray();
        Assert.Equal(1, FileServiceRetryDelay.TryParse("1", valid)?.Seconds);
        Assert.Equal(60, FileServiceRetryDelay.TryParse("60", "{\"error\":\"rate_limited\"}"u8.ToArray())?.Seconds);
        foreach (var header in new string?[] { null, "0", "61", "-1", "1.5", "01", "+1", "tomorrow" }) Assert.Null(FileServiceRetryDelay.TryParse(header, valid));
        foreach (var body in new[] { "{}", "{\"code\":\"retry\"}", "{\"code\":\"rate_limited\",\"object\":\"private\"}" }) Assert.Null(FileServiceRetryDelay.TryParse("1", System.Text.Encoding.UTF8.GetBytes(body)));
    }

    [Fact]
    public async Task RateWaitRetriesOnlyTheExactSavedCopyAndReturnsConsent()
    {
        var f = Fixture(); var peer = new Peer(f.Raw) { LimitedCopies = 1 }; var vault = Vault(); var sleeps = 0;
        var model = Model(f, peer, vault, sleep: (t, _) => { Assert.Equal(TimeSpan.FromMilliseconds(100), t); sleeps++; return Task.CompletedTask; });
        await model.PrepareAsync(f.Inspection);
        var saved = model.Request!; var copies = peer.Calls.Where(c => c.Action.IsCopy).ToList();
        Assert.Equal(2, copies.Count); Assert.Equal(copies[0].Action, copies[1].Action); Assert.All(copies, c => Assert.Equal(saved, c.Request));
        Assert.Equal(10, sleeps); Assert.NotNull(model.Consent); Assert.Null(model.Message); Assert.False(model.Busy);
        Assert.Equal(saved, ProjectFilePreparationRequest.FromJson(vault.Pending(saved.Account, saved.Origin)!));
    }

    [Fact]
    public async Task StopDuringRateWaitPreventsAnotherRequestAndKeepsOriginalRecovery()
    {
        var f = Fixture(); var peer = new Peer(f.Raw) { LimitedCopies = 99 }; var vault = Vault();
        ProjectFilePreparationModel model = null!;
        model = Model(f, peer, vault, sleep: (_, _) => { model.Stop(); return Task.CompletedTask; });
        await model.PrepareAsync(f.Inspection);
        var saved = model.Request!;
        Assert.Equal(1, peer.CopyCount); Assert.False(model.Busy); Assert.True(model.Paused); Assert.Null(model.Consent);
        Assert.Equal(saved, ProjectFilePreparationRequest.FromJson(vault.Pending(saved.Account, saved.Origin)!));
        peer.LimitedCopies = 0; await model.ResumeAsync(); Assert.Equal(saved, model.Request); Assert.NotNull(model.Consent);
    }

    [Fact]
    public async Task AccountChangeDuringRateWaitPreventsAnotherRequest()
    {
        var f = Fixture(); var peer = new Peer(f.Raw) { LimitedCopies = 99 }; var current = true;
        var model = Model(f, peer, current: () => current, sleep: (_, _) => { current = false; return Task.CompletedTask; });
        await model.PrepareAsync(f.Inspection);
        Assert.Equal(1, peer.CopyCount); Assert.NotNull(model.Request); Assert.Null(model.Consent); Assert.False(model.Busy);
    }

    [Fact]
    public async Task RepeatedRateLimitsStopAtTheBoundAndKeepRecovery()
    {
        var f = Fixture(); var peer = new Peer(f.Raw) { LimitedCopies = 99 }; var sleeps = 0;
        var model = Model(f, peer, sleep: (_, _) => { sleeps++; return Task.CompletedTask; });
        await model.PrepareAsync(f.Inspection);
        Assert.Equal(3, peer.CopyCount); Assert.Equal(20, sleeps); Assert.NotNull(model.Request); Assert.Null(model.Consent); Assert.NotNull(model.Message); Assert.False(model.Busy);
    }

    // ---- the real service contract

    [Fact]
    public void GenuineServiceContractProducesExplicitSignedCommandAndExactColdReceipt()
    {
        var f = Fixture();
        Assert.True(f.Inspection.FilePreparationSupported); Assert.True(f.Request.Matches(f.Inspection)); Assert.False(f.Inspection.CommitSupported);
        var consent = ProjectFileConsent.FromPages([f.Ready]); var decisions = Decisions(f.Raw);
        var review = new TeamProjectAdoptionReview(f.Raw.Obj("review")!, f.Inspection, decisions, null, null, consent);
        Assert.True(review.CanCommit); Assert.False(review.NeedsFileCustody);
        var command = TeamProjectAdoptionCommand.FromReview(review, f.Raw.Obj("command")!.Str("request_id"), review.Expires.AddSeconds(-60));
        Assert.True(Rec.Same(f.Raw.Obj("command"), command.Body)); Assert.Equal(consent, command.FileConsent);
        Assert.False(command.Confirmed(f.Raw.Obj("receipt")!).Replayed);
        var cold = TeamProjectAdoptionCommand.FromJson(command.ToJson());
        Assert.Equal(command, cold); Assert.Equal(command, cold.Confirmed(f.Raw.Obj("receipt")!).Command);
        Assert.DoesNotContain(f.Request.InspectionToken, f.Request.ToString());
    }

    [Fact]
    public void InventoryPreparationOrUnrequestedReceiptNeverSubstituteForConsent()
    {
        var f = Fixture();
        Assert.ThrowsAny<BackendException>(() => ProjectFileConsent.FromPages([new ProjectFilePreparationPage(f.Raw.Obj("prepared")!, f.Request)]));
        var decisions = Decisions(f.Raw);
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionReview(f.Raw.Obj("review")!, f.Inspection, decisions));
        var consent = ProjectFileConsent.FromPages([f.Ready]);
        var unrequested = With(f.Raw.Obj("review")!, v => v["file_transfer"] = consent.Receipt);
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionReview(unrequested, f.Inspection, decisions, null, null, consent));
        var changed = With(f.Raw.Obj("review")!, v => v.Obj("file_transfer")!["byte_count"] = consent.Bytes + 1);
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionReview(changed, f.Inspection, decisions, null, null, consent));
    }

    [Fact]
    public void PlanRejectsForeignScopeMissingKeysOverexposureAndFalseCommit()
    {
        var f = Fixture(); var ready = f.Raw.Obj("ready")!;
        foreach (var key in new[] { "scope", "request_id", "plan_id", "next" }) Assert.ThrowsAny<BackendException>(() => new ProjectFilePreparationPage(With(ready, v => v.Remove(key)), f.Request));
        var bad = new Dictionary<string, JsonNode?> { ["request_id"] = Rec.NewId(), ["source_name"] = "private/provider", ["project_transferred"] = true, ["prepared"] = 0, ["next"] = Rec.NewId() };
        foreach (var (key, value) in bad) Assert.ThrowsAny<BackendException>(() => new ProjectFilePreparationPage(With(ready, v => v[key] = value?.DeepClone()), f.Request));
        var committed = With(ready, v => { v["state"] = "committed"; v["project_transferred"] = true; });
        Assert.Equal(ProjectFilePreparationState.Committed, new ProjectFilePreparationPage(committed, f.Request).State);
        Assert.ThrowsAny<BackendException>(() => new ProjectFilePreparationPage(With(committed, v => v["prepared"] = 0), f.Request));
    }

    [Fact]
    public void EmptyCancellationIsClosedButCannotAuthorizeSharing()
    {
        var f = Fixture();
        var cancelled = new ProjectFilePreparationRequest(f.Request.Account, f.Request.Origin, f.Raw.Obj("cancelledRequest")!, f.Request.ExpectedCount);
        var page = new ProjectFilePreparationPage(f.Raw.Obj("cancelledEmpty")!, cancelled);
        Assert.Equal(0, page.Total); Assert.Equal(ProjectFilePreparationState.Cancelled, page.State); Assert.ThrowsAny<BackendException>(() => ProjectFileConsent.FromPages([page]));
        Assert.ThrowsAny<BackendException>(() => new ProjectFilePreparationPage(With(f.Raw.Obj("cancelledEmpty")!, v => v["state"] = "ready"), cancelled));
    }

    [Fact]
    public void RequestColdDecodeRevalidatesBodyAndBoundedCounts()
    {
        var f = Fixture();
        Assert.Equal(f.Request, new ProjectFilePreparationRequest(f.Inspection, f.Request.Id));
        Assert.Equal(f.Request, ProjectFilePreparationRequest.FromJson(f.Request.ToJson()));
        foreach (var count in new[] { 0, 10001 }) Assert.ThrowsAny<BackendException>(() => new ProjectFilePreparationRequest(f.Request.Account, f.Request.Origin, f.Request.Body, count));
        Assert.ThrowsAny<BackendException>(() => new ProjectFilePreparationRequest(f.Request.Account, f.Request.Origin, With(f.Request.Body, v => v["provider_path"] = "secret"), 1));
        Assert.ThrowsAny<BackendException>(() => new ProjectFilePreparationRequest(f.Request.Account, f.Request.Origin, With(f.Request.Body, v => v["inspection_token"] = "weak"), 1));
        Assert.ThrowsAny<BackendException>(() => ProjectFilePreparationRequest.FromJson("{\"account\":1}"));
    }

    // ---- the model

    [Fact]
    public async Task LostFirstReplyColdLoadIsReadOnlyThenExplicitResumeReusesExactRequest()
    {
        var f = Fixture(); var vault = Vault(); var peer = new Peer(f.Raw) { LosePrepare = true };
        var first = Model(f, peer, vault);
        await first.PrepareAsync(f.Inspection); var saved = first.Request!; Assert.Null(first.Consent); Assert.Single(peer.Calls); first.Close();
        var cold = Model(f, peer, vault);
        await cold.LoadAsync(); Assert.Equal(saved, cold.Request); Assert.Equal("resolve", peer.Calls.Last().Action.Name); Assert.Equal(2, peer.Calls.Count); Assert.Null(cold.Consent);
        await cold.ResumeAsync(); Assert.Equal(saved, cold.Request); Assert.NotNull(cold.Consent); Assert.All(peer.Calls, c => Assert.Equal(saved, c.Request));
        Assert.Equal(1, peer.CopyCount);
        await cold.CancelAsync(); Assert.Null(cold.Request); Assert.Null(cold.Consent); Assert.Null(vault.Pending(saved.Account, saved.Origin));
    }

    [Fact]
    public async Task SecureWriteFailureMakesNoNetworkCallOrSavedClaim()
    {
        var f = Fixture(); var io = new FlakyVault { FailSet = true }; var peer = new Peer(f.Raw);
        var model = Model(f, peer, Vault(io));
        await model.PrepareAsync(f.Inspection);
        Assert.Empty(peer.Calls); Assert.Null(model.Request); Assert.DoesNotContain("exact request is saved", model.Message ?? "");
    }

    [Fact]
    public async Task ForeignResponseAndClosedContextCannotProduceConsent()
    {
        var f = Fixture(); var peer = new Peer(f.Raw) { Foreign = true }; var current = true;
        var model = Model(f, peer, current: () => current);
        await model.PrepareAsync(f.Inspection); Assert.Null(model.Consent); Assert.Single(peer.Calls);
        current = false; await model.ResumeAsync(); Assert.Single(peer.Calls);
        model.Close(); Assert.Null(model.Request); Assert.Empty(model.Pages);
    }

    [Fact]
    public async Task StopKeepsRequestAndIgnoresLateCopyResult()
    {
        var f = Fixture(); var peer = new Peer(f.Raw); var vault = Vault(); var hold = peer.HoldNext();
        var model = Model(f, peer, vault);
        var task = model.PrepareAsync(f.Inspection); await hold.Started.Task;
        var saved = model.Request!; model.Stop(); Assert.False(model.Busy); Assert.True(model.Paused); Assert.Null(model.Consent);
        hold.Release.SetResult(); await task;
        Assert.Null(model.Consent); Assert.Equal(saved, model.Request); Assert.Equal(saved, ProjectFilePreparationRequest.FromJson(vault.Pending(saved.Account, saved.Origin)!));
        await model.ResumeAsync(); Assert.NotNull(model.Consent);
    }

    [Fact]
    public async Task LateStoppedRunCannotUnlockOrReplaceNewRun()
    {
        var f = Fixture(); var peer = new Peer(f.Raw); var model = Model(f, peer);
        var oldGate = peer.HoldNext();
        var first = model.PrepareAsync(f.Inspection); await oldGate.Started.Task;
        var saved = model.Request!; model.Stop(); Assert.False(model.Busy);
        var newGate = peer.HoldNext();
        var second = model.ResumeAsync(); await newGate.Started.Task;
        Assert.True(model.Busy); Assert.False(model.Paused);
        oldGate.Release.SetResult(); await first;
        Assert.True(model.Busy); Assert.Null(model.Consent); Assert.Equal(saved, model.Request); Assert.Equal(ProjectFilePreparationState.Preparing, model.Page?.State);
        newGate.Release.SetResult(); await second;
        Assert.False(model.Busy); Assert.NotNull(model.Consent); Assert.All(peer.Calls, c => Assert.Equal(saved, c.Request));
    }

    [Fact]
    public async Task CloseImmediatelyReleasesControlsAndFencesHeldReply()
    {
        var f = Fixture(); var peer = new Peer(f.Raw); var vault = Vault(); var hold = peer.HoldNext();
        var model = Model(f, peer, vault);
        var task = model.PrepareAsync(f.Inspection); await hold.Started.Task;
        var saved = model.Request!; model.Stop(); model.Close();
        Assert.False(model.Busy); Assert.Null(model.Request); Assert.Empty(model.Pages);
        hold.Release.SetResult(); await task;
        Assert.Null(model.Consent); Assert.Empty(model.Pages); Assert.Null(model.Message);
        Assert.Equal(saved, ProjectFilePreparationRequest.FromJson(vault.Pending(saved.Account, saved.Origin)!));
    }

    [Fact]
    public async Task PausedServiceCannotOfferReadyCopyConsent()
    {
        var f = Fixture(); var model = Model(f, new Peer(f.Raw));
        await model.PrepareAsync(f.Inspection); Assert.NotNull(model.ConsentFor(f.Inspection));
        var paused = new TeamProjectAdoptionInspection(With(f.Raw.Obj("inspection")!, v => v["file_preparation"] = new JsonObject { ["protocol"] = 1, ["enabled"] = false }), f.Inspection.Scope);
        Assert.True(model.Request!.Matches(paused)); Assert.Null(model.ConsentFor(paused)); Assert.NotNull(model.ConsentFor(f.Inspection));
        // An idle Stop must not revoke an already reviewed, ready preparation.
        model.Stop(); Assert.NotNull(model.ConsentFor(f.Inspection));
    }

    [Fact]
    public async Task AnotherWindowClearingSavedRequestRevokesLocalConsent()
    {
        var f = Fixture(); var vault = Vault(); var model = Model(f, new Peer(f.Raw), vault);
        await model.PrepareAsync(f.Inspection); var saved = model.Request!; Assert.NotNull(model.Consent);
        vault.Clear(saved.Account, saved.Origin, saved.ToJson()); await model.LoadAsync();
        Assert.Null(model.Request); Assert.Null(model.Consent); Assert.Empty(model.Pages);
    }

    [Fact]
    public async Task AnExpiredReadyPlanOffersNoConsent()
    {
        var f = Fixture(); var now = DateTimeOffset.UtcNow;
        var model = new ProjectFilePreparationModel(f.Inspection.Scope.Account, f.Inspection.Scope.Origin, Vault(), new Peer(f.Raw), () => true, (_, _) => Task.CompletedTask, () => now);
        await model.PrepareAsync(f.Inspection); Assert.NotNull(model.Consent);
        now = DateTimeOffset.UtcNow.AddDays(2); Assert.Null(model.Consent);
    }

    [Fact]
    public async Task LargeManifestPagesOnlyAtStartAndFinish()
    {
        var f = Fixture();
        var fields = With(f.Raw.Obj("inspection")!, v =>
        {
            var c = v.Obj("contents")!;
            c["file_custody"] = new JsonObject { ["protocol"] = 1, ["stored"] = 101, ["legacy"] = 0, ["unavailable"] = 0 };
            c["attachments"] = 102; c["provider_files"] = 101;
        });
        var inspection = new TeamProjectAdoptionInspection(fields, f.Inspection.Scope); var peer = new PagedPeer();
        var model = Model(f, peer);
        await model.PrepareAsync(inspection);
        Assert.Equal(101, model.Consent?.Count); Assert.Equal(101, peer.Completed.Count);
        Assert.Equal(2, peer.Actions.Count(a => a.IsCheck));
    }

    // ---- the hosted gateway

    [Fact]
    public async Task TheClientUsesTheFixedPrivateGatewayWithExactFrozenBody()
    {
        var f = Fixture(); await using var fx = new Fx(false);
        var backend = new Backend(Fx.Config, fx.Http, fx.Vault, fx.Time, fx.MakeSession(account: f.Request.Account));
        using var transport = new CloudTransport(backend, fx.Http);
        var request = new ProjectFilePreparationRequest(f.Request.Account, TeamRpc.Origin(backend), f.Request.Body, f.Request.ExpectedCount);
        var client = new ProjectFilePreparationClient(backend, transport);
        fx.Http.Reply("POST", "/functions/v1/project-files?action=resolve", 200, "{\"absent\":true}");
        Assert.Null(await client.SendAsync(request, ProjectFilePreparationAction.Resolve));
        var call = fx.Http.Requests.Single(r => r.Path.Contains("project-files"));
        Assert.Equal("POST", call.Method.Method); Assert.EndsWith("/functions/v1/project-files?action=resolve", call.Path); Assert.Equal("no-store", call.Header("Cache-Control"));
        Assert.StartsWith("Bearer ", call.Header("Authorization")); Assert.True(Rec.Same(request.Body, call.Json));

        var page = f.Raw.Obj("ready")!.Clone(); page["request_id"] = request.Body["request_id"]!.DeepClone(); page["scope"] = request.Scope.Body;
        fx.Http.Reply("POST", "/functions/v1/project-files?action=prepare", 200, new JsonObject { ["plan"] = page }.ToJsonString());
        var prepared = await client.SendAsync(request, ProjectFilePreparationAction.Prepare);
        Assert.Equal(ProjectFilePreparationState.Ready, prepared!.State);

        fx.Http.On(r => r.Is("POST", "/functions/v1/project-files?action=copy"), (_, _) =>
        {
            var busy = FakeHandler.Response(429, "{\"code\":\"rate_limited\"}"); busy.Headers.Add("Retry-After", "7"); return Task.FromResult(busy);
        });
        var copy = ProjectFilePreparationAction.Copy(prepared.Id, prepared.Items[0].Id);
        var limited = await Assert.ThrowsAsync<BackendException>(() => client.SendAsync(request, copy));
        Assert.Equal(BackendErrorKind.RateLimited, limited.Kind); Assert.Equal("7", limited.ServerMessage);
        fx.Http.Reply("POST", "/functions/v1/project-files?action=check", 500, "{}");
        await Assert.ThrowsAsync<BackendException>(() => client.SendAsync(request, ProjectFilePreparationAction.Check(prepared.Id, null)));
    }

    [Fact]
    public async Task TheClientRefusesTheWrongAccountBeforeAnyRequest()
    {
        var f = Fixture(); await using var fx = new Fx(true);
        using var transport = new CloudTransport(fx.Backend, fx.Http);
        var request = new ProjectFilePreparationRequest(f.Request.Account, TeamRpc.Origin(fx.Backend), f.Request.Body, f.Request.ExpectedCount);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ProjectFilePreparationClient(fx.Backend, transport).SendAsync(request, ProjectFilePreparationAction.Prepare));
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task ReviewCarriesTheFilePolicyAndTheReviewedConsentComesBack()
    {
        var f = Fixture(); await using var fx = new Fx(false);
        var backend = new Backend(Fx.Config, fx.Http, fx.Vault, fx.Time, fx.MakeSession(account: f.Request.Account));
        var origin = TeamRpc.Origin(backend);
        var scope = new TeamProjectAdoptionScope(f.Request.Account, origin, f.Inspection.Scope.Team, f.Inspection.Scope.Roots, f.Inspection.Scope.Visibility);
        var inspection = new TeamProjectAdoptionInspection(f.Raw.Obj("inspection")!, scope);
        var request = new ProjectFilePreparationRequest(f.Request.Account, origin, f.Request.Body, f.Request.ExpectedCount);
        var consent = new ProjectFileConsent(f.Ready.Id, f.Request.ExpectedCount, ProjectFileConsent.FromPages([f.Ready]).Bytes, request);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_project_adoption", 200, f.Raw.Obj("review")!.ToJsonString());
        var reviewed = await new TeamProjectAdoptionClient(backend).ReviewAsync(inspection, Decisions(f.Raw), null, null, consent);
        Assert.Equal(consent, reviewed.FileConsent); Assert.True(reviewed.CanCommit);
        var sent = fx.Http.Requests.Single(r => r.Path.Contains("taskfold_team_project_adoption")).Json;
        Assert.Equal("review", sent.Str("operation")); Assert.True(Rec.Same(consent.Policy, sent.Obj("body")!["file_policy"]));
    }

    [Fact]
    public void TransferredCopyRetainsExistingUploadReceiptCodec()
    {
        var f = Fixture(); var intent = f.Raw.Obj("taskFileResolveIntent")!;
        var bytes = Convert.FromBase64String(f.Raw.Str("syntheticSourceBase64")!);
        var journal = TaskFileUploadJournal.Create(f.Request.Account, f.Request.Origin, TaskFileTarget.TryParse(intent["target"])!, bytes, intent.Str("name")!, intent.Str("type")!, intent.Str("operation_id"));
        var received = journal.MarkingAttempted().Receiving(System.Text.Encoding.UTF8.GetBytes(new JsonObject { ["receipt"] = f.Raw["taskFileResolveReceipt"]!.DeepClone() }.ToJsonString()));
        Assert.Equal(TaskFilePhase.Published, received.Phase); Assert.Equal(bytes, received.Bytes);
    }

    // ---- inventory (the Mac's TeamProjectFileInventoryTests)

    static (JsonObject Raw, TeamProjectAdoptionScope Scope) InventoryFixture()
    {
        var raw = Load("team-project-file-inventory-v1"); var s = raw.Obj("scope")!;
        Assert.True(raw.Bool("syntheticOnly"));
        return (raw, new TeamProjectAdoptionScope(s.Str("account")!, s.Str("origin")!, s.Str("team_id")!, s.Arr("roots")!.Select(n => n!.GetValue<string>()), TeamProjectAdoptionVisibility.Private));
    }

    [Fact]
    public void RealLocalInspectionDistinguishesReferenceKindsAndKeepsProviderDetailsPrivate()
    {
        var (raw, scope) = InventoryFixture(); var inspection = new TeamProjectAdoptionInspection(raw.Obj("inspection")!, scope);
        var files = inspection.FileInventory!;
        Assert.Equal(3, files.Stored); Assert.Equal(1, files.Legacy); Assert.Equal(1, files.Unavailable); Assert.Equal(4, files.Count);
        Assert.False(inspection.CommitSupported); Assert.False(inspection.FilePreparationSupported);
        var serialized = raw.Obj("inspection")!.ToJsonString();
        foreach (var privateValue in new[] { "storage_object_id", "Do not reveal", "inventory_hash", "/storage/v1/" }) Assert.DoesNotContain(privateValue, serialized);
    }

    [Fact]
    public void StoredReferenceInventoryDoesNotAuthorizeTransferOrStripItsFileRequirement()
    {
        var (raw, scope) = InventoryFixture(); var i = new TeamProjectAdoptionInspection(raw.Obj("inspection")!, scope);
        var review = new TeamProjectAdoptionReview(raw.Obj("review")!, i, []);
        Assert.True(review.NeedsFileCustody); Assert.False(review.CanCommit);
        Assert.ThrowsAny<BackendException>(() => TeamProjectAdoptionCommand.FromReview(review, null, review.Expires.AddSeconds(-60)));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionReview(With(raw.Obj("review")!, v => v["requires_provider_custody"] = false), i, []));
    }

    [Fact]
    public void MalformedFutureAndContradictoryCountsRefuseWithoutNormalizing()
    {
        JsonObject Base() => new() { ["protocol"] = 1, ["stored"] = 3, ["legacy"] = 1, ["unavailable"] = 1 };
        foreach (var key in new[] { "protocol", "stored", "legacy", "unavailable" }) Assert.ThrowsAny<BackendException>(() => new TeamProjectFileInventory(With(Base(), v => v.Remove(key))));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectFileInventory(With(Base(), v => v["provider_path"] = "private")));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectFileInventory(With(Base(), v => v["protocol"] = 2)));
        foreach (var key in new[] { "stored", "legacy", "unavailable" })
            foreach (JsonNode? value in new JsonNode?[] { -1, 0.5, 10001, true, "1", null })
                Assert.ThrowsAny<BackendException>(() => new TeamProjectFileInventory(With(Base(), v => v[key] = value?.DeepClone())));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectFileInventory(With(Base(), v => v["stored"] = 10000)));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectFileInventory(With(Base(), v => v["unavailable"] = 4)));
    }

    [Fact]
    public void InspectionCannotClaimUncountedOrAlreadyApprovedFiles()
    {
        var (raw, scope) = InventoryFixture();
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(With(raw.Obj("inspection")!, v => v.Obj("contents")!["provider_files"] = 0), scope));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionInspection(With(raw.Obj("inspection")!, v => v["commit_supported"] = true), scope));
    }

    [Fact]
    public void ColdRoundTripPreservesExactInventoryAndOlderServerPayloadsStayReadable()
    {
        var (raw, scope) = InventoryFixture(); var original = raw.Obj("inspection")!;
        var copied = Rec.ParseObject(original.ToJsonString());
        var inspection = new TeamProjectAdoptionInspection(copied, scope);
        Assert.True(Rec.Same(original.Obj("contents"), inspection.Contents)); Assert.Equal(inspection, new TeamProjectAdoptionInspection(original, scope));
        var legacy = new TeamProjectAdoptionInspection(With(original, v => v.Obj("contents")!.Remove("file_custody")), scope);
        Assert.Null(legacy.FileInventory); Assert.False(legacy.CommitSupported);
        Assert.True(Rec.Same(new JsonObject { ["protocol"] = 1, ["stored"] = 3, ["legacy"] = 1, ["unavailable"] = 1 }, original.Obj("contents")!["file_custody"]));
    }

    // ---- files, recordings and connections in one review (the Mac's CombinedProjectCustodyTests)

    static (JsonObject Raw, TeamProjectAdoptionInspection Inspection, ProjectFileConsent Files) CombinedFixture()
    {
        var raw = Load("combined-project-custody-v1"); Assert.True(raw.Bool("syntheticOnly"));
        var request = new ProjectFilePreparationRequest(raw.Str("account")!, raw.Str("origin")!, raw.Obj("request")!, (int)raw.Long("expectedCount")!.Value);
        var inspection = new TeamProjectAdoptionInspection(raw.Obj("inspection")!, request.Scope);
        Assert.True(request.Matches(inspection));
        return (raw, inspection, ProjectFileConsent.FromPages([new ProjectFilePreparationPage(raw.Obj("ready")!, request)]));
    }

    static (JsonObject Raw, TeamProjectAdoptionCommand Command) CombinedCommand()
    {
        var (raw, inspection, files) = CombinedFixture();
        var review = new TeamProjectAdoptionReview(raw.Obj("review")!, inspection, Decisions(raw), TeamProjectConnectionPolicy.Pause, TeamProjectRecordingPolicy.PrivateHistory, files);
        Assert.True(review.CanCommit);
        var command = TeamProjectAdoptionCommand.FromReview(review, raw.Obj("command")!.Str("request_id"), review.Expires.AddSeconds(-60));
        Assert.True(Rec.Same(raw.Obj("command"), command.Body));
        return (raw, command);
    }

    [Fact]
    public void OneReviewBindsFilesRecordingsAndConnectionsThroughColdRecovery()
    {
        var (raw, command) = CombinedCommand();
        var cold = TeamProjectAdoptionCommand.FromJson(command.ToJson());
        Assert.Equal(command, cold); Assert.Equal(TeamProjectConnectionPolicy.Pause, cold.ConnectionPolicy); Assert.Equal(TeamProjectRecordingPolicy.PrivateHistory, cold.RecordingPolicy); Assert.NotNull(cold.FileConsent);
        Assert.Equal(command, cold.Confirmed(raw.Obj("receipt")!).Command);
        Assert.True(cold.Confirmed(With(raw.Obj("receipt")!, v => v["replayed"] = true)).Replayed);
    }

    [Fact]
    public void ReceiptCannotOmitOrChangeAnyReviewedEffect()
    {
        var (raw, command) = CombinedCommand(); var receipt = raw.Obj("receipt")!;
        foreach (var key in new[] { "file_transfer", "recording_policy", "recording_count", "unfinished_recording_count", "retained_recording_count", "connection_policy", "connection_effects" })
            Assert.ThrowsAny<BackendException>(() => command.Confirmed(With(receipt, v => v.Remove(key))));
        foreach (var key in new[] { "recording_count", "unfinished_recording_count", "retained_recording_count" })
            Assert.ThrowsAny<BackendException>(() => command.Confirmed(With(receipt, v => v[key] = 0)));
        Assert.ThrowsAny<BackendException>(() => command.Confirmed(With(receipt, v => v.Obj("connection_effects")!["email_routes_paused"] = 0)));
        Assert.ThrowsAny<BackendException>(() => command.Confirmed(With(receipt, v => v.Obj("file_transfer")!["byte_count"] = 0)));
    }

    [Fact]
    public void ReviewCannotSilentlyDropAnyConsent()
    {
        var (raw, inspection, files) = CombinedFixture(); var decisions = Decisions(raw); var review = raw.Obj("review")!;
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionReview(review, inspection, decisions, null, TeamProjectRecordingPolicy.PrivateHistory, files));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionReview(review, inspection, decisions, TeamProjectConnectionPolicy.Pause, null, files));
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionReview(review, inspection, decisions, TeamProjectConnectionPolicy.Pause, TeamProjectRecordingPolicy.PrivateHistory));
    }

    [Fact]
    public void AFileConsentCannotBeSavedForAnotherInspectionOrWithoutItsPolicy()
    {
        var (raw, command) = CombinedCommand();
        var body = command.Body.Clone(); body.Remove("file_policy");
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionCommand(command.Account, command.Origin, body, command.Projects, command.AssignmentsCleared, command.InvitationsClosed,
            command.ConnectionEffects, command.RecordingCount, command.UnfinishedRecordingCount, command.RetainedRecordingCount, command.FileConsent));
        var withoutConsent = command.Body.Clone();
        Assert.ThrowsAny<BackendException>(() => new TeamProjectAdoptionCommand(command.Account, command.Origin, withoutConsent, command.Projects, command.AssignmentsCleared, command.InvitationsClosed,
            command.ConnectionEffects, command.RecordingCount, command.UnfinishedRecordingCount, command.RetainedRecordingCount));
        Assert.NotNull(raw);
    }
}
