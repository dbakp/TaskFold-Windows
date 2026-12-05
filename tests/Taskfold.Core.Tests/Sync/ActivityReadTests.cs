using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>The server ledger is read-only on this client: paged by strictly increasing sequence, then the epoch row. No hosted calls (fake transport).</summary>
public class ActivityReadTests
{
    static JsonArray Page(int from, int count)
        => new(Enumerable.Range(from, count).Select(i => (JsonNode?)new JsonObject { ["id"] = "row-" + i, ["sequence"] = i }).ToArray());

    [Fact]
    public async Task TheLedgerIsPagedBySequenceNeverByOffsetThenTheEpochIsRead()
    {
        await using var fx = new Fx();
        fx.Http.ReplyWith("GET", "/rest/v1/task_activity?", r => r.Path.Contains("sequence=gt.0&") ? (200, Page(1, 500).ToJsonString()) : r.Path.Contains("sequence=gt.500&") ? (200, Page(501, 3).ToJsonString()) : (500, "[]"));
        fx.Http.Reply("GET", "/rest/v1/task_activity_epoch", 200, """[{"id":"current","recorded_from":"2026-10-01T00:00:00Z"}]""");

        var (rows, epoch) = await fx.Backend.ReadActivityAsync();

        Assert.Equal(503, rows.Count);
        Assert.Equal("current", Assert.Single(epoch).Id());
        var paths = fx.Http.Requests.Select(r => r.Path).ToList();
        Assert.Equal(3, paths.Count);
        Assert.All(paths.Take(2), p => Assert.DoesNotContain("offset", p));
        Assert.Contains("sequence=gt.500&limit=500", paths[1]);
        Assert.All(fx.Http.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task ANonAdvancingPageIsRejected()
    {
        await using var fx = new Fx();
        fx.Http.Reply("GET", "/rest/v1/task_activity?", 200, Page(5, 2).ToJsonString().Replace("\"sequence\":6", "\"sequence\":5"));
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.ReadActivityAsync());
        Assert.Equal(BackendErrorKind.Rejected, e.Kind);
    }
}
