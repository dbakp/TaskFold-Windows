using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

// The two ends of the agent link: the app listens on a per-user named pipe, and the helper (Taskfold.exe --mcp) speaks MCP over
// stdio to the agent and forwards each call over that pipe. Same shape as the Mac's Unix socket, with the same newline-delimited JSON.
// Nothing here listens on a network port: a named pipe created with CurrentUserOnly is reachable by this Windows account only.

/// <summary>The app's end: accepts helper connections and answers their hello and call messages through <see cref="AgentRuntime"/>.</summary>
public sealed class AgentPipeServer : IDisposable
{
    /// <summary>At most this many helpers at once (one per running agent app is normal).</summary>
    public const int MaxClients = 8;

    readonly AgentRuntime runtime;
    readonly CancellationTokenSource cts = new();
    Task? loop;
    int active;

    /// <summary>Creates a server. <paramref name="pipeName"/> defaults to the pipe of this app instance.</summary>
    public AgentPipeServer(AgentRuntime runtime, string? pipeName = null)
    {
        this.runtime = runtime;
        PipeName = pipeName ?? AgentPipe.CurrentName();
    }

    /// <summary>The pipe name.</summary>
    public string PipeName { get; }

    /// <summary>Starts accepting connections. Safe to call once.</summary>
    public void Start() => loop ??= Task.Run(() => ListenAsync(cts.Token));

