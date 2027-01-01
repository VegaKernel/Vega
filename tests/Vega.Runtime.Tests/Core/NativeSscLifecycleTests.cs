using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using Terraria.ID;
using Terraria.Net;
using Terraria.Net.Sockets;
using Vega.Contracts.Accounts;
using Vega.Contracts.Commands;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Core.Authorization;
using Vega.Core.Localization;
using Vega.Core.Modules;
using Vega.Persistence.Sqlite;
using Vega.Sandboxes;
using Vega.Sandboxes.Transport;
using Vega.Terraria.Hooking;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using static Vega.Terraria.Players.TerrariaSandboxSscCharacterAdapter;

namespace Vega.Runtime.Tests.Core;

[TestFixture, NonParallelizable]
public sealed class NativeSscLifecycleTests
{
    [Test]
    public void ProjectileSuppressionBelongsToTheExactConnectionAndExpires()
    {
        using var native = new NativeFixture(false);
        using var boundary = new TerrariaPlayerBoundary(native.Dispatcher);
        boundary.Attach();
        var player = native.Open(boundary);
        uint tick = global::Terraria.Main.GameUpdateCount;
        try
        {
            boundary.SuppressProjectileUse(player.Id, ProjectileID.WoodenArrowFriendly);
            Assert.That(boundary.TryGetSuppressedProjectileType(player.Id, out int type), Is.True);
            Assert.That(type, Is.EqualTo(ProjectileID.WoodenArrowFriendly));
            Assert.That(native.Socket.BuffTypes, Does.Contain(BuffID.Webbed).And.Contain(BuffID.Cursed));
            NativeTestAccess.GameUpdateCount = unchecked(tick + 330);
            Assert.That(boundary.TryGetSuppressedProjectileType(player.Id, out _), Is.False);
            boundary.SuppressProjectileUse(player.Id, ProjectileID.WoodenArrowFriendly);
            var replacement = native.Reconnect(boundary);
            Assert.That(replacement.SessionId, Is.Not.EqualTo(player.SessionId));
            Assert.That(boundary.TryGetSuppressedProjectileType(replacement.Id, out _), Is.False);
        }
        finally { NativeTestAccess.GameUpdateCount = tick; }
    }

