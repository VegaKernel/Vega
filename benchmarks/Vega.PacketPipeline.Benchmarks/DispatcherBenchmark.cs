using System.Diagnostics;
using System.Text.Json;
using Vega.Contracts.Threading;
using Vega.Terraria.Threading;

internal static class DispatcherBenchmark
{
    internal static void Run()
    {
        const int batch = 64, rounds = 100000, warmup = 80000;
        using var dispatcher = new TerrariaRuntimeGameThreadDispatcher(4096, batch, TimeSpan.FromSeconds(1));
        int completed = 0;
        Action increment = () => completed++;
        void RunBatch()
        {
            for (int i = 0; i < batch; i++)
                if (!dispatcher.TryPost("work", increment)) throw new InvalidOperationException();
            dispatcher.RunTick();
        }
        for (int i = 0; i < warmup; i++) RunBatch();
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < rounds; i++) RunBatch();
        double nanoseconds = Stopwatch.GetElapsedTime(start).TotalNanoseconds / (rounds * batch);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
        if (completed != (warmup + rounds) * batch) throw new InvalidOperationException();

        for (int i = 0; i < 4095; i++) dispatcher.TryPost("backlog", increment);
        bool controlApplied = false;
        if (!((IGameThreadDispatcher)dispatcher).TryPostControl("ban", () => controlApplied = true))
            throw new InvalidOperationException();
        int ticks = 0;
        while (!controlApplied && ticks < 65) { dispatcher.RunTick(); ticks++; }
        if (!controlApplied) throw new InvalidOperationException();
        Console.WriteLine(JsonSerializer.Serialize(new { nanoseconds, allocated, controlWaitTicks = ticks,
            fourProducerNanoseconds = MeasureConcurrentProducers() }));
    }

    private static double MeasureConcurrentProducers()
    {
        const int producers = 4, perProducer = 512, warmup = 250, rounds = 1000;
        const int batch = producers * perProducer;
        using var dispatcher = new TerrariaRuntimeGameThreadDispatcher(batch, batch, TimeSpan.FromSeconds(1));
        using var phase = new Barrier(producers + 1);
        int completed = 0, rejected = 0;
        Action increment = () => completed++;
        Task[] writers = Enumerable.Range(0, producers).Select(_ => Task.Factory.StartNew(() =>
        {
            for (int round = 0; round < warmup + rounds; round++)
            {
                phase.SignalAndWait();
                for (int i = 0; i < perProducer; i++)
                    if (!dispatcher.TryPost("work", increment)) Interlocked.Increment(ref rejected);
                phase.SignalAndWait();
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        long start = 0;
        for (int round = 0; round < warmup + rounds; round++)
        {
            if (round == warmup) start = Stopwatch.GetTimestamp();
            phase.SignalAndWait();
            phase.SignalAndWait();
            dispatcher.RunTick();
        }
        double nanoseconds = Stopwatch.GetElapsedTime(start).TotalNanoseconds / (rounds * batch);
        Task.WaitAll(writers);
        if (rejected != 0 || completed != (warmup + rounds) * batch) throw new InvalidOperationException();
        return nanoseconds;
    }

}
