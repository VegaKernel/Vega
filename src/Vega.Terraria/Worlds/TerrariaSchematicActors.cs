using Terraria;
using static Vega.Contracts.Localization.VegaText;
using Terraria.ID;
using Vega.Contracts.Scenes;

namespace Vega.Terraria.Worlds;

/// <summary>Owns the rollback of moving entities displaced by one schematic paste.</summary>
internal sealed class TerrariaSchematicActors
{
    private readonly Dictionary<int, NPC> npcs = [];
    private readonly Dictionary<int, (WorldItem Original, WorldItem Empty, int Cooldown)> items = [];
    private readonly SceneBounds bounds;
    private bool displaced;

    public int NpcCount => npcs.Count;
    public int ItemCount => items.Count;

    public TerrariaSchematicActors(SceneBounds bounds)
    {
        this.bounds = bounds;
        for (int i = 0; i < Math.Min(Main.maxNPCs, Main.npc.Length); i++)
            if (Main.npc[i] is { active: true } npc && Overlaps(npc.position.X, npc.position.Y, npc.width, npc.height))
                npcs.Add(i, npc);
        int itemSlots = Math.Min(Main.maxItems, Math.Min(Main.item.Length, Main.timeItemSlotCannotBeReusedFor.Length));
        for (int i = 0; i < itemSlots; i++)
            if (Main.item[i] is { active: true } item && Overlaps(item.position.X, item.position.Y, item.width, item.height))
                items.Add(i, (item, new WorldItem { whoAmI = i }, Main.timeItemSlotCannotBeReusedFor[i]));
    }

    private bool Overlaps(float x, float y, int width, int height) => x < bounds.Right * 16f && y < bounds.Bottom * 16f &&
        x + width > bounds.X * 16f && y + height > bounds.Y * 16f;

    public bool[] OccupiedNpcSlots() => Enumerable.Range(0, Math.Min(Main.maxNPCs, Main.npc.Length))
        .Select(i => Main.npc[i] is null || Main.npc[i].active && !npcs.ContainsKey(i)).ToArray();

    public bool CanReuseItemSlot(int slot) => items.ContainsKey(slot) && Main.timeItemSlotCannotBeReusedFor[slot] == 0;

    public void Displace()
    {
        // No native callbacks between checking ownership and detaching the references.
        if (npcs.Any(entry => !ReferenceEquals(Main.npc[entry.Key], entry.Value) || !entry.Value.active ||
                !Overlaps(entry.Value.position.X, entry.Value.position.Y, entry.Value.width, entry.Value.height)) ||
            items.Any(entry => !ReferenceEquals(Main.item[entry.Key], entry.Value.Original) || !entry.Value.Original.active ||
                !Overlaps(entry.Value.Original.position.X, entry.Value.Original.position.Y, entry.Value.Original.width, entry.Value.Original.height) ||
                Main.timeItemSlotCannotBeReusedFor[entry.Key] != entry.Value.Cooldown))
            throw new InvalidOperationException(GetText("Native entity slots changed during schematic preparation."));
        displaced = true;
        // NewNPC allocates a new instance in a vacant slot with its next generation.
        // Preserve the previous instance so failure can restore all of its native state.
        foreach (var npc in npcs.Values) npc.active = false;
        foreach (var (slot, item) in items)
        {
            Main.item[slot] = item.Empty;
            // Preserve native reuse cooldown; a protected slot is not available for creation.
        }
    }

    public void Rollback()
    {
        if (!displaced) return;
        foreach (var (slot, npc) in npcs) { Main.npc[slot] = npc; npc.active = true; }
        foreach (var (slot, item) in items)
        {
            Main.item[slot] = item.Original;
            Main.timeItemSlotCannotBeReusedFor[slot] = item.Cooldown;
        }
    }

    public void SynchronizeRemovals()
    {
        // Reused slots are synchronized once with their newly placed entity instead.
        foreach (int slot in npcs.Keys)
            if (!Main.npc[slot].active) NetMessage.SendData(MessageID.SyncNPC, -1, -1, null, slot);
        foreach (int slot in items.Keys)
            if (!Main.item[slot].active) NetMessage.SendData(MessageID.SyncItem, -1, -1, null, slot);
    }
}
