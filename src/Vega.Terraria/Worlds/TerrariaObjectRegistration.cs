using static Vega.Contracts.Localization.VegaText;
using Terraria.DataStructures;
using Terraria.GameContent.Tile_Entities;
using Terraria.ID;
using Vega.Contracts.Scenes;
using Chest = Terraria.Chest;
using Item = Terraria.Item;
using Main = Terraria.Main;
using Sign = Terraria.Sign;

namespace Vega.Terraria.Worlds;

/// <summary>A detached or currently registered native object. Native slot numbers are selected at replay time.</summary>
internal sealed class TerrariaObjectRegistration(int slot, Chest? chest = null, Sign? sign = null, TileEntity? entity = null)
{
    internal const int MaxPayloadLength = 64 * 1024;
    internal int Slot { get; } = slot;
    internal int EntityId => entity?.ID ?? -1;
    internal bool IsEmptyContainerOrSign => sign is not null ? string.IsNullOrEmpty(sign.text) :
        chest is not null && string.IsNullOrEmpty(chest.name) && NativeContainerRegistry.ValidStorage(chest) &&
        Array.TrueForAll(chest.item, static item => item is null or { type: 0, stack: <= 0 });
    internal bool IsEmptyOrphan => entity switch
    {
        null => IsEmptyContainerOrSign,
        TEItemFrame frame => frame.item is { type: 0, stack: <= 0 },
        TEWeaponsRack rack => rack.item is { type: 0, stack: <= 0 },
        TEFoodPlatter platter => platter.item is { type: 0, stack: <= 0 },
        TEDisplayDoll doll => !doll.ContainsItems(),
        TEHatRack hats => !hats.ContainsItems(),
        TELogicSensor or TETeleportationPylon or TETrainingDummy { npc: < 0 } => true,
        _ => false
    };
    internal bool HasTransientNpc => entity is TETrainingDummy { npc: >= 0 };
    internal bool Installed => chest is not null ? NativeContainerRegistry.TryResolveSlot(Slot, out var registered) && ReferenceEquals(registered, chest) :
        sign is not null ? ReferenceEquals(Main.sign[Slot], sign) :
        TileEntity.ByPosition.TryGetValue(entity!.Position, out var current) && ReferenceEquals(entity, current);
    internal bool IsBusy => chest is not null && Main.player.Any(p => p is {active: true} && p.chest == Slot) ||
        sign is not null && Main.player.Any(p => p is {active: true} && p.sign == Slot) ||
        entity is not null && Main.player.Any(p => p is {active: true} && p.tileEntityAnchor.interactEntityID == entity.ID) ||
        entity is TETrainingDummy { npc: >= 0 } or TELeashedEntityAnchor { leashedEntity.active: true };

    internal static bool IsObject(SceneTile tile) => tile.Flags.HasFlag(SceneTileFlags.Active) && IsObject(tile.TileType);

    // Rotating arrow signs (510/511) store their direction in the tiles and have no Sign record.
    internal static bool IsObject(ushort type) => type < TileID.Count && (Main.tileContainer[type] || Main.tileSign[type] ||
        type is TileID.Containers or TileID.Containers2 or TileID.Dressers or TileID.Signs or TileID.Tombstones or
            TileID.AnnouncementBox or TileID.TatteredWoodSign or TileID.TargetDummy or TileID.ItemFrame or
            TileID.LogicSensor or TileID.DisplayDoll or TileID.WeaponsRack2 or TileID.HatRack or TileID.FoodPlatter or
            TileID.TeleportationPylon or TileID.DeadCellsDisplayJar or TileID.KiteAnchor or TileID.CritterAnchor);

    // Legacy WorldEdit builds used a complete row of ordinary sign tiles under
    // an announcement box. Both rows share one Sign record at the upper left.
    internal static ushort RowType(ushort anchor, int dy, ushort first) =>
        anchor == TileID.AnnouncementBox && dy == 1 && first == TileID.Signs ? TileID.Signs : anchor;