    [Test]
    public void RestrictedSelectionClearsNativeUseAndSendsBothControlDebuffsToOwner()
    {
        using var native = new NativeFixture(false);
        using var boundary = new TerrariaPlayerBoundary(native.Dispatcher, worldId: WorldId.Primary, connectionMetadata: new());
        boundary.Attach();
        var player = native.Open(boundary);
        native.Player.controlUseItem = true;
        native.Player.releaseUseItem = true;
        native.Player.itemAnimation = 15;
        native.Player.itemTime = 15;
        boundary.SuppressItemUse(player.Id, 0);
        Assert.Multiple(() =>
        {
            Assert.That(native.Player.controlUseItem, Is.False);
            Assert.That(native.Player.releaseUseItem, Is.False);
            Assert.That(native.Player.itemAnimation, Is.Zero);
            Assert.That(native.Player.itemTime, Is.Zero);
            Assert.That(native.Socket.BuffTypes, Does.Contain(BuffID.Webbed).And.Contain(BuffID.Cursed));
        });
        int sent = native.Socket.BuffTypes.Count;
        boundary.SuppressItemUse(player.Id, 0);
        Assert.That(native.Socket.BuffTypes.Count, Is.EqualTo(sent));
    }
    [Test]
    public void ResizingPlayerSlotsPreservesSessionsAndLateCloseTargetsOnlyItsOriginalSocket()
    {
        using var native = new NativeFixture(false);
        using var boundary = new TerrariaPlayerBoundary(native.Dispatcher);
        boundary.Attach();
        var opened = new List<PlayerSessionId>();
        var closed = new List<PlayerSessionId>();
        var closing = new List<PlayerSessionId>();
        boundary.Opened += e => opened.Add(e.SessionId);
        boundary.Closed += e => closed.Add(e.SessionId);
        boundary.Closing += e => closing.Add(e.SessionId);
        var players = global::Terraria.Main.player;
        try
        {
            var first = native.Open(boundary);
            var firstClient = native.Client;
            global::Terraria.Main.player = players[..(NativeFixture.Slot + 1)];
            TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(NativeFixture.Slot);
            Assert.That(boundary.TryGet(first.Id, out var same), Is.True);
            Assert.That((same!.SessionId, same.ConnectedAt), Is.EqualTo((first.SessionId, first.ConnectedAt)));

            var second = native.Open(boundary);
            Assert.That(second.SessionId, Is.Not.EqualTo(first.SessionId));
            Assert.That(boundary.TryGetSessionPlayer(first, out _), Is.False);
            TerrariaRuntime.Hooks.Netplay.NotifyServerConnectionClosing(firstClient);
            TerrariaRuntime.Hooks.Netplay.NotifyServerConnectionClosing(native.Client);
            Assert.That(closing, Is.EqualTo(new[] { second.SessionId!.Value }));
            global::Terraria.Main.player = players[..NativeFixture.Slot];
            TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(NativeFixture.Slot);
            Assert.That(boundary.TryGet(first.Id, out _), Is.False);
            Assert.That(opened, Is.EqualTo(new[] { first.SessionId!.Value, second.SessionId.Value }));
            Assert.That(closed, Is.EqualTo(opened));
        }
        finally
        {
            global::Terraria.Main.player = players;
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public void SourceCanContinueSavingAfterFailedSendAndTargetCanConsumeAfterDelivery(bool failSend)
    {
        using var native = new NativeFixture(false);
        var metadata = new TerrariaConnectionMetadataRegistry();
        using var boundary = new TerrariaPlayerBoundary(native.Dispatcher, metadata);
        using var permissions = new PlayerSessionAuthorizationService(boundary);
        using var accounts = new PlayerAccountSessionService(native.Database.Accounts, native.Database.Authorization, permissions,
            new LocalizationService("en-US"), boundary);
        boundary.Attach();
        var player = native.Open(boundary);
        var store = new SandboxSscStore(Path.Combine(native.Root, "ssc.json"));
        var tickets = new SandboxTransferTicketService(Path.Combine(native.Root, "ticket.key"));
        var admissions = new SandboxTransferAdmissionService(Path.Combine(native.Root, "admissions.json"), tickets, store);
        var receipt = new TaskCompletionSource<SandboxPlayerTransferResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource<Guid>();
        var transfer = new TerrariaSandboxPlayerTransfer(native.Dispatcher, metadata, admissions, store,
            new TerrariaSandboxSscCharacterAdapter(native.Dispatcher, boundary), boundary, accounts, (sent, token) =>
            {
                waiting.SetResult(sent.TicketId);
                return new(receipt.Task.WaitAsync(token));
            });
        Assert.That(transfer.CanTransferAsync(player, default).AsTask().Result, Is.False);

        metadata.ConfigureDimensions(["127.0.0.1"]);
        const string ip = "203.0.113.9", uuid = "fixture-client-token";
        metadata.ObserveInboundDetailed((byte)Multiplicity.Packets.PacketTypes.Placeholder, ConnectionMetadataRegistryTests.EncodeDimensions(0, ip),
            player.Id.Slot, TerrariaConnectionState.ProtocolAccepted, "127.0.0.1:12345");
        metadata.ObserveInbound((byte)Multiplicity.Packets.PacketTypes.ClientUUID, ConnectionMetadataRegistryTests.EncodeString(uuid),
            player.Id.Slot, TerrariaConnectionState.ProtocolAccepted);
        Assert.That(transfer.CanTransferAsync(player, default).AsTask().Result, Is.True);
        string account = $"guest:{player.Name}";
        var arena = new WorldId("arena");
        var now = DateTimeOffset.UtcNow;
        var origin = store.Save(account, WorldId.Primary, SandboxSscMode.Inherit, "original", 0, now).State!;
        var lease = store.PrepareTransfer(account, WorldId.Primary, arena, SandboxSscMode.Inherit, SandboxSscMode.CopyOnEnter, now, TimeSpan.FromSeconds(30));
        var ticket = tickets.Issue(account, WorldId.Primary, arena, lease.Lease!.LeaseId);
        native.Socket.FailTransfer = failSend;
        Task<SandboxPlayerTransferResult> pending = transfer.TransferAsync(player, new("127.0.0.1", 7811), ticket).AsTask();
        if (!failSend)
        {
            native.Dispatcher.Until(() => waiting.Task.IsCompleted || pending.IsCompleted);
            Assert.That(pending.IsCompleted, Is.False, "sending the switch is not admission");
            Assert.That(waiting.Task.Result, Is.EqualTo(ticket.TicketId));
            receipt.SetResult(new(true));
        }
        native.Dispatcher.Until(() => pending.IsCompleted);
        Assert.That(waiting.Task.IsCompleted, Is.EqualTo(!failSend));
        Assert.That(pending.GetAwaiter().GetResult().Applied, Is.EqualTo(!failSend));
        Assert.That(admissions.Consume(arena, ip, uuid, DateTimeOffset.UtcNow).Accepted, Is.EqualTo(!failSend));
        if (failSend)
            Assert.That(store.SaveCheckpoint(account, WorldId.Primary, SandboxSscMode.Inherit, "still online", origin.Revision, now).IsSuccess, Is.True);
        else
            Assert.That(store.Read(account, arena, SandboxSscMode.CopyOnEnter)!.Payload,
                Is.EqualTo(store.Read(account, WorldId.Primary, SandboxSscMode.Inherit)!.Payload));
    }

    [Test]
    public void RegisteredCharacterReceivesConfiguredKitOnceAndKeepsLocalAppearance()
    {
        using var native = new NativeFixture(true);
        var db = native.Database;
        var acl = db.Authorization;
        var marker = new Dictionary<string, Vega.Contracts.Authorization.PermissionEffect?> {
            ["guest.marker"] = Vega.Contracts.Authorization.PermissionEffect.Grant };
        Assert.That(acl.CreateGroupWithPermissionsAsync("visitors", marker, "test").AsTask().Result.Succeeded, Is.True);
        Assert.That(acl.CreateGroupAsync("members", null, "test").AsTask().Result.Succeeded, Is.True);
        string path = Path.Combine(native.Root, "authentication.json");
        File.WriteAllText(path, """{"guestGroup":"visitors","registrationGroup":"members"}""");
        var options = AuthenticationOptions.Load(path);
        options.ValidateGroups(acl);
        Assert.Throws<InvalidDataException>(() => (options with { GuestGroup = "missing-group" }).ValidateGroups(acl));
        var store = new SandboxSscStore(Path.Combine(native.Root, "ssc.json"));
        using var boundary = new TerrariaPlayerBoundary(native.Dispatcher, worldId: WorldId.Primary, connectionMetadata: new());
        using var permissions = new PlayerSessionAuthorizationService(boundary);
        using var accounts = new PlayerAccountSessionService(db.Accounts, acl, permissions, new LocalizationService("en-US"), boundary, options: options);
        var adapter = new TerrariaSandboxSscCharacterAdapter(native.Dispatcher, boundary,
            new SscStarterProfile(180, 60, [new(7, ItemID.StoneBlock, 12)]), keepPlayerAppearance: true, allowTeams: false);
        using var coordinator = new SandboxSscSessionCoordinator(boundary, boundary, accounts, boundary, store, adapter,
            WorldId.Primary, SandboxSscMode.Inherit, native.Log, primaryCharacterStore: store);
        global::Terraria.GameContent.Creative.CreativePowerManager.Initialize();
        using var hold = new GuestSpawnHold(boundary, accounts, coordinator.IsCharacterReady, native.Dispatcher);
        using var hooks = new NativeSscLifecycleHooks(adapter, boundary, accounts, native.Dispatcher, native.Log, true);
        hold.Attach();
        boundary.Attach(); hooks.Attach();
        native.Dispatcher.PollClient = () =>
        {
            if (native.Socket.Ack is { } bytes)
            {
                native.Socket.Ack = null;
                Assert.That(hooks.Delivery!.Receive(NativeFixture.Slot, bytes), Is.True);
                Assert.That(hooks.Delivery.Receive(NativeFixture.Slot, bytes), Is.False);
            }
        };
        var player = native.Open(boundary);
        Assert.That(permissions.HasPermission(player.Id, "guest.marker"), Is.True);
        Assert.That(native.Player.ghost && native.Player.immune, Is.True);
        native.Player.position.X += 100;
        hold.Tick(TimeSpan.Zero);
        Assert.That(native.Player.position.X, Is.EqualTo(global::Terraria.Main.spawnTileX * 16 - native.Player.width / 2));
        Assert.That(native.Player.inventory[7].type, Is.Zero);
        native.Player.hair = 17;
        var registered = accounts.RegisterAsync(player.Id, "alice", "fixture-password", expectedSession: player.SessionId).AsTask().Result;
        Assert.That(registered.Account?.GroupName, Is.EqualTo("members"));
        native.Dispatcher.Until(() => coordinator.IsCharacterReady(player));
        hold.Tick(TimeSpan.Zero);
        Assert.That(native.Player.ghost || native.Player.immune, Is.False);
        Assert.That(native.Player.hair, Is.EqualTo(17));
        Assert.That(native.Player.statLife, Is.EqualTo(180));
        Assert.That(native.Player.statMana, Is.EqualTo(60));
        Assert.That(native.Player.inventory[7].stack, Is.EqualTo(12));
        Assert.That(native.Player.inventory[0].type, Is.Zero);
        native.Player.team = 2;
        native.Player.inventory[7].stack = 3;
        var next = native.Reconnect(boundary);
        native.Player.hair = 19;
        Assert.That(Login(accounts, next, "alice").Succeeded, Is.True);
        native.Dispatcher.Until(() => coordinator.IsCharacterReady(next));
        Assert.That(native.Player.inventory[7].stack, Is.EqualTo(3));
        Assert.That(native.Player.hair, Is.EqualTo(19));
        Assert.That(native.Player.team, Is.Zero);
        accounts.Logout(next.Id, next.SessionId);
        Assert.That(permissions.HasPermission(next.Id, "guest.marker"), Is.True);
    }

    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    public void NativeJoinLoginLogoutAndReconnectRespectServerCharacterAuthority(bool authoritative, bool resetOnNetworkThread)
    {
        using var native = new NativeFixture(authoritative);
        var database = native.Database;
        var alice = CreateAccount(database, "alice");
        var bob = CreateAccount(database, "bob");
        var store = new SandboxSscStore(Path.Combine(native.Root, "ssc.json"));
        using var boundary = new TerrariaPlayerBoundary(native.Dispatcher, worldId: WorldId.Primary, connectionMetadata: new());
        using var permissions = new PlayerSessionAuthorizationService(boundary);
        using var accounts = new PlayerAccountSessionService(database.Accounts, database.Authorization, permissions, new LocalizationService("en-US"), boundary);
        var adapter = new TerrariaSandboxSscCharacterAdapter(native.Dispatcher, boundary);
        using var coordinator = new SandboxSscSessionCoordinator(boundary, boundary, accounts, boundary, store, adapter,
            WorldId.Primary, SandboxSscMode.Inherit, native.Log, primaryCharacterStore: authoritative ? store : null);
        using var hooks = new NativeSscLifecycleHooks(adapter, boundary, accounts, native.Dispatcher, native.Log, authoritative);
        boundary.Attach(); hooks.Attach();
        native.Dispatcher.PollClient = () =>
        {
            if (native.Socket.Ack is { } bytes)
            {
                native.Socket.Ack = null;
                Assert.That(hooks.Delivery!.Receive(NativeFixture.Slot, bytes), Is.True);
                Assert.That(hooks.Delivery.Receive(NativeFixture.Slot, bytes), Is.False);
            }
        };
        var first = native.Open(boundary);
        Assert.That(native.Player.inventory[0].type, Is.EqualTo(authoritative ? 0 : ItemID.StoneBlock));
        Assert.That(native.Player.statLife, Is.EqualTo(authoritative ? 100 : 250));
        if (authoritative) Assert.That(native.Socket.PacketIds, Does.Contain(MessageID.SyncEquipment));

        Assert.That(Login(accounts, first, "alice").Succeeded, Is.True);
        if (!authoritative)
        {
            Assert.That(coordinator.GetCharacterReadiness(first), Is.EqualTo(SscCharacterReadiness.NotManaged));
            Assert.That(accounts.Logout(first.Id, first.SessionId).Succeeded, Is.True);
            Assert.That(native.Player.inventory[0].stack, Is.EqualTo(500));
            Assert.That(store.Read(alice.Id.Value.ToString(), WorldId.Primary, SandboxSscMode.Inherit), Is.Null);
            var next = native.Reconnect(boundary);
            Assert.That(next.SessionId, Is.Not.EqualTo(first.SessionId));
            Assert.That(Login(accounts, next, "alice").Succeeded, Is.True);
            Assert.That(native.Player.inventory[0].stack, Is.EqualTo(500));
            return;
        }

        native.Dispatcher.Until(() => coordinator.IsCharacterReady(first));
        Assert.That(native.Player.inventory[0].type, Is.EqualTo(ItemID.CopperShortsword));
        Assert.That(native.Player.statLife, Is.EqualTo(100));
        Assert.That(accounts.TryGetBinding(first, out var firstBinding), Is.True);
        var player = native.Player;
        SetItem(player.inventory[5], ItemID.StoneBlock, 37);
        SetItem(player.bank.item[2], ItemID.DirtBlock, 11);
        SetItem(player.Loadouts[1].Armor[0], ItemID.CopperHelmet, 1);
        player.CurrentLoadoutIndex = 1;
        player.statLife = 240; player.statLifeMax = 400; player.statMana = 80; player.statManaMax = 100;
        var checkpoint = new OverrideSscCommand(coordinator, boundary).ExecuteAsync(new("overridessc", [first.Name], new FixturePrincipal(), null!), default).AsTask();
        native.Dispatcher.Until(() => checkpoint.IsCompleted);
        Assert.That(checkpoint.Result.Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(Read(store, alice.Id, WorldId.Primary, SandboxSscMode.Inherit)?.Inventory[5].Stack, Is.EqualTo(37));
        SetItem(player.inventory[5], ItemID.DirtBlock, 1);
        var restore = new LoadSscCommand(coordinator, boundary).ExecuteAsync(new("loadssc", [first.Name], new FixturePrincipal(), null!), default).AsTask();
        native.Dispatcher.Until(() => restore.IsCompleted);
        Assert.That(restore.Result.Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(player.inventory[5].type, Is.EqualTo(ItemID.StoneBlock));
        Assert.That(player.inventory[5].stack, Is.EqualTo(37));
        Assert.That(native.Socket.Equipment[5], Is.EqualTo(((short)ItemID.StoneBlock, (short)37)));
        Assert.That(accounts.Logout(first.Id, first.SessionId).Succeeded, Is.True);
        Assert.That(player.inventory[5].type, Is.Zero);
        Assert.That(player.bank.item[2].type, Is.Zero);
        Assert.That(coordinator.GetCharacterReadiness(first), Is.EqualTo(SscCharacterReadiness.Unauthenticated));
        native.Dispatcher.Until(() => Read(store, alice.Id, WorldId.Primary, SandboxSscMode.Inherit)?.Inventory.ElementAtOrDefault(5).Stack == 37);

        Assert.That(Login(accounts, first, "bob").Succeeded, Is.True);
        native.Dispatcher.Until(() => coordinator.IsCharacterReady(first));
        Assert.That(player.inventory[5].type, Is.Zero, "A new account on the same native socket must not inherit the old account.");
        Assert.That(accounts.TryGetBinding(first, out var secondBinding), Is.True);
        Assert.That(secondBinding.AccountId, Is.EqualTo(bob.Id));
        Assert.That(secondBinding.AuthenticationId, Is.Not.EqualTo(firstBinding.AuthenticationId));
        Assert.That(accounts.Logout(first.Id, first.SessionId).Succeeded, Is.True);
        Assert.That(Login(accounts, first, "alice").Succeeded, Is.True);
        native.Dispatcher.Until(() => coordinator.IsCharacterReady(first));
        AssertRestored(player);
        player.inventory[5].stack = 41;
        var closing = new List<PlayerSessionClosed>();
        boundary.Closing += closing.Add;
        PlayerSnapshot reconnected;
        if (resetOnNetworkThread)
        {
            // Vanilla first deactivates the player, then the network worker resets
            // the slot. A new socket can arrive before the next directory refresh.
            player.active = false;
            var oldClient = native.Client;
            var worker = new Thread(() => TerrariaRuntime.Hooks.Netplay.NotifyServerConnectionClosing(oldClient));
            worker.Start();
            Assert.That(worker.Join(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(closing, Is.Empty);
            reconnected = native.Open(boundary);
            TerrariaRuntime.Hooks.Netplay.NotifyServerConnectionClosing(oldClient);
        }
        else reconnected = native.Reconnect(boundary);
        Assert.That(closing.Select(c => c.SessionId), Is.EqualTo(new[] { first.SessionId!.Value }));
        Assert.That(boundary.TryGetCharacterForCapture(first, out _), Is.False);
        Assert.That(boundary.TryGetSessionPlayer(first, out _), Is.False);
        Assert.That(reconnected.SessionId, Is.Not.EqualTo(first.SessionId));
        Assert.That(coordinator.IsCharacterReady(first), Is.False);
        Assert.That(native.Player.inventory[5].type, Is.Zero);
        Assert.That(Login(accounts, reconnected, "alice").Succeeded, Is.True);
        native.Dispatcher.Until(() => coordinator.IsCharacterReady(reconnected));
        AssertRestored(native.Player, expectedStack: 41);
        Assert.That(native.Socket.PacketIds, Does.Contain(MessageID.SyncEquipment));
        Assert.That(native.Socket.PacketIds, Does.Contain((byte)16)); // native life sync
        Assert.That(native.Socket.PacketIds, Does.Contain((byte)42)); // native mana sync
    }

    [TestCase(SandboxSscMode.Inherit)]
    [TestCase(SandboxSscMode.CopyOnEnter)]
    [TestCase(SandboxSscMode.Isolated)]
    [TestCase(SandboxSscMode.Disabled)]
    [TestCase(SandboxSscMode.Inherit, true)]
    public void ConsumedTransferRestoresActualNativeCharacterForEachMode(SandboxSscMode mode, bool missingState = false)
    {
        using var native = new NativeFixture(mode != SandboxSscMode.Disabled);
        var account = CreateAccount(native.Database, "alice");
        string accountId = account.Id.Value.ToString();
        var target = new WorldId("arena");
        var store = new SandboxSscStore(Path.Combine(native.Root, "ssc.json"));
        var now = DateTimeOffset.UtcNow;
        string payload = Payload(17);
        Assert.That(store.Save(accountId, WorldId.Primary, SandboxSscMode.Inherit, payload, 0, now).IsSuccess, Is.True);
        if (mode == SandboxSscMode.Isolated)
            Assert.That(store.Save(accountId, target, mode, Payload(29), 0, now).IsSuccess, Is.True);
        var preparation = store.PrepareTransfer(accountId, WorldId.Primary, target, SandboxSscMode.Inherit, mode, now, TimeSpan.FromSeconds(30));
        Assert.That(preparation.Accepted, Is.True, preparation.Message);
        Assert.That(store.StageTransferState(preparation.Lease!.LeaseId, accountId, payload, now).Accepted, Is.True);
        var tickets = new SandboxTransferTicketService(Path.Combine(native.Root, "control.key"));
        var generation = Guid.NewGuid();
        var admissions = new SandboxTransferAdmissionService(Path.Combine(native.Root, "admissions.json"), tickets, store, generation);
        var ticket = tickets.Issue(accountId, WorldId.Primary, target, preparation.Lease.LeaseId, generation);
        using var primary = new SandboxPipeTransport(native.Root, SandboxBackendLaunchOptions.Parse([]), new EmptyDirectory(),
            new PluginClusterRegistry(), native.Log);
        byte[] key = Convert.FromBase64String(File.ReadAllText(Path.Combine(native.Root, "data", "sandboxes", "control.key")).Trim());
        var launch = new SandboxBackendLaunchOptions(true, target, generation, Path.Combine(native.Root, "status.json"), key,
            new HashSet<string>(), mode, "", []);
        using var backend = new SandboxPipeTransport(native.Root, launch, new EmptyDirectory(), new PluginClusterRegistry(),
            native.Log, admissions: admissions);
        Assert.That(admissions.Register(ticket, "127.0.0.1", "fixture-client-token", now).Accepted, Is.True);
        var metadata = new TerrariaConnectionMetadataRegistry();
        metadata.ConfigureDimensions(["127.0.0.1"]);
        metadata.ConfigureSandboxAdmission(admissions, target, true);
        metadata.ObserveInboundDetailed((byte)Multiplicity.Packets.PacketTypes.Placeholder, ConnectionMetadataRegistryTests.EncodeDimensions(0, "127.0.0.1"),
            NativeFixture.Slot, TerrariaConnectionState.ProtocolAccepted, "127.0.0.1:12345");
        metadata.ObserveInbound((byte)Multiplicity.Packets.PacketTypes.ClientUUID, ConnectionMetadataRegistryTests.EncodeString("fixture-client-token"),
            NativeFixture.Slot, TerrariaConnectionState.ProtocolAccepted);
        Assert.That(admissions.Consume(target, "127.0.0.1", "fixture-client-token", DateTimeOffset.UtcNow).Accepted, Is.False);
        using var boundary = new TerrariaPlayerBoundary(native.Dispatcher, metadata, target);
        using var permissions = new PlayerSessionAuthorizationService(boundary);
        using var accounts = new PlayerAccountSessionService(native.Database.Accounts, native.Database.Authorization, permissions, new LocalizationService("en-US"), boundary);
        var adapter = new TerrariaSandboxSscCharacterAdapter(native.Dispatcher, boundary);
        var restoreStore = missingState ? new SandboxSscStore(Path.Combine(native.Root, "empty.json")) : store;
        using var coordinator = new SandboxSscSessionCoordinator(boundary, boundary, accounts, boundary, restoreStore, adapter, target, mode, native.Log, admissions: admissions);
        using var hooks = new NativeSscLifecycleHooks(adapter, boundary, accounts, native.Dispatcher, native.Log, mode != SandboxSscMode.Disabled);
        boundary.Attach(); hooks.Attach();
        native.Dispatcher.PollClient = () =>
        {
            if (native.Socket.Ack is { } bytes)
            {
                native.Socket.Ack = null;
                Assert.That(hooks.Delivery!.Receive(NativeFixture.Slot, bytes), Is.True);
                Assert.That(hooks.Delivery.Receive(NativeFixture.Slot, bytes), Is.False);
            }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var confirmation = primary.WaitForArrivalAsync(ticket, timeout.Token).AsTask();
        Assert.That(confirmation.Wait(200), Is.False, "consuming a grant alone is not a successful join");
        var player = native.Open(boundary);
        Assert.That(player.Connection?.TrustedTransferAccountId, Is.EqualTo(accountId));
        if (missingState)
        {
            native.Dispatcher.Until(() => confirmation.IsCompleted);
            Assert.That(confirmation.Result, Is.EqualTo(new SandboxPlayerTransferResult(false, "sandbox.transfer.destination_failed")));
            Assert.That(coordinator.IsCharacterReady(player), Is.False);
            Assert.That(Read(store, account.Id, target, mode)?.Inventory[0].Stack, Is.EqualTo(17));
            return;
        }
        native.Dispatcher.Until(() => accounts.TryGetBinding(player, out var binding) && binding.AccountId == account.Id &&
            (mode == SandboxSscMode.Disabled || coordinator.IsCharacterReady(player)));
        native.Dispatcher.Until(() => confirmation.IsCompleted);
        Assert.That(confirmation.Result.Applied, Is.True);
        Assert.That(primary.WaitForArrivalAsync(ticket, timeout.Token).AsTask().Result.Applied, Is.True, "lost receipt can be read again");
        using var early = new CancellationTokenSource(TimeSpan.FromMilliseconds(230));
        Assert.That(primary.WaitForArrivalAsync(ticket with { TicketId = Guid.NewGuid() }, early.Token).AsTask().Result.IsPending, Is.True);
        if (mode == SandboxSscMode.Disabled)
        {
            Assert.That(native.Player.inventory[0].stack, Is.EqualTo(500));
            Assert.That(coordinator.GetCharacterReadiness(player), Is.EqualTo(SscCharacterReadiness.NotManaged));
            // The process died before a retried read. A new launch at the same address
            // must not claim the previous receipt, even if its backend key is unchanged.
            backend.Dispose();
            using var replacement = new SandboxPipeTransport(native.Root, launch with { InstanceId = Guid.NewGuid() },
                new EmptyDirectory(), new PluginClusterRegistry(), native.Log, admissions: admissions);
            using var interrupted = new CancellationTokenSource(TimeSpan.FromMilliseconds(450));
            Assert.That(primary.WaitForArrivalAsync(ticket, interrupted.Token).AsTask().Result.IsPending, Is.True);
            return;
        }
        int expected = mode == SandboxSscMode.Isolated ? 29 : 17;
        Assert.That(native.Player.inventory[0].stack, Is.EqualTo(expected));
        Assert.That(native.Player.statLife, Is.EqualTo(220));
        native.Player.inventory[0].stack = 73;
        TerrariaRuntime.Hooks.Netplay.NotifyServerConnectionClosing(native.Client);
        native.Dispatcher.Until(() => Read(store, account.Id, target, mode)?.Inventory[0].Stack == 73);
        Assert.That(Read(store, account.Id, WorldId.Primary, SandboxSscMode.Inherit)?.Inventory[0].Stack,
            Is.EqualTo(mode == SandboxSscMode.Inherit ? 73 : 17));
    }

    private static AccountSnapshot CreateAccount(SqliteVegaDatabase database, string name) =>
        database.Accounts.CreateAsync(name, "fixture-password", "default", "fixture").AsTask().GetAwaiter().GetResult().After!;

    private static PlayerAccountSessionResult Login(PlayerAccountSessionService accounts, PlayerSnapshot player, string name) =>
        accounts.LoginAsync(player.Id, name, "fixture-password", expectedSession: player.SessionId).AsTask().GetAwaiter().GetResult();

    private static CharacterState? Read(SandboxSscStore store, AccountId account, WorldId world, SandboxSscMode mode) =>
        store.Read(account.Value.ToString(), world, mode) is { } state ? JsonSerializer.Deserialize<CharacterState>(state.Payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)) : null;

    private static string Payload(int stack) => SerializeImportedCharacter(new CharacterState
    {
        Version = 1, Life = 220, MaxLife = 400, Mana = 60, MaxMana = 100, SpawnX = -1, SpawnY = -1,
        Inventory = [new(ItemID.StoneBlock, stack, 0, false)]
    });

    private static void SetItem(global::Terraria.Item item, int type, int stack) { item.SetDefaults(type); item.stack = stack; }

    private static void AssertRestored(global::Terraria.Player player, int expectedStack = 37) => Assert.Multiple(() =>
    {
        Assert.That(player.inventory[5].type, Is.EqualTo(ItemID.StoneBlock));
        Assert.That(player.inventory[5].stack, Is.EqualTo(expectedStack));
        Assert.That(player.bank.item[2].stack, Is.EqualTo(11));
        Assert.That(player.Loadouts[1].Armor[0].type, Is.EqualTo(ItemID.CopperHelmet));
        Assert.That(player.CurrentLoadoutIndex, Is.EqualTo(1));
        Assert.That(player.statLife, Is.EqualTo(240));
        Assert.That(player.statLifeMax, Is.EqualTo(400));
        Assert.That(player.statMana, Is.EqualTo(80));
        Assert.That(player.statManaMax, Is.EqualTo(100));
    });

    private sealed class EmptyDirectory : ISandboxDirectory
    {
        public IReadOnlyList<SandboxStatus> Snapshot() => [];
    }

    [Test]
    public void OnlyIdenticalCompletedInventoryAndLifeRelaysAreSuppressed()
    {
        using var native = new NativeFixture(false);
        using var boundary = new TerrariaPlayerBoundary(native.Dispatcher);
        boundary.Attach();
        native.Open(boundary);
        using var hooks = new NativeGameplayEventHooks(WorldId.Primary, new Vega.Core.Events.WorldGameplayEventHub(),
            native.Dispatcher, native.Log);
        hooks.Attach();
        bool Relay(bool direct = false, int message = MessageID.SyncEquipment)
        {
            var args = new TerrariaRuntime.Hooks.NetMessage.SendDataEventArgs
            {
                Event = TerrariaRuntime.HookEvent.Before, MsgType = message,
                RemoteClient = direct ? 1 : -1, IgnoreClient = NativeFixture.Slot, Number = NativeFixture.Slot
            };
            if (TerrariaRuntime.Hooks.NetMessage.InvokeSendData(args) == TerrariaRuntime.HookResult.Cancel) return false;
            args.Event = TerrariaRuntime.HookEvent.After;
            TerrariaRuntime.Hooks.NetMessage.InvokeSendData(args);
            return true;
        }
        Assert.That(Relay(), Is.True);
        Assert.That(Relay(), Is.False);
        native.Player.inventory[0].stack--;
        Assert.That(Relay(), Is.True);
        native.Player.inventory[0].stack++;
        Assert.That(Relay(), Is.True);
        native.Player.inventory[0].favorited = true;
        Assert.That(Relay(), Is.True);
        bool Life(bool direct = false) => Relay(direct, (int)Multiplicity.Packets.PacketTypes.PlayerHp);
        Assert.That(Life(), Is.True);
        Assert.That(Life(), Is.False);
        native.Player.statLife--;
        Assert.That(Life(), Is.True);
        native.Player.statLife++;
        Assert.That(Life(), Is.True);
        native.Player.statLifeMax += 20;
        Assert.That(Life(), Is.True);
        Assert.That(Life(true), Is.True);
        Assert.That(Life(), Is.True);
        Assert.That(Relay(direct: true), Is.True);
        Assert.That(Relay(), Is.True);
        native.Reconnect(boundary);
        native.Player.inventory[0].favorited = true;
        Assert.That(Relay(), Is.True);
    }

    [Test]
    public void LifeSyncPreservesDeathAndGrowthButRejectsAStarterSnapshot()
    {
        Assert.That(NativeGameplayReadinessHooks.IsStaleLife(400, [3, 100, 0, 100, 0], 0, 5), Is.True);
        Assert.That(NativeGameplayReadinessHooks.IsStaleLife(400, [3, 0, 0, 144, 1], 0, 5), Is.False);
        Assert.That(NativeGameplayReadinessHooks.IsStaleLife(400, [3, 0, 0, 149, 1], 0, 5), Is.False);
        Assert.That(NativeGameplayReadinessHooks.IsStaleLife(400, [3], 0, 5), Is.False);
        Assert.That(GuestSpawnHold.Prompt(false, false, true), Does.Contain("/login").And.Not.Contain("/register"));
        Assert.That(GuestSpawnHold.Prompt(false, false, false), Does.Contain("/register").And.Not.Contain("/login"));
        Assert.That(GuestSpawnHold.Prompt(false, true, true), Does.Contain("Telegram").And.Not.Contain("/login"));
        Assert.That(GuestSpawnHold.Prompt(true, true, true), Does.Contain("character loads"));
        Assert.That(GuestSpawnHold.Block(Multiplicity.Packets.PacketTypes.PlayerUpdate, 0), Is.True);
        Assert.That(GuestSpawnHold.Block(Multiplicity.Packets.PacketTypes.Teleport, 3), Is.False);
        Assert.That(GuestSpawnHold.Block(Multiplicity.Packets.PacketTypes.CustomServerAck, 0), Is.False);
    }

    [Test]
    public void DeliveryUsesOnlyTheCurrentCompleteMarkerAndExpiresOnce()
    {
        var receipt = new SscDelivery.Receipt();
        receipt.Issue(1);
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        writer.Write7BitEncodedInt(receipt.Token);
        Assert.That(receipt.Matches(bytes.ToArray()), Is.True);
        Assert.That(receipt.Matches(bytes.ToArray()[..^1]), Is.False);
        Assert.That(receipt.Matches([.. bytes.ToArray(), 0]), Is.False);
        Assert.That(receipt.NeedsRetry(5000), Is.False);
        Assert.That(receipt.NeedsRetry(5001), Is.True);
        receipt.Issue(5001);
        Assert.That(receipt.Matches(bytes.ToArray()), Is.False);
        Assert.That(receipt.NeedsRetry(9900), Is.False);
        Assert.That(receipt.Expired(10001), Is.True);
    }

    private sealed class NativeFixture : IDisposable
    {
        public const int Slot = 3;
        private readonly global::Terraria.Player oldPlayer = global::Terraria.Main.player[Slot];
        private readonly global::Terraria.RemoteClient[] oldClients = (global::Terraria.RemoteClient[])global::Terraria.Netplay.Clients.Clone();
        private readonly global::Terraria.MessageBuffer[] oldBuffers = (global::Terraria.MessageBuffer[])global::Terraria.NetMessage.buffer.Clone();
        private readonly int oldMode = global::Terraria.Main.netMode;
        private readonly bool oldDedicated = global::Terraria.Main.dedServ, oldSsc = global::Terraria.Main.ServerSideCharacter;
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "vega-native-ssc", Guid.NewGuid().ToString("N"));
        public SqliteVegaDatabase Database { get; }
        public OwnerDispatcher Dispatcher { get; } = new();
        public QuietLogger Log { get; } = new();
        public global::Terraria.Player Player => global::Terraria.Main.player[Slot];
        public global::Terraria.RemoteClient Client => global::Terraria.Netplay.Clients[Slot];
        public RecordingSocket Socket { get; private set; } = new();

        public NativeFixture(bool authoritative)
        {
            Database = SqliteVegaDatabase.OpenAsync(new SqliteVegaDatabaseOptions(Path.Combine(Root, "vega.db"))).AsTask().GetAwaiter().GetResult();
            global::Terraria.Main.netMode = 2;
            global::Terraria.Main.dedServ = true;
            global::Terraria.Main.ServerSideCharacter = authoritative;
            for (int i = 0; i < global::Terraria.Netplay.Clients.Length; i++) global::Terraria.Netplay.Clients[i] = new global::Terraria.RemoteClient { Id = i };
            for (int i = 0; i < global::Terraria.NetMessage.buffer.Length; i++) global::Terraria.NetMessage.buffer[i] = new global::Terraria.MessageBuffer { whoAmI = i, broadcast = i == Slot };
        }

        public PlayerSnapshot Open(TerrariaPlayerBoundary boundary)
        {
            global::Terraria.Main.player[Slot] = new global::Terraria.Player { active = true, whoAmI = Slot, name = "fixture", statLife = 250, statLifeMax = 400, statMana = 60, statManaMax = 100 };
            SetItem(Player.inventory[0], ItemID.StoneBlock, 500);
            global::Terraria.Netplay.Clients[Slot] = new global::Terraria.RemoteClient { Id = Slot };
            Socket = new RecordingSocket();
            Client.Activate(Socket); Client.State = 2;
            TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerBeforeWorldData(Slot);
            Client.State = 10;
            TerrariaRuntime.Hooks.Netplay.NotifyServerPlayerEnteringWorld(Slot);
            Assert.That(boundary.TryGet(new(Slot), out var snapshot), Is.True);
            Assert.That(snapshot!.SessionId, Is.Not.Null);
            return snapshot;
        }

        public PlayerSnapshot Reconnect(TerrariaPlayerBoundary boundary)
        { TerrariaRuntime.Hooks.Netplay.NotifyServerConnectionClosing(Client); return Open(boundary); }

        public void Dispose()
        {
            global::Terraria.Main.player[Slot] = oldPlayer;
            Array.Copy(oldClients, global::Terraria.Netplay.Clients, oldClients.Length);
            Array.Copy(oldBuffers, global::Terraria.NetMessage.buffer, oldBuffers.Length);
            global::Terraria.Main.netMode = oldMode; global::Terraria.Main.dedServ = oldDedicated; global::Terraria.Main.ServerSideCharacter = oldSsc;
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
    }

    private sealed class OwnerDispatcher : IGameThreadDispatcher
    {
        private readonly int owner = Environment.CurrentManagedThreadId;
        private readonly ConcurrentQueue<Action> pending = new();
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => Environment.CurrentManagedThreadId == owner;
        public void AssertGameThread() => Assert.That(IsGameThread, Is.True);
        public bool TryPost(string name, Action action) { pending.Enqueue(action); return true; }
        public bool TrySchedule(string name, Func<bool> step) => throw new NotSupportedException();
        public Action? PollClient;
        public void Until(Func<bool> condition)
        {
            long started = Stopwatch.GetTimestamp();
            while (!condition())
            {
                while (pending.TryDequeue(out var action)) action();
                PollClient?.Invoke();
                Assert.That(Stopwatch.GetElapsedTime(started), Is.LessThan(TimeSpan.FromSeconds(10)), "SSC lifecycle did not reach expected state.");
                Thread.Sleep(5);
            }
        }
    }

    private sealed class RecordingSocket : ISocket
    {
        public byte[]? Ack;
        public bool FailTransfer { get; set; }
        public HashSet<byte> PacketIds { get; } = [];
        public List<int> BuffTypes { get; } = [];
        public Dictionary<int, (short Type, short Stack)> Equipment { get; } = [];
        public void Close() { }
        public bool IsConnected() => true;
        public bool IsDataAvailable() => false;
        public RemoteAddress GetRemoteAddress() => new TcpAddress(System.Net.IPAddress.Loopback, 12345);
        public void Connect(RemoteAddress remoteAddress) => throw new NotSupportedException();
        public bool StartListening(SocketConnectionAccepted callback) => throw new NotSupportedException();
        public void StopListening() => throw new NotSupportedException();
        public void AsyncSend(byte[] data, int offset, int size, SocketSendCallback callback, object? state = null)
        {
            if (FailTransfer && size >= 3 && data[offset + 2] == (byte)Multiplicity.Packets.PacketTypes.Placeholder)
                throw new IOException("Test transfer send failed.");
            if (size >= 3) PacketIds.Add(data[offset + 2]);
            if (size > 3 && data[offset + 2] == (byte)Multiplicity.Packets.PacketTypes.CustomServerAck)
                Ack = data.AsSpan(offset + 3, size - 3).ToArray();
            if (size >= 6 && data[offset + 2] == (byte)Multiplicity.Packets.PacketTypes.PlayerAddBuff)
                BuffTypes.Add(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset + 4, 2)));
            if (size >= 12 && data[offset + 2] == MessageID.SyncEquipment)
                Equipment[System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(offset + 4, 2))] =
                    (System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(offset + 9, 2)),
                     System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(offset + 6, 2)));
            callback(state);
        }
        public void AsyncReceive(byte[] data, int offset, int size, SocketReceiveCallback callback, object? state = null) => throw new NotSupportedException();
    }
    private sealed class QuietLogger : IOperationsLogger
    { public void Log(OperationsLogLevel level, string source, string text, Exception? exception = null, string? correlationId = null) { } }

    private sealed class FixturePrincipal : ICommandPrincipal
    {
        public string Name => "fixture-console";
        public bool IsServer => true;
        public string CultureSubjectId => "server";
        public bool HasPermission(string permission) => true;
    }
}