    async Task ListenAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                var connected = server; server = null;
                if (Interlocked.Increment(ref active) > MaxClients) { Interlocked.Decrement(ref active); await connected.DisposeAsync().ConfigureAwait(false); continue; }
                _ = Task.Run(() => ServeAsync(connected, token), CancellationToken.None);
            }
            catch (OperationCanceledException) { server?.Dispose(); return; }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
            {
                server?.Dispose();
                if (!token.IsCancellationRequested) await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        var link = new AgentLink();
        var framer = new McpLineFramer();
        var buffer = new byte[16 * 1024];
        try
        {
            while (!token.IsCancellationRequested)
            {
                var count = await pipe.ReadAsync(buffer, token).ConfigureAwait(false);
                if (count == 0) break;
                foreach (var line in framer.Append(buffer.AsSpan(0, count)))
                {
                    var reply = McpJson.Object(line) is { } request
                        ? await runtime.HandleAsync(link, request).ConfigureAwait(false)
                        : AgentWire.Refusal(AgentWire.Reason.Invalid, "Taskfold didn’t understand that request.");
                    await WriteLineAsync(pipe, reply, token).ConfigureAwait(false);
                }
                if (framer.Overflowed)
                {
                    await WriteLineAsync(pipe, AgentWire.Refusal(AgentWire.Reason.Invalid, "That request was too large."), token).ConfigureAwait(false);
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { /* the helper went away */ }
        finally
        {
            Interlocked.Decrement(ref active);
            await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal static async Task WriteLineAsync(Stream stream, JsonObject value, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(McpJson.Line(value) + "\n");
        await stream.WriteAsync(bytes, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    /// <summary>Stops listening.</summary>
    public void Dispose()
    {
        cts.Cancel();
        try { loop?.Wait(500); } catch (Exception) { /* cancelled */ }
        cts.Dispose();
    }
}

/// <summary>What the helper needs from its surroundings, so the real pipe and a test pipe are the same code.</summary>
public interface IAgentHelperEnvironment
{
    /// <summary>A connected stream to the app, or null when the app is not listening.</summary>
    Stream? TryConnect(int timeoutMs);
    /// <summary>Starts Taskfold in the background (the app keeps itself to one instance).</summary>
    void LaunchApp();
    /// <summary>The secret this helper was given for a connection, or null.</summary>
    string? GetSecret(string code);
    /// <summary>Remembers the secret the app issued.</summary>
    void SetSecret(string code, string secret);
}

/// <summary>The real environment: the per-user named pipe, a launch delegate and a secret vault.</summary>
public sealed class NamedPipeHelperEnvironment(string pipeName, Action launchApp, ISecretVault vault) : IAgentHelperEnvironment
{
    static string Key(string code) => "taskfold.agent-helper." + code;

    /// <inheritdoc />
    public Stream? TryConnect(int timeoutMs)
    {
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        try { client.Connect(timeoutMs); return client; }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException) { client.Dispose(); return null; }
    }

    /// <inheritdoc />
    public void LaunchApp() { try { launchApp(); } catch (Exception) { /* reported as "couldn't start" by the caller */ } }
    /// <inheritdoc />
    public string? GetSecret(string code) => vault.Get(Key(code));
    /// <inheritdoc />
    public void SetSecret(string code, string secret) => vault.Set(Key(code), secret);
}

/// <summary>The helper's connection to the app: one hello, then calls. Reconnects once when the pipe drops.</summary>
public sealed class AgentHelperClient(IAgentHelperEnvironment env, string code) : IDisposable
{
    /// <summary>How long to wait for the app to open its pipe after launching it.</summary>
    public TimeSpan LaunchWait { get; set; } = TimeSpan.FromSeconds(20);
    /// <summary>How many "waiting for approval" answers the helper sits through (about 45 s each) before it gives up.</summary>
    public int MaxWaitingRounds { get; set; } = 3;
    /// <summary>The longest one answer may take.</summary>
    public TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(150);

    Stream? stream;
    McpLineFramer framer = new();
    readonly Queue<string> lines = new();
    bool paired;

    /// <summary>Runs one tool call in the app and returns what the agent should be told.</summary>
    public McpToolOutcome Call(string tool, JsonObject arguments, McpClientInfo client)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (!paired && Pair(client) is { } failure) return failure;
                var reply = Exchange(AgentWire.Call(tool, arguments));
                if (reply is null) { Reset(); continue; }
                if ((bool?)reply["ok"] == true) return McpToolOutcome.Ok(McpJson.Text(reply["text"]) ?? "");
                var reason = McpJson.Text(reply["reason"]);
                if (reason == AgentWire.Reason.NotPaired) { Reset(); continue; }
                return McpToolOutcome.Failure(McpJson.Text(reply["message"]) ?? "Taskfold couldn’t do that.");
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or TimeoutException) { Reset(); }
        }
        return McpToolOutcome.Failure("Taskfold stopped answering. Open Taskfold and try again.");
    }

    McpToolOutcome? Pair(McpClientInfo client)
    {
        if (!EnsureConnected()) return McpToolOutcome.Failure("Taskfold isn’t running and couldn’t be started. Open Taskfold, then try again.");
        for (var round = 0; round < Math.Max(1, MaxWaitingRounds); round++)
        {
            var reply = Exchange(AgentWire.Hello(code, env.GetSecret(code), client.Name));
            if (reply is null) { Reset(); return McpToolOutcome.Failure("Taskfold stopped answering. Open Taskfold and try again."); }
            if ((bool?)reply["ok"] == true)
            {
                if (McpJson.Text(reply["secret"]) is { Length: > 0 } secret) env.SetSecret(code, secret);
                paired = true;
                return null;
            }
            if (McpJson.Text(reply["reason"]) != AgentWire.Reason.Waiting) return McpToolOutcome.Failure(McpJson.Text(reply["message"]) ?? "Taskfold refused this connection.");
        }
        return McpToolOutcome.Failure("Still waiting for you to approve this connection in Taskfold. Open Taskfold, answer the question there, then ask again.");
    }

    bool EnsureConnected()
    {
        if (stream is not null) return true;
        stream = env.TryConnect(500);
        if (stream is null)
        {
            env.LaunchApp();
            var deadline = DateTime.UtcNow + LaunchWait;
            while (stream is null && DateTime.UtcNow < deadline)
            {
                stream = env.TryConnect(500);
                if (stream is null) Thread.Sleep(300);
            }
        }
        framer = new McpLineFramer(); lines.Clear();
        return stream is not null;
    }

    JsonObject? Exchange(JsonObject request)
    {
        if (!EnsureConnected()) return null;
        var bytes = Encoding.UTF8.GetBytes(McpJson.Line(request) + "\n");
        stream!.Write(bytes, 0, bytes.Length);
        stream.Flush();
        var buffer = new byte[16 * 1024];
        while (lines.Count == 0)
        {
            var read = stream.ReadAsync(buffer, 0, buffer.Length);
            if (!read.Wait(ReadTimeout)) throw new TimeoutException();
            if (read.Result == 0) return null;
            foreach (var line in framer.Append(buffer.AsSpan(0, read.Result))) lines.Enqueue(line);
        }
        return McpJson.Object(lines.Dequeue());
    }

    void Reset()
    {
        try { stream?.Dispose(); } catch (Exception) { /* already gone */ }
        stream = null; paired = false;
    }

    /// <summary>Closes the pipe.</summary>
    public void Dispose() => Reset();
}

/// <summary>The command line of the helper: <c>Taskfold.exe --mcp --connection 7Q4-K2M</c>.</summary>
public static class AgentHelperArgs
{
    /// <summary>True when the process was started as the helper.</summary>
    public static bool IsHelper(IReadOnlyList<string> args) => args.Any(a => string.Equals(a, AgentSnippet.HelperFlag, StringComparison.OrdinalIgnoreCase));

    /// <summary>The raw value after <c>--connection</c> (or <c>--connection=</c>), or null.</summary>
    public static string? RawCode(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (string.Equals(args[i], "--connection", StringComparison.OrdinalIgnoreCase)) return i + 1 < args.Count ? args[i + 1] : null;
            if (args[i].StartsWith("--connection=", StringComparison.OrdinalIgnoreCase)) return args[i]["--connection=".Length..];
        }
        return null;
    }
}

/// <summary>The helper process: MCP over stdio on one side, the app's pipe on the other. Stdout carries protocol lines only.</summary>
public static class AgentHelper
{
    /// <summary>Serves the agent until its input closes. Returns the process exit code.</summary>
    public static async Task<int> RunAsync(Stream input, Stream output, IAgentHelperEnvironment env, IReadOnlyList<string> args, string version)
    {
        var code = AgentConnection.NormalizedPairingCode(AgentHelperArgs.RawCode(args));
        using var client = code is null ? null : new AgentHelperClient(env, code);
        var server = new McpServer(version, (tool, arguments, info) => client is null
            ? McpToolOutcome.Failure("This connection code isn’t valid. Copy the command again from Taskfold Settings ▸ Agents.")
            : client.Call(tool, arguments, info));
        var framer = new McpLineFramer();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var count = await input.ReadAsync(buffer).ConfigureAwait(false);
            if (count == 0) return 0;
            foreach (var line in framer.Append(buffer.AsSpan(0, count)))
            {
                // A tool call can wait for the person to answer a question in Taskfold, so run it off the read loop's thread.
                var reply = await Task.Run(() => server.Handle(line)).ConfigureAwait(false);
                if (reply is null) continue;
                var bytes = Encoding.UTF8.GetBytes(reply + "\n");
                await output.WriteAsync(bytes).ConfigureAwait(false);
                await output.FlushAsync().ConfigureAwait(false);
            }
            if (framer.Overflowed) return 1;
        }
    }
}
