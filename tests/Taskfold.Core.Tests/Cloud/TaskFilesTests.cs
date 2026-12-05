using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class TaskFilesTests
{
    const string Op = "aaaaaaaa-0000-4000-8000-000000000001", Team = "aaaaaaaa-0000-4000-8000-000000000002", Proj = "aaaaaaaa-0000-4000-8000-000000000003",
        TaskId = "aaaaaaaa-0000-4000-8000-000000000004", Gen = "aaaaaaaa-0000-4000-8000-000000000005", Object = "aaaaaaaa-0000-4000-8000-000000000006";
    static readonly TaskFileTarget Target = new(Team, Proj, TaskId, Gen);
    static readonly byte[] Data = Encoding.UTF8.GetBytes("hello file");

    static TaskFileIntent Intent(string name = "notes.txt", string type = "text/plain") => TaskFileIntent.Create(Target, Data, name, type, Op);

    static string ReceiptJson(TaskFileIntent i, string state = "published", string account = Fx.Account)
    {
        var attachment = state == "published"
            ? new JsonObject { ["id"] = i.OperationId, ["storage_object_id"] = Object, ["name"] = i.Name, ["size"] = i.ByteCount, ["type"] = i.Type, ["sha256"] = i.Sha256, ["uploadedAt"] = "2026-12-05T10:00:00.123Z" }
            : null;
        return new JsonObject { ["receipt"] = new JsonObject { ["protocol"] = 1, ["account"] = account, ["operation_id"] = i.OperationId, ["target"] = Target.ToJson(), ["state"] = state, ["attachment"] = attachment } }.ToJsonString();
    }

    [Fact]
    public void LimitsAndNamesFollowTheGateway()
    {
        Assert.Equal(5_242_880, TaskFileRules.MaximumBytes);
        Assert.Equal(7, TaskFileRules.Types.Count);
        Assert.True(TaskFileRules.ValidName("a.txt")); Assert.False(TaskFileRules.ValidName("")); Assert.False(TaskFileRules.ValidName("."));
        Assert.False(TaskFileRules.ValidName("..")); Assert.False(TaskFileRules.ValidName("a/b")); Assert.False(TaskFileRules.ValidName("a\\b"));
        Assert.False(TaskFileRules.ValidName("a\nb")); Assert.False(TaskFileRules.ValidName(new string('x', 241))); Assert.True(TaskFileRules.ValidName(new string('x', 240)));
        Assert.True(TaskFileRules.ValidSize(5 * 1024 * 1024)); Assert.False(TaskFileRules.ValidSize(5 * 1024 * 1024 + 1)); Assert.False(TaskFileRules.ValidSize(0));
        Assert.False(TaskFileRules.ValidId("AAAAAAAA-0000-4000-8000-000000000001")); Assert.False(TaskFileRules.ValidId("00000000-0000-0000-0000-000000000000"));
        Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", TaskFileRules.Digest(Encoding.UTF8.GetBytes("hello")));
        Assert.Throws<BackendException>(() => TaskFileIntent.Create(Target, Data, "x.exe", "application/x-msdownload", Op));
        Assert.Throws<BackendException>(() => TaskFileIntent.Create(Target, [], "x.txt", "text/plain", Op));
    }

    [Fact]
    public void TheIntentIsExactlyTheSixKeyWireObject()
    {
        var i = Intent();
        Assert.True(Rec.Same(Rec.ParseObject($$"""
            {"operation_id":"{{Op}}","target":{"team_id":"{{Team}}","project_id":"{{Proj}}","task_id":"{{TaskId}}","task_generation":"{{Gen}}"},
             "name":"notes.txt","type":"text/plain","byte_count":10,"sha256":"{{TaskFileRules.Digest(Data)}}"}
            """), i.ToJson()));
    }

    [Fact]
    public async Task PublishPostsTheIntentAndBase64Bytes()
    {
        await using var fx = new Fx();
        using var transport = new CloudTransport(fx.Backend, fx.Http);
        var i = Intent();
        fx.Http.Reply("POST", "/functions/v1/task-files", 200, ReceiptJson(i));
        var receipt = await new TaskFileClient(fx.Backend, transport).PublishAsync(i, Data);

        Assert.Equal(TaskFilePhase.Published, receipt.Phase);
        Assert.Equal(Object, receipt.Attachment!.Str("storage_object_id"));
        var r = fx.Http.Requests.Single();
        Assert.Equal("POST", r.Method.Method);
        Assert.Equal("https://example.test/functions/v1/task-files?action=publish", r.Url);
        Assert.Equal("anon-key", r.Header("apikey"));
        Assert.Equal("Bearer access-1", r.Header("Authorization"));
        Assert.Equal("no-store", r.Header("Cache-Control"));
        Assert.Equal("application/json", r.Header("Content-Type"));
        var body = r.Json;
        Assert.Equal(new[] { "bytes_base64", "intent" }, body.Select(k => k.Key).Order());
        Assert.Equal(Convert.ToBase64String(Data), body.Str("bytes_base64"));
        Assert.True(Rec.Same(i.ToJson(), body["intent"]));
    }

    [Fact]
    public async Task ResolveAndCancelSendOnlyTheOperationId()
    {
        await using var fx = new Fx();
        using var transport = new CloudTransport(fx.Backend, fx.Http);
        var i = Intent();
        fx.Http.Reply("POST", "/functions/v1/task-files?action=resolve", 200, ReceiptJson(i, "reserved"));
        fx.Http.Reply("POST", "/functions/v1/task-files?action=cancel", 200, ReceiptJson(i, "cancelled"));
        var client = new TaskFileClient(fx.Backend, transport);
        var pending = await client.ResolveAsync(i);
        Assert.Equal(TaskFilePhase.Attempted, pending.Phase); Assert.False(pending.Resolved);
        var stopped = await client.CancelAsync(i);
        Assert.Equal(TaskFilePhase.Cancelled, stopped.Phase); Assert.True(stopped.Resolved);
        Assert.Equal($$"""{"operation_id":"{{Op}}"}""", fx.Http.Requests[0].Body);
        Assert.Equal("https://example.test/functions/v1/task-files?action=cancel", fx.Http.Requests[1].Url);
    }

    [Fact]
    public async Task ASenderStopReceiptIsAccepted()
    {
        await using var fx = new Fx();
        using var transport = new CloudTransport(fx.Backend, fx.Http);
        var i = Intent();
        var stop = new JsonObject { ["receipt"] = new JsonObject { ["protocol"] = 1, ["sender_stop_protocol"] = 1, ["account"] = Fx.Account, ["operation_id"] = Op, ["state"] = "cancelled" } };
        fx.Http.Reply("POST", "/functions/v1/task-files", 200, stop.ToJsonString());
        Assert.Equal(TaskFilePhase.Cancelled, (await new TaskFileClient(fx.Backend, transport).CancelAsync(i)).Phase);
    }

    [Fact]
    public async Task AReceiptForAnotherAccountOperationTargetOrFileIsRefused()
    {
        var i = Intent();
        foreach (var bad in new[]
        {
            ReceiptJson(i, account: "someone-else"),
            ReceiptJson(Intent() with { OperationId = "bbbbbbbb-0000-4000-8000-000000000001" }),
            ReceiptJson(i).Replace("text/plain", "image/png"),
            ReceiptJson(i).Replace(i.Sha256, new string('0', 64)),
            ReceiptJson(i).Replace("\"size\":10", "\"size\":11"),
            ReceiptJson(i).Replace("2026-12-05T10:00:00.123Z", "yesterday"),
            ReceiptJson(i, "reserved").Replace("\"attachment\":null", "\"attachment\":{}"),
            ReceiptJson(i, "weird"),
            """{"receipt":{"protocol":1},"extra":1}""",
            "not json",
        })
            Assert.Throws<BackendException>(() => TaskFileReceipt.Parse(bad, Fx.Account, i));
    }

    [Fact]
    public void PublishRefusesBytesThatDoNotMatchTheIntent()
    {
        Assert.Throws<BackendException>(() => TaskFileClient.PublishBody(Intent(), Encoding.UTF8.GetBytes("different")));
    }

    [Fact]
    public async Task DownloadPostsTheThreeIdsAndVerifiesTheBytes()
    {
        await using var fx = new Fx();
        using var transport = new CloudTransport(fx.Backend, fx.Http);
        var attachment = new JsonObject { ["id"] = Op, ["storage_object_id"] = Object, ["name"] = "n", ["size"] = 10, ["type"] = "text/plain", ["sha256"] = TaskFileRules.Digest(Data), ["uploadedAt"] = "2026-12-05T10:00:00Z" };
        var binary = new byte[] { 0, 255, 128, 10, 13, 200, 1, 2, 3, 4 };
        attachment["size"] = binary.Length; attachment["sha256"] = TaskFileRules.Digest(binary);
        fx.Http.On(r => r.Is("POST", "/functions/v1/task-files?action=download"), (_, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(binary) }));
        var bytes = await new TaskFileClient(fx.Backend, transport).DownloadAsync(attachment, Target);
        Assert.Equal(binary, bytes);
        Assert.Equal($$"""{"object_id":"{{Object}}","task_id":"{{TaskId}}","task_generation":"{{Gen}}"}""", fx.Http.Requests.Single().Body);

        fx.Http.Clear();
        fx.Http.On(r => r.Is("POST", "/functions/v1/task-files"), (_, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4, 5, 6, 7, 8, 9, 9]) }));
        await Assert.ThrowsAsync<BackendException>(() => new TaskFileClient(fx.Backend, transport).DownloadAsync(attachment, Target));
    }

    [Fact]
    public async Task ARateLimitNoticeBecomesARateLimitedErrorWithItsDelay()
    {
        await using var fx = new Fx();
        using var transport = new CloudTransport(fx.Backend, fx.Http);
        fx.Http.On(r => r.Is("POST", "/functions/v1/task-files"), (_, _) =>
        {
            var m = new HttpResponseMessage((System.Net.HttpStatusCode)429) { Content = new StringContent("""{"error":"rate_limited"}""") };
            m.Headers.TryAddWithoutValidation("Retry-After", "7");
            return Task.FromResult(m);
        });
        var e = await Assert.ThrowsAsync<BackendException>(() => new TaskFileClient(fx.Backend, transport).ResolveAsync(Intent()));
        Assert.Equal(BackendErrorKind.RateLimited, e.Kind);
        Assert.Equal("7", e.ServerMessage);
    }

    [Fact]
    public void RetryDelayNeedsABoundedHeaderAndTheExactNotice()
    {
        byte[] B(string s) => Encoding.UTF8.GetBytes(s);
        Assert.Equal(7, FileServiceRetryDelay.TryParse("7", B("""{"code":"rate_limited"}"""))!.Seconds);
        Assert.Equal(60, FileServiceRetryDelay.TryParse("60", B("""{"error":"rate_limited"}"""))!.Seconds);
        Assert.Null(FileServiceRetryDelay.TryParse("0", B("""{"code":"rate_limited"}""")));
        Assert.Null(FileServiceRetryDelay.TryParse("61", B("""{"code":"rate_limited"}""")));
        Assert.Null(FileServiceRetryDelay.TryParse("07", B("""{"code":"rate_limited"}""")));
        Assert.Null(FileServiceRetryDelay.TryParse("5 ", B("""{"code":"rate_limited"}""")));
        Assert.Null(FileServiceRetryDelay.TryParse(null, B("""{"code":"rate_limited"}""")));
        Assert.Null(FileServiceRetryDelay.TryParse("5", B("""{"code":"rate_limited","x":1}""")));
        Assert.Null(FileServiceRetryDelay.TryParse("5", B("""{"code":"other"}""")));
        Assert.Null(FileServiceRetryDelay.TryParse("5", new byte[2000]));
    }

    [Fact]
    public async Task A401RefreshesOnceAndRetries()
    {
        await using var fx = new Fx();
        using var transport = new CloudTransport(fx.Backend, fx.Http);
        var i = Intent();
        var calls = 0;
        fx.Http.Reply("POST", "/auth/v1/token?grant_type=refresh_token", 200, fx.TokenResponse("access-2", "refresh-2"));
        fx.Http.ReplyWith("POST", "/functions/v1/task-files", r => ++calls == 1 ? (401, "{}") : (200, ReceiptJson(i, "reserved")));
        await new TaskFileClient(fx.Backend, transport).ResolveAsync(i);
        var sent = fx.Http.Matching("POST", "/functions/v1/task-files");
        Assert.Equal("Bearer access-1", sent[0].Header("Authorization"));
        Assert.Equal("Bearer access-2", sent[1].Header("Authorization"));
    }
}
