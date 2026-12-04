using System.Diagnostics;
using System.Text.Json;
using Vega.Contracts.Threading;
using Vega.Core.Modules;
using Vega.PluginSdk;

internal static class PluginTaskPressure
{
    internal static async Task RunAsync()
    {
        const int requests = 2048;
        var host = new ServerPluginHostServices(new RecordingRegistry(), new NullLogger())
            { Players = new(GameThread: new InlineDispatcher()) };
        await using var scope = new HotModuleRegistrationScope(host, new("pressure", Path.GetTempPath()));
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int applied = 0, admitted = 0;
        long bytes = GC.GetTotalAllocatedBytes(true);
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < requests; i++)
        {
            try { if (!scope.Tasks.TryRunIo(_ => new ValueTask<int>(gate.Task), value => Interlocked.Add(ref applied, value))) throw new InvalidOperationException("Budget exhausted."); }
            catch (InvalidOperationException) { continue; }
            admitted++;
        }
        double admissionMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long pendingBytes = GC.GetTotalAllocatedBytes(true) - bytes;
        gate.SetResult(1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (Volatile.Read(ref applied) < admitted) await Task.Delay(1, timeout.Token);
        Console.WriteLine(JsonSerializer.Serialize(new { requests, admitted, applied, admissionMs, pendingBytes }));
    }

    internal static async Task MeasureDeliveryAsync()
    {
        const int batches = 32, workers = 8;
        var host = new ServerPluginHostServices(new RecordingRegistry(), new NullLogger())
            { Players = new(GameThread: new InlineDispatcher(rejectFirstPost: true)) };
        await using var scope = new HotModuleRegistrationScope(host, new("delivery", Path.GetTempPath()));
        int admitted = 0, computed = 0, applied = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        for (int batch = 0; batch < batches; batch++)
        {
            for (int worker = 0; worker < workers; worker++)
            {
                if (scope.Tasks.TryRunIo(_ =>
                {
                    Interlocked.Increment(ref computed);
                    return ValueTask.FromResult(1);
                }, value => Interlocked.Add(ref applied, value))) admitted++;
            }
            while (scope.TrackedTaskCount > 0) await Task.Delay(1, timeout.Token);
        }
        if (admitted != batches * workers || computed != admitted || applied > admitted)
            throw new InvalidOperationException("Admission or worker count mismatch.");
        Console.WriteLine(JsonSerializer.Serialize(new { admitted, computed, applied }));
    }

    // Compare the previous dummy-result idiom with the background-only API.
    // Inline delivery is deliberately a best case for the old path.
    internal static async Task MeasureBackgroundOnlyAsync()
    {
        const int iterations = 20_000, warmup = 1_000;
        var dispatcher = new InlineDispatcher();
        var host = new ServerPluginHostServices(new RecordingRegistry(), new NullLogger())
            { Players = new(GameThread: dispatcher) };
        await using var scope = new HotModuleRegistrationScope(host, new("background-only", Path.GetTempPath()));
        async Task Run(bool legacy, int count)
        {
            for (int i = 0; i < count; i++)
            {
                var outcome = legacy
                    ? await scope.Tasks.RunIoAsync(static _ => ValueTask.FromResult(1), static _ => { })
                    : await scope.Tasks.RunIoAsync(static _ => ValueTask.CompletedTask);
                if (outcome != (legacy ? PluginTaskOutcome.Applied : PluginTaskOutcome.Completed))
                    throw new InvalidOperationException("Background task failed.");
            }
        }

        foreach (bool legacy in new[] { true, false, false, true })
        {
            await Run(legacy, warmup);
            long posts = dispatcher.Posts;
            long bytes = GC.GetTotalAllocatedBytes(true);
            long started = Stopwatch.GetTimestamp();
            await Run(legacy, iterations);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                legacy, iterations, elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                allocatedBytes = GC.GetTotalAllocatedBytes(true) - bytes,
                gameThreadPosts = dispatcher.Posts - posts
            }));
        }
    }

    private sealed class InlineDispatcher(bool rejectFirstPost = false) : IGameThreadDispatcher
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> seen = new();
        private long posts;
        public long Posts => Interlocked.Read(ref posts);
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() { }
        public bool TryPost(string name, Action action)
        {
            if (rejectFirstPost && seen.TryAdd(name, 0)) return false;
            Interlocked.Increment(ref posts);
            action();
            return true;
        }
        public bool TrySchedule(string name, Func<bool> step) => throw new NotSupportedException();
    }
}
