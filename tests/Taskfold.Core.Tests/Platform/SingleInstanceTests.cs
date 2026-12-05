using Taskfold.Core;

namespace Taskfold.Core.Tests.Platform;

public class SingleInstanceTests
{
    private static string Id() => "tftest" + Guid.NewGuid().ToString("N")[..8];

    /// <summary>Runs the first instance on its own long-lived thread (like a UI thread) so no other test work can re-enter its mutex.</summary>
    private sealed class Primary : IDisposable
    {
        private readonly Thread thread;
        private readonly ManualResetEventSlim stop = new();
        public readonly SingleInstance Instance;
        public bool Acquired;

        public Primary(string id, Action<Action>? dispatcher = null, Action<string[]>? onActivated = null)
        {
            Instance = new SingleInstance(id, dispatcher);
            if (onActivated is not null) Instance.Activated += onActivated;
            var ready = new ManualResetEventSlim();
            thread = new Thread(() =>
            {
                Acquired = Instance.TryAcquire(Array.Empty<string>());
                ready.Set();
                stop.Wait();
                Instance.Dispose();
            }) { IsBackground = true };
            thread.Start();
            ready.Wait();
        }

        public void Dispose() { stop.Set(); thread.Join(); }
    }

    [Fact]
    public void ResourceName_IsPerUserAndShort()
    {
        var a = SingleInstance.ResourceName("Taskfold", "S-1-5-21-1");
        Assert.Equal(a, SingleInstance.ResourceName("Taskfold", "S-1-5-21-1"));
        Assert.NotEqual(a, SingleInstance.ResourceName("Taskfold", "S-1-5-21-2"));
        Assert.True(a.Length < 40);
    }

    [Fact]
    public async Task SecondLaunchForwardsArgumentsAndExits()
    {
        var id = Id();
        var received = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var first = new Primary(id, null, args => received.TrySetResult(args));
        Assert.True(first.Acquired);
        Assert.True(first.Instance.IsPrimary);

        // A mutex is re-entrant on its owning thread, so the "second process" runs on another thread.
        var forwarded = false;
        var secondResult = await Task.Run(() =>
        {
            using var second = new SingleInstance(id) { Forwarded = () => forwarded = true };
            return second.TryAcquire(new[] { "taskfold://auth/callback?code=abc", "--quick-add" }, TimeSpan.FromSeconds(10));
        });

        Assert.False(secondResult);
        Assert.True(forwarded);
        var args = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { "taskfold://auth/callback?code=abc", "--quick-add" }, args);
    }

    [Fact]
    public async Task ManyForwardsAllArrive_AndUseTheDispatcher()
    {
        var id = Id();
        var count = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatched = 0;
        using var first = new Primary(id, a => { Interlocked.Increment(ref dispatched); a(); },
            _ => { if (Interlocked.Increment(ref count) == 5) done.TrySetResult(); });
        Assert.True(first.Acquired);

        for (var i = 0; i < 5; i++)
        {
            var n = i;
            Assert.False(await Task.Run(() =>
            {
                using var s = new SingleInstance(id);
                return s.TryAcquire(new[] { "n" + n }, TimeSpan.FromSeconds(10));
            }));
        }
        await done.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(5, dispatched);
    }

    [Fact]
    public async Task AfterDispose_NewInstanceBecomesPrimary()
    {
        var id = Id();
        using (var first = new Primary(id)) Assert.True(first.Acquired);
        var again = await Task.Run(() =>
        {
            using var s = new SingleInstance(id);
            return s.TryAcquire(Array.Empty<string>());
        });
        Assert.True(again);
    }

    [Fact]
    public async Task ForwardingWithNoListener_GivesUpQuietly()
    {
        // Simulate a wedged first instance: it owns the mutex but never listens. Use a raw mutex with the same name.
        var id = Id();
        var name = new SingleInstance(id).ResourceNameInUse;
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var owner = Task.Run(() => { using var m = new Mutex(false, name); m.WaitOne(0); held.Set(); release.Wait(); m.ReleaseMutex(); });
        held.Wait(TimeSpan.FromSeconds(5));
        var result = await Task.Run(() => { using var s = new SingleInstance(id); return s.TryAcquire(new[] { "x" }, TimeSpan.FromMilliseconds(400)); });
        release.Set();
        await owner;
        Assert.False(result);
    }
}
