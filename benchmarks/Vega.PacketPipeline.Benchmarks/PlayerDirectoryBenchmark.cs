using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Multiplicity.Packets;
using Terraria;
using Vega.Contracts.Worlds;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;

internal static class PlayerDirectoryBenchmark
{
    internal static void Run()
    {
        global::Terraria.Program.SavePath = Path.GetTempPath();
        foreach (int count in new[] { 1, 255 })
        {
            Main.player = new Player[256];
            var metadata = new TerrariaConnectionMetadataRegistry();
            var directory = new TerrariaPlayerDirectory(metadata, WorldId.Primary);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var peers = new TcpClient[count];
            for (int slot = 0; slot < count; slot++)
            {
                Main.player[slot] = new Player { whoAmI = slot, name = $"Player{slot}", active = true };
                Netplay.Clients[slot] = new RemoteClient { Id = slot };
                var peer = peers[slot] = new TcpClient();
                peer.Connect((IPEndPoint)listener.LocalEndpoint);
                Netplay.Clients[slot].Activate(new Terraria.Net.Sockets.TcpSocket(listener.AcceptTcpClient()));
                metadata.ObserveInbound((byte)PacketTypes.ClientUUID, new byte[] { 1, 65 }, slot, TerrariaConnectionState.ProtocolAccepted);
            }
            foreach (int moving in new[] { 0, 1, count }.Distinct())
            {
                void Refresh()
                {
                    for (int i = 0; i < moving; i++) Main.player[i].position.X++;
                    directory.Refresh();
                }
                long warmup = Stopwatch.GetTimestamp();
                do
                {
                    for (int i = 0; i < 256; i++) Refresh();
                } while (Stopwatch.GetElapsedTime(warmup).TotalMilliseconds < 750);
                const int iterations = 12_000;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < iterations; i++) Refresh();
                double us = Stopwatch.GetElapsedTime(start).TotalMicroseconds / iterations;
                long allocated = (GC.GetAllocatedBytesForCurrentThread() - bytes) / iterations;
                var players = directory.SnapshotOnlinePlayers();
                if (players.Count != count || players[0].Position.X != Main.player[0].position.X)
                    throw new InvalidOperationException("Incorrect player projection.");
                Console.WriteLine(JsonSerializer.Serialize(new { count, moving, us, allocated }));
            }
            for (int slot = 0; slot < count; slot++)
            {
                Netplay.Clients[slot].Socket.Close();
                peers[slot].Dispose();
            }
        }
    }
}
