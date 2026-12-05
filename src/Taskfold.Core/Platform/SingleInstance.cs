using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Taskfold.Core;

/// <summary>
/// One running app per user. The first instance owns a per-user mutex and listens on a per-user named pipe
/// (<see cref="PipeOptions.CurrentUserOnly"/>). Later launches forward their command-line arguments over the pipe and
/// should exit. Works on every OS .NET supports named pipes on.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly string name;
    private readonly Action<Action> dispatcher;
    private readonly CancellationTokenSource cts = new();
    private Mutex? mutex;
    private bool ownsMutex;
    private Task? loop;

    /// <summary>
    /// Creates the guard.
    /// </summary>
    /// <param name="appId">Application id; identical ids on the same user account collide, which is the point.</param>
    /// <param name="dispatcher">Runs a callback on the UI thread (for example <c>a =&gt; Dispatcher.UIThread.Post(a)</c>); default runs inline.</param>
    public SingleInstance(string appId = "Taskfold", Action<Action>? dispatcher = null)
    {
        name = ResourceName(appId, CurrentUserKey());
        this.dispatcher = dispatcher ?? (a => a());
    }

    /// <summary>Raised on the dispatcher thread with the arguments of every later launch.</summary>
    public event Action<string[]>? Activated;

    /// <summary>Optional hook run in the second process right after its arguments were delivered (Windows: allow the first instance to take the foreground).</summary>
    public Action? Forwarded { get; set; }

    /// <summary>True when this process is the first instance.</summary>
    public bool IsPrimary => ownsMutex;

    /// <summary>The per-user name used for the mutex and the pipe (exposed for diagnostics and tests).</summary>
    public string ResourceNameInUse => name;

    /// <summary>Builds a short, filesystem-safe, per-user resource name.</summary>
    public static string ResourceName(string appId, string userKey)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userKey))).ToLowerInvariant()[..16];
        return $"{appId}-{hash}";
    }

    /// <summary>The SID on Windows, otherwise the user name; stable per account.</summary>
    public static string CurrentUserKey()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
                if (!string.IsNullOrEmpty(sid)) return sid;
            }
            catch (Exception) { /* fall through to the user name */ }
        }
        return Environment.UserName;
    }

    /// <summary>
    /// Tries to become the first instance. Returns true (and starts listening) when this process is the first one.
    /// Otherwise forwards <paramref name="args"/> to the first instance and returns false; the caller should then exit.
    /// </summary>
    /// <param name="args">This process's command-line arguments.</param>
    /// <param name="forwardTimeout">How long to keep trying to reach a starting-up first instance.</param>
    public bool TryAcquire(string[] args, TimeSpan? forwardTimeout = null)
    {
        mutex = new Mutex(false, name);
        try { ownsMutex = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { ownsMutex = true; } // previous owner crashed; we own it now
        if (ownsMutex)
        {
            loop = Task.Run(() => ListenAsync(cts.Token));
            return true;
        }
        mutex.Dispose();
        mutex = null;
        Forward(args, forwardTimeout ?? TimeSpan.FromSeconds(5));
        return false;
    }

    private void Forward(string[] args, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                client.Connect(500);
                var payload = JsonSerializer.SerializeToUtf8Bytes(args);
                var length = BitConverter.GetBytes(payload.Length);
                client.Write(length, 0, length.Length);
                client.Write(payload, 0, payload.Length);
                client.Flush();
                break;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                if (DateTime.UtcNow >= deadline) break; // give up quietly; the first instance is wedged or still starting
                Thread.Sleep(100);
            }
        }
        try { Forwarded?.Invoke(); } catch (Exception) { /* best effort */ }
    }

    private async Task ListenAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                // Several instances may exist at once: a fresh listener is created before the previous connection is
                // processed, so a client never meets a moment without a listening pipe.
                server = new NamedPipeServerStream(name, PipeDirection.In, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                var connected = server;
                server = null;
                _ = Task.Run(() => HandleAsync(connected, token), CancellationToken.None);
            }
            catch (OperationCanceledException) { server?.Dispose(); return; }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
            {
                server?.Dispose();
                if (!token.IsCancellationRequested) await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleAsync(NamedPipeServerStream server, CancellationToken token)
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            linked.CancelAfter(TimeSpan.FromSeconds(5)); // a client that connects and stalls must not leak a task
            var header = new byte[4];
            if (!await ReadExactlyAsync(server, header, linked.Token).ConfigureAwait(false)) return;
            var length = BitConverter.ToInt32(header);
            if (length is < 2 or > 1_000_000) return;
            var payload = new byte[length];
            if (!await ReadExactlyAsync(server, payload, linked.Token).ConfigureAwait(false)) return;
            var args = JsonSerializer.Deserialize<string[]>(payload) ?? Array.Empty<string>();
            dispatcher(() => Activated?.Invoke(args));
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or JsonException or ObjectDisposedException) { /* bad or vanished client */ }
        finally { await server.DisposeAsync().ConfigureAwait(false); }
    }

    private static async Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), token).ConfigureAwait(false);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    /// <summary>Stops listening and releases the mutex.</summary>
    public void Dispose()
    {
        cts.Cancel();
        try { loop?.Wait(500); } catch (Exception) { /* cancelled */ }
        if (mutex is not null)
        {
            // ReleaseMutex must run on the thread that acquired it; at shutdown that is normally the UI thread.
            if (ownsMutex) { try { mutex.ReleaseMutex(); } catch (ApplicationException) { /* other thread: released at process exit */ } }
            mutex.Dispose();
        }
        ownsMutex = false;
        cts.Dispose();
    }
}
