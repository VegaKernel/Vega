using System.Diagnostics;
using MonoMod.RuntimeDetour;
using Terraria;
using Vega.Terraria.Worlds;

namespace Vega.MixedGameplay.Benchmarks;

/// <summary>Diagnostic-only sampler for the remaining object-producing indexer calls.</summary>
internal sealed class TilePromotionProbe : IDisposable
{
    private delegate ITile Original(PackedNativeTileCollection grid, int x, int y);
    private delegate ITile Detour(Original original, PackedNativeTileCollection grid, int x, int y);

    private Hook? hook;
    private readonly bool allThreads;
    private readonly int thread = Environment.CurrentManagedThreadId;
    private readonly Dictionary<string, int> samples = [];
    private long calls;
    private int totalSamples;

    public TilePromotionProbe(bool allThreads = false)
    {
        this.allThreads = allThreads;
        var getter = typeof(PackedNativeTileCollection).GetProperty("Item")!.GetMethod!;
        hook = new Hook(getter, (Detour)Observe);
    }

    private ITile Observe(Original original, PackedNativeTileCollection grid, int x, int y)
    {
        // A prime-sized interval avoids phase-locking with column and page loops.
        long sequence = allThreads ? Interlocked.Increment(ref calls) :
            Environment.CurrentManagedThreadId == thread ? ++calls : 0;
        if (sequence != 0 && sequence % 127 == 0 &&
            (uint)x < (uint)grid.Width && (uint)y < (uint)grid.Height && grid.TryReadPrivate(x, y, out _))
        {
            var frames = new StackTrace(false).GetFrames();
            var native = frames.Select(frame => frame.GetMethod())
                .Where(method => method?.DeclaringType?.FullName is { } type &&
                    (type.StartsWith("Terraria.", StringComparison.Ordinal) ||
                     type.StartsWith("Vega.Terraria.", StringComparison.Ordinal)) &&
                    type != typeof(PackedNativeTileCollection).FullName)
                .Take(3)
                .Select(method => $"{method!.DeclaringType!.FullName}.{method.Name}");
            string caller = string.Join(" <- ", native);
            lock (samples)
            {
                samples[caller] = samples.GetValueOrDefault(caller) + 1;
                totalSamples++;
            }
        }
        return original(grid, x, y);
    }

    public object Report()
    {
        lock (samples)
            return new
            {
                SampleInterval = 127,
                IndexerCalls = Volatile.Read(ref calls),
                PrivateReadSamples = totalSamples,
                Sites = samples.OrderByDescending(entry => entry.Value)
                    .ToDictionary(entry => entry.Key, entry => entry.Value)
            };
    }

    public void Dispose() => Interlocked.Exchange(ref hook, null)?.Dispose();
}
