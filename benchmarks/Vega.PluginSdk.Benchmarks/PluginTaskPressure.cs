using System.Diagnostics;
using System.Text.Json;
using Vega.Contracts.Threading;
using Vega.Core.Modules;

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
            try { scope.Tasks.RunIo("held", _ => new ValueTask<int>(gate.Task), value => Interlocked.Add(ref applied, value)); }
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

    private sealed class InlineDispatcher : IGameThreadDispatcher
    {
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() { }
        public bool TryPost(string name, Action action) { action(); return true; }
        public bool TrySchedule(string name, Func<bool> step) => throw new NotSupportedException();
    }
}
