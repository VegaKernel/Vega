using System.Diagnostics;
using System.Text.Json;
using Terraria;
using Terraria.ID;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Core.Events;
using Vega.Terraria.Threading;
using Vega.Terraria.Worlds;

internal static class NpcPatrolBenchmark
{
    public static void Run()
    {
        const int actors = 64, warmupTicks = 100_000, ticks = 200_000;
        // A fresh benchmark process owns the native array. Spawn is deterministic;
        // each measured call enters Terraria's actual NPC.AI hook.
        global::Terraria.Program.SavePath = Path.GetTempPath();
        Main.netMode = 0;
        Main.rightWorld = Main.bottomWorld = 1_000_000;
        using var dispatcher = new TerrariaRuntimeGameThreadDispatcher();
        dispatcher.RunTick();
        var world = new WorldId("patrol-benchmark");
        int nextSlot = 0;
        using var service = new TerrariaNpcActorService(dispatcher, world, null, new WorldGameplayEventHub(), new BenchmarkLogger())
        {
            SpawnNative = (_, _, type) =>
            {
                int slot = nextSlot++;
                Main.npc[slot] = new NPC { whoAmI = slot, active = true, type = type, townNPC = true,
                    width = 18, height = 40, life = 100 };
                typeof(NPC).GetProperty(nameof(NPC.generation))!.SetValue(Main.npc[slot], (byte)1);
                return slot;
            }
        };
        for (int i = 0; i < actors; i++)
        {
            float left = 100 + i * 8;
            PlayerPosition start = new(left, 100);
            var created = service.CreateAsync(world, new(NPCID.Merchant, "Patrol"), start).GetAwaiter().GetResult();
            var intent = new NpcActorIntent(NpcActorIntentKind.Patrol) { Waypoints = [start, new(left + 120 + i, 100)] };
            if (created.Actor?.SetIntentAsync(intent).GetAwaiter().GetResult() != true)
                throw new InvalidOperationException("Native patrol setup failed.");
        }

        Simulate(actors, warmupTicks);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        int reversals = Simulate(actors, ticks);
        double ns = Stopwatch.GetElapsedTime(started).TotalNanoseconds / (ticks * actors);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        long checksum = 0;
        for (int i = 0; i < actors; i++)
        {
            var npc = Main.npc[i];
            if (!npc.active || !float.IsFinite(npc.position.X) || MathF.Abs(npc.velocity.X) > 1.5f ||
                npc.position.X < 100 + i * 8 - 32 || npc.position.X > 100 + i * 8 + 120 + i + 32)
                throw new InvalidOperationException("Patrol escaped its route.");
            checksum = unchecked(checksum * 31 + BitConverter.SingleToInt32Bits(npc.position.X));
            checksum = unchecked(checksum * 31 + BitConverter.SingleToInt32Bits(npc.velocity.X));
        }
        if (reversals <= actors) throw new InvalidOperationException("Patrol directions did not change.");
        Console.WriteLine(JsonSerializer.Serialize(new { actors, warmupTicks, ticks, aiCalls = actors * ticks,
            nanoseconds = ns, allocated, reversals, checksum }));
    }

    private static int Simulate(int actors, int ticks)
    {
        int reversals = 0;
        for (int tick = 0; tick < ticks; tick++)
        {
            for (int slot = 0; slot < actors; slot++)
            {
                var npc = Main.npc[slot];
                int previous = npc.direction;
                npc.AI();
                // Apply only horizontal velocity between visits to exercise waypoint transitions.
                npc.position.X += npc.velocity.X;
                if (npc.direction != previous) reversals++;
            }
        }
        return reversals;
    }

    private sealed class BenchmarkLogger : IOperationsLogger
    {
        public void Log(OperationsLogLevel level, string source, string text, Exception? exception = null, string? correlationId = null)
        {
            if (exception is not null) throw new InvalidOperationException(text, exception);
        }
    }
}
