using Multiplicity.Packets;
using Terraria.DataStructures;
using Terraria.ID;
using Vega.Contracts.Players;
using Vega.Contracts.Items;
using Vega.Contracts.Worlds;
using Vega.Terraria.Worlds;

namespace Vega.Terraria.Players;

public sealed partial class TerrariaPlayerBoundary : IPlayerPvpOperations
{
    internal Func<PlayerSnapshot, bool?, PlayerOperationResult>? PvpChange { get; set; }

    public ValueTask<PlayerOperationResult> TogglePvpAsync(PlayerSnapshot player, CancellationToken cancellationToken = default) =>
        DispatchAsync("player.pvp", () => PvpChange?.Invoke(player, null) ?? PlayerOperationResult.DispatcherUnavailable(),
            "pvp.failed", cancellationToken);

    public ValueTask<PlayerOperationResult> SetPvpAsync(PlayerSnapshot player, bool enabled, CancellationToken cancellationToken = default) =>
        DispatchAsync("player.pvp", () => PvpChange?.Invoke(player, enabled) ?? PlayerOperationResult.DispatcherUnavailable(),
            "pvp.failed", cancellationToken);

    public Contracts.Scenes.SceneBounds? ExistingObjectBounds(int x, int y)
    {
        if (!dispatcher.IsGameThread || !global::Terraria.WorldGen.InWorld(x,y) || !NativeTileAccess.TryGet(global::Terraria.Main.tile, x, y, out var tile) ||
            !tile.active() || !global::Terraria.Main.tileFrameImportant[tile.type]) return null;
        return global::Terraria.ObjectData.TileObjectData.TryGetTileBounds(x,y,out var area)
            ? new(area.X, area.Y, area.Width, area.Height) : null;
    }

    public Contracts.Scenes.SceneBounds? PlacementBounds(int x, int y, int type, int style, int alternate)
    {
        var data = global::Terraria.ObjectData.TileObjectData.GetTileData(type, style, alternate);
        return data is not null ? new(x - data.Origin.X, y - data.Origin.Y, data.Width, data.Height) : null;
    }

    public bool TryGetActiveTileType(int x, int y, out int type)
    {
        type = 0;
        if (!dispatcher.IsGameThread || !global::Terraria.WorldGen.InWorld(x, y) ||
            !NativeTileAccess.TryGet(global::Terraria.Main.tile, x, y, out var tile) || !tile.active()) return false;
        type = tile.type;
        return true;
    }

    public bool IsFrameImportant(ushort type) => type < global::Terraria.Main.tileFrameImportant.Length &&
        global::Terraria.Main.tileFrameImportant[type];

    public void CorrectBuildInteraction(PlayerSnapshot player, WorldTilePosition first, WorldTilePosition last)
    {
        if (!dispatcher.IsGameThread || !TryGetSessionPlayer(player, out var live)) return;
        CorrectBuildInteraction(live.whoAmI, first, last);
    }

    internal static void CorrectBuildInteraction(int slot, WorldTilePosition first, WorldTilePosition last)
    {
        // Include adjacent frames when a client has already predicted a break or placement.
        int x = Math.Max(3, first.X - 2), y = Math.Max(3, first.Y - 2);
        int right = Math.Min(global::Terraria.Main.maxTilesX - 3, last.X + 3);
        int bottom = Math.Min(global::Terraria.Main.maxTilesY - 3, last.Y + 3);
        if (right - x is > 0 and <= 32 && bottom - y is > 0 and <= 32)
            global::Terraria.NetMessage.SendTileSquare(slot, x, y, right - x, bottom - y);
    }

    public ValueTask<PlayerOperationResult> RefreshTileAsync(PlayerSnapshot player, int x, int y, CancellationToken cancellationToken = default) =>
        DispatchAsync("player.refresh-tile", () =>
        {
            if (!TryGetSessionPlayer(player, out var live)) return PlayerOperationResult.NotFound();
            // The native MessageBuffer tile-square receiver discards origins outside this margin.
            if (!global::Terraria.WorldGen.InWorld(x, y, 3))
                return PlayerOperationResult.Failed("player.sync_position");
            global::Terraria.NetMessage.SendTileSquare(live.whoAmI, x, y, 1, 1);
            return PlayerOperationResult.Applied();
        }, "player.sync_failed", cancellationToken);

