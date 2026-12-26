using System.Text.Json;
using System.Text.Json.Nodes;
using Terraria.ID;
using Vega.Contracts.Players;
using Slots = Vega.Contracts.Players.CharacterInventorySlots;

namespace Vega.Terraria.Players;

public sealed partial class TerrariaSandboxSscCharacterAdapter
{
    /// <summary>Reads detached SSC slots without accessing live Terraria state or localized item names.
    /// Character scope includes equipment, four banks, trash and three loadout buffers.
    /// Missing trailing slots in compact starter profiles are returned as empty.</summary>
    public IReadOnlyList<InventoryItemSnapshot> ReadInventory(string payloadJson, InventoryScope scope = InventoryScope.Main) =>
        ReadInventory(payloadJson, scope, out _);

    internal IReadOnlyList<InventoryItemSnapshot> ReadInventory(string payloadJson, InventoryScope scope, out int? currentLoadoutIndex)
    {
        var character = ParseOfflineInventory(payloadJson, scope).Character;
        currentLoadoutIndex = scope == InventoryScope.Character ? character.CurrentLoadoutIndex : null;
        var result = new InventoryItemSnapshot[scope == InventoryScope.Character ? Slots.Count : Slots.MainCount];
        for (int slot = 0; slot < result.Length; slot++)
        {
            var item = Locate(character, slot).Item;
            result[slot] = new(slot, item.Type, item.Stack, item.Prefix, item.Favorited, string.Empty);
        }
        return Array.AsReadOnly(result);
    }

    /// <summary>Validates a detached edit on the game thread, preserving all unrelated JSON fields.
    /// Returns null on rejection. The caller owns the offline account and revision check at commit.</summary>
    public async ValueTask<string?> ReplaceInventoryAsync(string payloadJson, IReadOnlyList<InventorySlotReplacement> replacements,
        CancellationToken cancellationToken = default, InventoryScope scope = InventoryScope.Main)
    {
        ArgumentNullException.ThrowIfNull(replacements);
        cancellationToken.ThrowIfCancellationRequested();
        var (profile, character) = ParseOfflineInventory(payloadJson, scope);
        var changes = TerrariaPlayerInventoryService.CopyReplacements(replacements, out _, scope);
        if (changes is null) return null;
        bool allowed = await DispatchAsync("ssc.offline.validate-inventory", () =>
        {
            dispatcher.AssertGameThread();
            if (!Validate(character) || AllItems(character).Any(static item => item.Prefix >= PrefixID.Count))
                throw new InvalidDataException("ssc.invalid_offline_inventory");
            foreach (var change in changes)
                if (!TerrariaPlayerInventoryService.TryPrepareReplacement(change, out _) ||
                    change.ItemType != 0 && isItemBanned?.Invoke(change.ItemType) != false) return false;
            return scope == InventoryScope.Main || TerrariaPlayerInventoryService.ValidateEquipment(
                character.CurrentLoadoutIndex, character.ExtraAccessory, changes, slot =>
                {
                    var item = Locate(character, slot).Item;
                    return (item.Type, item.Favorited);
                });
        }, cancellationToken, unavailable: false, cancelled: false).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!allowed) return null;

