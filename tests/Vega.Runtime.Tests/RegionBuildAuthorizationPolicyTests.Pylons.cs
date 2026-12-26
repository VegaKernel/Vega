using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using NUnit.Framework;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.GameContent.Tile_Entities;
using Terraria.ID;
using Terraria.Net;
using Terraria.Net.Sockets;
using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Core.Events;
using Vega.Core.Modules;
using Vega.Core.Networking;
using Vega.Regions;
using Vega.Terraria.Hooking;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Vega.Terraria.Worlds;
using Game = global::Terraria.Main;
using Native = global::Terraria;
using Hooks = global::TerrariaRuntime.Hooks;

namespace Vega.Runtime.Tests;

public sealed partial class RegionBuildAuthorizationPolicyTests
{
    [Test, NonParallelizable]
    public async Task AdditionalPylonsUsePrivatePreviewAndRequireBothAuthorizedVanillaPackets()
    {
        const int slot = 4, peer = 5, x = 12, y = 14;
        var oldMode = (Game.netMode, Game.myPlayer, Game.dedServ, Game.maxTilesX, Game.maxTilesY);
        var oldPlayers = (Game.player[slot], Game.player[peer]);
        var clients = Native.Netplay.Clients;
        var oldClients = clients.ToArray();
        var buffers = Native.NetMessage.buffer;
        var oldBuffers = buffers.ToArray();
        var oldWorld = (Game.tile, Game.PylonSystem, Game.tileSolid[TileID.Stone], Game.tileFrameImportant[TileID.TeleportationPylon]);
        var oldEntities = (TileEntity.manager, TileEntity.ByID, TileEntity.ByPosition, TileEntity.UpdateEntities,
            TileEntity.TileEntitiesNextID, TETeleportationPylon.EntityTypeID);
        var thread = new TilePolicyThread();
        var events = new WorldGameplayEventHub();
        var boundary = new TerrariaPlayerBoundary(thread, new TerrariaConnectionMetadataRegistry());
        var hooks = new NativeGameplayEventHooks(WorldId.Primary, events, thread, new TilePolicyLogger(), boundary);
        try
        {
            (Game.netMode, Game.myPlayer, Game.dedServ, Game.maxTilesX, Game.maxTilesY) = (2, 255, true, 64, 64);
            for (int i = 0; i < clients.Length; i++) clients[i] = new Native.RemoteClient { Id = i };
            Array.Fill(buffers, new Native.MessageBuffer());
            buffers[slot] = new Native.MessageBuffer { whoAmI = slot, broadcast = true };
            buffers[peer] = new Native.MessageBuffer { whoAmI = peer, broadcast = true };
            NativeTileTestGrid.Set(NativeTileTestGrid.Create(64, 64));
            Game.tileSolid[TileID.Stone] = true;
            Game.tileFrameImportant[TileID.TeleportationPylon] = true;
            Game.PylonSystem = new TeleportPylonsSystem();
            TETeleportationPylon.EntityTypeID = (byte)PlaceTileEntityType.TeleportationPylon;
            TileEntity.manager = NativeTestAccess.CreateEntityManager(8, new() { [7] = new TETeleportationPylon() });
            TileEntity.ByID = [];
            TileEntity.ByPosition = [];
            TileEntity.UpdateEntities = [];
            TileEntity.TileEntitiesNextID = 0;
            for (int i = 0; i < 3; i++)
            {
                var tile = Game.tile[x + i, y + 4];
                tile.active(true);
                tile.type = TileID.Stone;
            }
            var anchor = Game.tile[40, 40];
            anchor.active(true);
            anchor.type = TileID.TeleportationPylon;
            TETeleportationPylon.Place(40, 40);
            boundary.Attach();
            hooks.Attach();
            PylonSocket Open(int id)
            {
                var live = Game.player[id] = new Native.Player { whoAmI = id, active = true, name = $"P{id}",
                    statLife = 100, position = new((x + 1) * 16, (y + 3) * 16) };
                live.inventory[live.selectedItem] = new Native.Item();
                live.inventory[live.selectedItem].SetDefaults(ItemID.TeleportationPylonPurity);
                var client = clients[id] = new Native.RemoteClient { Id = id, TileSections = new bool[1, 1] };
                var socket = new PylonSocket();
                client.Activate(socket);
                client.State = 10;
                client.TileSections[0, 0] = true;
                Hooks.Netplay.NotifyServerPlayerEnteringWorld(id);
                return socket;
            }
            var viewer = Open(slot);
            var observer = Open(peer);
            Assert.That(boundary.TryGet(new(slot), out var snapshot), Is.True);
            var source = snapshot! with { Connection = new(new(4), null, null, ConnectionForwardingProvenance.Direct,
                ClientPlatformInfo.Unknown, null, ConnectionLoginPhase.FullyConnected) };
            var policy = new PlayerGameplayIntentPolicy(new FakeDirectory(source), boundary, events, thread, WorldId.Primary,
                p => new(p.Position, false, 0), new TilePolicyLogger());
            var denied = new PacketProcessorPipeline<PacketView>([CreatePolicy(Region()), policy]);
            var permitted = new RegionBuildAuthorizationPolicy(new FakeRegions(Region()), boundary,
                new FakeAuthorization([RegionBuildAuthorizationPolicy.BypassPermission]));
            var allowed = new PacketProcessorPipeline<PacketView>([permitted, policy]);
            var user = new PylonUser(source);
            using var tiles = new TerrariaWorldTileService(thread, WorldId.Primary);
            tiles.ConfigureSectionEditing(permitted.CanEditSection, events);
            await using var plugin = new HotModuleRegistrationScope(
                new(new CommandDispatcher([]), new TilePolicyLogger())
                {
                    Players = new(Directory: boundary, Operations: boundary, GameThread: thread),
                    World = new(WorldId.Primary, events),
                    Identity = new(Sessions: user, Permissions: user),
                    NativeWorld = new(WorldId.Primary, null, tiles, null, null, null, null)
                }, new("Fixture.Pylons", Path.GetTempPath()));
            plugin.World.Tiles.Events.AllowAdditionalPylons("additionalpylons.inf");
            void Tick() => Hooks.Main.NotifyDedicatedTickCompleted(System.Diagnostics.Stopwatch.StartNew());
            Tick();
            Assert.That(viewer.Hidden, Is.Zero);
            user.Permission = true;
            for (int i = 0; i < 6; i++) Tick();
            Assert.That(viewer.Hidden, Is.EqualTo(1));
            Assert.That(observer.Hidden, Is.Zero);
            Assert.That(viewer.ClientPreview(), Is.Zero, "The vanilla client allows the placement.");
            Assert.That(observer.ClientPreview(), Is.EqualTo(1), "An unauthenticated peer retains the vanilla limit.");
            Assert.That(Game.PylonSystem.Pylons, Has.Count.EqualTo(1));

            using var payload = new MemoryStream();
            using var writer = new BinaryWriter(payload);
            for (short i = 0; i < 3; i++)
            for (short j = 0; j < 4; j++)
            {
                writer.Write(new byte[] { 1, 0, 0 });
                writer.Write((ushort)TileID.TeleportationPylon);
                writer.Write((short)(i * 18));
                writer.Write((short)(j * 18));
            }
            var square = new TileSendSquare { TileX = x, TileY = y, Width = 3, Height = 4, TilePayload = payload.ToArray() };
            var place = new PlaceTileEntity { X = x, Y = y, EntityType = PlaceTileEntityType.TeleportationPylon };
            void NativePacket(TerrariaPacket packet)
            {
                Assert.That(Process(allowed, packet).Kind, Is.EqualTo(PacketDecisionKind.Allow));
                using var wire = new MemoryStream();
                packet.ToStream(wire, includeHeader: true);
                var buffer = new Native.MessageBuffer { whoAmI = slot };
                wire.ToArray().CopyTo(buffer.readBuffer, 0);
                buffer.GetData(2, (int)wire.Length - 2, out int type);
                Assert.That(type, Is.EqualTo((int)packet.PacketType));
            }
            Assert.That(Process(denied, square).Reason, Is.EqualTo("packet.region.build_denied"));
            Process(allowed, place);
            Assert.That(TileEntity.ByID, Has.Count.EqualTo(1));
            NativePacket(square);
            Assert.That(Game.tile[x, y].type, Is.EqualTo(TileID.TeleportationPylon));
            user.Permission = false;
            Process(allowed, place);
            Assert.That(TileEntity.ByID, Has.Count.EqualTo(1), "Permission revoked after the square.");
            user.Permission = true;
            Process(allowed, place);
            Assert.That(TileEntity.ByID, Has.Count.EqualTo(1), "Consumed request cannot be replayed.");
            for (int i = 0; i < 3; i++)
            for (int j = 0; j < 4; j++) Game.tile[x + i, y + j].active(false);
            NativePacket(square);
            NativePacket(place);
            Assert.That(TileEntity.ByID, Has.Count.EqualTo(2));
            Assert.That(Game.PylonSystem.Pylons, Has.Count.EqualTo(2));
            Assert.That(observer.Hidden, Is.Zero);
            Assert.That(observer.Added, Is.EqualTo(1));
            Assert.That(observer.Shared, Is.EqualTo(1));
            Assert.That(viewer.Shared, Is.EqualTo(1));
            Assert.That(viewer.Added, Is.GreaterThanOrEqualTo(2));
            for (int i = 0; i < 6; i++) Tick();
            int before = viewer.Added;
            await plugin.DisposeAsync();
            Tick();
            Assert.That(viewer.Added, Is.EqualTo(before + 2));
            Assert.That(observer.Hidden, Is.Zero);
            Assert.That(viewer.ClientPreview(), Is.EqualTo(1));
        }
        finally
        {
            hooks.Dispose();
            boundary.Dispose();
            (TileEntity.manager, TileEntity.ByID, TileEntity.ByPosition, TileEntity.UpdateEntities,
                TileEntity.TileEntitiesNextID, TETeleportationPylon.EntityTypeID) = oldEntities;
            NativeTileTestGrid.Set(oldWorld.tile);
            (Game.PylonSystem, Game.tileSolid[TileID.Stone], Game.tileFrameImportant[TileID.TeleportationPylon]) =
                (oldWorld.PylonSystem, oldWorld.Item3, oldWorld.Item4);
            oldClients.CopyTo(clients, 0);
            oldBuffers.CopyTo(buffers, 0);
            (Game.player[slot], Game.player[peer]) = oldPlayers;
            (Game.netMode, Game.myPlayer, Game.dedServ, Game.maxTilesX, Game.maxTilesY) = oldMode;
        }
    }