    public ValueTask<PlayerOperationResult> ResynchronizeAreaAsync(PlayerSnapshot player, int radius, CancellationToken cancellationToken = default) =>
        DispatchAsync("player.sync", () =>
        {
            if (!TryGetSessionPlayer(player, out var live)) return PlayerOperationResult.NotFound();
            if (radius is < 1 or > 16) return PlayerOperationResult.Failed("player.sync_radius");
            int x = (int)(live.Center.X / 16), y = (int)(live.Center.Y / 16);
            int minX = Math.Max(0, x - radius), minY = Math.Max(0, y - radius);
            int maxX = Math.Min(global::Terraria.Main.maxTilesX - 1, x + radius), maxY = Math.Min(global::Terraria.Main.maxTilesY - 1, y + radius);
            if (minX > maxX || minY > maxY) return PlayerOperationResult.Failed("player.sync_position");
            // Limit each native tile packet to a small square, including dense tile data.
            for (int tx = minX; tx <= maxX; tx += 16)
                for (int ty = minY; ty <= maxY; ty += 16)
                    global::Terraria.NetMessage.SendTileSquare(live.whoAmI, tx, ty, Math.Min(16, maxX - tx + 1), Math.Min(16, maxY - ty + 1));
            return PlayerOperationResult.Applied();
        }, "player.sync_failed", cancellationToken);
	private (int Id, string Name)[]? itemCatalog;
	private (int Id, string Name)[]? buffCatalog;
	private IContentRestrictionPolicy? contentRestrictions;
    private const int RestrictionSuppressionTicks = 330;
    private readonly uint[] restrictionBuffTick = new uint[global::Terraria.Main.maxPlayers];
    private readonly global::Terraria.Player?[] restrictionBuffPlayer = new global::Terraria.Player?[global::Terraria.Main.maxPlayers];
    private readonly (global::Terraria.Net.Sockets.ISocket? Socket, int Type, uint Started)[] projectileSuppression = new (global::Terraria.Net.Sockets.ISocket?, int, uint)[global::Terraria.Main.maxPlayers];

	public void ConfigureContentRestrictions(IContentRestrictionPolicy policy) => contentRestrictions = policy;

    internal bool CanGiveItem(PlayerId player, int type) =>
        CanUseContent(player, RestrictedContentKind.Item, type);

    internal bool CanUseContent(PlayerId player, RestrictedContentKind kind, int type) =>
        contentRestrictions?.IsAllowed(player, kind, type) != false;

    public bool TryGetSelectedItemType(PlayerId player, out int type)
    {
        type = 0;
        return TerrariaPlayerDirectory.TryGetActivePlayer(player, out var live) && TryGetItemType(player, live.selectedItem, out type);
    }

    public bool TryGetDirectProjectileType(PlayerId player, int? slot, out int type)
    {
        type = 0;
        if (!TerrariaPlayerDirectory.TryGetActivePlayer(player, out var live)) return false;
        int index = slot ?? live.selectedItem;
        if ((uint)index >= (uint)live.inventory.Length) return false;
        var item = live.inventory[index];
        // Ammo-dependent weapons may legitimately produce different projectiles.
        if (!item.noMelee || item.useAmmo != 0 || item.shoot <= 0) return false;
        type = item.shoot;
        return true;
    }

    public void SuppressProjectileUse(PlayerId player, int type, int? selectedSlot = null)
    {
        if (!TerrariaPlayerDirectory.TryGetActivePlayer(player, out var live) ||
            TerrariaPlayerDirectory.GetSocket(player.Slot) is not { } socket) return;
        projectileSuppression[player.Slot] = (socket, type, global::Terraria.Main.GameUpdateCount);
        SuppressItemUse(player, selectedSlot ?? live.selectedItem);
    }

    public bool TryGetSuppressedProjectileType(PlayerId player, out int type)
    {
        type = 0;
        if ((uint)player.Slot >= (uint)projectileSuppression.Length) return false;
        var entry = projectileSuppression[player.Slot];
        if (entry.Socket is null) return false;
        if (unchecked(global::Terraria.Main.GameUpdateCount - entry.Started) >= RestrictionSuppressionTicks ||
            !ReferenceEquals(entry.Socket, TerrariaPlayerDirectory.GetSocket(player.Slot)))
        {
            projectileSuppression[player.Slot] = default;
            return false;
        }
        type = entry.Type;
        return true;
    }

    private void EnforceHeldItemRestrictions(IContentRestrictionPolicy restrictions)
    {
        foreach (var player in global::Terraria.Main.player)
        {
            if (player is not { active: true } || player.whoAmI >= global::Terraria.Main.maxPlayers) continue;
            var id = new PlayerId(player.whoAmI);
            if ((uint)player.selectedItem < (uint)player.inventory.Length &&
                !restrictions.IsAllowed(id, RestrictedContentKind.Item, player.inventory[player.selectedItem].type))
                SuppressItemUse(id, player.selectedItem);
            else if (!TryGetSuppressedProjectileType(id, out _)) restrictionBuffPlayer[id.Slot] = null;
        }
    }

