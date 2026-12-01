using System.Diagnostics;
using System.Runtime.Loader;
using Microsoft.Xna.Framework;
using Terraria.Map;
using Vega.Contracts.Runtime;
using Vega.Contracts.Scenes;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Main = global::Terraria.Main;

namespace Vega.Terraria.Worlds;

/// <summary>Cooperative native map sampling without allocating a complete exploration map on the server.</summary>
public sealed class TerrariaWorldMapColors(IGameThreadDispatcher dispatcher, WorldId worldId, IRuntimeLifecycle? lifecycle = null) : IWorldMapColors
{
    private const int MaximumPixels = 65_536;
    private const int PixelsPerStep = 8192;
    private static readonly Lazy<bool> mapLibrary = new(() =>
    {
        // Terraria bundles this library for its map compression code. The map type's
        // initializer references it even when we only sample colors; Vega does not
        // otherwise start the native client assembly resolver.
        var native = typeof(Main).Assembly;
        var loadContext = AssemblyLoadContext.GetLoadContext(native) ?? AssemblyLoadContext.Default;
        if (!loadContext.Assemblies.Any(a => a.GetName().Name == "Ionic.Zip.CF"))
        {
            using var stream = native.GetManifestResourceStream("Terraria.Libraries.DotNetZip.Ionic.Zip.CF.dll")
                ?? throw new FileNotFoundException("Native map compression dependency is not embedded.");
            loadContext.LoadFromStream(stream);
        }
        return true;
    });

    internal static void EnsureMapLibraryLoaded() => _ = mapLibrary.Value;

    public ValueTask<WorldMapColorSnapshot?> CaptureAsync(WorldId world, SceneBounds bounds, CancellationToken cancellationToken = default)
    {
        long count = (long)bounds.Width * bounds.Height;
        if (world != worldId || bounds.Width <= 0 || bounds.Height <= 0 || count > MaximumPixels ||
            cancellationToken.IsCancellationRequested || !dispatcher.IsGameThreadKnown)
            return ValueTask.FromResult<WorldMapColorSnapshot?>(null);

        EnsureMapLibraryLoaded();

        var completion = new TaskCompletionSource<WorldMapColorSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[]? pixels = null;
        object? grid = null;
        Guid? file = null;
        int position = 0;
        bool Step()
        {
            try
            {
                dispatcher.AssertGameThread();
                if (cancellationToken.IsCancellationRequested || Main.gameMenu || Main.tile is null ||
                    lifecycle is not null && (lifecycle.CurrentStage < RuntimeLifecycleStage.WorldReady || lifecycle.CurrentStage >= RuntimeLifecycleStage.Stopping) ||
                    !TerrariaWorldTileService.ValidateBounds(bounds, out _))
                { completion.TrySetResult(null); return true; }
                if (pixels is null)
                {
                    grid = Main.tile;
                    file = Main.ActiveWorldFileData?.UniqueId;
                    pixels = new byte[(int)count * 3];
                    if (MapHelper.colorLookup is not { Length: > 0 }) MapHelper.Initialize();
                }
                if (!ReferenceEquals(grid, Main.tile) || file != Main.ActiveWorldFileData?.UniqueId)
                { completion.TrySetResult(null); return true; }

                // The server has no client exploration map. Use the same neutral cave
                // background as an empty exploration map, without allocating WorldMap.
                var oldArea = MapHelper.sceneArea;
                float oldSnow = MapHelper.sceneSnowiness;
                try
                {
                    MapHelper.sceneArea = new Rectangle(bounds.X, bounds.Y, bounds.Width, bounds.Height);
                    MapHelper.sceneSnowiness = 0;
                    long started = Stopwatch.GetTimestamp();
                    int end = Math.Min((int)count, position + PixelsPerStep);
                    while (position < end)
                    {
                        int x = bounds.X + position % bounds.Width, y = bounds.Y + position / bounds.Width;
                        var color = MapHelper.GetMapTileXnaColor(MapHelper.CreateMapTile(x, y, byte.MaxValue), x, y);
                        int offset = position++ * 3;
                        pixels[offset] = color.R; pixels[offset + 1] = color.G; pixels[offset + 2] = color.B;
                        if ((position & 255) == 0 && Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 1) break;
                    }
                }
                finally { MapHelper.sceneArea = oldArea; MapHelper.sceneSnowiness = oldSnow; }
                if (position < count) return false;
                completion.TrySetResult(new(worldId, file, bounds, pixels));
                return true;
            }
            catch (Exception ex) { completion.TrySetException(ex); return true; }
        }
        if (!dispatcher.TrySchedule("world.map-colors", Step)) return ValueTask.FromResult<WorldMapColorSnapshot?>(null);
        return new(completion.Task.WaitAsync(cancellationToken));
    }
}
