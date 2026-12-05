using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Agents;

// The real thing end to end: an MCP client on stdio -> the helper -> a real named pipe -> the runtime -> an in-memory workspace.
public class AgentTransportTests : IDisposable
{
    const string Code = "7Q4-K2M";
    readonly string pipeName = "tf-agent-test-" + Guid.NewGuid().ToString("N")[..12];
    readonly List<IDisposable> disposables = [];
    readonly MemorySecretVault appVault = new(), helperVault = new();
    readonly ScriptedAgentPrompts prompts = new();
    readonly AgentRuntime runtime;
    readonly MemoryAgentWorkspace workspace;
    int launches;

    public AgentTransportTests()
    {
        var snapshot = new Snapshot();
        var row = MutationCapture.NewTask("11111111-1111-4111-8111-111111111111");
        row["title"] = "Send invoices"; row["due_date"] = "2026-10-26";
        snapshot.Rows("tasks").Add(row);
        workspace = new MemoryAgentWorkspace(snapshot);
        runtime = new AgentRuntime(new MemoryAgentState(), appVault, prompts) { Workspace = workspace, Now = () => workspace.Clock };
        runtime.Load();
        runtime.UpdateSettings(s => s with { MainSwitch = true });
        runtime.Upsert(new AgentConnection(Code, "Claude Desktop", AgentKind.ClaudeDesktop, [AutomationScope.Read, AutomationScope.Create], createdAt: workspace.Clock));
    }

    public void Dispose() { foreach (var d in disposables) d.Dispose(); }

    void StartServer() { var s = new AgentPipeServer(runtime, pipeName); disposables.Add(s); s.Start(); }

    NamedPipeHelperEnvironment Env(Action? launch = null) => new(pipeName, () => { launches++; launch?.Invoke(); }, helperVault);

    static MemoryStream Input(params JsonObject[] messages) => new(Encoding.UTF8.GetBytes(string.Concat(messages.Select(m => McpJson.Line(m) + "\n"))));

    static JsonObject Rpc(int id, string method, JsonObject? parameters = null)
    {
        var o = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (parameters is not null) o["params"] = parameters;
        return o;
    }

