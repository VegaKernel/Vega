using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using TerraRuntime.Schematics;
using TerrariaRuntime;
using Vega.Contracts.Scenes;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;

namespace Vega.Terraria.Worlds;

/// <summary>One-shot native template materialization, with no runtime modules or account services.</summary>
internal static class TerrariaSchematicTemplateHost
{
    internal static int GenerateWipe(string[] input)
    {
        if (input.Length != 7 || !int.TryParse(input[2], out int size) || size is < 1 or > 3 ||
            !int.TryParse(input[3], out int mode) || mode is < 0 or > 3 ||
            !int.TryParse(input[4], out int evil) || evil is < -1 or > 1 || input[5].Any(char.IsControl) || input[6].Any(char.IsControl)) return 2;
        string path = Path.GetFullPath(input[1]);
        if (File.Exists(path) || !path.EndsWith(".wld", StringComparison.OrdinalIgnoreCase)) return 2;
        string dir = Path.GetDirectoryName(path)!;
        string seed = string.IsNullOrWhiteSpace(input[5])
            ? RandomNumberGenerator.GetInt32(int.MaxValue).ToString(CultureInfo.InvariantCulture) : input[5];
        string config = Path.Combine(dir, "generation.cfg");
        using (var file = new StreamWriter(new FileStream(config, FileMode.CreateNew, FileAccess.Write)))
        {
            file.WriteLine($"difficulty={mode}");
            file.WriteLine($"seed={seed}");
            file.WriteLine($"worldname={input[6]}");
        }
        bool ready = false;
        void OnReady()
        {
            ready = global::Terraria.Main.ActiveWorldFileData is { IsCloudSave: false } active &&
                Path.GetFullPath(active.Path) == path && File.Exists(path) && global::Terraria.Main.GameMode == mode &&
                global::Terraria.Main.maxTilesX == (size switch { 1 => 4200, 2 => 6400, _ => 8400 }) &&
                !string.IsNullOrWhiteSpace(active.SeedText);
            if (ready)
                File.WriteAllText(path + ".ready", string.Join(" ", global::Terraria.Main.maxTilesX, global::Terraria.Main.GameMode,
                    global::Terraria.WorldGen.crimson, global::Terraria.Main.ActiveWorldFileData.SeedText));
            global::Terraria.Netplay.SaveOnServerExit = false;
            global::Terraria.Netplay.Disconnect = true;
        }
        string[] args = [.. BuilderArguments(path), "-autocreate", input[2], "-config", config];
        Hooks.Main.DedicatedWorldReady += OnReady;
        try
        {
            TerrariaServerHost.PrepareSavePath(args);
            TerrariaServerHost.InitialiseTerrariaInternals();
            global::Terraria.Main.AutogenSeedName = seed;
            global::Terraria.WorldGen.WorldGenParam_Evil = evil;
            TerrariaServerHost.LaunchNativeServer(args);
            return ready ? 0 : 1;
        }
        finally { Hooks.Main.DedicatedWorldReady -= OnReady; }
    }

    public static int Build(string worldPath, SchematicDocument document, SceneTileArea tiles, SceneBounds bounds, long maximumBytes, bool generateWorld)
    {
        string path = Path.GetFullPath(worldPath);
        string directory = Path.GetDirectoryName(path)!;
        string[] args = BuilderArguments(path);
        if (generateWorld)
        {
            string size = (bounds.Right, bounds.Bottom) switch
            {
                (<= 4200, <= 1200) => "1",
                (<= 6400, <= 1800) => "2",
                (<= 8400, <= 2400) => "3",
                _ => throw new InvalidDataException(GetText("Placement exceeds the largest native world."))
            };
            args = [.. args, "-autocreate", size, "-worldname", "Sandbox"];
        }
        bool completed = false;
        void OnReady()
        {
            try
            {
                if (global::Terraria.Main.ActiveWorldFileData is not { IsCloudSave: false } active ||
                    !string.Equals(Path.GetFullPath(active.Path), path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(GetText("The native server did not load the fresh staged world."));

                // The native ready hook runs on DedServ's owning thread, before its first tick.
                var placement = new TerrariaSchematicPlacement(new OwningThread(), new WorldId("schematic-build"));
                var result = placement.Place(document, tiles, bounds);
                if (result.Status != WorldSchematicPlacementStatus.Applied)
                    throw new InvalidOperationException(result.Error ?? result.Status.ToString());
                bool saved = false;
                Exception? saveFailure = null;
                void OnSave(bool success, Exception error) { saved = success; saveFailure = error; }
                Hooks.Main.DedicatedWorldSaveCompleted += OnSave;
                try { global::Terraria.IO.WorldFile.SaveWorld(resetTime: false, useTemps: false, canBeSkipped: false); }
                finally { Hooks.Main.DedicatedWorldSaveCompleted -= OnSave; }
                if (!saved || new FileInfo(path).Length is <= 0 || new FileInfo(path).Length > maximumBytes)
                    throw new IOException(GetText("The native save did not complete within the template budget."), saveFailure);
                // The controller accepts only a successful exited child with this marker. A
                // native exit status alone is not evidence that placement and validated save ran.
                using var marker = new FileStream(Path.Combine(directory, "complete"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                marker.WriteByte(1);
                marker.Flush(flushToDisk: true);
                completed = true;
                Console.WriteLine(ServerText($"Native schematic template saved with {result.NpcsPlaced} NPCs."));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ServerText($"Native schematic placement/save failed: {ex.Message}"));
            }
            finally
            {
                global::Terraria.Netplay.SaveOnServerExit = false;
                global::Terraria.Netplay.Disconnect = true;
            }
        }

        Hooks.Main.DedicatedWorldReady += OnReady;
        try
        {
            TerrariaServerHost.PrepareSavePath(args);
            TerrariaServerHost.InitialiseTerrariaInternals();
            TerrariaServerHost.LaunchNativeServer(args);
            return completed ? 0 : 1;
        }
        finally { Hooks.Main.DedicatedWorldReady -= OnReady; }
    }

    private static string[] BuilderArguments(string path)
    {
        string directory = Path.GetDirectoryName(path)!;
        string saveDirectory = Path.Combine(directory, "saves");
        Directory.CreateDirectory(saveDirectory);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return ["-world", path, "-savedirectory", saveDirectory, "-ip", "127.0.0.1", "-port",
            port.ToString(CultureInfo.InvariantCulture), "-maxplayers", "1", "-password", Guid.NewGuid().ToString("N"), "-noupnp"];
    }

    private sealed class OwningThread : IGameThreadDispatcher
    {
        private readonly int id = Environment.CurrentManagedThreadId;
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => Environment.CurrentManagedThreadId == id;
        public void AssertGameThread() { if (!IsGameThread) throw new InvalidOperationException(GetText("Native template mutation must stay on the owning thread.")); }
        public bool TryPost(string name, Action action) => false;
        public bool TrySchedule(string name, Func<bool> step) => false;
    }
}
