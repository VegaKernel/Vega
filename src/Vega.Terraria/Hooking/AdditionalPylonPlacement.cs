using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.GameContent.NetModules;
using Terraria.GameContent.Tile_Entities;
using Terraria.ID;
using Terraria.Net;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Terraria.Players;
using Game = global::Terraria.Main;
using Native = global::Terraria;

namespace Vega.Terraria.Hooking;

/// <summary>Only the holder's preview is filtered. The server's pylon list remains authoritative.</summary>
internal sealed class AdditionalPylonPlacement(TerrariaPlayerBoundary players, IWorldGameplayEvents events)
{
    // Vanilla rebuilds the pylon list on every change and sends it on every join.
    private const int MaximumPylons = 128;
    private readonly Preview?[] previews = new Preview?[Game.maxPlayers];
    private int ticks;

    private sealed class Preview(PlayerSessionId session, TeleportPylonType type)
    {
        public PlayerSessionId Session { get; } = session;
        public TeleportPylonType Type { get; } = type;
        public int LastCount = Game.PylonSystem.Pylons.Count;
        public WorldTilePosition? Pending;
        public int Started;
    }

    public bool Update()
    {
        var policy = events.AdditionalPylonPolicy;
        if (++ticks % 6 != 1 && policy is not null) return true;
        var system = Game.PylonSystem;
        if (system is null) return policy is not null;
        var online = players.SnapshotOnlinePlayers();
        for (int i = 0; i < online.Count; i++)
        {
            var player = online[i];
            int slot = player.Id.Slot;
            if ((uint)slot >= (uint)previews.Length) continue;
            var previous = previews[slot];
            if (player.SessionId is not { } session || !players.TryGetSessionPlayer(player, out var live))
            {
                previews[slot] = null;
                continue;
            }
            TeleportPylonType? next = null;
            if (policy is not null && system.Pylons.Count < MaximumPylons && Held(live) is { } held &&
                system.HasPylonOfType(held) && players.CanGiveItem(player.Id, TETeleportationPylon.GetPylonItemTypeFromTileStyle((int)held)) &&
                policy(player, null)) next = held;
            if (previous?.Session == session)
            {
                if (previous.Type == next)
                {
                    // Another player may have just placed a pylon of this type.
                    if (previous.LastCount != system.Pylons.Count)
                    {
                        Show(slot, previous.Type, false);
                        previous.LastCount = system.Pylons.Count;
                    }
                    continue;
                }
                Show(slot, previous.Type, true);
            }
            previews[slot] = null;
            if (next is { } type)
            {
                previews[slot] = new(session, type);
                Show(slot, type, false);
            }
        }
        return policy is not null;
    }

    private static TeleportPylonType? Held(Native.Player live)
    {
        if (live.dead || live.ghost || (uint)live.selectedItem >= (uint)live.inventory.Length ||
            live.inventory[live.selectedItem] is not { stack: > 0, createTile: TileID.TeleportationPylon } item ||
            (uint)item.placeStyle >= (uint)TeleportPylonType.Count ||
            item.type != TETeleportationPylon.GetPylonItemTypeFromTileStyle(item.placeStyle)) return null;
        return (TeleportPylonType)item.placeStyle;
    }

    private static void Show(int slot, TeleportPylonType type, bool visible)
    {
        var action = visible ? NetTeleportPylonModule.SubPacketType.PylonWasAdded : NetTeleportPylonModule.SubPacketType.PylonWasRemoved;
        foreach (var pylon in Game.PylonSystem.Pylons)
            if (pylon.TypeOfPylon == type)
                NetManager.Instance.SendToClient(NetTeleportPylonModule.SerializePylonWasAddedOrRemoved(pylon, action), slot);
    }

    public void Accept(in PlayerTileInteractionEvent intent)
    {
        int slot = intent.PlayerId.Slot;
        if ((uint)slot >= (uint)previews.Length || previews[slot] is not { } preview || preview.Session != intent.SessionId ||
            intent.Access != TileInteractionAccess.Build || intent.Details.Action is not ("TileSendSquare" or "PlaceTileEntity")) return;
        var pending = preview.Pending;
        preview.Pending = null;
        int x = intent.Start.X, y = intent.Start.Y;
        bool square = intent.Details.Action == "TileSendSquare";
        if (square ? intent.End != new WorldTilePosition(x + 2, y + 3) :
            intent.ContentType != TETeleportationPylon.EntityTypeID || pending != intent.Start || unchecked(ticks - preview.Started) > 30) return;
        if (!Native.WorldGen.InWorld(x, y, 3) || !Native.WorldGen.InWorld(x + 2, y + 4, 3) ||
            !players.TryGet(intent.PlayerId, out var player) || player?.SessionId != intent.SessionId ||
            !players.TryGetSessionPlayer(player, out var live) || Held(live) != preview.Type ||
            !live.IsInTileInteractionRange(x + 1, y + 3, TileReachCheckSettings.Simple) ||
            !players.CanGiveItem(player.Id, TETeleportationPylon.GetPylonItemTypeFromTileStyle((int)preview.Type)) ||
            events.AdditionalPylonPolicy?.Invoke(player, new SceneBounds(x, y, 3, 4)) != true ||
            Game.PylonSystem.Pylons.Count >= MaximumPylons || !Game.PylonSystem.HasPylonOfType(preview.Type)) return;

        // A vanilla placement sends a 3x4 square (20), then a tile entity (87).
        // Both must pass the ordinary packet policies. Never register a pre-existing or partial object.
        for (int i = 0; i < 3; i++)
        {
            if (!Native.WorldGen.SolidTileAllowBottomSlope(x + i, y + 4)) return;
            for (int j = 0; j < 4; j++)
            {
                if (TileEntity.ByPosition.ContainsKey(new(x + i, y + j))) return;
                var tile = Game.tile[x + i, y + j];
                if (square ? tile.active() :
                    !tile.active() || tile.type != TileID.TeleportationPylon || tile.frameX != 54 * (int)preview.Type + i * 18 ||
                    tile.frameY != j * 18 || tile.inActive() || tile.halfBrick() || tile.slope() != 0) return;
            }
        }
        if (square)
        {
            preview.Pending = intent.Start;
            preview.Started = ticks;
            return;
        }
        if (TileEntity.ByID.ContainsKey(TileEntity.TileEntitiesNextID)) return;
        // The vanilla handler skips an occupied anchor. OnPlaced publishes the delta to peers.
        int id = TETeleportationPylon.Place(x, y);
        previews[slot] = null;
        Show(slot, preview.Type, true);
        Native.NetMessage.TrySendData(MessageID.TileEntitySharing, -1, -1, null, id, x, y);
    }
}
