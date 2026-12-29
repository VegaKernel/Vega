using Terraria.ID;
using Vega.Contracts.Players;
using Game = Terraria.Main;
using Item = Terraria.Item;
using Player = Terraria.Player;
using Slots = Vega.Contracts.Players.CharacterInventorySlots;

namespace Vega.Terraria.Players;

public sealed partial class TerrariaPlayerInventoryService
{
    private const int LoadoutSize = Slots.Loadout2Armor - Slots.Loadout1Armor;
    private const int ArmorSize = Slots.Dye - Slots.Armor;

    private static Item[]? ReadSlots(Player player, InventoryScope scope)
    {
        if (scope == InventoryScope.Main) return player.inventory;
        if (scope != InventoryScope.Character || player.CurrentLoadoutIndex is < 0 or > 2 ||
            player.inventory.Length != Slots.MainCount || player.armor.Length != ArmorSize || player.dye.Length != 10 ||
            player.miscEquips.Length != 5 || player.miscDyes.Length != 5 || player.Loadouts.Length != 3 ||
            player.bank.item.Length != 40 || player.bank2.item.Length != 40 ||
            player.bank3.item.Length != 40 || player.bank4.item.Length != 40) return null;
        foreach (var loadout in player.Loadouts)
            if (loadout.Armor.Length != ArmorSize || loadout.Dye.Length != 10) return null;

        // Switching sets swaps the equipped arrays with a backing buffer. Writing into the active
        // buffer would hide items until the next swap and can displace the next set.
        int active = Slots.Loadout1Armor + player.CurrentLoadoutIndex * LoadoutSize;
        var slots = new Item[Slots.Count];
        for (int i = 0; i < slots.Length; i++)
        {
            var item = CharacterSlot(player, i);
            if (item is null || i >= active && i < active + LoadoutSize && !item.IsAir) return null;
            slots[i] = item;
        }
        return slots;
    }

    private static ref Item CharacterSlot(Player player, int slot)
    {
        if (slot < Slots.Armor) return ref player.inventory[slot];
        if (slot < Slots.Dye) return ref player.armor[slot - Slots.Armor];
        if (slot < Slots.MiscEquips) return ref player.dye[slot - Slots.Dye];
        if (slot < Slots.MiscDyes) return ref player.miscEquips[slot - Slots.MiscEquips];
        if (slot < Slots.Piggy) return ref player.miscDyes[slot - Slots.MiscDyes];
        if (slot < Slots.Safe) return ref player.bank.item[slot - Slots.Piggy];
        if (slot < Slots.Trash) return ref player.bank2.item[slot - Slots.Safe];
        if (slot == Slots.Trash) return ref player.trashItem;
        if (slot < Slots.VoidVault) return ref player.bank3.item[slot - Slots.Forge];
        if (slot < Slots.Loadout1Armor) return ref player.bank4.item[slot - Slots.VoidVault];
        int index = (slot - Slots.Loadout1Armor) % LoadoutSize;
        var set = player.Loadouts[(slot - Slots.Loadout1Armor) / LoadoutSize];
        if (index < ArmorSize) return ref set.Armor[index];
        return ref set.Dye[index - ArmorSize];
    }

    // Native packets reserve 200 IDs per bank even though each bank holds 40 items.
    internal static int ToPacketSlot(int slot) => slot switch
    {
        < Slots.Piggy => slot,
        < Slots.Safe => PlayerItemSlotID.Bank1_0 + slot - Slots.Piggy,
        < Slots.Trash => PlayerItemSlotID.Bank2_0 + slot - Slots.Safe,
        Slots.Trash => PlayerItemSlotID.TrashItem,
        < Slots.VoidVault => PlayerItemSlotID.Bank3_0 + slot - Slots.Forge,
        < Slots.Loadout1Armor => PlayerItemSlotID.Bank4_0 + slot - Slots.VoidVault,
        _ => PlayerItemSlotID.Loadout1_Armor_0 + slot - Slots.Loadout1Armor
    };

