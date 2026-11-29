using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.Sandboxes;
using Vega.Persistence;
using Microsoft.Data.Sqlite;

internal static class SscCheckpointBenchmark
{
    private static readonly string Initial = new('x', 2048);
    private static readonly string Changed = new('y', 2048);

    internal static async Task RunAsync(string[] args)
    {
        string provider = args.Length < 2 ? "json" : args[1];
        int players = args.Length < 3 ? 255 : int.Parse(args[2]);
        if (provider is not ("json" or "sqlite") || players is < 2 or > 255)
            throw new ArgumentException("--ssc-checkpoints [json|sqlite] [2..255]");
        if (args.Length == 5)
        {
            await Worker(args[3], int.Parse(args[4]), provider, players);
            return;
        }
        string root = Directory.CreateTempSubdirectory("vega-ssc-benchmark-").FullName;
        try
        {
            var store = await Open(root, provider);
            for (int i = 0; i < players; i++)
                if (!store.Save(i.ToString(), WorldId.Primary, SandboxSscMode.Inherit, Initial, 0, DateTimeOffset.UtcNow).IsSuccess)
                    throw new InvalidDataException("Primary fixture setup failed.");
            for (int i = 1; i < players; i += 2)
                if (!store.Save(i.ToString(), new WorldId("arena"), SandboxSscMode.Isolated, Initial, 0, DateTimeOffset.UtcNow).IsSuccess)
                    throw new InvalidDataException("Sandbox fixture setup failed.");
            using var primary = StartWorker(root, 0, provider, players);
            using var arena = StartWorker(root, 1, provider, players);
            await Task.WhenAll(primary.WaitForExitAsync(), arena.WaitForExitAsync()).WaitAsync(TimeSpan.FromMinutes(3));
            if (primary.ExitCode != 0 || arena.ExitCode != 0) throw new InvalidDataException("SSC worker failed.");
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }

    private static async Task<ISandboxSscStore> Open(string root, string provider)
    {
        if (provider == "json") return new SandboxSscStore(Path.Combine(root, "ssc.json"));
        var database = VegaDatabaseFactory.Create(VegaDatabaseOptions.Default, root);
        await database.InitializeAsync();
        return database.SandboxCharacters;
    }

    private static Process StartWorker(string root, int index, string provider, int players)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (string arg in new[] { "--ssc-checkpoints", provider, players.ToString(), root, index.ToString() }) start.ArgumentList.Add(arg);
        return Process.Start(start)!;
    }

    private static async Task Worker(string root, int index, string provider, int players)
    {
        var store = await Open(root, provider);
        var world = index == 0 ? WorldId.Primary : new WorldId("arena");
        var mode = index == 0 ? SandboxSscMode.Inherit : SandboxSscMode.Isolated;
        int[] accounts = Enumerable.Range(0, players).Where(i => i % 2 == index).ToArray();
        var revisions = accounts.ToDictionary(i => i, i => store.Read(i.ToString(), world, mode)!.Revision);
        foreach (bool change in new[] { false, true })
        {
            string prefix = Path.Combine(root, $"ready-{change}-");
            File.WriteAllText(prefix + index, "");
            var timeout = Stopwatch.StartNew();
            while (!File.Exists(prefix + (1 - index)) && timeout.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(5);
            if (!File.Exists(prefix + (1 - index))) throw new TimeoutException("SSC peer did not become ready.");
            var latency = new double[players];
            var elapsed = Stopwatch.StartNew();
            Parallel.ForEach(accounts, new ParallelOptions { MaxDegreeOfParallelism = 8 }, id =>
            {
                long start = Stopwatch.GetTimestamp();
                var saved = store.SaveCheckpoint(id.ToString(), world, mode, change ? Changed : Initial, revisions[id], DateTimeOffset.UtcNow);
                if (!saved.IsSuccess || (saved.State!.Revision != revisions[id]) != change)
                    throw new InvalidDataException($"Invalid SSC checkpoint for {id}.");
                latency[id] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            });
            elapsed.Stop();
            double[] sorted = accounts.Select(i => latency[i]).Order().ToArray();
            Console.WriteLine(JsonSerializer.Serialize(new { Provider = provider, TotalPlayers = players, World = world.Value, Changed = change, Players = accounts.Length,
                ElapsedMs = elapsed.Elapsed.TotalMilliseconds, P95Ms = sorted[(int)Math.Ceiling(sorted.Length * .95) - 1] }));
        }
        foreach (int id in accounts)
            if (store.Read(id.ToString(), world, mode)?.Payload != Changed) throw new InvalidDataException("SSC readback failed.");
    }
}
