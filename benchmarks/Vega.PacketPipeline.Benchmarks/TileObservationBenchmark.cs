using System.Diagnostics;
using System.Text.Json;
using Terraria;
using Terraria.Net;
using Terraria.Net.Sockets;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Contracts.Worlds;
using Vega.Core.Events;
using Vega.Terraria.Hooking;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Vega.Terraria.Threading;

internal static class TileObservationBenchmark
{
    public static void Run()
    {
        const int slot = 0, side = 64, x = 32, y = 32;
        const int warmup = 100_000, iterations = 400_000;
        global::Terraria.Program.SavePath = Path.GetTempPath();
        Main.netMode = 2;
        Main.myPlayer = 255;
        Main.dedServ = true;
        Main.maxTilesX = Main.maxTilesY = side;
        var grid = new TileMap(side, side);
        typeof(TileMap).GetMethod("InitializeWorld", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(grid, [side, side]);
        typeof(Main).GetProperty("tile")!.SetValue(null, grid);
        using var dispatcher = new TerrariaRuntimeGameThreadDispatcher();
        dispatcher.RunTick();
        var world = new WorldId("tile-observation-benchmark");
        var events = new WorldGameplayEventHub();
        using var boundary = new TerrariaPlayerBoundary(dispatcher, new TerrariaConnectionMetadataRegistry(), world);
        using var hooks = new NativeGameplayEventHooks(world, events, dispatcher, new BenchmarkLogger(), boundary);
        boundary.Attach();
        hooks.Attach();
        if (!hooks.TileChangesObservationAvailable)
            throw new InvalidOperationException("Native committed tile observation unavailable.");

        Main.player[slot] = new Player { whoAmI = slot, active = true, name = "Editor" };
        Netplay.Clients[slot] = new RemoteClient { Id = slot };
        var client = Netplay.Clients[slot];
        client.Activate(new FixtureSocket());
        client.State = (int)TerrariaConnectionState.FullyConnected;
        TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
        if (!boundary.TryGet(new(slot), out var player) || player?.SessionId is not { } session)
            throw new InvalidOperationException("Native player session not opened.");

        var intent = new PlayerTileInteractionEvent(world, new(slot), session, TileInteractionKind.Tile,
            TileInteractionAccess.Build, new(x, y), new(x, y), TileEditOperation.PlaceTile, 1);
        var accepted = new PlayerTileInteractionAcceptedEvent(intent);
        var buffer = new MessageBuffer { whoAmI = slot };
        int observations = 0, sum = 0;
        bool mutate = false;
        using var registration = events.Subscribe<PlayerTileChangesCommittedEvent>(value =>
        {
            if (value.Changes.Count != 1 || value.Changes[0].Position != new WorldTilePosition(x, y))
                throw new InvalidOperationException("Unexpected committed tile snapshot.");
            observations++;
            sum += value.Changes[0].After.TileType;
        });
        On.Terraria.MessageBuffer.orig_GetData native = (MessageBuffer _, int _, int _, out int type) =>
        {
            events.Publish(accepted);
            if (mutate) grid[x, y].type = (ushort)(grid[x, y].type == 1 ? 2 : 1);
            type = 0;
        };
        foreach (var changing in new[] { false, true })
        {
            mutate = changing;
            for (int i = 0; i < warmup; i++) Observe();
            observations = sum = 0;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            long started = Stopwatch.GetTimestamp();
            for (int i = 0; i < iterations; i++) Observe();
            TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            if (observations != (mutate ? iterations : 0) || sum != (mutate ? iterations * 3 / 2 : 0))
                throw new InvalidOperationException("Committed tile observation checksum mismatch.");
            Console.WriteLine(JsonSerializer.Serialize(new { mutate, iterations, observations, checksum = sum,
                nanosecondsPerOperation = elapsed.TotalNanoseconds / iterations, bytesPerOperation = (double)bytes / iterations }));
        }

        void Observe() => hooks.ObserveNativeTileInteraction(native, buffer, 0, 0, out _);
    }

    private sealed class BenchmarkLogger : IOperationsLogger
    {
        public void Log(OperationsLogLevel level, string source, string text, Exception? exception = null, string? correlationId = null)
        {
            if (level >= OperationsLogLevel.Error || exception is not null)
                throw new InvalidOperationException(text, exception);
        }
    }

    private sealed class FixtureSocket : ISocket
    {
        private readonly RemoteAddress address = new TcpAddress(System.Net.IPAddress.Loopback, 12345);
        public bool IsConnected() => true;
        public bool IsDataAvailable() => false;
        public RemoteAddress GetRemoteAddress() => address;
        public void Close() { }
        public void Connect(RemoteAddress address) => throw new NotSupportedException();
        public void AsyncSend(byte[] data, int offset, int size, SocketSendCallback callback, object? state = null) => callback(state);
        public void AsyncReceive(byte[] data, int offset, int size, SocketReceiveCallback callback, object? state = null) => throw new NotSupportedException();
        public bool StartListening(SocketConnectionAccepted callback) => throw new NotSupportedException();
        public void StopListening() { }
    }
}
