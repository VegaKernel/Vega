using Terraria;
using Terraria.GameContent.ItemDropRules;
using Terraria.ID;

namespace Vega.Terraria.Worlds;

public sealed record PersonalNpcLoot
{
    public sealed record Group(double DropChance, int[] Items);

    public HashSet<int> ExcludedNpcIds { get; init; } = [];
    public Group[] LootGroups { get; init; } = [];

    internal void Validate()
    {
        // Variants such as BigHornetFatty use negative network IDs, distinct from their base type.
        if (ExcludedNpcIds is null || ExcludedNpcIds.Any(id => id is < short.MinValue or 0 || id >= NPCID.Count) ||
            LootGroups is null || LootGroups.Any(group => group is null || !double.IsFinite(group.DropChance) ||
                group.DropChance is < 0 or > 100 || group.Items is null ||
                group.Items.Any(id => id <= 0 || id >= ItemID.Count)))
            throw new InvalidDataException("Invalid personalNpcLoot table in world-rules.json.");
    }

    internal bool Eligible(NPC npc) => !npc.friendly && !npc.SpawnedFromStatue && npc.damage > 0 &&
        !ExcludedNpcIds.Contains(npc.type) && (npc.netID >= 0 || !ExcludedNpcIds.Contains(npc.netID));

    internal void Drop(NPC npc)
    {
        if (!Eligible(npc)) return;
        foreach (var group in LootGroups)
        {
            if (group.Items.Length == 0 || Random.Shared.NextDouble() * 100 >= group.DropChance) continue;
            int item = group.Items[Random.Shared.Next(group.Items.Length)];
            // Terraria handles playerInteraction, instanced item ownership and native sync.
            CommonCode.DropItemLocalPerClientAndSetNPCMoneyTo0(npc, item, 1, true);
        }
    }
}