    static List<JsonObject> Lines(MemoryStream output) => Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => McpJson.Object(l)!).ToList();

    async Task<List<JsonObject>> RunHelper(IAgentHelperEnvironment env, params JsonObject[] messages)
    {
        var output = new MemoryStream();
        var exit = await AgentHelper.RunAsync(Input(messages), output, env, ["--mcp", "--connection", Code], "1.0.0");
        Assert.Equal(0, exit);
        return Lines(output);
    }

    static JsonObject Initialize(int id = 1) => Rpc(id, "initialize", new JsonObject { ["protocolVersion"] = "2025-06-18", ["clientInfo"] = new JsonObject { ["name"] = "Claude Desktop", ["version"] = "1" } });
    static JsonObject ToolCall(int id, string tool, JsonObject? args = null) => Rpc(id, "tools/call", new JsonObject { ["name"] = tool, ["arguments"] = args ?? new JsonObject() });

    [Fact]
    public async Task EndToEnd_PairsOnce_ThenReadsAndAddsTasks()
    {
        StartServer();
        var replies = await RunHelper(Env(), Initialize(), Rpc(2, "tools/list"), ToolCall(3, "list_tasks"), ToolCall(4, "add_tasks", new JsonObject { ["tasks"] = new JsonArray("Book the venue") }));
        Assert.Equal(4, replies.Count);
        Assert.Equal("taskfold", (string?)replies[0]["result"]!["serverInfo"]!["name"]);
        Assert.Equal(9, ((JsonArray)replies[1]["result"]!["tools"]!).Count);
        var list = (JsonObject)McpJson.Object((string)replies[2]["result"]!["content"]![0]!["text"]!)!;
        Assert.Equal("Send invoices", (string?)list["tasks"]![0]!["title"]);
        Assert.False((bool)replies[3]["result"]!["isError"]!);
        Assert.Equal(2, workspace.Rows("tasks").Count);
        // The person was asked exactly once, and the helper now holds the secret the app issued.
        Assert.Equal(["pair:Claude Desktop:7Q4-K2M:False"], prompts.Asked);
        Assert.Equal(appVault.Get("taskfold.agent." + Code), helperVault.Get("taskfold.agent-helper." + Code));
        // A second helper process with the same secret is not asked again.
        var again = await RunHelper(Env(), Initialize(), ToolCall(2, "list_tasks"));
        Assert.False((bool)again[1]["result"]!["isError"]!);
        Assert.Single(prompts.Asked);
    }

    [Fact]
    public async Task SwitchOff_ReachesTheAgentAsAnErrorWithTheMacWording()
    {
        runtime.UpdateSettings(s => s with { MainSwitch = false });
        StartServer();
        var replies = await RunHelper(Env(), Initialize(), ToolCall(2, "list_tasks"));
        Assert.True((bool)replies[1]["result"]!["isError"]!);
        Assert.Equal("AI agents are turned off in Taskfold Settings ▸ Agents.", (string?)replies[1]["result"]!["content"]![0]!["text"]);
        Assert.Empty(prompts.Asked);
    }

    [Fact]
    public async Task Declined_ReachesTheAgent()
    {
        prompts.Pairing = false;
        StartServer();
        var replies = await RunHelper(Env(), Initialize(), ToolCall(2, "list_tasks"));
        Assert.True((bool)replies[1]["result"]!["isError"]!);
        Assert.Contains("was declined in Taskfold", (string?)replies[1]["result"]!["content"]![0]!["text"]);
        Assert.Null(helperVault.Get("taskfold.agent-helper." + Code));
    }

    [Fact]
    public async Task AppNotRunning_IsLaunched_AndTheCallThenWorks()
    {
        var replies = await RunHelper(Env(launch: StartServer), Initialize(), ToolCall(2, "list_tasks"));
        Assert.Equal(1, launches);
        Assert.False((bool)replies[1]["result"]!["isError"]!);
    }

    [Fact]
    public void AppThatCannotBeStarted_GivesAReadableError()
    {
        using var client = new AgentHelperClient(Env(), Code) { LaunchWait = TimeSpan.FromMilliseconds(400) };
        var outcome = client.Call("list_tasks", new JsonObject(), new McpClientInfo("Claude Desktop"));
        Assert.True(outcome.IsError);
        Assert.Contains("isn’t running", outcome.Text);
        Assert.Equal(1, launches);
    }

    [Fact]
    public async Task InvalidCode_StillSpeaksMcp_AndSaysHowToFixIt()
    {
        var output = new MemoryStream();
        await AgentHelper.RunAsync(Input(Initialize(), ToolCall(2, "list_tasks")), output, Env(), ["--mcp", "--connection", "bad"], "1.0.0");
        var replies = Lines(output);
        Assert.True((bool)replies[1]["result"]!["isError"]!);
        Assert.Contains("code isn’t valid", (string?)replies[1]["result"]!["content"]![0]!["text"]);
    }

    [Fact]
    public async Task PipeServer_AnswersGarbageWithARefusal_AndSurvivesIt()
    {
        StartServer();
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(3000);
        await client.WriteAsync(Encoding.UTF8.GetBytes("this is not json\n"));
        var buffer = new byte[4096];
        var count = await client.ReadAsync(buffer);
        var reply = McpJson.Object(Encoding.UTF8.GetString(buffer, 0, count).Trim())!;
        Assert.False((bool)reply["ok"]!);
        Assert.Equal(AgentWire.Reason.Invalid, (string?)reply["reason"]);
        // A call before any hello is refused too.
        await client.WriteAsync(Encoding.UTF8.GetBytes(McpJson.Line(AgentWire.Call("list_tasks", new JsonObject())) + "\n"));
        count = await client.ReadAsync(buffer);
        Assert.Equal(AgentWire.Reason.NotPaired, (string?)McpJson.Object(Encoding.UTF8.GetString(buffer, 0, count).Trim())!["reason"]);
    }

    [Fact]
    public void HelperArguments_AreParsed()
    {
        Assert.True(AgentHelperArgs.IsHelper(["--MCP", "--connection", Code]));
        Assert.False(AgentHelperArgs.IsHelper(["--background"]));
        Assert.Equal(Code, AgentHelperArgs.RawCode(["--mcp", "--connection", Code]));
        Assert.Equal("7q4-k2m", AgentHelperArgs.RawCode(["--mcp", "--connection=7q4-k2m"]));
        Assert.Null(AgentHelperArgs.RawCode(["--mcp"]));
        Assert.Null(AgentHelperArgs.RawCode(["--mcp", "--connection"]));
    }
}
