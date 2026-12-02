using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Terraria;

if (args.Length != 1 || args[0] is not ("small" or "medium" or "large"))
    throw new ArgumentException("Usage: Vega.TileStorage.Benchmarks small|medium|large");
(int width, int height) = args[0] switch { "small" => (4200, 1200), "medium" => (6400, 1800), _ => (8400, 2400) };
// Only the native component owner is measured; there is no heap Tile proxy.
var watch = Stopwatch.StartNew();
long allocated = GC.GetTotalAllocatedBytes(true);
var grid = new TileMap(width, height);
typeof(TileMap).GetMethod("InitializeWorld", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(grid, [width, height]);
double initializationMs = watch.Elapsed.TotalMilliseconds;
long initializationBytes = GC.GetTotalAllocatedBytes(true) - allocated;
watch.Restart();
for (int x = 0; x < width; x++)
    for (int y = 0; y < height; y++) grid[x, y].type = 1;
double fillMs = watch.Elapsed.TotalMilliseconds;
watch.Restart();
long checksum = 0;
for (int x = 0; x < width; x++)
    for (int y = 0; y < height; y++) checksum += grid[x, y].type;
if (checksum != (long)width * height) throw new InvalidOperationException("Native component checksum differs.");
Console.WriteLine(JsonSerializer.Serialize(new { Variant = "SoA", width, height, initializationMs, initializationBytes, fillMs, scanMs = watch.Elapsed.TotalMilliseconds, checksum }));
GC.KeepAlive(grid);