    private static bool FitsCharacterSlot(int slot, Item item)
    {
        if (slot >= Slots.Loadout1Armor) slot = Slots.Armor + (slot - Slots.Loadout1Armor) % LoadoutSize;
        if (slot < Slots.Dye)
            return ((slot - Slots.Armor) % 10) switch
            {
                0 => item.headSlot >= 0,
                1 => item.bodySlot >= 0,
                2 => item.legSlot >= 0,
                _ => item.accessory
            };
        if (slot is < Slots.MiscEquips or >= Slots.MiscDyes and < Slots.Piggy) return item.dye > 0;
        return (slot - Slots.MiscEquips) switch
        {
            0 => item.buffType > 0 && Game.vanityPet[item.buffType] && !Game.lightPet[item.buffType],
            1 => item.buffType > 0 && Game.lightPet[item.buffType],
            2 => item.mountType >= 0 && MountID.Sets.Cart[item.mountType],
            3 => item.mountType >= 0 && !MountID.Sets.Cart[item.mountType],
            4 => item.shoot > 0 && Game.projHook[item.shoot],
            _ => true
        };
    }

    private static bool CheckLoadouts(Player player, Item[] inventory, InventorySlotReplacement[] changes) =>
        ValidateEquipment(player.CurrentLoadoutIndex, player.extraAccessory, changes,
            slot => (inventory[slot].type, inventory[slot].favorited));

    // Evaluate the post-edit sets, so exchanging two accessories never conflicts with the pre-edit slot.
    internal static bool ValidateEquipment(int currentLoadoutIndex, bool extraAccessory,
        IReadOnlyList<InventorySlotReplacement> changes, Func<int, (int Type, bool Favorited)> originalItem)
    {
        if (currentLoadoutIndex is < 0 or > 2) return false;
        if (!changes.Any(static change => change.Slot is >= Slots.Armor and < Slots.MiscEquips or >= Slots.Loadout1Armor)) return true;
        Span<(int Type, bool Favorited)> sets = stackalloc (int, bool)[3 * LoadoutSize];
        for (int set = 0; set < 3; set++)
        {
            int start = set == currentLoadoutIndex ? Slots.Armor : Slots.Loadout1Armor + set * LoadoutSize;
            for (int index = 0; index < LoadoutSize; index++) sets[set * LoadoutSize + index] = originalItem(start + index);
        }
        foreach (var change in changes)
        {
            if (change.Slot is < Slots.Armor or >= Slots.MiscEquips and < Slots.Loadout1Armor) continue;
            int offset = change.Slot - Slots.Loadout1Armor;
            if (offset < 0) offset = currentLoadoutIndex * LoadoutSize + change.Slot - Slots.Armor;
            else if (offset / LoadoutSize == currentLoadoutIndex)
            {
                if (change.ItemType != 0) return false;
                continue;
            }
            if (change.ItemType != 0 && (offset % 10 == 8 && (!extraAccessory || !Game.expertMode) ||
                offset % 10 == 9 && !Game.masterMode)) return false;
            sets[offset] = (change.ItemType, change.Favorited);
        }

        // A favorited piece shares a position across loadouts. There can only be one source per position.
        for (int i = 0; i < LoadoutSize; i++)
            if (sets[i].Favorited && (sets[i + LoadoutSize].Favorited || sets[i + 2 * LoadoutSize].Favorited) ||
                sets[i + LoadoutSize].Favorited && sets[i + 2 * LoadoutSize].Favorited) return false;
        var equipment = new Item?[ArmorSize];
        for (int set = 0; set < 3; set++)
        {
            for (int i = 0; i < ArmorSize; i++)
            {
                int type = sets[set * LoadoutSize + i].Type;
                equipment[i] = null;
                if (type == 0) continue;
                if ((uint)type >= ItemID.Count) return false;
                var item = equipment[i] = new Item();
                item.SetDefaults(type);
                if (!FitsCharacterSlot(Slots.Armor + i, item)) return false;
                if (i % 10 < 3)
                {
                    if (i >= 10 && equipment[i - 10]?.type == type && !ItemID.Sets.DualEquipArmor[type]) return false;
                    continue;
                }
                for (int other = 3; other < i; other++)
                {
                    if (other % 10 < 3 || equipment[other] is not { } previous) continue;
                    if (i >= 10 && other < 10 ? type == previous.type :
                        !global::Terraria.UI.ItemSlot.CanEquipBothAccessories(item, previous, i >= 10)) return false;
                }
            }
        }
        return true;
    }
}