        foreach (var change in changes)
        {
            var item = EditableItem(profile, character, change.Slot);
            item["type"] = change.ItemType;
            item["stack"] = change.Stack;
            item["prefix"] = change.Prefix;
            item["favorited"] = change.Favorited;
        }
        return profile.ToJsonString(JsonOptions);
    }

    // SSC stores the equipped set in armor/dye. The matching loadout is an empty swap buffer.
    // Reading and patching JSON use the same layout, including the single object at the trash slot.
    private static (ItemState Item, string Field, int Index, int Loadout) Locate(CharacterState state, int slot)
    {
        (ItemState, string, int, int) At(ItemState[]? items, string field, int start, int loadout = -1)
        {
            int index = slot - start;
            return (items is not null && index < items.Length ? items[index] : ItemState.Empty, field, index, loadout);
        }

        if (slot < Slots.Armor) return At(state.Inventory, "inventory", Slots.Inventory);
        if (slot < Slots.Dye) return At(state.Armor, "armor", Slots.Armor);
        if (slot < Slots.MiscEquips) return At(state.Dye, "dye", Slots.Dye);
        if (slot < Slots.MiscDyes) return At(state.MiscEquips, "miscEquips", Slots.MiscEquips);
        if (slot < Slots.Piggy) return At(state.MiscDyes, "miscDyes", Slots.MiscDyes);
        if (slot < Slots.Safe) return At(state.Piggy, "piggy", Slots.Piggy);
        if (slot < Slots.Trash) return At(state.Safe, "safe", Slots.Safe);
        if (slot == Slots.Trash) return (state.Trash, "trash", -1, -1);
        if (slot < Slots.VoidVault) return At(state.Forge, "forge", Slots.Forge);
        if (slot < Slots.Loadout1Armor) return At(state.VoidVault, "voidVault", Slots.VoidVault);

        const int perSet = Slots.Loadout2Armor - Slots.Loadout1Armor;
        int set = (slot - Slots.Loadout1Armor) / perSet;
        var buffer = set < state.Loadouts.Length ? state.Loadouts[set] : null;
        int dyeStart = Slots.Loadout1Dye + perSet * set;
        return slot < dyeStart ? At(buffer?.Armor, "armor", Slots.Loadout1Armor + perSet * set, set) :
            At(buffer?.Dye, "dye", dyeStart, set);
    }

    private static JsonObject EditableItem(JsonObject profile, CharacterState state, int slot)
    {
        var (_, field, index, set) = Locate(state, slot);
        if (slot == Slots.Trash) return (profile[field] ??= new JsonObject()).AsObject();
        if (set >= 0)
        {
            var loadouts = (profile["loadouts"] ??= new JsonArray()).AsArray();
            while (loadouts.Count <= set) loadouts.Add(new JsonObject());
            profile = loadouts[set]!.AsObject();
        }
        var slots = (profile[field] ??= new JsonArray()).AsArray();
        while (slots.Count <= index) slots.Add(JsonSerializer.SerializeToNode(ItemState.Empty, JsonOptions));
        return slots[index]!.AsObject();
    }

    private static (JsonObject Profile, CharacterState Character) ParseOfflineInventory(string payload, InventoryScope scope)
    {
        const string error = "ssc.invalid_offline_inventory";
        if (!Enum.IsDefined(scope)) throw new ArgumentOutOfRangeException(nameof(scope));
        if (string.IsNullOrWhiteSpace(payload)) throw new InvalidDataException(error);
        try
        {
            if (JsonNode.Parse(payload, new JsonNodeOptions { PropertyNameCaseInsensitive = true },
                    new JsonDocumentOptions { AllowDuplicateProperties = false }) is not JsonObject profile ||
                !ValidItemFields(profile) ||
                profile.Deserialize<CharacterState>(JsonOptions) is not { Version: SchemaVersion } character ||
                !HasValidShape(character) || character.CurrentLoadoutIndex is < 0 or > 2 ||
                AllItems(character).Any(static item => item.Type is < 0 or > short.MaxValue || item.Stack is < 0 or > 9999 ||
                    (item.Type == 0 ? item != ItemState.Empty : item.Stack == 0)))
                throw new InvalidDataException(error);
            if (scope == InventoryScope.Character && character.CurrentLoadoutIndex < character.Loadouts.Length)
            {
                var active = character.Loadouts[character.CurrentLoadoutIndex];
                if (active.Armor.Any(static item => item.Type != 0) || active.Dye.Any(static item => item.Type != 0))
                    throw new InvalidDataException(error);
            }
            return (profile, character);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException(error, ex);
        }
    }

    private static bool ValidItemFields(JsonObject profile)
    {
        static bool IsItem(JsonNode? node) => node is JsonObject item && item["type"] is not null && item["stack"] is not null;
        static bool Fits(JsonNode? node, int capacity) =>
            node is null || node is JsonArray slots && slots.Count <= capacity && slots.All(IsItem);
        static bool Equipment(JsonNode? set) =>
            set is JsonObject && Fits(set["armor"], 20) && Fits(set["dye"], 10);

        return profile["inventory"] is JsonArray { Count: > 0 } inventory && Fits(inventory, Slots.MainCount) &&
            Equipment(profile) && Fits(profile["miscEquips"], 5) && Fits(profile["miscDyes"], 5) &&
            Fits(profile["piggy"], 40) && Fits(profile["safe"], 40) && Fits(profile["forge"], 40) && Fits(profile["voidVault"], 40) &&
            (!profile.ContainsKey("trash") || IsItem(profile["trash"])) &&
            (!profile.ContainsKey("loadouts") || profile["loadouts"] is JsonArray { Count: <= 3 } sets && sets.All(Equipment));
    }
}
