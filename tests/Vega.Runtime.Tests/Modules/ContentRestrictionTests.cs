using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using NUnit.Framework;
using Microsoft.Data.Sqlite;
using Vega.Contracts.Authorization;
using Vega.Contracts.Commands;
using Vega.Contracts.Items;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Modules.Restrictions;
using Vega.Persistence.Sqlite;
using Vega.Terraria.Worlds;

namespace Vega.Runtime.Tests.Modules;

[TestFixture]
public sealed class ContentRestrictionTests
{
    [Test]
    public async Task NamedRestrictionsAndPerContentGroupRulesAreDurableAndDelegationChecked()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-restrictions", Guid.NewGuid().ToString("N"));
        try
        {
            var db = await SqliteVegaDatabase.OpenAsync(new SqliteVegaDatabaseOptions(Path.Combine(root, "vega.db")));
            Assert.That((await db.Authorization.CreateGroupAsync("builders", "default", "server")).Succeeded, Is.True);
            var store = new RestrictionStore(Path.Combine(root, "restrictions.json"), 100, 100, 100);
            var cmd = new RestrictionCommand(store, RestrictedContentKind.Item, name => name == "Blue Torch" ? 8 : null, db.Authorization);
            CommandInvocation request = new("itemban", ["add", "Blue", "Torch"], new Principal(true), new Output());
            Assert.That((await cmd.ExecuteAsync(request, default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(await store.SetAsync(RestrictedContentKind.Item, 9, true), Is.True);
            var policy = new ContentRestrictionPolicy(store, new GroupAuthorization(db.Authorization), new Selection());
            Assert.That(policy.IsAllowed(new PlayerId(1), RestrictedContentKind.Item, 8), Is.False);
            var allowance = request with { Arguments = ["allow", "Blue", "Torch", "builders"] };
            Assert.That((await cmd.ExecuteAsync(allowance with { Principal = new Principal(false) }, default)).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
            Assert.That((await cmd.ExecuteAsync(allowance, default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(policy.IsAllowed(new PlayerId(1), RestrictedContentKind.Item, 8), Is.True);
            Assert.That(policy.IsAllowed(new PlayerId(1), RestrictedContentKind.Item, 9), Is.False);
            Assert.That(policy.IsAllowed(new PlayerId(2), RestrictedContentKind.Item, 8), Is.False);
            var reopened = await SqliteVegaDatabase.OpenAsync(new SqliteVegaDatabaseOptions(Path.Combine(root, "vega.db")));
            Assert.That(reopened.Authorization.HasPermission("builders", "vega.restrictions.allow.item.8"), Is.True);
            Assert.That((await cmd.ExecuteAsync(request with { Arguments = ["disallow", "Blue Torch", "builders"] }, default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(policy.IsAllowed(new PlayerId(1), RestrictedContentKind.Item, 8), Is.False);
        }
        finally { SqliteConnection.ClearAllPools(); if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Test]
    public void NativeSymbolicContentAndPrefixNamesResolveWithoutAmbiguity()
    {
        Assert.That(TerrariaReferenceDataExporter.ResolveContentName(RestrictedContentKind.Item, "Copper Shortsword"), Is.EqualTo(global::Terraria.ID.ItemID.CopperShortsword));
        Assert.That(TerrariaReferenceDataExporter.ResolveContentName(RestrictedContentKind.Tile, "Dirt"), Is.EqualTo(global::Terraria.ID.TileID.Dirt));
        Assert.That(TerrariaReferenceDataExporter.ResolvePrefixName("legendary"), Is.EqualTo(global::Terraria.ID.PrefixID.Legendary));
        Assert.That(TerrariaReferenceDataExporter.ResolvePrefixName("unknown"), Is.Null);
    }

    [Test]
    public async Task ProjectileRestrictionSuppressesCombatUntilRestrictionIsRemoved()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-projectile-restrictions", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new RestrictionStore(Path.Combine(root, "restrictions.json"), 100, 100, 100);
            Assert.That(await store.SetAsync(RestrictedContentKind.Projectile, 1, true), Is.True);
            var auth = new Authorization();
            var selection = new Selection { DirectProjectile = 1 };
            var policy = new ContentRestrictionPolicy(store, auth, selection);
            Assert.That(Process(policy, useItem: false).Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(Process(policy, useItem: true).Reason, Is.EqualTo("restriction.projectile"));
            Assert.That(selection.SuppressedProjectile, Is.EqualTo(1));
            Assert.That(ProjectileDecision(policy).Reason, Is.EqualTo("restriction.projectile"));
            Assert.That(AttackDecision(policy, new NpcStrike { Damage = 10 }, PacketTypes.NpcStrike).Reason, Is.EqualTo("restriction.projectile"));
            Assert.That(AttackDecision(policy, new NpcAddBuff { Buff = 24, Time = 30 }, PacketTypes.NpcAddBuff).Reason, Is.EqualTo("restriction.projectile"));
            auth.Bypass = true;
            Assert.That(AttackDecision(policy, new NpcStrike { Damage = 10 }, PacketTypes.NpcStrike).Kind, Is.EqualTo(PacketDecisionKind.Allow));
            auth.Bypass = false;
            Assert.That(await store.SetAsync(RestrictedContentKind.Projectile, 1, false), Is.True);
            Assert.That(Process(policy, useItem: true).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Test]
    public async Task TileRestrictionIncludesContainerPlacements()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-tile-restrictions", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new RestrictionStore(Path.Combine(root, "restrictions.json"), 100, 100, 500);
            var auth = new Authorization();
            var policy = new ContentRestrictionPolicy(store, auth, new Selection());
            Assert.That(await store.SetAsync(RestrictedContentKind.Tile, global::Terraria.ID.TileID.Containers, true), Is.True);
            var place = new PlaceChest { Action = PlaceChestAction.PlaceChest, TileX = 50, TileY = 50 };
            Assert.That(AttackDecision(policy, place, PacketTypes.PlaceChest).Reason, Is.EqualTo("restriction.tile"));
            auth.Bypass = true;
            Assert.That(AttackDecision(policy, place, PacketTypes.PlaceChest).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Test]
    public async Task TileRectangleAllowsExistingBannedTileButRejectsNewPlacement()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-tile-rectangle", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new RestrictionStore(Path.Combine(root, "restrictions.json"), 100, 100, 500);
            Assert.That(await store.SetAsync(RestrictedContentKind.Tile, global::Terraria.ID.TileID.Dirt, true), Is.True);
            var world = new TileWorld();
            var policy = new ContentRestrictionPolicy(store, new Authorization(), new Selection(), world);
            // A single ordinary active dirt cell, no frame, wall or liquid data.
            var square = new TileSendSquare { TileX = 50, TileY = 50, Width = 1, Height = 1, TilePayload = [1, 0, 0, 0, 0] };
            Assert.That(AttackDecision(policy, square, PacketTypes.TileSendSquare).Reason, Is.EqualTo("restriction.tile"));
            world.HasDirt = true;
            Assert.That(AttackDecision(policy, square, PacketTypes.TileSendSquare).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Test]
    public async Task RestrictedItemUseIsRejectedUnlessPermittedAndStoreSurvivesReopen()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-restrictions", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "restrictions.json");
        try
        {
            var store = new RestrictionStore(path, 100, 100, 100);
            Assert.That(await store.SetAsync(RestrictedContentKind.Item, 7, true), Is.True);
            Assert.That(await store.SetAsync(RestrictedContentKind.Tile, 0, true), Is.True);
            Assert.That(await store.SetAsync(RestrictedContentKind.Projectile, 100, true), Is.False);
            var reopened = new RestrictionStore(path, 100, 100, 100);
            var auth = new Authorization();
            var policy = new ContentRestrictionPolicy(reopened, auth, new Selection());
            Assert.That(Process(policy, useItem: false).Reason, Is.EqualTo("restriction.item_use"));
            Assert.That(Process(policy, useItem: true).Reason, Is.EqualTo("restriction.item_use"));
            Assert.That(ProjectileDecision(policy).Reason, Is.EqualTo("restriction.item_use"));
            Assert.That(AttackDecision(policy, new NpcStrike { Damage = 10 }, PacketTypes.NpcStrike).Reason, Is.EqualTo("restriction.item_use"));
            Assert.That(AttackDecision(policy, new NpcAddBuff { Buff = 24, Time = 30 }, PacketTypes.NpcAddBuff).Reason, Is.EqualTo("restriction.item_use"));
            auth.Bypass = true;
            Assert.That(ProjectileDecision(policy).Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(AttackDecision(policy, new NpcStrike { Damage = 10 }, PacketTypes.NpcStrike).Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(Process(policy, useItem: true).Kind, Is.EqualTo(PacketDecisionKind.Allow));
            Assert.That(reopened.List(RestrictedContentKind.Tile), Is.EqualTo(new[] { 0 }));
            Assert.That(await reopened.SetAsync(RestrictedContentKind.Item, 7, false), Is.True);
            auth.Bypass = false;
            Assert.That(Process(policy, useItem: true).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static PacketProcessingDecision ProjectileDecision(ContentRestrictionPolicy policy)
    {
        var projectile = new ProjectileNew { Type = 1 };
        using var stream = new MemoryStream();
        projectile.ToStream(stream, includeHeader: false);
        var packet = PacketView.FromPayload(PacketTypes.ProjectileNew, stream.ToArray());
        var context = new PacketProcessingContext<PacketView>(packet, PacketDirection.Inbound, new(1), new PlayerId(1), DateTimeOffset.UtcNow);
        return policy.Process(in context);
    }

    private static PacketProcessingDecision AttackDecision(ContentRestrictionPolicy policy, TerrariaPacket action, PacketTypes type)
    {
        using var stream = new MemoryStream();
        action.ToStream(stream, includeHeader: false);
        var view = PacketView.FromPayload(type, stream.ToArray());
        var context = new PacketProcessingContext<PacketView>(view, PacketDirection.Inbound, new(1), new PlayerId(1), DateTimeOffset.UtcNow);
        return policy.Process(in context);
    }

    private static PacketProcessingDecision Process(ContentRestrictionPolicy policy, bool useItem)
    {
        var packet = new PlayerUpdate { PlayerId = 1, SelectedItem = 0, ControlFlags = useItem ? UpdatePlayerControlFlags.ControlUseItem : UpdatePlayerControlFlags.None };
        using var stream = new MemoryStream();
        packet.ToStream(stream, includeHeader: false);
        var view = PacketView.FromPayload(PacketTypes.PlayerUpdate, stream.ToArray());
        var context = new PacketProcessingContext<PacketView>(view, PacketDirection.Inbound, new ConnectionId(1), new PlayerId(1), DateTimeOffset.UtcNow);
        return policy.Process(in context);
    }

    private sealed class Authorization : IPlayerAuthorizationService
    {
        public bool Bypass { get; set; }
        public bool HasPermission(PlayerId playerId, string permission) => Bypass;
    }

    private sealed class GroupAuthorization(IAuthorizationService groups) : IPlayerAuthorizationService
    {
        public bool HasPermission(PlayerId playerId, string permission) => groups.HasPermission(playerId.Slot == 1 ? "builders" : "default", permission);
    }
    private sealed class Principal(bool server) : ICommandPrincipal
    {
        public string Name => server ? "Server" : "RestrictionManager";
        public bool IsServer => server;
        public bool HasPermission(string permission) => server || permission == "vega.restrictions.manage";
    }
    private sealed class Output : ICommandOutput
    {
        public ValueTask InfoAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SuccessAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask WarningAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ErrorAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class Selection : IPlayerItemSelection
    {
        public int DirectProjectile { get; set; }
        public int SuppressedProjectile { get; set; }
        public bool TryGetSelectedItemType(PlayerId player, out int type) { type = 7; return true; }
        public void SuppressItemUse(PlayerId player, int selectedSlot) { }
        public bool TryGetItemType(PlayerId player, int slot, out int type) { type = 7; return true; }
        public bool TryGetDirectProjectileType(PlayerId player, int? slot, out int type) { type = DirectProjectile; return type > 0; }
        public void SuppressProjectileUse(PlayerId player, int type, int? selectedSlot = null) => SuppressedProjectile = type;
        public bool TryGetSuppressedProjectileType(PlayerId player, out int type) { type = SuppressedProjectile; return type > 0; }
    }

    private sealed class TileWorld : IWorldInteractionState
    {
        public bool HasDirt { get; set; }
        public bool TryGetActiveTileType(int x, int y, out int type) { type = global::Terraria.ID.TileID.Dirt; return HasDirt; }
        public bool TryGetActiveChest(PlayerId playerId, out int chestId) { chestId = 0; return false; }
        public bool TryGetChestPosition(int chestId, out WorldTilePosition position) { position = default; return false; }
        public bool TryGetTileEntityPosition(int tileEntityId, out WorldTilePosition position) { position = default; return false; }
    }
}