    public void SuppressItemUse(PlayerId player, int selectedSlot)
    {
        if (!TerrariaPlayerDirectory.TryGetActivePlayer(player, out var live) || (uint)selectedSlot >= (uint)live.inventory.Length) return;
        live.controlUseItem = false;
        live.releaseUseItem = false;
        live.itemAnimation = live.itemTime = 0;
        live.selectedItemState.Select(selectedSlot);
        // TShock uses Webbed to disable control while a prohibited item is held.
        // Refresh on a server-owned clock, not the client's reported buff duration.
        uint tick = global::Terraria.Main.GameUpdateCount;
        if (ReferenceEquals(restrictionBuffPlayer[player.Slot], live) && unchecked(tick - restrictionBuffTick[player.Slot]) < 60) return;
        restrictionBuffPlayer[player.Slot] = live;
        restrictionBuffTick[player.Slot] = tick;
        global::Terraria.NetMessage.SendData((int)PacketTypes.PlayerAddBuff, player.Slot, -1, null, player.Slot, BuffID.Webbed, RestrictionSuppressionTicks);
        global::Terraria.NetMessage.SendData((int)PacketTypes.PlayerAddBuff, player.Slot, -1, null, player.Slot, BuffID.Cursed, RestrictionSuppressionTicks);
    }

	public bool TryGetItemType(PlayerId player, int slot, out int type)
	{
		if (TerrariaPlayerDirectory.TryGetActivePlayer(player, out var live) && (uint)slot < (uint)live.inventory.Length)
		{
			type = live.inventory[slot].type;
			return true;
		}
		type = 0;
		return false;
	}

	public void CorrectDeniedItem(PlayerSnapshot expected, Vega.Contracts.Worlds.PlayerItemChangeRequest request)
	{
		if (!dispatcher.IsGameThread || !TryGetSessionPlayer(expected, out var live)) return;
		if (request.Kind == Vega.Contracts.Worlds.PlayerItemChangeKind.InventorySlot)
			global::Terraria.NetMessage.SendData(MessageID.SyncEquipment, expected.Id.Slot, -1, null, expected.Id.Slot, request.Slot);
		else if (request.ChestId is { } chest && live.chest == chest)
			global::Terraria.NetMessage.SendData(MessageID.SyncChestItem, expected.Id.Slot, -1, null, chest, request.Slot);
	}

	public ValueTask<PlayerOperationResult> GiveAsync(PlayerSnapshot player, string item, int stack, int prefix, CancellationToken cancellationToken = default) =>
		GiveItemAsync(player, item, stack, prefix, false, cancellationToken);

	public ValueTask<PlayerOperationResult> GiveCommandAsync(PlayerSnapshot player, string item, int stack, int prefix, CancellationToken cancellationToken = default) =>
		GiveItemAsync(player, item, stack, prefix, true, cancellationToken);

	private ValueTask<PlayerOperationResult> GiveItemAsync(PlayerSnapshot player, string item, int stack, int prefix, bool command, CancellationToken cancellationToken,
		CustomWorldItemStats? worldStats = null) =>
		DispatchAsync("player.give-item", () =>
		{
			if (!TryGetSessionPlayer(player, out var live) || live.dead) return PlayerOperationResult.NotFound();
			if (stack < 0 || (!command && stack == 0) || prefix < 0 || prefix >= PrefixID.Count || string.IsNullOrWhiteSpace(item))
				return PlayerOperationResult.Failed("item.invalid_request");
			if (!int.TryParse(item, out int type))
			{
				itemCatalog ??= Enumerable.Range(1, ItemID.Count - 1).Select(id => (id, global::Terraria.Lang.GetItemNameValue(id))).ToArray();
				var matches = FindItemMatches(itemCatalog, item);
				if (matches.Length == 0) return PlayerOperationResult.Failed("item.invalid_type");
				if (matches.Length > 1) return PlayerOperationResult.Failed("item.not_unique") with { MatchingItems = Array.AsReadOnly(matches) };
				type = matches[0].Id;
			}
			if (type <= 0 || type >= ItemID.Count) return PlayerOperationResult.Failed("item.invalid_type");
			if (!CanGiveItem(player.Id, type))
				return PlayerOperationResult.Failed("restriction.item_give");
			var template = new global::Terraria.Item();
			template.SetDefaults(type);
			if (command && PrepareCommandDelivery(live, template, type, ref stack, ref prefix) is { } error)
				return PlayerOperationResult.Failed(error);
			if (stack > template.maxStack || (prefix != 0 && !template.Prefix(prefix))) return PlayerOperationResult.Failed("item.invalid_stack_or_prefix");
			if (worldStats is not null && (live.preventAllItemPickups || !NativeWorldItemStats.CanApply(template, stack, worldStats)))
				return PlayerOperationResult.Failed("item.unsupported_world_stats");
			if (worldStats is not null && template.shoot > 0 && contentRestrictions?.IsAllowed(player.Id, RestrictedContentKind.Projectile, template.shoot) == false)
				return PlayerOperationResult.Failed("restriction.item_projectile");
			return SpawnAndDeliverItem(live, template, type, stack, prefix, worldStats);
		}, "item.delivery_failed", cancellationToken);