    internal static TerrariaObjectRegistration? Find(int x, int y)
    {
        if (NativeContainerRegistry.TryResolveOrigin(x, y, out int chestId, out var chest))
            return NativeContainerRegistry.ValidStorage(chest) ? new(chestId, chest: chest) : null;
        if (Chest._chestsByCoords.ContainsKey(new(x, y))) return null;
        if (TileEntity.ByPosition.TryGetValue(new Point16(x, y), out var te)) return new(te.ID, entity: te);
        int signId = Array.FindIndex(Main.sign, s => s is not null && s.x == x && s.y == y);
        return signId < 0 ? null : new(signId, sign: Main.sign[signId]);
    }

    internal string Encode()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)1);
        writer.Write(Main.curRelease);
        if (chest is not null)
        {
            writer.Write((byte)1);
            writer.Write(chest.name ?? "");
            writer.Write(chest.maxItems);
            foreach (var item in chest.item)
            {
                bool present = item is {type: > 0, stack: > 0};
                writer.Write(present ? item!.type : 0);
                if (!present) continue;
                writer.Write(item!.stack);
                writer.Write(item.prefix);
                writer.Write(item.favorited);
            }
        }
        else if (sign is not null)
        {
            writer.Write((byte)2);
            writer.Write(sign.text ?? "");
        }
        else
        {
            writer.Write((byte)3);
            writer.Write(entity!.type);
            entity.WriteExtraData(writer, false);
        }
        if (stream.Length > MaxPayloadLength * 3 / 4) throw new InvalidDataException(GetText("World object exceeds journal capacity."));
        return Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length);
    }

    internal static TerrariaObjectRegistration Decode(string encoded, SceneBounds bounds, ushort tileType, TerrariaObjectRegistration? previous)
    {
        if (encoded.Length > MaxPayloadLength) throw new InvalidDataException(GetText("World object exceeds journal capacity."));
        using var stream = new MemoryStream(Convert.FromBase64String(encoded));
        using var reader = new BinaryReader(stream);
        if (reader.ReadByte() != 1 || reader.ReadInt32() != Main.curRelease) throw new InvalidDataException(GetText("Object format or Terraria version differs."));
        TerrariaObjectRegistration result;
        switch (reader.ReadByte())
        {
            case 1 when Main.tileContainer[tileType]:
                int chestSlot = previous?.HasChest == true ? previous.Slot : Array.FindIndex(Main.chest, c => c is null);
                string name = reader.ReadString();
                int capacity = reader.ReadInt32();
                if (chestSlot < 0 || capacity < Chest.DefaultMaxItems || capacity > Chest.AbsoluteMaxItemsWeCanEverReachInAChestForNow ||
                    name.Length > Chest.MaxNameLength) throw new InvalidDataException(GetText("Invalid chest registration."));
                var chest = new Chest(chestSlot, bounds.X, bounds.Y, false, capacity) { name = name };
                for (int i = 0; i < capacity; i++)
                {
                    int type = reader.ReadInt32();
                    var item = chest.item[i] = new Item();
                    if (type == 0) continue;
                    if (type < 0 || type >= ItemID.Count) throw new InvalidDataException(GetText("Invalid chest item type."));
                    item.SetDefaults(type);
                    int stack = reader.ReadInt32();
                    byte prefix = reader.ReadByte();
                    if (stack <= 0 || stack > item.maxStack || prefix >= PrefixID.Count || (prefix != 0 && !item.Prefix(prefix)))
                        throw new InvalidDataException(GetText("Invalid chest item."));
                    item.stack = stack;
                    item.favorited = reader.ReadBoolean();
                }
                result = new(chestSlot, chest: chest);
                break;
            case 2 when Main.tileSign[tileType]:
                int signSlot = previous?.HasSign == true ? previous.Slot : Array.FindIndex(Main.sign, s => s is null);
                if (signSlot < 0) throw new InvalidDataException(GetText("No available sign slot."));
                result = new(signSlot, sign: new Sign { x = bounds.X, y = bounds.Y, text = reader.ReadString() });
                break;
            case 3:
                byte entityType = reader.ReadByte();
                var te = TileEntity.manager.GenerateInstance(entityType);
                bool matches = (tileType, te) switch
                {
                    (TileID.TargetDummy, TETrainingDummy) or (TileID.ItemFrame, TEItemFrame) or
                    (TileID.LogicSensor, TELogicSensor) or (TileID.DisplayDoll, TEDisplayDoll) or
                    (TileID.WeaponsRack2, TEWeaponsRack) or (TileID.HatRack, TEHatRack) or
                    (TileID.FoodPlatter, TEFoodPlatter) or (TileID.TeleportationPylon, TETeleportationPylon) or
                    (TileID.DeadCellsDisplayJar, TEDeadCellsDisplayJar) or (TileID.KiteAnchor, TEKiteAnchor) or
                    (TileID.CritterAnchor, TECritterAnchor) => true,
                    _ => false
                };
                if (!matches) throw new InvalidDataException(GetText("Tile entity type and footprint disagree."));
                te.type = entityType;
                te.Position = new(bounds.X, bounds.Y);
                te.ReadExtraData(reader, Main.curRelease, false);
                if (te is TETrainingDummy { npc: >= 0 } ||
                    te is TELeashedEntityAnchorWithItem anchor && (anchor.itemType < 0 || anchor.itemType >= ItemID.Count ||
                        anchor.itemType != 0 && !anchor.FitsItem(anchor.itemType)))
                    throw new InvalidDataException(GetText("Invalid or transient entity binding."));
                result = new(-1, entity: te);
                break;
            default: throw new InvalidDataException(GetText("Registration kind and tile type differ."));
        }
        if (stream.Position != stream.Length || result.Encode() != encoded) throw new InvalidDataException(GetText("Invalid object data."));
        return result;
    }

    private bool HasChest => chest is not null;
    private bool HasSign => sign is not null;
    internal void NotifyRemoval(int recipient, SceneBounds bounds, ushort tileType)
    {
        if (entity is not null) global::Terraria.NetMessage.SendData(MessageID.TileEntitySharing, recipient, number: entity.ID);
        else if (chest is not null)
        {
            int action = tileType switch { TileID.Dressers => 3, TileID.Containers2 => 5, _ => 1 };
            global::Terraria.NetMessage.SendData(MessageID.ChestUpdates, recipient, number: action,
                number2: bounds.X, number3: bounds.Y, number5: Slot);
        }
        else if (sign is not null)
            global::Terraria.NetMessage.SendData(MessageID.TileManipulation, recipient,
                number: (int)Multiplicity.Packets.TileAction.KillTileNoItem, number2: bounds.X, number3: bounds.Y);
    }

    internal void Remove()
    {
        if (chest is not null)
        {
            if (!Installed) throw new InvalidOperationException(GetText("Invalid chest registration."));
            Chest.RemoveChest(Slot);
        }
        else if (sign is not null) Main.sign[Slot] = null!;
        else TileEntity.Remove(entity!, false);
    }

    // Roll back an orphan removal with the original ID. Normal Install requires a live tile.
    internal void RestoreOrphan()
    {
        if (entity is null) Install(restoreOriginal: true);
        else TileEntity.Add(entity);
    }

    internal void Install(bool restoreOriginal = false)
    {
        if (chest is not null)
        {
            if ((uint)Slot >= (uint)Main.chest.Length || chest.index != Slot ||
                Main.chest[Slot] is not null || Chest._chestsByCoords.ContainsKey(new(chest.x, chest.y)) ||
                !NativeContainerRegistry.ValidStorage(chest))
                throw new InvalidOperationException(GetText("Invalid chest registration."));
            Chest.Assign(chest);
        }
        else if (sign is not null) Main.sign[Slot] = sign;
        else
        {
            var te = entity!;
            // World edits replay pylons by position, as in a saved world. Only gameplay
            // placement checks whether a type already exists elsewhere on the map.
            int x = te.Position.X, y = te.Position.Y;
            if (!te.IsTileValidForEntity(x, y) || te is TETeleportationPylon &&
                !TerrariaSchematicObjects.ValidAnchorFrame(TileID.TeleportationPylon, 3, Main.tile[x, y].frameX, Main.tile[x, y].frameY))
                throw new InvalidDataException(GetText("Invalid tile entity anchor."));
            if (!restoreOriginal)
            {
                te.ID = TileEntity.AssignNewID();
            }
            TileEntity.Add(te);
            // Logic sensors already contain the observed persistent state and frame. Vanilla OnPlaced
            // computes a new state from the current surroundings; the next normal update owns that work.
            if (te is not TELogicSensor) te.OnPlaced();
        }
    }
}
