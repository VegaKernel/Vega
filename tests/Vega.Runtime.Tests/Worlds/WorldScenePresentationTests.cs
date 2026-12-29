using Multiplicity.Packets;
using NUnit.Framework;
using Terraria.Net;
using Terraria.Net.Sockets;
using TerrariaRuntime;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Vega.Terraria.Worlds;
using Native = global::Terraria;

namespace Vega.Runtime.Tests.Worlds;

[NonParallelizable]
public sealed class WorldScenePresentationTests
{
    private static byte[] Bytes(TerrariaPacket packet)
    {
        using var stream = new MemoryStream();
        packet.ToStream(stream);
        return stream.ToArray();
    }

    [Test]
    public void VisibleFieldsChangeWithoutReplacingIdentityProgressionOrOtherPlayersBytes()
    {
        var source = new WorldInfo
        {
            WorldName = "World", WorldId = 105, DayandMoonInfo = 1, MaxTilesX = 4200, MaxTilesY = 1200,
            EventInfo = 0xff, EventInfo3 = 0x80, EventInfo11 = 0xfa, TreeBackground = 3,
            WorldUniqueId = Guid.NewGuid().ToByteArray(), ExtraSpawnPoints = [new(2, 3)],
            TrailingData = [1, 5, 7]
        };
        var original = Bytes(source);
        var result = TerrariaWorldScenePresentation.Rewrite(original, new()
        {
            WorldName = "Вечер", Time = 1290, DayTime = false, BloodMoon = true, SlimeRain = true,
            WorldSurface = 720, RockLayer = 960, MoonPhase = 3, TreeBG1 = 2, WindSpeedTarget = -0.25f, MaxRaining = 0.9f
        });
        source.WorldName = "Вечер";
        source.DayandMoonInfo = 2;
        source.Time = 1290;
        source.EventInfo3 = 0x84;
        source.WorldSurface = 720;
        source.RockLayer = 960;
        source.MoonPhase = 3;
        source.TreeBackground = 2;
        source.WindSpeedSet = -0.25f;
        source.Rain = 0.9f;
        Assert.That(result, Is.EqualTo(Bytes(source)));
        Assert.That(TerrariaWorldScenePresentation.Rewrite(original, new()), Is.EqualTo(original));
        Assert.That(TerrariaWorldScenePresentation.Rewrite(original.AsSpan(1), new()), Is.Null);
        Assert.That(TerrariaWorldScenePresentation.Rewrite([3,0,7], new()), Is.Null);
        Assert.That(TerrariaWorldScenePresentation.Rewrite([3,0,13], new()), Is.Null);
    }

    [Test]
    public void RewritesOnlyTheOriginalPlayersSocketAndRestoresOnUnload()
    {
        const int slot = 3;
        var old = Native.Main.player[slot];
        var client = Native.Netplay.Clients[slot];
        bool dedicated = Native.Main.dedServ;
        int mode = Native.Main.netMode;
        var dispatcher = new Inline();
        using var players = new TerrariaPlayerBoundary(dispatcher, new TerrariaConnectionMetadataRegistry(), WorldId.Primary);
        using var appearance = new TerrariaWorldScenePresentation(dispatcher, WorldId.Primary, players);
        var refreshes = new List<int>();
        void Observe(object? sender, Hooks.NetMessage.SendDataEventArgs args)
        {
            if (args.Event != HookEvent.Before) return;
            refreshes.Add(args.RemoteClient);
            args.Result = HookResult.Cancel;
        }
        try
        {
            Native.Main.dedServ = true;
            Native.Main.netMode = 2;
            Native.Main.player[slot] = new Native.Player { whoAmI = slot, active = true, name = "Observer" };
            var socket = new Sink();
            var other = new Sink();
            var connection = Native.Netplay.Clients[slot] = new Native.RemoteClient { Id = slot };
            connection.Activate(socket);
            connection.State = 10;
            players.Attach();
            Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            Hooks.NetMessage.SendData += Observe;
            Assert.That(players.TryGet(new PlayerId(slot), out var player), Is.True);
            var scene = new WorldSceneAppearance { Time = 2100, DayTime = false, SunModY = -10 };
            Assert.That(appearance.Set(player! with { SessionId = PlayerSessionId.New() }, scene), Is.False);
            Assert.That(appearance.Set(player! with { WorldId = new("elsewhere") }, scene), Is.False);
            Assert.That(appearance.Set(player!, scene with { MaxRaining = float.NaN }), Is.False);
            Assert.That(appearance.Set(player!, scene), Is.True);
            Assert.That(appearance.Set(player!, scene), Is.True);
            Assert.That(refreshes, Is.EqualTo(new[] { slot, slot }));
            var clock = new TimeSet { DayTime = true, MoonModY = 10, TimeValue = 100 };
            var bytes = Bytes(clock);
            int completed = 0;
            void Send(Sink target) => Hooks.NetMessage.InvokeSendBytes(target, bytes, 0, bytes.Length, _ => completed++, null!, slot);
            Send(socket);
            Send(other);
            Assert.That(completed, Is.EqualTo(2));
            Assert.That(other.Packet, Is.EqualTo(bytes));
            Assert.That(socket.Packet, Is.EqualTo(Bytes(new TimeSet { DayTime = false, TimeValue = 2100, MoonModY = 10, SunModY = -10 })));
            connection.State = 3;
            Send(socket);
            Assert.That(socket.Packet, Is.EqualTo(bytes));
            Assert.That(appearance.Set(player!, scene, force: true), Is.False);
            connection.State = 10;
            appearance.Dispose();
            Send(socket);
            Assert.That(socket.Packet, Is.EqualTo(bytes));
            Assert.That(refreshes.Count, Is.EqualTo(4));
            Assert.That(appearance.Set(player!, scene), Is.False);
        }
        finally
        {
            Hooks.NetMessage.SendData -= Observe;
            Native.Main.player[slot] = old;
            Native.Netplay.Clients[slot] = client;
            Native.Main.dedServ = dedicated;
            Native.Main.netMode = mode;
        }
    }

    private sealed class Inline : IGameThreadDispatcher
    {
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() { }
        public bool TryPost(string name, Action action) { action(); return true; }
        public bool TrySchedule(string name, Func<bool> step) => throw new NotSupportedException();
    }

    private sealed class Sink : ISocket
    {
        public byte[]? Packet { get; private set; }
        public void Close() { }
        public bool IsConnected() => true;
        public bool IsDataAvailable() => false;
        public RemoteAddress GetRemoteAddress() => throw new NotSupportedException();
        public void Connect(RemoteAddress remoteAddress) => throw new NotSupportedException();
        public bool StartListening(SocketConnectionAccepted callback) => throw new NotSupportedException();
        public void StopListening() => throw new NotSupportedException();
        public void AsyncSend(byte[] data, int offset, int size, SocketSendCallback callback, object? state = null)
        {
            Packet = data.AsSpan(offset, size).ToArray();
            callback(state);
        }
        public void AsyncReceive(byte[] data, int offset, int size, SocketReceiveCallback callback, object? state = null) =>
            throw new NotSupportedException();
    }
}
