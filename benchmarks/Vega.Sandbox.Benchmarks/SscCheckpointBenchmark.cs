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
        if (provider is not ("json" or "sqlite" or "mysql" or "postgresql") || players is < 2 or > 255)
            throw new ArgumentException($"{args[0]} [json|sqlite|mysql|postgresql] [2..255]");
        if (args.Length == 5)
        {
            await Worker(args[3], int.Parse(args[4]), provider, players);
            return;
        }
        string root = Directory.CreateTempSubdirectory("vega-ssc-benchmark-").FullName;
        try
        {
            var store = await Open(root, provider);
            if (args[0] == "--ssc-admissions")
            {
                MeasureAdmissions(root, store, provider, players);
                return;
            }
            for (int i = 0; i < players; i++)
                if (!store.Save(Account(root, i), WorldId.Primary, SandboxSscMode.Inherit, Initial, 0, DateTimeOffset.UtcNow).IsSuccess)
                    throw new InvalidDataException("Primary fixture setup failed.");
            for (int i = 1; i < players; i += 2)
                if (!store.Save(Account(root, i), new WorldId("arena"), SandboxSscMode.Isolated, Initial, 0, DateTimeOffset.UtcNow).IsSuccess)
                    throw new InvalidDataException("Sandbox fixture setup failed.");
            using var primary = StartWorker(root, 0, provider, players);
            using var arena = StartWorker(root, 1, provider, players);
            await Task.WhenAll(primary.WaitForExitAsync(), arena.WaitForExitAsync()).WaitAsync(TimeSpan.FromMinutes(3));
            if (primary.ExitCode != 0 || arena.ExitCode != 0) throw new InvalidDataException("SSC worker failed.");
            string[] outcomes = [File.ReadAllText(Path.Combine(root, "cas-0")), File.ReadAllText(Path.Combine(root, "cas-1"))];
            if (outcomes.Count(result => result == "won") != 1 ||
                store.Read(Account(root, players), WorldId.Primary, SandboxSscMode.Inherit)?.Revision is not > 0)
                throw new InvalidDataException("Concurrent checkpoints must produce exactly one revision.");
            Console.WriteLine(JsonSerializer.Serialize(new { Provider = provider, TotalPlayers = players, CompetingRevision = 0, Applied = 1, Conflicts = 1 }));
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }

    private static void MeasureAdmissions(string root, ISandboxSscStore store, string provider, int players)
    {
        var world = new WorldId("arena");
        var lifetime = TimeSpan.FromMinutes(2);
        var tickets = new SandboxTransferTicketService(Path.Combine(root, "key"), lifetime);
        var path = Path.Combine(root, "admissions.json");
        var source = new SandboxTransferAdmissionService(path, tickets, store);
        var receiver = new SandboxTransferAdmissionService(path, tickets, store);
        for (int i = 0; i < players; i++)
        {
            string account = Account(root, i);
            var now = DateTimeOffset.UtcNow;
            var lease = store.PrepareTransfer(account, WorldId.Primary, world, SandboxSscMode.Inherit,
                SandboxSscMode.CopyOnEnter, now, lifetime).Lease!;
            if (!store.StageTransferState(lease.LeaseId, account, Initial, now).Accepted ||
                !source.Register(tickets.Issue(account, WorldId.Primary, world, lease.LeaseId), "127.0.0.1", account, now).Accepted)
                throw new InvalidDataException("SSC transfer fixture setup failed.");
        }

        // All grants are pending when the destination starts accepting them. Keep fixture setup
        // outside the timed region and use separate service instances for source and receiver.
        var latency = new double[players];
        var elapsed = Stopwatch.StartNew();
        for (int i = 0; i < players; i++)
        {
            string account = Account(root, i);
            long start = Stopwatch.GetTimestamp();
            if (receiver.Consume(world, "127.0.0.1", account, DateTimeOffset.UtcNow).Ticket?.AccountId != account)
                throw new InvalidDataException("SSC transfer admission failed.");
            latency[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        elapsed.Stop();
        Array.Sort(latency);
        Console.WriteLine(JsonSerializer.Serialize(new { Provider = provider, TotalPlayers = players, ElapsedMs = elapsed.Elapsed.TotalMilliseconds,
            P95Ms = latency[(int)Math.Ceiling(players * .95) - 1] }));
    }

    private static async Task<ISandboxSscStore> Open(string root, string provider)
    {
        if (provider == "json") return new SandboxSscStore(Path.Combine(root, "ssc.json"));
        var options = VegaDatabaseOptions.Default with
        {
            Provider = provider, ConnectionStringEnvironmentVariable = $"VEGA_BENCH_SSC_{provider.ToUpperInvariant()}"
        };
        var database = VegaDatabaseFactory.Create(options, root);
        await database.InitializeAsync();
        return database.SandboxCharacters;
    }

    private static string Account(string root, int id) => $"{Path.GetFileName(root)}-{id}";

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
        var revisions = accounts.ToDictionary(i => i, i => store.Read(Account(root, i), world, mode)!.Revision);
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
                var saved = store.SaveCheckpoint(Account(root, id), world, mode, change ? Changed : Initial, revisions[id], DateTimeOffset.UtcNow);
                if (!saved.IsSuccess || (saved.State!.Revision != revisions[id]) != change)
                    throw new InvalidDataException($"Invalid SSC checkpoint for {id}.");
                latency[id] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            });
            elapsed.Stop();
            double[] sorted = accounts.Select(i => latency[i]).Order().ToArray();
            Console.WriteLine(JsonSerializer.Serialize(new { Provider = provider, TotalPlayers = players, World = world.Value, Changed = change, Players = accounts.Length,
                ElapsedMs = elapsed.Elapsed.TotalMilliseconds, P95Ms = sorted[(int)Math.Ceiling(sorted.Length * .95) - 1] }));
        }
        string prefixCas = Path.Combine(root, "compete-");
        File.WriteAllText(prefixCas + index, "");
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!File.Exists(prefixCas + (1 - index))) await Task.Delay(1, wait.Token);
        var competed = store.SaveCheckpoint(Account(root, players), WorldId.Primary, SandboxSscMode.Inherit,
            index.ToString(), 0, DateTimeOffset.UtcNow);
        if (!competed.IsSuccess && competed.Status != SandboxSscWriteStatus.Conflict)
            throw new InvalidDataException("Concurrent checkpoint did not return success or revision conflict.");
        File.WriteAllText(Path.Combine(root, $"cas-{index}"), competed.IsSuccess ? "won" : "conflict");
        foreach (int id in accounts)
            if (store.Read(Account(root, id), world, mode)?.Payload != Changed) throw new InvalidDataException("SSC readback failed.");
    }
}
