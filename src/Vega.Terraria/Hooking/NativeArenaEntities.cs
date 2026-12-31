using Microsoft.Xna.Framework;
using Multiplicity.Packets;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Native = global::Terraria;

namespace Vega.Terraria.Hooking;

/// <summary>Last accepted positions in the shared simulation. Used only on the game thread while L1 rooms exist.</summary>
internal sealed class NativeArenaEntities(ISceneVisibilityRuntime rooms, WorldId world)
{
    private readonly record struct Anchor(Native.Entity Instance, int Generation, VisibilityLayerId Arena, Vector2 Position);
    private readonly Anchor[] npcs = new Anchor[Native.Main.maxNPCs];
    private readonly Anchor[] items = new Anchor[Native.Main.maxItems];

    private VisibilityLayerId Arena(Vector2 point) =>
        rooms.GetArenaAt(world, (int)MathF.Floor(point.X / 16), (int)MathF.Floor(point.Y / 16));

    internal bool Crossed(Native.NPC npc) => (uint)npc.whoAmI < npcs.Length &&
        Crossed(npc, npcs[npc.whoAmI], Arena(npc.Center));

    private bool Crossed(Native.NPC npc, in Anchor anchor, VisibilityLayerId area) =>
        anchor.Instance == npc && anchor.Generation == npc.generation && anchor.Arena != area &&
        anchor.Arena == Arena(anchor.Position + npc.Size * .5f);

    internal void Reconcile()
    {
        for (int slot = 0; slot < npcs.Length && slot < Native.Main.npc.Length; slot++)
        {
            ref var anchor = ref npcs[slot];
            if (Native.Main.npc[slot] is not { active: true } npc)
            {
                anchor = default;
                continue;
            }
            var area = Arena(npc.Center);
            if (Crossed(npc, anchor, area))
            {
                npc.position = npc.oldPosition = anchor.Position;
                npc.velocity = Vector2.Zero;
                npc.netUpdate = true;
            }
            else anchor = new(npc, npc.generation, area, npc.position);
        }
        for (int slot = 0; slot < items.Length && slot < Native.Main.item.Length; slot++)
        {
            ref var anchor = ref items[slot];
            if (Native.Main.item[slot] is not { active: true } item)
            {
                anchor = default;
                continue;
            }
            // Item ownership checks use the item's position, not its center. Reusing a slot or
            // releasing the original arena must not pull a new drop back to the previous round.
            var area = Arena(item.position);
            if (anchor.Instance == item && item.timeSinceItemSpawned >= anchor.Generation &&
                anchor.Arena != area && anchor.Arena == Arena(anchor.Position))
            {
                item.position = item.oldPosition = anchor.Position;
                item.velocity = Vector2.Zero;
                Native.NetMessage.TrySendData((int)PacketTypes.ItemDrop, -1, -1, null, slot);
            }
            else anchor = new(item, item.timeSinceItemSpawned, area, item.position);
        }
    }
}
