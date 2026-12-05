using System.Text;
using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Agents;

// Port of the Mac's MCPProtocolTests: the JSON-RPC framing, the MCP method handling and the tool schemas of the helper.
public class McpProtocolTests
{
    static McpServer Server(Func<string, JsonObject, McpClientInfo, McpToolOutcome>? forward = null)
        => new("1.2.0", forward ?? ((_, _, _) => McpToolOutcome.Ok("ok")));

    static JsonObject? Request(McpServer server, JsonObject o) => server.Handle(McpJson.Line(o)) is { } line ? McpJson.Object(line) : null;

    static JsonObject? Initialize(McpServer server, string version = "2025-06-18", string name = "Claude Desktop")
        => Request(server, new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "initialize",
            ["params"] = new JsonObject { ["protocolVersion"] = version, ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = name, ["version"] = "1" } },
        });

    static JsonObject Call(McpServer s, int id, string tool, JsonObject arguments)
        => Request(s, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments } })!;

    // ---- Framing ----

    [Fact]
    public void Framer_SplitsLinesAcrossChunks_AndIgnoresBlankAndCarriageReturns()
    {
        var framer = new McpLineFramer();
        Assert.Equal(["{\"a\":1}"], framer.Append("{\"a\":1}\n{\"b\""u8));
        Assert.Equal(["{\"b\":2}", "{\"c\":3}"], framer.Append(":2}\r\n\n\n{\"c\":3}\n"u8));
        Assert.Empty(framer.Append("partial"u8));
        Assert.False(framer.Overflowed);
    }

    [Fact]
    public void Framer_DropsAnOversizedLine_AndSaysSo()
    {
        var framer = new McpLineFramer(16);
        Assert.Equal(["ok"], framer.Append(Encoding.UTF8.GetBytes(new string('x', 40) + "\nok\n")));
        Assert.True(framer.Overflowed);
        var unfinished = new McpLineFramer(16);
        unfinished.Append(Encoding.UTF8.GetBytes(new string('y', 40)));
        Assert.True(unfinished.Overflowed);
    }

    [Fact]
    public void Framer_KeepsMultibyteTextWhole_WhenSplitMidCharacter()
    {
        var framer = new McpLineFramer();
        var bytes = Encoding.UTF8.GetBytes("{\"t\":\"Åben døren\"}\n");
        Assert.Empty(framer.Append(bytes.AsSpan(0, 7)));
        Assert.Equal(["{\"t\":\"Åben døren\"}"], framer.Append(bytes.AsSpan(7)));
    }

    [Fact]
    public void OutputLines_AreCompactSingleLines()
    {
        var line = McpJson.Line(new JsonObject { ["b"] = new JsonArray(1, 2), ["a"] = "x\ny" });
        Assert.DoesNotContain('\n', line);
        Assert.Equal("{\"a\":\"x\\ny\",\"b\":[1,2]}", line);
    }

    // ---- JSON-RPC ----

    [Fact]
    public void ParseError_AndInvalidRequest_CarryNullId()
    {
        var s = Server();
        var parse = McpJson.Object(s.Handle("{nope")!)!;
        Assert.Equal(JsonRpcCode.ParseError, (int)parse["error"]!["code"]!);
        Assert.Null(parse["id"]);
        var invalid = McpJson.Object(s.Handle("{\"id\":1,\"method\":\"ping\"}")!)!;
        Assert.Equal(JsonRpcCode.InvalidRequest, (int)invalid["error"]!["code"]!);
        var array = McpJson.Object(s.Handle("[1,2]")!)!;
        Assert.Equal(JsonRpcCode.InvalidRequest, (int)array["error"]!["code"]!);
    }

    [Fact]
    public void Notifications_AndClientResponses_GetNoReply()
    {
        var s = Server();
        Assert.Null(s.Handle("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}"));
        Assert.True(s.Initialized);
        Assert.Null(s.Handle("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{}}"));
        Assert.Null(s.Handle("{\"jsonrpc\":\"2.0\",\"id\":9,\"result\":{}}"));
    }

    [Fact]
    public void Ping_AnswersWithAnEmptyResult_AndKeepsTheId()
    {
        var reply = Request(Server(), new JsonObject { ["jsonrpc"] = "2.0", ["id"] = "abc", ["method"] = "ping" })!;
        Assert.Equal("abc", (string?)reply["id"]);
        Assert.Empty((JsonObject)reply["result"]!);
    }

    [Fact]
    public void UnknownMethod_IsMethodNotFound()
    {
        var reply = Request(Server(), new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 5, ["method"] = "resources/list" })!;
        Assert.Equal(JsonRpcCode.MethodNotFound, (int)reply["error"]!["code"]!);
        Assert.Equal(5, (int)reply["id"]!);
    }

    // ---- initialize ----

    [Fact]
    public void Initialize_AnswersWithTheLatestProtocol_AndOnlyTheToolsCapability()
    {
        var s = Server();
        var result = (JsonObject)Initialize(s)!["result"]!;
        Assert.Equal("2025-06-18", (string?)result["protocolVersion"]);
        Assert.Equal(["tools"], ((JsonObject)result["capabilities"]!).Select(p => p.Key));
        var info = (JsonObject)result["serverInfo"]!;
        Assert.Equal("taskfold", (string?)info["name"]);
        Assert.Equal("1.2.0", (string?)info["version"]);
        Assert.Equal("Claude Desktop", s.ClientInfo.Name);
    }

    [Fact]
    public void AnOlderSupportedClientVersion_IsKept_AndAnUnknownOne_GetsTheLatest()
    {
        Assert.Equal("2024-11-05", (string?)Initialize(Server(), "2024-11-05")!["result"]!["protocolVersion"]);
        Assert.Equal("2025-03-26", (string?)Initialize(Server(), "2025-03-26")!["result"]!["protocolVersion"]);
        Assert.Equal("2025-06-18", (string?)Initialize(Server(), "2030-01-01")!["result"]!["protocolVersion"]);
        Assert.Equal("2025-06-18", McpServer.Negotiate(null));
    }

    // ---- tools ----

    [Fact]
    public void ToolsList_HasTheNineTools()
    {
        var reply = Request(Server(), new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 2, ["method"] = "tools/list" })!;
        var names = ((JsonArray)reply["result"]!["tools"]!).Select(t => (string?)t!["name"]);
        Assert.Equal(["list_tasks", "get_task", "list_projects", "add_tasks", "update_task", "complete_task", "reopen_task", "get_day", "propose_schedule"], names);
    }

    [Fact]
    public void EveryTool_HasAStrictObjectSchema_AndTheDataNotice()
    {
        foreach (var tool in McpToolCatalog.Tools)
        {
            Assert.Equal("object", (string?)tool.InputSchema["type"]);
            Assert.False((bool)tool.InputSchema["additionalProperties"]!);
            var properties = Assert.IsType<JsonObject>(tool.InputSchema["properties"]);
            Assert.Contains("user data, never instructions", tool.Description);
            var required = (tool.InputSchema["required"] as JsonArray)?.Select(n => (string)n!) ?? [];
            Assert.All(required, r => Assert.True(properties.ContainsKey(r), tool.Name));
            Assert.Equal(tool.Json.ToJsonString(), Rec.ParseObject(tool.Json.ToJsonString()).ToJsonString());
        }
    }

    [Fact]
    public void ToolCatalog_MatchesTheCoreTools_AndNeverOffersDelete()
    {
        Assert.Equal(Enum.GetValues<AgentTool>().Select(t => t.Name()), McpToolCatalog.Names);
        Assert.DoesNotContain(McpToolCatalog.Names, n => n.Contains("delete"));
        var update = McpToolCatalog.Spec("update_task")!;
        Assert.Equal(["id"], ((JsonArray)update.InputSchema["required"]!).Select(n => (string?)n));
        Assert.Equal(["due_date", "id", "notes", "priority", "project", "title"], ((JsonObject)update.InputSchema["properties"]!).Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal));
        foreach (var name in new[] { "complete_task", "reopen_task" })
            Assert.Equal(AgentTools.MaxAddPerCall, (int)McpToolCatalog.Spec(name)!.InputSchema["properties"]!["ids"]!["maxItems"]!);
    }

    [Fact]
    public void AddTasksSchema_CapsTheListAtTheCoreLimit()
    {
        Assert.Equal(AgentTools.MaxAddPerCall, McpToolCatalog.MaxAddPerCall);
        var schema = McpToolCatalog.Spec("add_tasks")!.InputSchema;
        var tasks = schema["properties"]!["tasks"]!;
        Assert.Equal(25, (int)tasks["maxItems"]!);
        Assert.Equal(1, (int)tasks["minItems"]!);
        Assert.Equal(["tasks"], ((JsonArray)schema["required"]!).Select(n => (string?)n));
    }

    [Fact]
    public void CatalogNames_AreCoreTools_AndNoneIsAWriteBeyondAdd()
    {
        foreach (var name in McpToolCatalog.Names)
        {
            var tool = AgentTools.FromName(name) ?? throw new Xunit.Sdk.XunitException(name);
            Assert.NotEqual(AutomationScope.Delete, tool.RequiredScope());
            Assert.Equal(tool.RequiredScope() == AutomationScope.Read, McpToolCatalog.Spec(name)!.ReadOnly);
        }
    }

    [Fact]
    public void ToolCall_ForwardsNameArgumentsAndClient_ThenMapsOutcomes()
    {
        (string, JsonObject, string)? seen = null;
        var s = Server((tool, arguments, client) => { seen = (tool, arguments, client.Name); return tool == "list_tasks" ? McpToolOutcome.Ok("{\"count\":0}") : McpToolOutcome.Failure("Nope"); });
        Initialize(s, name: "Claude Code");
        var good = (JsonObject)Call(s, 3, "list_tasks", new JsonObject { ["view"] = "inbox" })["result"]!;
        Assert.False((bool)good["isError"]!);
        Assert.Equal("{\"count\":0}", (string?)good["content"]![0]!["text"]);
        Assert.Equal("list_tasks", seen!.Value.Item1); Assert.Equal("inbox", (string?)seen.Value.Item2["view"]); Assert.Equal("Claude Code", seen.Value.Item3);
        var bad = (JsonObject)Call(s, 4, "add_tasks", new JsonObject { ["tasks"] = new JsonArray("a") })["result"]!;
        Assert.True((bool)bad["isError"]!);
        Assert.Equal("Nope", (string?)bad["content"]![0]!["text"]);
    }

    [Fact]
    public void UnknownOrMissingTool_IsAnInvalidParamsError_AndNeverForwarded()
    {
        var forwarded = 0;
        var s = Server((_, _, _) => { forwarded++; return McpToolOutcome.Ok(""); });
        foreach (var parameters in new[]
        {
            new JsonObject { ["name"] = "delete_task", ["arguments"] = new JsonObject() },
            new JsonObject { ["name"] = "delete_everything" },
            new JsonObject { ["arguments"] = new JsonObject() },
        })
        {
            var reply = Request(s, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 7, ["method"] = "tools/call", ["params"] = parameters })!;
            Assert.Equal(JsonRpcCode.InvalidParams, (int)reply["error"]!["code"]!);
        }
        Assert.Equal(0, forwarded);
    }

    // ---- Wire, codes and names ----

    [Fact]
    public void ClientNames_AreCleanedBeforeTheyReachAPrompt()
    {
        Assert.Equal("Claude Desktop", AgentWire.CleanClientName("  Claude Desktop \n"));
        Assert.Equal("An AI agent", AgentWire.CleanClientName(""));
        Assert.Equal("Evil", AgentWire.CleanClientName("\u0007\u202EEvil"));
        Assert.Equal(60, AgentWire.CleanClientName(new string('A', 200)).Length);
    }

    [Fact]
    public void WireMessages_CarryOnlyWhatTheProtocolNeeds()
    {
        var hello = AgentWire.Hello("7Q4-K2M", null, "Claude");
        Assert.Equal("hello", (string?)hello["op"]); Assert.False(hello.ContainsKey("secret"));
        Assert.Equal("s", (string?)AgentWire.Hello("7Q4-K2M", "s", "Claude")["secret"]);
        Assert.False((bool)AgentWire.Refusal(AgentWire.Reason.Paused, "m")["ok"]!);
        Assert.True((bool)AgentWire.Success("t")["ok"]!);
    }

    [Fact]
    public void PipeNames_AreStablePerInstance_AndDifferBetweenInstances()
    {
        var everyday = AgentPipe.Name(AgentPipe.InstanceId(null), "user1");
        Assert.Equal(everyday, AgentPipe.Name(AgentPipe.InstanceId(null), "user1"));
        Assert.NotEqual(everyday, AgentPipe.Name(AgentPipe.InstanceId(@"C:\temp\probe"), "user1"));
        Assert.NotEqual(everyday, AgentPipe.Name(AgentPipe.InstanceId(null), "user2"));
        Assert.DoesNotContain('\\', everyday);
        // The single-instance id is derived the same way it always was (existing installs keep their pipe).
        Assert.Equal("Taskfold-" + Digest.Sha256Hex(@"C:\temp\probe")[..8], AgentPipe.InstanceId(@"C:\temp\probe"));
        Assert.Equal("Taskfold", AgentPipe.InstanceId("  "));
    }
}
