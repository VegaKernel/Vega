using NUnit.Framework;
using Terraria.ID;
using Vega.Contracts.Items;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Core.Modules;
using Vega.PluginSdk;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Game = Terraria.Main;
using Slots = Vega.Contracts.Players.CharacterInventorySlots;

namespace Vega.Runtime.Tests.Core;

public sealed partial class PluginSdkWorldContextTests
{
    private sealed class ProhibitGel : IContentRestrictionPolicy
    {
        public bool IsAllowed(PlayerId player, RestrictedContentKind kind, int type) =>
            kind != RestrictedContentKind.Item || type != ItemID.Gel;
    }

    [Test]
    [NonParallelizable]
    public async Task CharacterInventoryUsesIndependentRevisionsAndPrivateBankPackets()
    {
        const int slot = 237;
        var dispatcher = new EventGameThread();
        using var boundary = new TerrariaPlayerBoundary(dispatcher);
        boundary.ConfigureContentRestrictions(new ProhibitGel());
        var inventory = new TerrariaPlayerInventoryService(dispatcher, boundary);
        await using var scope = new HotModuleRegistrationScope(new(new CommandDispatcher([]), new NullLogger())
        {
            Players = new(Directory: boundary), World = new(Id: WorldId.Primary),
            NativeWorld = new(WorldId.Primary, null, null, null, null, null, inventory)
        }, new("InvSee", Path.GetTempPath()));
        var clients = global::Terraria.Netplay.Clients;
        var previousClients = (global::Terraria.RemoteClient[])clients.Clone();
        var previousPlayer = Game.player[slot];
        var previousMode = (Game.netMode, Game.myPlayer, Game.dedServ, Game.ServerSideCharacter);
        var packets = new List<(int Viewer, int Ignored, int WireSlot)>();
        void Observe(object? _, global::TerrariaRuntime.Hooks.NetMessage.SendDataEventArgs e)
        {
            if (e.Event != global::TerrariaRuntime.HookEvent.Before || e.MsgType != MessageID.SyncEquipment || e.Number != slot) return;
            e.Result = global::TerrariaRuntime.HookResult.Cancel;
            packets.Add((e.RemoteClient, e.IgnoreClient, (int)e.Number2));
        }

        global::TerrariaRuntime.Hooks.NetMessage.SendData += Observe;
        try
        {
            (Game.netMode, Game.myPlayer, Game.dedServ, Game.ServerSideCharacter) = (2, 255, true, true);
            for (int i = 0; i < clients.Length; i++) clients[i] ??= new global::Terraria.RemoteClient { Id = i };
            var live = Game.player[slot] = new global::Terraria.Player { active = true, whoAmI = slot, name = "Collector" };
            var client = clients[slot] = new global::Terraria.RemoteClient { Id = slot };
            client.Activate(new StrikeFixtureSocket());
            client.State = (int)TerrariaConnectionState.FullyConnected;
            boundary.Attach();
            global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            var player = scope.Players.FindByNameOrSlot($"tsi:{slot}").Single();
            var main = (await player.CaptureInventoryAsync())!;
            var full = (await player.CaptureInventoryAsync(scope: InventoryScope.Character))!;
            Assert.That(main.Items, Has.Count.EqualTo(59));
            Assert.That(full.Items, Has.Count.EqualTo(350));
            Assert.That(full.CurrentLoadoutIndex, Is.EqualTo(0));
            live.selectedItemState.Select(2);
            var afterSelection = (await player.CaptureInventoryAsync(scope: InventoryScope.Character))!;
            Assert.That(afterSelection.SelectedSlot, Is.EqualTo(2));
            Assert.That(afterSelection.Revision, Is.EqualTo(full.Revision));
            live.selectedItemState.Select(0);
            var bank = new InventorySlotReplacement(Slots.Piggy, ItemID.Wood, 2);
            Assert.That((await player.ReplaceInventorySlotAsync(main, bank)).IsSuccess, Is.False);
            foreach (var bad in new InventorySlotReplacement[]
            {
                new(Slots.Armor, ItemID.Wood, 1), new(Slots.Dye, ItemID.Wood, 1), new(Slots.MiscEquips, ItemID.Wood, 1),
                new(Slots.Loadout1Armor, ItemID.CopperHelmet, 1), new(Slots.Armor + 8, ItemID.HermesBoots, 1),
                new(Slots.VoidVault, ItemID.Gel, 1), new(Slots.Count, 0, 0)
            })
                Assert.That((await player.ReplaceInventorySlotsAsync(full, [bank, bad])).Status,
                    Is.EqualTo(InventoryMutationStatus.InvalidItem), bad.ToString());
            var duplicate = await player.ReplaceInventorySlotsAsync(full,
                [bank, new(Slots.Armor + 3, ItemID.HermesBoots, 1), new(Slots.Armor + 4, ItemID.HermesBoots, 1)]);
            Assert.That(duplicate.IsSuccess, Is.False);
            Assert.That(live.bank.item[0].IsAir, Is.True);
            Assert.That(packets, Is.Empty);

            var stored = await player.ReplaceInventorySlotsAsync(full,
                [bank, bank with { Slot = Slots.Safe }, bank with { Slot = Slots.Trash },
                 bank with { Slot = Slots.Forge }, bank with { Slot = Slots.VoidVault + 39 }]);
            Assert.That(stored.IsSuccess, Is.True);
            Assert.That(stored.Snapshot!.Revision, Is.EqualTo(full.Revision + 1));
            Assert.That((await player.CaptureInventoryAsync())!.Revision, Is.EqualTo(main.Revision));
            Assert.That(live.bank4.item[39].type, Is.EqualTo(ItemID.Wood));
            Assert.That(live.trashItem.stack, Is.EqualTo(2));
            Assert.That(packets, Is.EqualTo(new[]
            {
                (slot, -1, PlayerItemSlotID.Bank1_0), (slot, -1, PlayerItemSlotID.Bank2_0),
                (slot, -1, PlayerItemSlotID.TrashItem), (slot, -1, PlayerItemSlotID.Bank3_0), (slot, -1, PlayerItemSlotID.Bank4_0 + 39)
            }));

            // All armor buffers are empty, so this conflict depends on the active index alone.
            live.TrySwitchingLoadout(2);
            var changed = await player.ReplaceInventorySlotAsync(stored.Snapshot!, bank);
            Assert.That(changed.Status, Is.EqualTo(InventoryMutationStatus.RevisionConflict));
            Assert.That(changed.Snapshot!.CurrentLoadoutIndex, Is.EqualTo(2));
            packets.Clear();
            var equipped = await player.ReplaceInventorySlotsAsync(changed.Snapshot!,
                [new(Slots.Armor, ItemID.CopperHelmet, 1), new(Slots.Loadout2Armor, ItemID.IronHelmet, 1)]);
            Assert.That(equipped.IsSuccess, Is.True);
            Assert.That(live.armor[0].type, Is.EqualTo(ItemID.CopperHelmet));
            Assert.That(live.Loadouts[1].Armor[0].type, Is.EqualTo(ItemID.IronHelmet));
            Assert.That(packets, Is.EqualTo(new[]
            {
                (slot, -1, PlayerItemSlotID.Armor0), (-1, slot, PlayerItemSlotID.Armor0),
                (slot, -1, PlayerItemSlotID.Loadout2_Armor_0), (-1, slot, PlayerItemSlotID.Loadout2_Armor_0)
            }));
            var mainChange = await player.ReplaceInventorySlotAsync(main, new(2, ItemID.Torch, 1));
            Assert.That(mainChange.IsSuccess, Is.True);
            Assert.That((await player.ReplaceInventorySlotAsync(equipped.Snapshot!, bank)).Status, Is.EqualTo(InventoryMutationStatus.RevisionConflict));
            live.Loadouts[2].Armor[0].SetDefaults(ItemID.GoldHelmet);
            var mirrored = (await player.CaptureInventoryAsync(scope: InventoryScope.Character))!;
            Assert.That(mirrored.Items[Slots.Armor].ItemType, Is.EqualTo(ItemID.CopperHelmet));
            Assert.That(mirrored.Items[Slots.Loadout3Armor].ItemType, Is.Zero);
            Assert.That((await player.ReplaceInventorySlotAsync(mirrored, new(Slots.Loadout3Armor, 0, 0))).Status,
                Is.EqualTo(InventoryMutationStatus.InvalidItem));
            live.Loadouts[2].Armor[0].SetDefaults(ItemID.IronHelmet);
            Assert.That((await player.ReplaceInventorySlotAsync(mirrored, bank)).Status,
                Is.EqualTo(InventoryMutationStatus.RevisionConflict));
            var refreshed = (await player.CaptureInventoryAsync(scope: InventoryScope.Character))!;
            Assert.That((await player.ReplaceInventorySlotAsync(refreshed, new(Slots.Trash, ItemID.Wood, 4))).IsSuccess, Is.True);
            Assert.That(live.Loadouts[2].Armor[0].type, Is.EqualTo(ItemID.IronHelmet));
            Assert.That(await player.CaptureInventoryAsync(), Is.Not.Null);

            live.inventory[0].SetDefaults(ItemID.Wood);
            live.inventory[0].favorited = true;
            live.inventory[1].SetDefaults(ItemID.Gel);
            live.inventory[3].SetDefaults(ItemID.SilverCoin);
            live.selectedItemState.Select(0);
            var before = (await player.CaptureInventoryAsync())!;
            live.selectedItemState.Select(1);
            packets.Clear();
            Assert.That((await player.RefillInventoryAsync(before)).Status, Is.EqualTo(InventoryMutationStatus.RevisionConflict));
            var selected = (await player.CaptureInventoryAsync())!;
            Assert.That((await player.RefillInventoryAsync(selected)).ErrorCode, Is.EqualTo("inventory.item_banned"));
            live.preventAllItemPickups = true;
            Assert.That((await player.RefillInventoryAsync(selected, true)).ErrorCode, Is.EqualTo("inventory.pickup_disabled"));
            live.preventAllItemPickups = false;
            Assert.That(packets, Is.Empty);
            var refill = await player.RefillInventoryAsync(selected, true);
            Assert.That(refill.IsSuccess, Is.True);
            Assert.That(refill.Snapshot!.Revision, Is.EqualTo(selected.Revision + 1));
            Assert.That(live.inventory[0].stack, Is.EqualTo(live.inventory[0].maxStack));
            Assert.That(live.inventory[0].favorited, Is.True);
            Assert.That(live.inventory[1].stack, Is.EqualTo(1));
            Assert.That(live.inventory[2].stack, Is.EqualTo(live.inventory[2].maxStack));
            Assert.That(live.inventory[3].stack, Is.EqualTo(1));
            Assert.That(packets.Select(p => p.WireSlot).Distinct(), Is.EquivalentTo(new[] { 0, 2 }));
            live.selectedItemState.Select(3);
            Assert.That((await player.RefillInventoryAsync((await player.CaptureInventoryAsync())!)).IsSuccess, Is.True);
            Assert.That(live.inventory[3].stack, Is.EqualTo(live.inventory[3].maxStack));

            var oldItems = Game.item;
            var oldTimers = Game.timeItemSlotCannotBeReusedFor.ToArray();
            void Pickup(object? _, global::TerrariaRuntime.Hooks.NetMessage.SendDataEventArgs e)
            {
                if (e.Event == global::TerrariaRuntime.HookEvent.Before && e.MsgType is MessageID.SyncItem or MessageID.ItemOwner)
                    e.Result = global::TerrariaRuntime.HookResult.Cancel;
            }
            global::TerrariaRuntime.Hooks.NetMessage.SendData += Pickup;
            try
            {
                Game.item = Enumerable.Range(0, oldItems.Length).Select(i => new global::Terraria.WorldItem { whoAmI = i }).ToArray();
                Array.Clear(Game.timeItemSlotCannotBeReusedFor);
                Game.ServerSideCharacter = false;
                live.selectedItemState.Select(0);
                live.inventory[0].stack = 7;
                packets.Clear();
                var clientOwned = (await player.CaptureInventoryAsync())!;
                var delivered = await player.RefillInventoryAsync(clientOwned, true);
                Assert.That(delivered.IsSuccess, Is.True, delivered.ErrorCode);
                var drop = Game.item.Single(i => i.active);
                Assert.That(drop.playerIndexTheItemIsReservedFor, Is.EqualTo(slot));
                Assert.That(drop.inner.type, Is.EqualTo(ItemID.Wood));
                Assert.That(drop.inner.stack, Is.EqualTo(live.inventory[0].maxStack - 7));
                Assert.That(live.inventory[0].stack, Is.EqualTo(7));
                Assert.That(packets, Is.Empty);
                Assert.That((await player.RefillInventoryAsync(clientOwned)).Status, Is.EqualTo(InventoryMutationStatus.RevisionConflict));
            }
            finally
            {
                global::TerrariaRuntime.Hooks.NetMessage.SendData -= Pickup;
                Game.item = oldItems;
                oldTimers.CopyTo(Game.timeItemSlotCannotBeReusedFor, 0);
            }
        }
        finally
        {
            global::TerrariaRuntime.Hooks.NetMessage.SendData -= Observe;
            Game.player[slot] = previousPlayer;
            Array.Copy(previousClients, clients, clients.Length);
            (Game.netMode, Game.myPlayer, Game.dedServ, Game.ServerSideCharacter) = previousMode;
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    [NonParallelizable]
    public async Task InventoryBatchCommitsOnceAndPublishesOnlyAfterValidation(bool ssc)
    {
        const int slot = 238;
        var dispatcher = new EventGameThread();
        using var boundary = new TerrariaPlayerBoundary(dispatcher);
        boundary.ConfigureContentRestrictions(new ProhibitGel());
        var inventory = new TerrariaPlayerInventoryService(dispatcher, boundary);
        await using var scope = new HotModuleRegistrationScope(new(new CommandDispatcher([]), new NullLogger())
        {
            Players = new(Directory: boundary), World = new(Id: WorldId.Primary),
            NativeWorld = new(WorldId.Primary, null, null, null, null, null, inventory)
        }, new("Inventory", Path.GetTempPath()));
        var clients = global::Terraria.Netplay.Clients;
        var previousClients = (global::Terraria.RemoteClient[])clients.Clone();
        var previousPlayer = Game.player[slot];
        var previousMode = (Game.netMode, Game.myPlayer, Game.dedServ, Game.ServerSideCharacter);
        var packets = new List<(int Viewer, int Ignored, int Slot, int First, int Second)>();
        using var duringPublication = new CancellationTokenSource();
        void Observe(object? _, global::TerrariaRuntime.Hooks.NetMessage.SendDataEventArgs e)
        {
            if (e.Event != global::TerrariaRuntime.HookEvent.Before || e.MsgType != MessageID.SyncEquipment || e.Number != slot) return;
            e.Result = global::TerrariaRuntime.HookResult.Cancel;
            var live = Game.player[slot].inventory;
            packets.Add((e.RemoteClient, e.IgnoreClient, (int)e.Number2, live[4].type, live[7].type));
            duringPublication.Cancel();
        }
        PluginPlayer Join()
        {
            Game.player[slot] = new global::Terraria.Player { active = true, whoAmI = slot, name = "Trader" };
            Game.player[slot].selectedItemState.Select(4);
            var client = clients[slot] = new global::Terraria.RemoteClient { Id = slot };
            client.Activate(new StrikeFixtureSocket());
            client.State = (int)TerrariaConnectionState.FullyConnected;
            global::TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(slot);
            return scope.Players.FindByNameOrSlot($"tsi:{slot}").Single();
        }

        global::TerrariaRuntime.Hooks.NetMessage.SendData += Observe;
        try
        {
            (Game.netMode, Game.myPlayer, Game.dedServ, Game.ServerSideCharacter) = (2, 255, true, ssc);
            for (int i = 0; i < clients.Length; i++) clients[i] ??= new global::Terraria.RemoteClient { Id = i };
            boundary.Attach();
            var player = Join();
            var live = Game.player[slot].inventory;
            live[4].SetDefaults(ItemID.StoneBlock);
            live[7].SetDefaults(ItemID.StoneBlock);
            var initial = (await player.CaptureInventoryAsync())!;
            Assert.That(initial.SelectedSlot, Is.EqualTo(4));
            Assert.That(initial.IsServerAuthoritative, Is.EqualTo(ssc));
            var clear = new InventorySlotReplacement(4, 0, 0);
            var reward = new InventorySlotReplacement(7, ItemID.Wood, 3, Favorited: true);
            Assert.That((await player.ReplaceInventorySlotsAsync(initial, [])).Status, Is.EqualTo(InventoryMutationStatus.InvalidItem));
            foreach (var invalid in new InventorySlotReplacement[]
            {
                clear, new(-1, 0, 0), new(live.Length, 0, 0), new(7, ItemID.Count, 1), new(7, ItemID.Wood, int.MaxValue),
                new(7, ItemID.Wood, 1, 5), new(7, 0, 1), new(7, 0, 0, Favorited: true), new(7, ItemID.Gel, 1),
                new(Game.InventoryCoinSlotsStart, ItemID.Wood, 1), new(Game.InventoryAmmoSlotsStart, ItemID.StoneBlock, 1)
            })
                Assert.That((await player.ReplaceInventorySlotsAsync(initial, [clear, invalid])).Status,
                    Is.EqualTo(InventoryMutationStatus.InvalidItem), invalid.ToString());
            Assert.That((await player.ReplaceInventorySlotAsync(initial, new(7, ItemID.Gel, 1))).ErrorCode, Is.EqualTo("restriction.item_give"));
            using var beforeCommit = new CancellationTokenSource();
            dispatcher.OnThread = false;
            var cancelled = player.ReplaceInventorySlotsAsync(initial, [clear, reward], beforeCommit.Token);
            beforeCommit.Cancel();
            dispatcher.RunPending();
            Assert.That((await cancelled).Status, Is.EqualTo(InventoryMutationStatus.Cancelled));
            dispatcher.OnThread = true;
            var afterRejection = (await player.CaptureInventoryAsync())!;
            Assert.That(afterRejection.Revision, Is.EqualTo(initial.Revision));
            Assert.That(afterRejection.Items, Is.EqualTo(initial.Items));
            Assert.That(packets, Is.Empty);

            dispatcher.OnThread = false;
            InventorySlotReplacement[] changes = [clear, reward];
            var scheduled = player.ReplaceInventorySlotsAsync(initial, changes, duringPublication.Token);
            changes[1] = new(7, ItemID.Gel, 1); // Plugin-owned buffer can be reused immediately.
            dispatcher.RunPending();
            var result = await scheduled;
            dispatcher.OnThread = true;
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.ErrorCode, Is.Null);
            var applied = result.Snapshot!;
            Assert.That(applied.Revision, Is.EqualTo(initial.Revision + 1));
            Assert.That(applied.Items[7] is { Favorited: true, Stack: 3 }, Is.True);
            Assert.That(packets, Is.EqualTo(new[]
            {
                (slot, -1, 4, 0, (int)ItemID.Wood), (-1, slot, 4, 0, (int)ItemID.Wood),
                (slot, -1, 7, 0, (int)ItemID.Wood), (-1, slot, 7, 0, (int)ItemID.Wood)
            }));
            Assert.That((await player.ReplaceInventorySlotAsync(initial, reward)).Status, Is.EqualTo(InventoryMutationStatus.RevisionConflict));
            live[9].SetDefaults(ItemID.Torch);
            var conflict = await player.ReplaceInventorySlotsAsync(applied, [clear, reward]);
            Assert.That(conflict.Status, Is.EqualTo(InventoryMutationStatus.RevisionConflict));
            Game.player[slot].selectedItemState.Select(7);
            var heldChanged = await player.ReplaceInventorySlotsAsync(conflict.Snapshot!, [clear, reward]);
            Assert.That(heldChanged.Status, Is.EqualTo(InventoryMutationStatus.RevisionConflict));
            var latest = heldChanged.Snapshot!;
            dispatcher.OnThread = false;
            var stale = player.ReplaceInventorySlotsAsync(latest, [clear, reward]);
            dispatcher.OnThread = true;
            var replacement = Join();
            dispatcher.RunPending();
            Assert.That((await stale).Status, Is.EqualTo(InventoryMutationStatus.PlayerNotFound));
            dispatcher.OnThread = true;
            Assert.That(Game.player[slot].inventory[7].IsAir, Is.True);
            Assert.That((await player.ReplaceInventorySlotsAsync(latest, [clear, reward])).Status, Is.EqualTo(InventoryMutationStatus.RevisionConflict));
            var current = (await replacement.CaptureInventoryAsync())!;
            dispatcher.OnThread = false;
            var retiring = replacement.ReplaceInventorySlotsAsync(current, [clear, reward]);
            await scope.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That((await retiring).Status, Is.EqualTo(InventoryMutationStatus.Cancelled));
            dispatcher.RunPending();
            dispatcher.OnThread = true;
            Assert.That((await replacement.ReplaceInventorySlotsAsync(current, [clear, reward])).IsSuccess, Is.False);
            Assert.That(packets, Has.Count.EqualTo(4));
        }
        finally
        {
            if (dispatcher.HasPending) dispatcher.RunPending();
            global::TerrariaRuntime.Hooks.NetMessage.SendData -= Observe;
            Game.player[slot] = previousPlayer;
            Array.Copy(previousClients, clients, clients.Length);
            (Game.netMode, Game.myPlayer, Game.dedServ, Game.ServerSideCharacter) = previousMode;
        }
    }
}
