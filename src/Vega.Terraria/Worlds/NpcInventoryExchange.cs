using static Vega.Contracts.Localization.VegaText;
using Terraria.ID;
using Vega.Contracts.Worlds;

namespace Vega.Terraria.Worlds;

internal sealed class NpcInventoryExchange
{
    private int[]? coinStackLimits;

    internal static bool ValidShop(NpcShopCatalog? shop) => shop is null ||
        shop.Offers.All(offer => TryCreateOfferPrototype(offer, out _) &&
            (offer.ItemPrice is not { } currency || TryCreateItemPrototype(currency.ItemType, currency.Prefix, out _)));

    internal static bool ValidQuests(NpcQuestCatalog? quests) => quests is null || quests.Quests.All(quest =>
        TryCreateItemPrototype(quest.Required.ItemType, quest.Required.Prefix, out _) &&
        TryCreateItemPrototype(quest.Reward.ItemType, quest.Reward.Prefix, out var reward) && quest.Reward.Amount <= reward.maxStack);

    private static bool TryCreateOfferPrototype(NpcShopOffer offer, out global::Terraria.Item prototype)
        => TryCreateItemPrototype(offer.ItemType, offer.Prefix, out prototype) && offer.Stack > 0 && offer.Stack <= prototype.maxStack;

    private static bool TryCreateItemPrototype(int itemType, byte prefix, out global::Terraria.Item prototype)
    {
        prototype = new global::Terraria.Item();
        if (itemType <= 0 || itemType >= ItemID.Count || prefix >= PrefixID.Count) return false;
        prototype.SetDefaults(itemType);
        if (prefix != 0) prototype.Prefix(prefix);
        // One presentation slot must describe a real native item, not a stack or prefix that the
        // stock decoder would accept into its UI but could never deliver as specified.
        return prototype.type == itemType && prototype.prefix == prefix && prototype.maxStack > 0;
    }

    public NpcShopPurchaseStatus Prepare(global::Terraria.Player live, NpcShopOffer offer, out Changes changes)
    {
        changes = default;
        if (live.inventory.Length < NpcShopPurchasePlan.Slots) return NpcShopPurchaseStatus.InvalidInventory;
        var original = new NpcShopPurchasePlan.Slot[NpcShopPurchasePlan.Slots];
        for (int i = 0; i < original.Length; i++) original[i] = NpcShopPurchasePlan.Snapshot(live.inventory[i]);

        if (!TryCreateOfferPrototype(offer, out var prototype) || offer.ItemPrice is { } itemCost &&
            !TryCreateItemPrototype(itemCost.ItemType, itemCost.Prefix, out _))
            return NpcShopPurchaseStatus.InvalidOffer;
        var status = NpcShopPurchasePlan.Prepare(original, offer, prototype.maxStack,
            offer.ItemPrice is null ? coinStackLimits ??= NpcShopPurchasePlan.ReadCoinStackLimits() : [], out var planned);
        if (status != NpcShopPurchaseStatus.Committed || planned is null) return status;

        // Prepare every replacement before committing any native slot. Preserve extra item fields
        // on an existing stack; newly created stacks use normal Terraria item defaults/prefixes.
        var replacements = new List<(int Slot, global::Terraria.Item Item)>();
        for (int i = 0; i < original.Length; i++)
        {
            if (original[i] == planned[i]) continue;
            var target = planned[i];
            global::Terraria.Item item;
            if (target.Type == original[i].Type && target.Prefix == original[i].Prefix) item = live.inventory[i].Clone();
            else
            {
                item = new global::Terraria.Item();
                item.SetDefaults(target.Type);
                if (target.Prefix != 0) item.Prefix(target.Prefix);
            }
            if (item.type != target.Type || item.prefix != target.Prefix || target.Stack > item.maxStack)
                return NpcShopPurchaseStatus.InvalidOffer;
            item.stack = target.Stack;
            replacements.Add((i, item));
        }
        changes = new(live, original, replacements);
        return NpcShopPurchaseStatus.Committed;
    }

    internal readonly struct Changes(global::Terraria.Player live, NpcShopPurchasePlan.Slot[] original, List<(int Slot, global::Terraria.Item Item)> replacements)
    {
        public NpcShopPurchaseStatus Commit(int recipient, Action committed, Action<string, Exception> logFailure)
        {
            if (live.inventory.Length < original.Length) return NpcShopPurchaseStatus.InventoryChanged;
            for (int i = 0; i < original.Length; i++)
                if (NpcShopPurchasePlan.Snapshot(live.inventory[i]) != original[i]) return NpcShopPurchaseStatus.InventoryChanged;

            foreach (var (slot, item) in replacements) live.inventory[slot] = item;
            committed();
            // Publication is post-commit. A delivery/observer exception must never invite a second debit.
            foreach (var (slot, item) in replacements)
            {
                try
                {
                    if (global::Terraria.Main.netMode == 2)
                    {
                        global::Terraria.NetMessage.SendData(MessageID.SyncEquipment, recipient, -1, null, recipient, slot, item.prefix);
                        global::Terraria.NetMessage.SendData(MessageID.SyncEquipment, -1, recipient, null, recipient, slot, item.prefix);
                    }
                }
                catch (Exception ex) { logFailure(GetText("Committed shop inventory sync failed."), ex); }
            }
            return NpcShopPurchaseStatus.Committed;
        }
    }
}