	internal static (int Id, string Name)[] FindItemMatches((int Id, string Name)[] catalog, string item)
	{
		var exact = catalog.Where(entry => string.Equals(entry.Name, item, StringComparison.OrdinalIgnoreCase)).ToArray();
		if (exact.Length != 0) return exact;
		var startsWith = catalog.Where(entry => entry.Name.StartsWith(item, StringComparison.OrdinalIgnoreCase)).ToArray();
		// Like TShock, a single prefix match wins over substring matches.
		return startsWith.Length == 1 ? startsWith : [.. startsWith, .. catalog.Where(entry =>
			entry.Name.Contains(item, StringComparison.OrdinalIgnoreCase) && !entry.Name.StartsWith(item, StringComparison.OrdinalIgnoreCase))];
	}

	private static string? PrepareCommandDelivery(global::Terraria.Player live, global::Terraria.Item template, int type, ref int stack, ref int prefix)
	{
		if (live.preventAllItemPickups) return "item.pickups_disabled";
		if (!(type is > 70 and < 75 || template.ammo > 0 || type is 58 or 184) &&
			!live.inventory.Take(50).Any(slot => slot is null || slot.IsAir)) return "item.inventory_full";
		if (stack == 0 || stack > template.maxStack) stack = template.maxStack;
		if (prefix == PrefixID.Quick && template.accessory) prefix = PrefixID.Quick2;
		return null;
	}

	internal static PlayerOperationResult SpawnAndDeliverItem(global::Terraria.Player live, global::Terraria.Item template,
		int type, int stack, int prefix, CustomWorldItemStats? worldStats)
	{
		bool vacant = false;
		for (int i = 0; i < global::Terraria.Main.maxItems; i++)
		{
			if (!global::Terraria.Main.item[i].active && global::Terraria.Main.timeItemSlotCannotBeReusedFor[i] == 0) { vacant = true; break; }
		}
		if (!vacant) return PlayerOperationResult.Failed("item.no_free_slot");
		int slot = global::Terraria.Item.NewItem(new EntitySource_DebugCommand(), live.Center,
			type, stack, prefix, global::Terraria.NewItemOwnership.None, noBroadcast: true);
		if ((uint)slot >= (uint)global::Terraria.Main.maxItems || !global::Terraria.Main.item[slot].active)
			return PlayerOperationResult.Failed("item.spawn_failed");
		global::Terraria.Main.item[slot].playerIndexTheItemIsReservedFor = live.whoAmI;
		if (worldStats is not null)
		{
			var worldItem = global::Terraria.Main.item[slot];
			if (worldItem.inner.type != type || worldItem.inner.stack != stack || worldItem.inner.prefix != prefix)
			{ worldItem.TurnToAirAndSync(); return PlayerOperationResult.Failed("item.spawn_changed"); }
			if (!SendCustomWorldItem(worldItem, slot, live.whoAmI, worldStats)) return PlayerOperationResult.Failed("item.delivery_failed");
			return PlayerOperationResult.Applied() with { DeliveredItemStack = stack, DeliveredItemName = template.AffixName() };
		}
		global::Terraria.NetMessage.SendData(MessageID.SyncItem, live.whoAmI, -1, null, slot, 1);
		global::Terraria.NetMessage.SendData(MessageID.ItemOwner, live.whoAmI, -1, null, slot);
		return PlayerOperationResult.Applied() with { DeliveredItemStack = stack, DeliveredItemName = template.AffixName() };
	}

