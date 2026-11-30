using System.Diagnostics;
using System.Text.Json;
using Multiplicity.Packets;
using TerrariaRuntime;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Core.Scenes;
using Vega.Terraria.Hooking;

internal static class SceneBroadcastBenchmark
{
    public static void Run()
    {
        var visibility = new SceneVisibilityRuntime();
        var directory = new OnlinePlayers();
        using var hooks = new NativeSceneVisibilityHooks(visibility, directory, WorldId.Primary);
        hooks.Attach();
        var movement = new Hooks.NetMessage.SendDataEventArgs
        {
            Event = HookEvent.Before, MsgType = (int)PacketTypes.PlayerUpdate, RemoteClient = -1
        };
        Measure("empty", movement, directory);
        using var layer = visibility.CreateLayer(WorldId.Primary, "private", "fixture", [new PlayerId(0)]);
        layer.Assign(new SceneEntity(SceneEntityKind.Npc, 7));
        Measure("unrelated_layer", movement, directory);
        using (var privatePlayers = visibility.CreateLayer(WorldId.Primary, "hidden", "fixture", []))
        {
            for (int slot = 0; slot < 255; slot++) privatePlayers.Assign(new SceneEntity(SceneEntityKind.Player, slot));
            Measure("hidden_from_all", movement, directory, cancelled: true);
            privatePlayers.SetObservers(Enumerable.Range(0, 255).Select(slot => new PlayerId(slot)));
            Measure("visible_to_all", movement, directory);
        }
        movement.MsgType = (int)PacketTypes.NpcUpdate;
        movement.Number = 7;
        movement.RemoteClient = 1;
        if (Hooks.NetMessage.InvokeSendData(movement) != HookResult.Cancel)
            throw new InvalidOperationException("A private NPC was visible to an outsider.");
        movement.Result = null;
        movement.RemoteClient = 0;
        if (Hooks.NetMessage.InvokeSendData(movement) == HookResult.Cancel)
            throw new InvalidOperationException("A layer observer lost access.");
    }

    private static void Measure(string scenario, Hooks.NetMessage.SendDataEventArgs packet, OnlinePlayers directory, bool cancelled = false)
    {
        void Send(int i)
        {
            packet.Number = packet.IgnoreClient = i % 255;
            packet.Result = null;
            if ((Hooks.NetMessage.InvokeSendData(packet) == HookResult.Cancel) != cancelled)
                throw new InvalidOperationException("Incorrect broadcast decision.");
        }
        for (int i = 0; i < 10_000; i++) Send(i);
        int scans = directory.Snapshots;
        long before = GC.GetAllocatedBytesForCurrentThread();
        long started = Stopwatch.GetTimestamp();
        const int iterations = 100_000;
        for (int i = 0; i < iterations; i++) Send(i);
        var elapsed = Stopwatch.GetElapsedTime(started);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine(JsonSerializer.Serialize(new { scenario, iterations,
            nsPerBroadcast = elapsed.TotalNanoseconds / iterations, allocated, scans = directory.Snapshots - scans }));
    }

    private sealed class OnlinePlayers : IPlayerDirectory
    {
        private readonly PlayerSnapshot[] players = Enumerable.Range(0, 255).Select(i =>
            new PlayerSnapshot(new(i), $"P{i}", false, 400, 400, 200, 200, new(100, 100), false, 0)
            { WorldId = WorldId.Primary }).ToArray();
        public int Snapshots { get; private set; }
        public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() { Snapshots++; return players; }
        public bool TryGet(PlayerId id, out PlayerSnapshot? player) => throw new NotSupportedException();
        public bool TryFindExact(string name, out PlayerSnapshot? player) => throw new NotSupportedException();
    }
}
