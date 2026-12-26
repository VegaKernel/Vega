using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Vega.Terraria.Worlds;

internal static class RuntimeImageBenchmark
{
    internal static int Run(string[] worlds)
    {
        if (worlds.Length == 0)
        {
            Console.Error.WriteLine("Usage: --runtime <small.wld> [medium.wld] [large.wld] (validated adjacent .vworld files required)");
            return 2;
        }

        global::Terraria.Program.SavePath = Path.GetTempPath();
        foreach (string world in worlds)
        {
            string image = Path.ChangeExtension(world, ".vworld");
            var validation = VegaWorldImageReader.Validate(world, image);
            if (!validation.IsValid || validation.Manifest is not { } manifest)
                throw new InvalidDataException($"World image is invalid: {validation.Reason}");
            // Real fixture dimensions and native component storage. Allocation, as in the
            // real server, is outside the decoder measurement. The cache must fill those cells.
            int width = manifest.MaxTilesX, height = manifest.MaxTilesY;
            var grid = InitializeGrid(width, height);
            var decode = Measure(() => WorldImageTileLoader.Load(image, manifest));
            WorldImageRuntimeSnapshot snapshot = null!;
            var capture = Measure(() => snapshot = WorldImageRuntimeSnapshot.FromLoadedTiles(manifest.SourceWorld.Sha256));
            using var section = new MemoryStream(checked((int)snapshot.TileBytes));
            var encode = Measure(() => snapshot.WriteTileRuns(section));
            var result = new
            {
                World = Path.GetFullPath(world), Width = width, Height = height,
                Decode = decode, Capture = capture, Encode = encode,
                SectionBytes = section.Length,
                SectionSha256 = Convert.ToHexString(SHA256.HashData(section.GetBuffer().AsSpan(0, checked((int)section.Length))))
            };
            Console.WriteLine(JsonSerializer.Serialize(result));
        }
        return 0;
    }

    internal static global::Terraria.TileMap InitializeGrid(int width, int height)
    {
        var grid = new global::Terraria.TileMap(width, height);
        typeof(global::Terraria.TileMap).GetMethod("InitializeWorld", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(grid, [width, height]);
        typeof(global::Terraria.Main).GetProperty("tile")!.SetValue(null, grid);
        global::Terraria.Main.maxTilesX = width;
        global::Terraria.Main.maxTilesY = height;
        global::Terraria.Main.worldSurface = height / 3.0;
        return grid;
    }

    private static Timing Measure(Action action)
    {
        using var process = Process.GetCurrentProcess();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        TimeSpan cpu = process.TotalProcessorTime;
        long start = Stopwatch.GetTimestamp();
        action();
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        return new(ms, (process.TotalProcessorTime - cpu).TotalMilliseconds, bytes);
    }

    private sealed record Timing(double DurationMilliseconds, double CpuMilliseconds, long AllocatedBytes);
}
