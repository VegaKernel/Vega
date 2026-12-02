using Multiplicity.Packets;
using Multiplicity.Packets.Models;
using Native = global::Terraria;

namespace Vega.Terraria.Networking;

/// <summary>One-time removal of source-world projections before the destination
/// begins its native join. Must be captured on the source game thread.</summary>
internal static class NativeClientWorldReset
{
    internal static byte[] Capture(int localSlot)
    {
        using var frames = new MemoryStream(32 * 1024);
        var player = new PlayerActive { Active = false };
        for (int i = 0; i < Native.Main.maxPlayers; i++)
        {
            if (i == localSlot) continue;
            player.PlayerId = (byte)i;
            player.ToStream(frames);
        }
        var npc = new NpcUpdate { Life = 0, NpcNetId = 0 };
        for (int i = 0; i < Native.Main.maxNPCs; i++)
        {
            byte generation = Native.Main.npc[i].generation;
            // Only allocated generations can have been observed by the client.
            if (generation == 0) continue;
            npc.NpcSlot = (byte)i;
            npc.Generation = generation;
            npc.ToStream(frames);
        }
        var item = new ItemDrop { ItemNetId = 0, Stack = 0 };
        for (int i = 0; i < 400; i++)
        {
            item.ItemIndex = (short)i;
            item.ToStream(frames);
        }
        // Native packet 29 uses NaN position for presentation-only removal;
        // no death effects or gameplay Kill are needed during a world switch.
        var projectile = new ProjectileDestroy { PositionX = float.NaN, PositionY = float.NaN };
        foreach (var source in Native.Main.projectile)
        {
            if (source is not { active: true } || (int)source.key == 0) continue;
            projectile.Key = ProjectileKey.FromPacked((int)source.key);
            projectile.ToStream(frames);
        }
        var pylon = new NetTeleportPylonModule { MessageType = NetTeleportPylonMessageType.PylonWasRemoved };
        foreach (var source in Native.Main.PylonSystem.Pylons)
        {
            pylon.TileX = source.PositionInTiles.X;
            pylon.TileY = source.PositionInTiles.Y;
            pylon.PylonType = (byte)source.TypeOfPylon;
            pylon.ToStream(frames);
        }
        return frames.ToArray();
    }
}
