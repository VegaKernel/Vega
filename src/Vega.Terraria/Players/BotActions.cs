using Microsoft.Xna.Framework;
using Terraria.ID;

using TerrariaRuntime;
using Vega.Contracts.Items;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Modules.Bots;
using Game = global::Terraria.Main;
using Native = global::Terraria;

namespace Vega.Terraria.Players;

/// <summary>Game-thread-only inventory and interaction boundary. No synthetic network messages enter packet processing.</summary>
internal sealed class BotActions(ServerPlayerActor actor, Func<RestrictedContentKind, int, bool> banned,
    Func<int, int, bool> canMine, BotResourceClaims claims)
{
    private Native.Player Player => actor.Player;
    private const int InventorySlots = 58;
    private const int ScanInterval = 15;
    private Native.NPC? enemy;
    private int itemSlot = -1;
    private Native.WorldItem? observedItem;
    private Native.Item? observedStack;
    private (int X, int Y)? ore;
    private uint lastScan;
    private BotAction previous;
    private bool scanned;
    private int selectedWeapon = -1;
    private readonly Func<int, int, int, bool> authorizeShot = (weapon, ammo, projectile) =>
        !banned(RestrictedContentKind.Item, weapon) &&
        (ammo == 0 || !banned(RestrictedContentKind.Item, ammo)) &&
        (projectile == 0 || !banned(RestrictedContentKind.Projectile, projectile));

    public void Reset()
    {
        ReleaseClaims();
        scanned = false;
        enemy = null;
        itemSlot = -1;
        observedItem = null;
        observedStack = null;
        ore = null;
        selectedWeapon = -1;
        previous = BotAction.Idle;
        actor.StopWeaponUse();
        actor.DismissSummon();
    }

    internal void Initialize()
    {
        // One finite loadout, assigned at creation only. No automatic refill,
        // account inventory, or item drops on retirement.
        Equip(new(0, ItemID.CopperPickaxe, 1));
        Equip(new(1, ItemID.WoodenSword, 1));
        Equip(new(2, ItemID.WoodenBow, 1));
        Equip(new(3, ItemID.Musket, 1));
        Equip(new(4, ItemID.LesserHealingPotion, 5));
        Equip(new(54, ItemID.WoodenArrow, 50));
        Equip(new(55, ItemID.MusketBall, 50));
    }

    public IReadOnlyList<BotInventoryItem> Inventory() => Player.inventory.Take(InventorySlots)
        .Select((item, slot) => new BotInventoryItem(slot, item.type, item.stack))
        .Concat(Player.armor.Take(8).Select((item, slot) => new BotInventoryItem(PlayerItemSlotID.Armor0 + slot, item.type, item.stack)))
        .Where(item => item.Type > 0 && item.Stack > 0).ToArray();

    public bool Equip(BotInventoryItem item)
    {
        int armor = item.Slot - PlayerItemSlotID.Armor0;
        bool equipment = (uint)armor < 8;
        if ((!equipment && (uint)item.Slot >= InventorySlots) || item.Type < 0 || item.Type >= ItemID.Count ||
            item.Stack < 0 || (item.Type == 0) != (item.Stack == 0) ||
            banned(RestrictedContentKind.Item, item.Type) || Player.itemAnimation != 0) return false;
        var replacement = new Native.Item();
        replacement.SetDefaults(item.Type);
        if (replacement.maxStack < item.Stack) return false;
        if (equipment && item.Type != 0)
        {
            if (item.Stack != 1 || armor switch
                {
                    0 => replacement.headSlot < 0,
                    1 => replacement.bodySlot < 0,
                    2 => replacement.legSlot < 0,
                    _ => !replacement.accessory || replacement.wingSlot <= 0
                }) return false;
            for (int i = 3; i < 8 && armor >= 3; i++)
                if (i != armor && !Player.armor[i].IsAir &&
                    (Player.armor[i].type == item.Type || replacement.wingSlot > 0 && Player.armor[i].wingSlot > 0))
                    return false;
        }
        replacement.stack = item.Stack;
        if (equipment) Player.armor[armor] = replacement;
        else Player.inventory[item.Slot] = replacement;
        SyncSlot(item.Slot);
        Reset();
        return true;
    }

    internal void ValidateEquipment()
    {
        for (int i = 0; i < 8; i++)
            if (!Player.armor[i].IsAir && !Allowed(Player.armor[i]))
            {
                Player.armor[i].TurnToAir();
                SyncSlot(PlayerItemSlotID.Armor0 + i);
            }
    }

    internal float FlightTicks()
    {
        if (Player.wingsLogic <= 0 || Player.wingTime <= 0) return 0;
        for (int i = 3; i < 8; i++)
            if (Player.armor[i] is { wingSlot: > 0 } wing && Allowed(wing)) return Player.wingTime;
        return 0;
    }
    public (WorldBotBehavior State, PlayerPosition? Goal, int Distance) Step(WorldBotMode mode,
        Vector2? target, BotMiningArea? area, BotWeaponPolicy weapon)
    {
        uint tick = Game.GameUpdateCount;
        // First observation is immediate. Subsequent scans are spread across
        // native ticks by actor slot instead of waking an entire group together.
        if (!scanned || tick != lastScan && unchecked(tick + (uint)actor.Slot) % ScanInterval == 0)
        {
            scanned = true;
            lastScan = tick;
            ReleaseClaims();
            enemy = mode == WorldBotMode.Guard ? FindEnemy(target ?? Player.Center) : null;
            itemSlot = mode is WorldBotMode.Collect or WorldBotMode.Mine ? FindItem() : -1;
            ore = mode == WorldBotMode.Mine && area is { } bounds ? FindOre(bounds) : null;
            observedItem = itemSlot >= 0 ? Game.item[itemSlot] : null;
            observedStack = observedItem?.inner;
            if (itemSlot >= 0) claims.Claim(false, itemSlot, 0, this);
            if (ore is { } claimedOre) claims.Claim(true, claimedOre.X, claimedOre.Y, this);
        }
        var healing = CanHeal();
        bool enemyAvailable = EnemyValid(enemy) && (target is not { } anchor || Vector2.DistanceSquared(enemy!.Center, anchor) <= 320 * 320);
        bool hasItem = ItemValid(itemSlot) && ReferenceEquals(Game.item[itemSlot], observedItem) && ReferenceEquals(observedItem!.inner, observedStack);
        bool hasOre = ore is { } tile && OreValid(tile.X, tile.Y) && (area?.OreType is not { } type || Game.tile[tile.X, tile.Y].type == type);
        var action = BotBrain.Decide(new(mode, Player.dead, healing, target.HasValue,
            target is { } t && Vector2.DistanceSquared(t, Player.Center) > 320 * 320,
            enemyAvailable, hasItem, hasOre), previous);
        previous = action;
        if (action != BotAction.Attack) actor.StopWeaponUse();

        switch (action)
        {
            case BotAction.Heal:
                TryHeal();
                return (WorldBotBehavior.Healing, null, 12);
            case BotAction.Return when target is { } goal:
                return (mode == WorldBotMode.Guard ? WorldBotBehavior.Guarding : WorldBotBehavior.Returning, ToPosition(goal), 64);
            case BotAction.Attack when enemyAvailable:
                return Attack(enemy!, weapon);
            case BotAction.Collect when hasItem:
                var item = Game.item[itemSlot];
                if (Vector2.DistanceSquared(Player.Center, item.Center) <= 28 * 28 && Player.CanHit(item))
                {
                    Span<(int Type, int Stack, byte Prefix)> beforePickup = stackalloc (int, int, byte)[InventorySlots];
                    CaptureSlots(beforePickup);
                    var remainder = Player.GetItem(item.inner.Clone(), new Native.GetItemSettings(NoText: true, NoSound: true));
                    if (remainder.IsAir) item.TurnToAirAndSync();
                    else if (remainder.stack < item.stack)
                    {
                        item.stack = remainder.stack;
                        Native.NetMessage.TrySendData(21, -1, -1, null, itemSlot);
                    }
                    SyncChanged(beforePickup);
                    claims.Release(false, itemSlot, 0, this);
                    itemSlot = -1;
                    observedItem = null;
                    observedStack = null;
                }
                else return (WorldBotBehavior.Collecting, ToPosition(item.Center), 16);
                return (WorldBotBehavior.Collecting, null, 16);
            case BotAction.Mine when ore is { } point && hasOre:
                return Mine(point);
            default:
                return (WorldBotBehavior.Idle, null, 12);
        }
    }

    private bool CanHeal() => Player.statLife * 2 < Player.statLifeMax2 && Player.potionDelay == 0 &&
        Player.QuickHeal_GetItemToUse() is { } potion && Allowed(potion);

    internal void TryHeal()
    {
        if (!CanHeal()) return;
        Span<(int Type, int Stack, byte Prefix)> beforeHeal = stackalloc (int, int, byte)[InventorySlots];
        CaptureSlots(beforeHeal);
        int life = Player.statLife;
        Player.QuickHeal();
        if (life != Player.statLife) Native.NetMessage.TrySendData(16, -1, actor.Slot, null, actor.Slot);
        SyncChanged(beforeHeal);
    }

    internal (WorldBotBehavior State, PlayerPosition? Goal, int Distance) Duel(Native.Player opponent, BotWeaponPolicy weapon)
    {
        bool current = opponent.active && !opponent.dead &&
            (ReferenceEquals(actor.DuelOpponent?.Player, opponent) || ReferenceEquals(actor.HumanDuelOpponent, opponent));
        var action = BotBrain.Decide(new(WorldBotMode.Duel, Player.dead, CanHeal(), current, false, current, false, false), previous);
        previous = action;
        if (action == BotAction.Attack) return Attack(opponent, weapon, WorldBotBehavior.Dueling);
        actor.StopWeaponUse();
        if (action == BotAction.Heal) { TryHeal(); return (WorldBotBehavior.Healing, null, 12); }
        return (WorldBotBehavior.Idle, null, 12);
    }

    private (WorldBotBehavior, PlayerPosition?, int) Attack(Native.Entity target, BotWeaponPolicy weapon, WorldBotBehavior behavior = WorldBotBehavior.Guarding)
    {
        float distance = Vector2.Distance(Player.Center, target.Center);
        bool allowSummon = behavior != WorldBotBehavior.Dueling;
        if (Player.statMana * 2 < Player.statManaMax2 &&
            (weapon == BotWeaponPolicy.Magic || weapon == BotWeaponPolicy.Automatic && HasMagicWeapon()))
            TryRestoreMana();
        if (selectedWeapon < 0 || !WeaponAllowed(Player.inventory[selectedWeapon], distance, weapon, allowSummon, Player.itemAnimation == 0 || Player.itemTime == 0))
            selectedWeapon = FindWeapon(distance, weapon, allowSummon);
        if (selectedWeapon >= 0 && Player.CanHit(target) && actor.SetWeaponUse(selectedWeapon, target.Center, authorizeShot))
            return (behavior, null, 12);
        actor.StopWeaponUse();
        return FindWeapon(0, weapon, allowSummon) < 0 ? (behavior, null, 12) : (behavior, ToPosition(target.Center), 32);
    }
    private int FindWeapon(float distance, BotWeaponPolicy weapon, bool allowSummon)
    {
        int best = -1, damage = 0;
        for (int i = 0; i < 10; i++)
        {
            var item = Player.inventory[i];
            if (item.damage <= damage || !WeaponAllowed(item, distance, weapon, allowSummon)) continue;
            best = i;
            damage = item.damage;
        }
        return best;
    }

    private bool WeaponAllowed(Native.Item item, float distance, BotWeaponPolicy weapon, bool allowSummon, bool checkShot = true)
    {
        if (!Allowed(item) || !ServerPlayerActor.SupportsWeapon(item)) return false;
        if (item.summon)
        {
            if (!allowSummon || weapon is not (BotWeaponPolicy.Automatic or BotWeaponPolicy.Summon) ||
                distance > 320 || Player.maxMinions < 1 ||
                !actor.HasActiveSummon(item) && Player.statMana < (int)(item.mana * Player.manaCost)) return false;
        }
        else if (item.magic)
        {
            if (weapon is not (BotWeaponPolicy.Automatic or BotWeaponPolicy.Magic) || distance > 320 ||
                Player.statMana < (int)(item.mana * Player.manaCost)) return false;
        }
        else if (item.useAmmo == 0)
            return weapon is BotWeaponPolicy.Automatic or BotWeaponPolicy.Melee && distance <= 52;
        else
        {
            if (distance > 320) return false;
            bool bow = item.useAmmo == AmmoID.Arrow;
            if (bow ? weapon is not (BotWeaponPolicy.Automatic or BotWeaponPolicy.Bow) :
                weapon is not (BotWeaponPolicy.Automatic or BotWeaponPolicy.Gun)) return false;
        }
        return !checkShot || actor.TryGetWeaponShot(item, out int ammo, out int projectile) && authorizeShot(item.type, ammo, projectile);
    }

    private bool HasMagicWeapon()
    {
        for (int i = 0; i < 10; i++)
            if (Player.inventory[i] is { magic: true } item && Allowed(item) && ServerPlayerActor.SupportsWeapon(item))
                return true;
        return false;
    }

    private void TryRestoreMana()
    {
        if (Player.statMana * 2 >= Player.statManaMax2 || Player.manaPotionDelay != 0 ||
            Player.QuickMana_GetItemToUse() is not { } potion || !Allowed(potion)) return;
        Span<(int Type, int Stack, byte Prefix)> before = stackalloc (int, int, byte)[InventorySlots];
        CaptureSlots(before);
        int mana = Player.statMana;
        Player.QuickMana();
        if (mana != Player.statMana) Native.NetMessage.TrySendData(42, -1, actor.Slot, null, actor.Slot);
        SyncChanged(before);
    }

    private (WorldBotBehavior, PlayerPosition?, int) Mine((int X, int Y) point)
    {
        Vector2 center = new(point.X * 16 + 8, point.Y * 16 + 8);
        if (Vector2.DistanceSquared(center, Player.Center) > 56 * 56)
            return (WorldBotBehavior.Mining, ToPosition(center), 40);
        if (Player.itemTime != 0 || Player.itemAnimation != 0) return (WorldBotBehavior.Mining, null, 12);
        int slot = -1, power = 0;
        for (int i = 0; i < 10; i++)
        {
            var pick = Player.inventory[i];
            if (!Allowed(pick) || pick.pick <= power) continue;
            slot = i;
            power = pick.pick;
        }
        if (slot < 0) return (WorldBotBehavior.Idle, null, 12);
        // Revalidate authorization on the actual mutation, not only on observation.
        if (OreValid(point.X, point.Y) && canMine(point.X, point.Y) &&
            CanReachOre(point.X, point.Y))
        {
            Player.selectedItemState.Select(slot);
            Player.PickTile(point.X, point.Y, power);
            Player.ApplyItemTime(Player.inventory[slot]);
            Native.NetMessage.SendTileSquare(-1, point.X, point.Y);
        }
        return (WorldBotBehavior.Mining, null, 12);
    }

    private bool CanReachOre(int x, int y)
    {
        // Test the exposed adjacent cell, not the solid destination itself.
        int dx = Math.Sign(Player.Center.X - (x * 16 + 8));
        int dy = Math.Sign(Player.Center.Y - (y * 16 + 8));
        return dx != 0 && Face(x + dx, y) || dy != 0 && Face(x, y + dy);

        bool Face(int tx, int ty)
        {
            var tile = Game.tile[tx, ty];
            if (tile.active() && !tile.inActive() && Game.tileSolid[tile.type] && !Game.tileSolidTop[tile.type]) return false;
            return Native.Collision.CanHit(Player.position, Player.width, Player.height, new Vector2(tx * 16, ty * 16), 16, 16);
        }
    }

    private Native.NPC? FindEnemy(Vector2 anchor)
    {
        Native.NPC? result = null;
        float best = 320 * 320;
        foreach (var npc in Game.npc)
        {
            if (!EnemyValid(npc) || Vector2.DistanceSquared(npc.Center, anchor) > 320 * 320) continue;
            float distance = Vector2.DistanceSquared(npc.Center, Player.Center);
            if (distance < best) { best = distance; result = npc; }
        }
        return result;
    }

    private static bool EnemyValid(Native.NPC? npc) => npc is { active: true, friendly: false, townNPC: false,
        dontTakeDamage: false, life: > 0 } && npc.damage > 0 &&
        (uint)npc.whoAmI < (uint)Game.npc.Length && ReferenceEquals(Game.npc[npc.whoAmI], npc);

    private int FindItem()
    {
        int result = -1;
        float best = 320 * 320;
        for (int i = 0; i < Game.item.Length; i++)
        {
            var item = Game.item[i];
            if (item is null || item.IsAir) continue;
            float distance = Vector2.DistanceSquared(item.Center, Player.Center);
            // Expensive inventory-space and claim checks only for a closer candidate.
            if (distance >= best || !claims.Available(false, i, 0, this) || !ItemValid(i)) continue;
            best = distance;
            result = i;
        }
        return result;
    }

    private bool ItemValid(int slot)
    {
        if ((uint)slot >= (uint)Game.item.Length) return false;
        var item = Game.item[slot];
        return item is { IsAir: false, instanced: false, shimmered: false, beingGrabbed: false } &&
            (item.grabDelayTime == 0 || item.grabDelayPlayer != actor.Slot) &&
            (item.playerIndexTheItemIsReservedFor == 255 || item.playerIndexTheItemIsReservedFor == actor.Slot) &&
            Allowed(item.inner) && Player.ItemSpace(item).CanTakeItem;
    }

    private (int, int)? FindOre(BotMiningArea area)
    {
        int px = (int)(Player.Center.X / 16), py = (int)(Player.Center.Y / 16);
        (int, int)? result = null;
        int best = int.MaxValue;
        // ponytail: bounded local search, no world-sized pathfinder or scanning on every tick.
        for (int y = Math.Max(area.Y, py - 12); y < Math.Min(area.Y + area.Height, py + 13); y++)
            for (int x = Math.Max(area.X, px - 12); x < Math.Min(area.X + area.Width, px + 13); x++)
            {
                int distance = Math.Abs(x - px) + Math.Abs(y - py);
                if (distance >= best || !claims.Available(true, x, y, this) || !OreValid(x, y) || (area.OreType is { } type && Game.tile[x, y].type != type) || !canMine(x, y)) continue;
                result = (x, y);
                best = distance;
            }
        return result;
    }

    private bool OreValid(int x, int y)
    {
        if (!Native.WorldGen.InWorld(x, y, 10)) return false;
        var tile = Game.tile[x, y];
        return tile.active() && tile.type < TileID.Sets.Ore.Length && TileID.Sets.Ore[tile.type] &&
            !Game.tileFrameImportant[tile.type] && !banned(RestrictedContentKind.Tile, tile.type);
    }

    private void ReleaseClaims()
    {
        if (itemSlot >= 0) claims.Release(false, itemSlot, 0, this);
        if (ore is { } tile) claims.Release(true, tile.X, tile.Y, this);
    }

    private bool Allowed(Native.Item item) => !item.IsAir && !banned(RestrictedContentKind.Item, item.type);
    private static PlayerPosition ToPosition(Vector2 point) => new(point.X, point.Y);
    private void SyncSlot(int slot) => Native.NetMessage.TrySendData(5, -1, actor.Slot, null, actor.Slot, slot);
    private void CaptureSlots(Span<(int Type, int Stack, byte Prefix)> snapshot)
    {
        for (int i = 0; i < InventorySlots; i++)
        {
            var item = Player.inventory[i];
            snapshot[i] = (item.type, item.stack, item.prefix);
        }
    }
    private void SyncChanged(ReadOnlySpan<(int Type, int Stack, byte Prefix)> snapshot)
    {
        for (int i = 0; i < InventorySlots; i++)
        {
            var item = Player.inventory[i];
            if (snapshot[i] != (item.type, item.stack, item.prefix)) SyncSlot(i);
        }
    }
}
