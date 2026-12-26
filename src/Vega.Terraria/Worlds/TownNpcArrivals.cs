using Terraria;
using Terraria.DataStructures;
using Terraria.ID;

namespace Vega.Terraria.Worlds;

// The administrative candidate list from NoDieNPC is intentionally more permissive
// than Terraria's natural arrivals (no housing, inventory or money requirements).
internal static class TownNpcArrivals
{
    private static readonly Dictionary<int, Func<bool>> Candidates = new()
    {
        [NPCID.Guide] = () => true,
        [NPCID.Merchant] = () => true,
        [NPCID.Nurse] = () => true,
        [NPCID.Demolitionist] = () => true,
        [NPCID.DyeTrader] = () => true,
        [NPCID.ArmsDealer] = () => true,
        [NPCID.Dryad] = () => NPC.downedBoss1 || NPC.downedBoss2 || NPC.downedBoss3,
        [NPCID.Painter] = () => CountTownNpcs() >= 8,
        [NPCID.GoblinTinkerer] = () => NPC.savedGoblin,
        [NPCID.WitchDoctor] = () => NPC.downedQueenBee,
        [NPCID.Clothier] = () => NPC.downedBoss3,
        [NPCID.Mechanic] = () => NPC.savedMech,
        [NPCID.PartyGirl] = () => CountTownNpcs() >= 14,
        [NPCID.Wizard] = () => NPC.savedWizard,
        [NPCID.TaxCollector] = () => NPC.savedTaxCollector,
        [NPCID.Truffle] = () => Main.hardMode,
        [NPCID.Pirate] = () => NPC.downedPirates,
        [NPCID.Steampunker] = () => NPC.downedMechBossAny,
        [NPCID.Cyborg] = () => NPC.downedPlantBoss,
        [NPCID.Angler] = () => NPC.savedAngler,
        [NPCID.Stylist] = () => NPC.savedStylist,
        [NPCID.Golfer] = () => NPC.savedGolfer,
        [NPCID.BestiaryGirl] = () => true,
        [NPCID.Princess] = () => CountTownNpcs() >= 24,
        [NPCID.TownCat] = () => NPC.boughtCat,
        [NPCID.TownDog] = () => NPC.boughtDog,
        [NPCID.TownBunny] = () => NPC.boughtBunny,
        [NPCID.DD2Bartender] = () => NPC.savedBartender,
        [NPCID.SantaClaus] = () => NPC.downedFrost && Main.xMas,
    };

    private static int CountTownNpcs() => Main.npc.Count(n => n is { active: true, townNPC: true });

    internal static (int Spawned, int Failed, string Present, string Eligible, string Locked) Inspect(bool summon, TownNpcControl control)
    {
        var existing = Main.npc.Where(n => n is { active: true, townNPC: true }).Select(n => n.type).ToHashSet();
        List<string> present = [], eligible = [], locked = [];
        int spawned = 0, failed = 0;
        foreach (var (type, allowed) in Candidates)
        {
            var name = Lang.GetNPCNameValue(type);
            if (existing.Contains(type)) { present.Add(name); continue; }
            if (!allowed()) { locked.Add(name); continue; }
            eligible.Add(name);
            if (!summon) continue;
            int index = NPC.NewNPC(new EntitySource_DebugCommand(), Main.spawnTileX * 16,
                Math.Max(16, (Main.spawnTileY - 5) * 16 - spawned * 32), type);
            if ((uint)index >= Main.maxNPCs || Main.npc[index] is not { active: true, townNPC: true } npc || npc.type != type)
            {
                failed++;
                continue;
            }
            npc.velocity = default;
            npc.netUpdate = true;
            npc.netSpam = 0;
            control.Update(npc);
            NetMessage.TrySendData(MessageID.SyncNPC, -1, -1, null, index);
            spawned++;
        }
        static string Names(List<string> items) => items.Count > 0 ? string.Join(", ", items) : "—";
        return (spawned, failed, Names(present), Names(eligible), Names(locked));
    }
}