    private sealed class PylonUser(PlayerSnapshot player, string permissionName = "additionalpylons.inf") : IPlayerAccountSessionService, IPlayerAuthorizationService
    {
        private readonly PlayerAccountBinding binding = new(player.Id, player.SessionId!.Value, new(42), Guid.NewGuid());
        public bool Permission;
        public bool HasPermission(PlayerId id, string permission) => Permission && permission == permissionName;
        public bool TryGetBinding(PlayerSnapshot p, out PlayerAccountBinding value)
        {
            value = binding;
            return p.Id == binding.PlayerId && p.SessionId == binding.SessionId;
        }
        public bool TryRunWithBinding<T>(PlayerAccountBinding expected, Func<T> operation, out T result)
        {
            result = expected == binding ? operation() : default!;
            return expected == binding;
        }
        public bool TryGetAccount(PlayerId id, out AccountSnapshot? account) => throw new NotSupportedException();
        public ValueTask<bool> SetCultureAsync(PlayerId id, string? culture, CancellationToken token = default) => throw new NotSupportedException();
    }

    private sealed class PylonSocket : ISocket
    {
        internal int Added, Hidden, Shared;
        private readonly List<byte[]> packets = [];

        internal int ClientPreview()
        {
            var before = (Game.PylonSystem, Game.dedServ, Game.netMode);
            try
            {
                (Game.PylonSystem, Game.dedServ, Game.netMode) = (new TeleportPylonsSystem(), false, 1);
                Game.PylonSystem.AddForClient(new TeleportPylonInfo { PositionInTiles = new(40, 40) });
                var module = new Native.GameContent.NetModules.NetTeleportPylonModule();
                foreach (var bytes in packets)
                {
                    using var reader = new BinaryReader(new MemoryStream(bytes));
                    Assert.That(module.Deserialize(reader, 4), Is.True);
                }
                return TETeleportationPylon.PlacementPreviewHook_CheckIfCanPlace(13, 17);
            }
            finally { (Game.PylonSystem, Game.dedServ, Game.netMode) = before; }
        }
        public void Close() { }
        public bool IsConnected() => true;
        public bool IsDataAvailable() => false;
        public RemoteAddress GetRemoteAddress() => new TcpAddress(System.Net.IPAddress.Loopback, 12345);
        public void Connect(RemoteAddress remoteAddress) => throw new NotSupportedException();
        public bool StartListening(SocketConnectionAccepted callback) => throw new NotSupportedException();
        public void StopListening() => throw new NotSupportedException();
        public void AsyncSend(byte[] data, int offset, int size, SocketSendCallback callback, object? state = null)
        {
            if (size == 11 && data[offset + 2] == MessageID.NetModules)
            {
                packets.Add(data.AsSpan(offset + 5, 6).ToArray());
                if (data[offset + 5] == 0) Added++;
                if (data[offset + 5] == 1) Hidden++;
            }
            if (size > 7 && data[offset + 2] == MessageID.TileEntitySharing) Shared++;
            callback(state);
        }
        public void AsyncReceive(byte[] data, int offset, int size, SocketReceiveCallback callback, object? state = null) =>
            throw new NotSupportedException();
    }
}