	public ValueTask<PlayerOperationResult> HealAsync(PlayerSnapshot player, int amount, CancellationToken cancellationToken = default) =>
		DispatchAsync("player.heal", () =>
		{
			if (!TryGetSessionPlayer(player, out var live) || live.dead) return PlayerOperationResult.NotFound();
			if (amount <= 0) return PlayerOperationResult.Failed("heal.invalid_amount");
			int applied = Math.Min(amount, Math.Max(0, live.statLifeMax2 - live.statLife));
			live.statLife += applied;
			if (applied > 0) global::Terraria.NetMessage.SendData((int)PacketTypes.PlayerHealOther, -1, -1, null, live.whoAmI, applied);
			return PlayerOperationResult.Applied();
		}, "heal.failed", cancellationToken);

	public ValueTask<PlayerOperationResult> BuffAsync(PlayerSnapshot player, string buff, int seconds, CancellationToken cancellationToken = default) =>
		DispatchAsync("player.buff", () =>
		{
			if (!TryGetSessionPlayer(player, out var live) || live.dead) return PlayerOperationResult.NotFound();
			if (seconds is < 1 or > 3600 || string.IsNullOrWhiteSpace(buff)) return PlayerOperationResult.Failed("buff.invalid_duration");
			int type;
			if (!int.TryParse(buff, out type))
			{
				buffCatalog ??= Enumerable.Range(1, BuffID.Count - 1).Select(id => (id, global::Terraria.Lang.GetBuffName(id))).ToArray();
				var matches = buffCatalog.Where(entry => string.Equals(entry.Name, buff, StringComparison.OrdinalIgnoreCase)).ToArray();
				if (matches.Length == 0) matches = buffCatalog.Where(entry => entry.Name.StartsWith(buff, StringComparison.OrdinalIgnoreCase)).ToArray();
				if (matches.Length != 1) return PlayerOperationResult.Failed("buff.not_unique");
				type = matches[0].Id;
			}
			if (type <= 0 || type >= BuffID.Count) return PlayerOperationResult.Failed("buff.invalid_type");
			int ticks = seconds * 60;
			live.AddBuff(type, ticks);
			global::Terraria.NetMessage.SendData((int)PacketTypes.PlayerAddBuff, live.whoAmI, -1, null, live.whoAmI, type, ticks);
			return PlayerOperationResult.Applied();
		}, "buff.failed", cancellationToken);

	// These native requests are sent to the owning client only. Vanilla confirms
	// the transition through its normal incoming player-state handling.
	public ValueTask<PlayerOperationResult> KillAsync(PlayerSnapshot player, CancellationToken cancellationToken = default) =>
		DispatchAsync("player.kill", () =>
		{
			if (!TryGetSessionPlayer(player, out var live)) return PlayerOperationResult.NotFound();
			if (live.dead || live.ghost) return PlayerOperationResult.Failed("kill.already_dead");
			global::Terraria.NetMessage.SendPlayerDeath(live.whoAmI, PlayerDeathReason.LegacyDefault(), short.MaxValue, 0,
				pvp: false, remoteClient: live.whoAmI);
			return PlayerOperationResult.Applied();
		}, "kill.failed", cancellationToken);

	public ValueTask<PlayerOperationResult> SlapAsync(PlayerSnapshot player, int damage, CancellationToken cancellationToken = default) =>
		DispatchAsync("player.slap", () =>
		{
			if (!TryGetSessionPlayer(player, out var live)) return PlayerOperationResult.NotFound();
			if (live.dead || live.ghost) return PlayerOperationResult.Failed("slap.already_dead");
			if (damage < 0 || damage > short.MaxValue) return PlayerOperationResult.Failed("slap.invalid_damage");
			global::Terraria.NetMessage.SendPlayerHurt(live.whoAmI, PlayerDeathReason.LegacyDefault(), damage, 0,
				critical: false, pvp: false, hitContext: 0, dodgeable: false, remoteClient: live.whoAmI);
			return PlayerOperationResult.Applied();
		}, "slap.failed", cancellationToken);

	internal event Action<int>? RespawnRequested;

	public ValueTask<PlayerOperationResult> RespawnAsync(PlayerSnapshot player, CancellationToken cancellationToken = default) =>
		DispatchAsync("player.respawn", () =>
		{
			if (!TryGetSessionPlayer(player, out var live)) return PlayerOperationResult.NotFound();
			if (!live.dead) return PlayerOperationResult.Failed("respawn.not_dead");
			if (live.ghost) return PlayerOperationResult.Failed("respawn.ghost");
			RespawnRequested?.Invoke(live.whoAmI);
			global::Terraria.NetMessage.SendData(MessageID.PlayerSpawn, live.whoAmI, -1, null,
				live.whoAmI, (int)global::Terraria.PlayerSpawnContext.ReviveFromDeath);
			return PlayerOperationResult.Applied();
		}, "respawn.failed", cancellationToken);

}
