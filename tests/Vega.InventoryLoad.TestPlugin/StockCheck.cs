using System.Diagnostics.Metrics;
using System.Text.Json;
using Terraria;
using Vega.Contracts.Commands;
using Vega.Contracts.Modules;
using Vega.PluginSdk;

namespace Vega.InventoryLoad.TestPlugin;

// Only loaded by Test-InventoryLoad.py in a disposable server process.
[ApiVersion(1, 0)]
public sealed class StockCheck : VegaPlugin
{
    public override VegaModuleDescriptor Descriptor { get; } = new("Vega.InventoryLoad.TestPlugin", "1.0.0", ["Vega.PluginSdk"]);

    private readonly MeterListener meter = new();

    protected override ValueTask DisposePluginAsync()
    {
        meter.Dispose();
        return ValueTask.CompletedTask;
    }

    protected override void Configure()
    {
        if (Environment.GetEnvironmentVariable("VEGA_LOCAL_STOCK_CHECK") == "1")
            Context.Commands.Register(new Check(Context, meter));
    }

    private sealed class Check(IVegaPluginContext plugin, MeterListener meter) : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = new("fixture-stock", [], []);
        private int chest = -1;
        private readonly Dictionary<string, long> counters = new();
        private readonly int[] bins = new int[3001];
        private long count;

        private void Start()
        {
            int x = Main.spawnTileX + 3, y = Main.spawnTileY - 2;
            if (Chest.FindChest(x, y) >= 0) throw new InvalidOperationException("Fixture chest position occupied");
            WorldGen.PlaceChestDirect(x, y + 1, 21, 0, -1);
            chest = Chest.FindChest(x, y);
            if (chest < 0) throw new InvalidOperationException("Fixture chest missing");

            meter.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Vega.Network") listener.EnableMeasurementEvents(instrument);
            };
            meter.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            {
                lock (counters) counters[instrument.Name] = counters.GetValueOrDefault(instrument.Name) + value;
            });
            meter.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
            {
                if (instrument.Name != "vega.send.queue_to_write") return;
                Interlocked.Increment(ref bins[Math.Clamp((int)(value * 10), 0, bins.Length - 1)]);
                Interlocked.Increment(ref count);
            });
            meter.Start();
        }

        private void Snapshot()
        {
            if (chest < 0) Start();
            var stock = Main.player.Take(255).Where(p => p.active)
                .ToDictionary(p => p.name, p => p.inventory.Where(i => i.type == 8).Sum(i => i.stack));
            int saved = Main.chest[chest].item.Where(i => i is { type: 8 }).Sum(i => i.stack);
            int loose = Main.item.Where(i => i is { active: true, type: 8 }).Sum(i => i.stack);
            long writes = Interlocked.Read(ref count);

            // Cumulative histogram in milliseconds, overflow is reported as null.
            double? Quantile(double fraction)
            {
                if (writes == 0) return null;
                long seen = 0;
                for (int i = 0; i < bins.Length - 1; i++)
                    if ((seen += Volatile.Read(ref bins[i])) >= writes * fraction) return (i + 1) / 10.0;
                return null;
            }

            lock (counters)
            {
                var report = new
                {
                    chest, saved, loose, owner = Chest.UsingChest(chest), writes,
                    p50 = Quantile(.5), p95 = Quantile(.95), p99 = Quantile(.99), counters, stock
                };
                File.AppendAllText("probe.jsonl", JsonSerializer.Serialize(report) + "\n");
            }
        }

        public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
        {
            if (!invocation.Principal.IsServer) return ValueTask.FromResult(CommandExecutionResult.Failed("console_only"));
            return ValueTask.FromResult(plugin.Tasks.Post(Snapshot)
                ? CommandExecutionResult.Success
                : CommandExecutionResult.Failed("dispatch_failed"));
        }
    }
}
