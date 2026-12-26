using System.Diagnostics;
using System.Text.Json;
using Terraria;
using Terraria.ID;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Terraria.Worlds;

// One observer with every section loaded. Measure selection plus the native compressed payload,
// excluding the socket and the original edit. Both variants encode the same post-edit grid.
internal static class SectionPacketBenchmark
{
    internal static int Run()
    {
        Terraria.Program.SavePath = Path.GetTempPath();
        const int size = 128;
        var bounds = new SceneBounds(6, 6, size, size);
        var before = new WorldSectionImage(SceneTileArea.Fill(size, size, SceneTile.Air), []);
        using var output = new MemoryStream(4096);
        foreach (bool dense in new[] { false, true })
        {
            var map = RuntimeImageBenchmark.InitializeGrid(160, 160);
            var cells = new SceneTile[size * size];
            for (int i = 0; i < cells.Length; i++)
            {
                if (!dense && i != 0 && i != cells.Length - 1) continue;
                var tile = map[bounds.X + i % size, bounds.Y + i / size];
                tile.type = TileID.Stone;
                tile.active(true);
                cells[i] = new(TileID.Stone, Flags: SceneTileFlags.Active);
            }
            var after = new WorldSectionImage(new(size, size, cells), []);
            (int Packets, long Bytes) Encode(bool filter)
            {
                var packets = TerrariaWorldTileService.SectionPackets(bounds, filter ? before : null, filter ? after : null);
                long bytes = 0;
                foreach (var area in packets)
                {
                    output.SetLength(0);
                    NetMessage.CompressTileBlock(area.X, area.Y, (short)area.Width, (short)area.Height, output);
                    bytes += output.Length;
                }
                return (packets.Count, bytes);
            }
            var all = Encode(false);
            var delta = Encode(true);
            if (all.Packets != 64 || delta.Packets != (dense ? 16 : 2) || delta.Bytes >= all.Bytes)
                throw new InvalidOperationException("Unexpected section packet coverage.");
            for (int i = 0; i < 64; i++) Encode((i & 1) == 0);
            const int iterations = 200;
            foreach (bool filter in new[] { false, true, true, false })
            {
                var expected = filter ? delta : all;
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < iterations; i++)
                    if (Encode(filter) != expected) throw new InvalidOperationException("Section packet size changed.");
                double meanMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds / iterations;
                long allocatedBytes = (GC.GetAllocatedBytesForCurrentThread() - allocated) / iterations;
                Console.WriteLine(JsonSerializer.Serialize(new { dense, filter, iterations, expected.Packets, expected.Bytes, meanMs, allocatedBytes }));
            }
        }
        return 0;
    }
}
