using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class WebhookTests
{
    const string Account = Fx.Account;
    const string Origin = Fx.Host;
    static string Id(int n) => $"00000000-0000-4000-8000-{n:D12}";
    static JsonObject J(string s) => Rec.ParseObject(s);
    static byte[] Bytes() => Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

    static WebhookDraft Draft(string scope = "all", string? project = null)
        => new(Account, Origin, "Receiver", "https://receiver.example/events", scope, project, [WebhookEvent.Updated, WebhookEvent.Created], 30, Id(7), Bytes);

    static JsonObject Summary() => J("""{"version":1,"pending":1,"retained_bytes":10,"missed":0,"delivered":4,"failed":0,"capture_issue":null,"blocked_reason":null,"last_error":null,"missed_since":null,"missed_until":null,"last_success":"2026-06-01T10:00:00Z","last_failure":null}""");

    static JsonObject Conn(string state = "pending", string id = "00000000-0000-4000-8000-000000000007")
    {
        var row = J($$"""{"id":"{{id}}","revision":"{{Id(9)}}","name":"Receiver","origin":"https://receiver.example","scope":"all","state":"{{state}}","project_id":null,"events":["task.created","task.updated"],"created_at":"2026-06-01T00:00:00Z","expires_at":"2026-07-01T00:00:00Z","verified_at":null,"revoked_at":null}""");
        row["delivery"] = Summary();
        return row;
    }

    static JsonObject EventRow() => J($$"""{"id":"{{Id(30)}}","type":"task.updated","status":"failed","task_id":"{{Id(31)}}","task_generation":"{{Id(32)}}","parts":3,"parts_delivered":1,"attempts":2,"manual_retries":0,"created_at":"2026-06-01T00:00:00Z","expires_at":"2026-06-02T00:00:00Z","next_attempt_at":"2026-06-01T01:00:00Z","finished_at":null,"error":"temporary","http_status":503}""");

    [Fact]
    public void SecretVectorAndBodyMatchTheMac()
    {
        var d = Draft();
        Assert.Equal("tfwh_v1_AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8", d.Secret);
        Assert.DoesNotContain(d.Secret, d.ToString());
        var b = d.Body();
        Assert.Equal(d.Secret, b.Str("secret"));
        Assert.True(b.ContainsKey("project_id") && b["project_id"] is null);
        Assert.Equal("""["task.created","task.updated"]""", b["events"]!.ToJsonString());
        Assert.Equal(30, (int)b["ttl_days"]!);
        Assert.Equal(new[] { "endpoint", "events", "id", "name", "project_id", "scope", "secret", "ttl_days" }, b.Select(p => p.Key).OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void ReceiverRules()
    {
        Assert.True(WebhookRules.SameReceiverOrigin("https://receiver.example", "https://RECEIVER.example:443/path?private=x"));
        Assert.True(WebhookRules.SameReceiverOrigin("https://[2606:4700:4700::1111]", "https://[2606:4700:4700:0:0:0:0:1111]/events"));
        Assert.False(WebhookRules.SameReceiverOrigin("https://other.example", "https://receiver.example/events"));
        foreach (var bad in new[] { "http://receiver.example/", "https://user:pass@receiver.example/", "https://receiver.example/#secret", "https://receiver.example:444/", "https://receiver.example/ bad" })
            Assert.False(WebhookRules.Endpoint(bad), bad);
        Assert.True(WebhookRules.Endpoint("https://receiver.example:443/events?a=b"));
        Assert.ThrowsAny<Exception>(() => new WebhookDraft(Account, Origin, "Bad", "https://receiver.example", "project", null, [WebhookEvent.Created], 30));
        Assert.ThrowsAny<Exception>(() => new WebhookDraft(Account, Origin, "Bad", "https://receiver.example", "inbox", null, [], 30));
        Assert.ThrowsAny<Exception>(() => new WebhookDraft(Account, Origin, "Bad", "https://receiver.example", "inbox", null, [WebhookEvent.Created], 7));
        Assert.ThrowsAny<Exception>(() => new WebhookDraft(Account, Origin, " padded", "https://receiver.example", "inbox", null, [WebhookEvent.Created], 30));
    }

    [Fact]
    public void StrictMetadata()
    {
        Assert.Equal(1, WebhookConnection.Parse(Conn()).Delivery.Pending);
        foreach (var (k, v) in new (string, JsonNode?)[] { ("revision", "bad"), ("events", new JsonArray("task.other")), ("delivery", null), ("origin", "https://receiver.example/private?secret=x"), ("state", "enabled") })
        {
            var row = Conn(); row[k] = v;
            Assert.ThrowsAny<Exception>(() => WebhookConnection.Parse(row));
        }
        var s = Summary(); s["missed"] = 3; s["capture_issue"] = "event_quota";
        Assert.Contains("3 changes", WebhookDelivery.Parse(s).Recovery);
        s["pending"] = 257;
        Assert.ThrowsAny<Exception>(() => WebhookDelivery.Parse(s));
        var e = WebhookHistoryEvent.Parse(EventRow());
        Assert.Equal(1, e.PartsDelivered);
        Assert.True(e.Retryable(DateTimeOffset.Parse("2026-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture)));
        var bad = EventRow(); bad["parts_delivered"] = 4;
        Assert.ThrowsAny<Exception>(() => WebhookHistoryEvent.Parse(bad));
    }

    [Fact]
    public async Task CreateSendsTheDraftBodyWithTheSecretAndChecksTheEcho()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/functions/v1/automation-webhooks", 200, $$"""{"account":"{{Account}}","subscription":{{Conn().ToJsonString()}} }""");
        var d = Draft();
        var c = await new WebhookClient(fx.Backend).CreateAsync(d);
        Assert.Equal("pending", c.State);
        var req = fx.Http.Requests[0];
        Assert.Equal("https://example.test/functions/v1/automation-webhooks", req.Url);
        Assert.Equal("1", req.Header("X-Taskfold-Automation"));
        Assert.Equal("no-store", req.Header("Cache-Control"));
        Assert.Equal("create", req.Json.Str("action"));
        Assert.Equal(d.Body().ToJsonString(), req.Json.Obj("body")!.ToJsonString());
    }

    [Fact]
    public async Task CreateRejectsAnEchoForADifferentReceiver()
    {
        await using var fx = new Fx();
        var row = Conn(); row["origin"] = "https://elsewhere.example";
        fx.Http.Reply("POST", "/functions/v1/automation-webhooks", 200, $$"""{"account":"{{Account}}","subscription":{{row.ToJsonString()}} }""");
        await Assert.ThrowsAnyAsync<Exception>(() => new WebhookClient(fx.Backend).CreateAsync(Draft()));
    }

    [Fact]
    public async Task ListIsBoundedAndPaged()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/functions/v1/automation-webhooks", 200, $$"""{"account":"{{Account}}","subscriptions":[{{Conn().ToJsonString()}}],"next_cursor":"{{Id(7)}}"}""");
        var page = await new WebhookClient(fx.Backend).ListAsync(Account, Origin, Id(5), true);
        Assert.Equal(Id(7), page.NextCursor);
        Assert.True(Rec.Same(J($$"""{"action":"list","body":{"limit":25,"include_inactive":true,"cursor":"{{Id(5)}}"} }"""), fx.Http.Requests[0].Json));
    }

    [Fact]
    public async Task ControlsKeepTheSameIntentAndRequireBoundConfirmation()
    {
        await using var fx = new Fx();
        var ids = new Queue<string>([Id(50), Id(51)]);
        var client = new WebhookClient(fx.Backend, ids.Dequeue);
        var c = WebhookConnection.Parse(Conn("active"));
        var body = client.ControlBody("pause", c);
        Assert.True(Rec.Same(J($$"""{"id":"{{Id(7)}}","request_id":"{{Id(50)}}","revision":"{{Id(9)}}"}"""), body));
        var paused = Conn("paused");
        fx.Http.Reply("POST", "/functions/v1/automation-webhooks", 200, $$"""{"account":"{{Account}}","subscription":{{paused.ToJsonString()}},"command":{"request_id":"{{Id(50)}}","applied":true} }""");
        Assert.Equal("paused", (await client.ControlAsync("pause", body, Account, Origin)).State);
        fx.Http.Clear();
        fx.Http.Reply("POST", "/functions/v1/automation-webhooks", 200, $$"""{"account":"{{Account}}","subscription":{{paused.ToJsonString()}},"command":{"request_id":"{{Id(99)}}","applied":true} }""");
        await Assert.ThrowsAnyAsync<Exception>(() => client.ControlAsync("pause", body, Account, Origin));
        Assert.Equal(fx.Http.Requests[0].Body, fx.Http.Requests[1].Body);
        Assert.Equal("pause", fx.Http.Requests[0].Json.Str("action"));
    }

    [Fact]
    public async Task VerifyRevokeAndRetryDelivery()
    {
        await using var fx = new Fx();
        var client = new WebhookClient(fx.Backend, () => Id(60));
        var c = WebhookConnection.Parse(Conn("active"));
        var verify = client.ControlBody("verify", c);
        Assert.Equal(Id(60), verify.Str("attempt_id"));
        fx.Http.Reply("POST", "/functions/v1/automation-webhooks", 200, $$"""{"account":"{{Account}}","subscription":{{Conn("active").ToJsonString()}},"verification":{"attempt_id":"{{Id(60)}}","outcome":"verified"} }""");
        await client.ControlAsync("verify", verify, Account, Origin);
        fx.Http.Clear();
        fx.Http.Reply("POST", "/functions/v1/automation-webhooks", 200, $$"""{"account":"{{Account}}","subscription":{{Conn("active").ToJsonString()}} }""");
        await Assert.ThrowsAnyAsync<Exception>(() => client.ControlAsync("revoke", client.ControlBody("revoke", c), Account, Origin));
        fx.Http.Clear();
        var e = WebhookHistoryEvent.Parse(EventRow());
        var retry = client.RetryBody(c, e);
        Assert.True(Rec.Same(J($$"""{"id":"{{Id(7)}}","event_id":"{{Id(30)}}","request_id":"{{Id(60)}}"}"""), retry));
        fx.Http.Reply("POST", "/functions/v1/automation-webhooks", 200, $$"""{"account":"{{Account}}","subscription":{{Conn("active").ToJsonString()}},"retry":{"request_id":"{{Id(60)}}","event_id":"{{Id(30)}}","applied":true},"event":{{EventRow().ToJsonString()}} }""");
        await client.ControlAsync("retry_delivery", retry, Account, Origin);
        Assert.Equal("retry_delivery", fx.Http.Requests[^1].Json.Str("action"));
    }

    [Fact]
    public async Task HistoryAndCancel()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/functions/v1/automation-webhooks", 200, $$"""{"account":"{{Account}}","subscription":{{Conn("active").ToJsonString()}},"events":[{{EventRow().ToJsonString()}}],"next_cursor":"{{Id(30)}}" }""");
        var client = new WebhookClient(fx.Backend);
        var page = await client.HistoryAsync(Id(7), Account, Origin);
        Assert.Single(page.Events);
        Assert.Equal(Id(30), page.NextCursor);
        Assert.True(Rec.Same(J($$"""{"action":"history","body":{"id":"{{Id(7)}}","limit":25} }"""), fx.Http.Requests[0].Json));
        fx.Http.Clear();
        fx.Http.Reply("POST", "/functions/v1/automation-webhooks", 200, $$"""{"account":"{{Account}}","id":"{{Id(7)}}","cancelled":true}""");
        await client.CancelAsync(Id(7), Account, Origin);
        Assert.True(Rec.Same(J($$"""{"action":"cancel","body":{"id":"{{Id(7)}}"} }"""), fx.Http.Requests[1].Json));
    }

    [Fact]
    public async Task AForeignAccountReplyIsRejected()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/functions/v1/automation-webhooks", 200, $$"""{"account":"{{Id(99)}}","subscriptions":[],"next_cursor":null}""");
        await Assert.ThrowsAnyAsync<Exception>(() => new WebhookClient(fx.Backend).ListAsync(Account, Origin));
    }
}
