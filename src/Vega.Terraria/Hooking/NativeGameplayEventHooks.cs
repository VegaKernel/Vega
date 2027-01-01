using Vega.Contracts.Scenes;
using static Vega.Contracts.Localization.VegaText;
using Multiplicity.Packets;
using TerrariaRuntime;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Terraria.Players;
using Vega.Terraria.Worlds;
using Main = global::Terraria.Main;
using Projectile = global::Terraria.Projectile;

namespace Vega.Terraria.Hooking;

/// <summary>Converts native gameplay notifications to detached, world-local values.</summary>
internal sealed partial class NativeGameplayEventHooks(WorldId world, IWorldGameplayEvents events,
    IGameThreadDispatcher dispatcher, IOperationsLogger logger, TerrariaPlayerBoundary? players = null,
    PersonalNpcLoot? personalLoot = null, Func<PlayerSnapshot?, SceneBounds, bool>? canChangeTerrain = null) : IDisposable
{
    private bool attached;
    private int attachmentEpoch;
    private bool? previousHardmode;
    private Guid? hardmodeWorldFile;
    private AdditionalPylonPlacement? pylonPlacement;
    private NativeIceRod? iceRod;
    public void Attach()
    {
        if (attached) return;
        ResetPlayerStateObservations();
        previousHardmode = null;
        Interlocked.Increment(ref attachmentEpoch);
        Hooks.NPC.Create += Creating;
        HookEvents.Terraria.NPC.NewNPC += BeforeNpcSpawn;
        HookEvents.Terraria.NPC.GetActivePlayerCount += NpcPlayerCount;
        On.Terraria.GameContent.Bestiary.NPCKillsTracker.RegisterKill += TrackBestiaryKill;
        Hooks.NPC.Killed += Killed;
        Hooks.NPC.StrikeCompleted += StrikeCompleted;
        Hooks.NPC.StrikeCompletedWithSource += StrikeCompletedWithSource;
        Hooks.NPC.Transforming += Transforming;
        Hooks.NPC.DropLoot += Loot;
        Hooks.MessageBuffer.ServerProjectileSynced += ProjectileSynced;
        Hooks.MessageBuffer.ServerProjectileRemoved += ProjectileRemoved;
        Hooks.Main.DedicatedTickCompleted += TickCompleted;
        Hooks.Main.DedicatedWorldSaveCompleted += SaveCompleted;
        Hooks.NetMessage.PlayerAnnounce += OnPlayerAnnouncement;
        Hooks.NetMessage.SendData += OnWorldBroadcast;
        AttachPlayerHurtHooks();
        AttachTileChangesHooks();
        AttachFallingBlockHooks();
        AttachTerrainPolicy();
        Volatile.Write(ref attached, true);
    }

    public void Dispose()
    {
        if (!attached) return;
        Volatile.Write(ref attached, false);
        Interlocked.Increment(ref attachmentEpoch);
        Hooks.NPC.Create -= Creating;
        HookEvents.Terraria.NPC.NewNPC -= BeforeNpcSpawn;
        HookEvents.Terraria.NPC.GetActivePlayerCount -= NpcPlayerCount;
        On.Terraria.GameContent.Bestiary.NPCKillsTracker.RegisterKill -= TrackBestiaryKill;
        Hooks.NPC.Killed -= Killed;
        Hooks.NPC.StrikeCompleted -= StrikeCompleted;
        Hooks.NPC.StrikeCompletedWithSource -= StrikeCompletedWithSource;
        Hooks.NPC.Transforming -= Transforming;
        Hooks.NPC.DropLoot -= Loot;
        Hooks.MessageBuffer.ServerProjectileSynced -= ProjectileSynced;
        Hooks.MessageBuffer.ServerProjectileRemoved -= ProjectileRemoved;
        Hooks.Main.DedicatedTickCompleted -= TickCompleted;
        Hooks.Main.DedicatedWorldSaveCompleted -= SaveCompleted;
        Hooks.NetMessage.PlayerAnnounce -= OnPlayerAnnouncement;
        Hooks.NetMessage.SendData -= OnWorldBroadcast;
        DetachPlayerHurtHooks();
        DetachTileChangesHooks();
        pylonPlacement = null;
        iceRod?.Clear();
        iceRod = null;
        lastRelay = null;
        DetachTerrainPolicy();
        DetachFallingBlockHooks();
        ResetPlayerStateObservations();
        previousHardmode = null;
    }

    private void OnPlayerAnnouncement(object? sender, Hooks.NetMessage.PlayerAnnounceEventArgs args)
    {
        if (!events.AllowsBroadcast(new(null)))
            args.Result &= ~Hooks.NetMessage.PlayerAnnounceResult.SendToPlayer;
    }

    // Compare the actual authoritative state after vanilla commits an inventory update.
    // Keep only the last completed relay. Any correction, targeted sync or different slot
    // breaks the sequence. No inbound operation waits for, or is dropped by, this filter.
    private readonly record struct InventoryRelay(global::Terraria.Net.Sockets.ISocket Socket, int Sender, int Slot, int Type, int Stack, int Prefix, bool Favorite, uint Tick);
    private InventoryRelay? lastRelay;
    private (global::Terraria.Net.Sockets.ISocket Socket, int Source, int Life, int Max, uint Tick)? lastLife;

    private bool RepeatedLifeRelay(Hooks.NetMessage.SendDataEventArgs args)
    {
        int source = args.Number;
        if (args.Result == HookResult.Cancel || args.RemoteClient != -1 || args.IgnoreClient != source ||
            (uint)source >= Main.maxPlayers || !NativeGameplayReadinessHooks.IsFullyConnected(source) ||
            Main.player[source] is not { active: true } player)
        {
            lastLife = null;
            return false;
        }
        var state = (global::Terraria.Netplay.Clients[source].Socket, source, player.statLife, player.statLifeMax, Main.GameUpdateCount);
        if (args.Event == HookEvent.After) lastLife = state;
        else if (args.Event == HookEvent.Before && lastLife == state) return true;
        else lastLife = null;
        return false;
    }

    private bool RepeatedRelay(Hooks.NetMessage.SendDataEventArgs args)
    {
        int source = args.Number, index = (int)args.Number2;
        if (args.Result == HookResult.Cancel || args.RemoteClient != -1 || args.IgnoreClient != source ||
            args.Number3 != 0 || (uint)source >= Main.maxPlayers || (uint)index > 58 ||
            !NativeGameplayReadinessHooks.IsFullyConnected(source) ||
            Main.player[source] is not { active: true } player || player.inventory[index] is not { } item)
        {
            lastRelay = null;
            return false;
        }
        var state = new InventoryRelay(global::Terraria.Netplay.Clients[source].Socket, source, index, item.type, item.stack, item.prefix, item.favorited, Main.GameUpdateCount);
        if (args.Event == HookEvent.After) lastRelay = state;
        else if (args.Event == HookEvent.Before && lastRelay == state)
        {
            Networking.NetworkDeliveryMetrics.Coalesced.Add(1);
            return true;
        }
        else lastRelay = null;
        return false;
    }

    private void OnWorldBroadcast(object? sender, Hooks.NetMessage.SendDataEventArgs args)
    {
        if (args.MsgType == (int)PacketTypes.PlayerSlot && dispatcher.IsGameThread && RepeatedRelay(args) ||
            args.MsgType == (int)PacketTypes.PlayerHp && dispatcher.IsGameThread && RepeatedLifeRelay(args))
        {
            args.Result = HookResult.Cancel;
            return;
        }
        if (args.Event != HookEvent.Before || args.Result == HookResult.Cancel || args.RemoteClient != -1 ||
            (uint)args.MsgType > byte.MaxValue || (PacketTypes)args.MsgType is PacketTypes.Teleport or
                PacketTypes.Disconnect or PacketTypes.ContinueConnecting or PacketTypes.Status or PacketTypes.CustomServerAck)
            return;
        if (!events.AllowsBroadcast(new((byte)args.MsgType))) args.Result = HookResult.Cancel;
    }

    private bool Observed<T>() where T : struct => dispatcher.IsGameThread && events.HasSubscribers<T>();

    private void TickCompleted(TimeSpan duration)
    {
        if (!Volatile.Read(ref attached) || !dispatcher.IsGameThread) return;
        lastRelay = null;
        lastLife = null;
        if (iceRod is not null)
        {
            try
            {
                if (iceRod.HasPending)
                    for (int i = 0; i < Main.maxProjectiles; i++)
                        if (Main.projectile[i] is { active: true, type: global::Terraria.ID.ProjectileID.IceBlock } ice &&
                            ice.ai[0] < 0 && CurrentProjectileOwner(ice) is { } owner)
                            iceRod.Impact(ice.owner, owner, ice);
                if (!iceRod.Tick()) iceRod = null;
            }
            catch (Exception ex) { logger.Log(OperationsLogLevel.Error, "world-events", ServerText("Ice Rod update failed."), ex); }
        }
        if (players is not null && (pylonPlacement is not null || events.AdditionalPylonPolicy is not null))
        {
            try
            {
                pylonPlacement ??= new AdditionalPylonPlacement(players, events);
                if (!pylonPlacement.Update()) pylonPlacement = null;
            }
            catch (Exception ex) { logger.Log(OperationsLogLevel.Error, "world-events", ServerText("Pylon preview failed."), ex); }
        }
        try { SamplePlayerStates(world, events, players); }
        catch (Exception ex) { logger.Log(OperationsLogLevel.Error, "world-events", ServerText("Player state observation failed."), ex); }
        if (events.HasSubscribers<WorldHardmodeChangedEvent>())
        {
            Guid? file = global::Terraria.Main.ActiveWorldFileData?.UniqueId;
            bool hardmode = global::Terraria.Main.hardMode;
            bool? previous = previousHardmode;
            previousHardmode = hardmode;
            if (file == hardmodeWorldFile && previous.HasValue && previous.Value != hardmode)
                Publish(new WorldHardmodeChangedEvent(world, file, previous.Value, hardmode));
            hardmodeWorldFile = file;
        }
        else previousHardmode = null;
        if (events.HasSubscribers<WorldTickCompletedEvent>()) Publish(new WorldTickCompletedEvent(world, duration));
    }

    private void SaveCompleted(bool success, Exception? error)
    {
        // Native autosave can finish on a worker. Never call plugin code there,
        // and never retain the native exception object across the thread boundary.
        if (!Volatile.Read(ref attached) || !events.HasSubscribers<WorldSaveCompletedEvent>()) return;
        int epoch = Volatile.Read(ref attachmentEpoch);
        var value = new WorldSaveCompletedEvent(world, success, error?.GetType().Name);
        if (dispatcher.IsGameThread)
        {
            Publish(value);
            return;
        }
        try
        {
            if (!dispatcher.TryPost("world.save.completed", () =>
            {
                if (Volatile.Read(ref attached) && Volatile.Read(ref attachmentEpoch) == epoch &&
                    dispatcher.IsGameThread && events.HasSubscribers<WorldSaveCompletedEvent>())
                    Publish(value);
            }))
                logger.Log(OperationsLogLevel.Warning, "world-events", ServerText("World save notification dropped: game-thread queue unavailable."));
        }
        catch (Exception ex)
        {
            logger.Log(OperationsLogLevel.Error, "world-events", ServerText("World save notification dispatch failed."), ex);
        }
    }

    private void Creating(object? sender, Hooks.NPC.CreateEventArgs args)
    {
        if (Observed<NpcCreatingEvent>()) Publish(new NpcCreatingEvent(world, args.Slot, args.Generation, args.Type, new(args.X, args.Y)));
    }

    private void Killed(object? sender, Hooks.NPC.KilledEventArgs args)
    {
        if (personalLoot is not null && dispatcher.IsGameThread && Volatile.Read(ref attached))
        {
            try { personalLoot.Drop(args.Npc); }
            catch (Exception ex) { logger.Log(OperationsLogLevel.Error, "npc-loot", ServerText("Personal NPC loot failed."), ex); }
        }
        if (Observed<NpcKilledEvent>()) Publish(new NpcKilledEvent(Snapshot(args.Npc)));
    }

    private void StrikeCompleted(global::Terraria.NPC npc, int damage, int requestedDamage, bool critical)
    {
        if (Volatile.Read(ref attached) && Observed<NpcStrikeCompletedEvent>())
            Publish(new NpcStrikeCompletedEvent(Snapshot(npc), requestedDamage, damage, critical));
    }

    private void StrikeCompletedWithSource(global::Terraria.NPC npc, int damage, int requestedDamage, bool critical, global::Terraria.Entity? source)
    {
        if (!Volatile.Read(ref attached) || !Observed<NpcStrikeCompletedWithSourceEvent>()) return;
        Publish(new NpcStrikeCompletedWithSourceEvent(new(Snapshot(npc), requestedDamage, damage, critical), SnapshotSource(source)));
    }

    private NpcStrikeSourceSnapshot SnapshotSource(global::Terraria.Entity? source)
    {
        if (source is global::Terraria.Player player)
        {
            if (players is not null && players.TryGet(new PlayerId(player.whoAmI), out var snapshot) &&
                snapshot is { SessionId: { } session } && snapshot.WorldId == world &&
                players.TryGetSessionPlayer(snapshot, out var live) && ReferenceEquals(live, player))
                return new(NpcStrikeSourceKind.Player, snapshot.Id, session);
            return new(NpcStrikeSourceKind.Player);
        }
        if (source is global::Terraria.Projectile projectile)
            return new(NpcStrikeSourceKind.Projectile, Projectile: Snapshot(projectile));
        return new(source is null ? NpcStrikeSourceKind.Unknown : NpcStrikeSourceKind.Other);
    }

    private void Transforming(object? sender, Hooks.NPC.TransformingEventArgs args)
    {
        if (args.Result == HookResult.Cancel || !dispatcher.IsGameThread) return;
        bool hasPolicy = events.HasPolicies<NpcTransformingEvent>();
        bool hasObservers = events.HasSubscribers<NpcTransformingEvent>();
        if (!hasPolicy && !hasObservers) return;
        var value = new NpcTransformingEvent(Snapshot(args.Npc), args.NewType);
        if (hasPolicy && !Allows(value)) { args.Result = HookResult.Cancel; return; }
        if (hasObservers) Publish(value);
    }

    private void Loot(object? sender, Hooks.NPC.DropLootEventArgs args)
    {
        if (args.Event == HookEvent.Before)
        {
            if (args.Result != HookResult.Cancel && dispatcher.IsGameThread && events.HasPolicies<NpcLootCreatingEvent>() &&
                !Allows(new NpcLootCreatingEvent(Snapshot(args.Npc), args.Type, args.Stack, args.Pfix, new(args.X, args.Y))))
            {
                // Native Item.NewItem uses the out-of-range slot for an unsuccessful allocation.
                // The legacy hook's default ItemIndex is zero, which could alias a live item.
                args.ItemIndex = global::Terraria.Main.maxItems;
                args.Result = HookResult.Cancel;
            }
            return;
        }
        if (args.Event != HookEvent.After || !Observed<NpcLootDroppedEvent>()) return;
        int slot = args.ItemIndex;
        if ((uint)slot >= (uint)Math.Min(global::Terraria.Main.maxItems, global::Terraria.Main.item.Length) ||
            global::Terraria.Main.item[slot] is not { active: true } item) return;
        Publish(new NpcLootDroppedEvent(Snapshot(args.Npc), slot, item.type, item.stack, item.prefix));
    }

    // Terraria pools both the slot and the object. Every NewProjectileSetup retires the
    // previous entry, even for a server effect or a repeated wire key. Type 0 is pending.
    private readonly record struct ProjectileOwner(Projectile Shot, int Key, PlayerSessionId Session, int Type = 0);
    private ProjectileOwner[]? projectileOwners;
    private WeakReference<object>? projectileGrid;
    private Guid? projectileWorldFile;

    private bool SameProjectileWorld() =>
        projectileGrid is not null && projectileGrid.TryGetTarget(out var grid) && ReferenceEquals(grid, Main.tile) &&
        projectileWorldFile == Main.ActiveWorldFileData?.UniqueId;

    private PlayerSessionId? ProjectileSession(int slot) =>
        (uint)slot < (uint)Main.maxPlayers && (uint)slot < (uint)Main.player.Length &&
            NativeGameplayReadinessHooks.IsFullyConnected(slot) && Main.player[slot] is { } player && player.whoAmI == slot
            ? ExactPlayer(player)?.SessionId : null;

    private void ObserveNetworkAllocation(Projectile projectile, global::Terraria.DataStructures.ProjectileKey key)
    {
        if (players is null || !(canChangeTerrain != null || events.IceRodPolicy is not null || events.HasSubscribers<ProjectileSynchronizedEvent>() ||
            events.HasSubscribers<ProjectileRemovedEvent>() || events.HasSubscribers<NpcStrikeCompletedWithSourceEvent>() ||
            events.HasSubscribers<PlayerHurtCompletedEvent>())) return;
        if (Main.tile is not { } grid || (int)key != (int)projectile.key || (uint)projectile.whoAmI >= (uint)Main.projectile.Length ||
            !ReferenceEquals(Main.projectile[projectile.whoAmI], projectile) ||
            ProjectileSession(key.Spawner) is not { } session) return;

        projectileOwners ??= new ProjectileOwner[Main.maxProjectiles];
        if (!SameProjectileWorld())
        {
            Array.Clear(projectileOwners);
            projectileGrid = new(grid);
            projectileWorldFile = Main.ActiveWorldFileData?.UniqueId;
        }
        projectileOwners[projectile.whoAmI] = new(projectile, (int)key, session);
    }

    private PlayerSessionId? CurrentProjectileOwner(Projectile projectile, int? sender = null)
    {
        int slot = projectile.whoAmI;
        if (projectileOwners is null || (uint)slot >= (uint)projectileOwners.Length || (uint)slot >= (uint)Main.projectile.Length)
            return null;
        ref var entry = ref projectileOwners[slot];
        if (!ReferenceEquals(entry.Shot, projectile) || !ReferenceEquals(Main.projectile[slot], projectile) ||
            entry.Key != (int)projectile.key || projectile.owner != projectile.key.Spawner || !SameProjectileWorld() ||
            ProjectileSession(projectile.owner) != entry.Session) return null;
        // The dedicated receive hook follows SetDefaultsFromSpawnValues for a new
        // allocation. An update to an existing projectile must never bind a new owner.
        if (sender.HasValue)
        {
            if (!projectile.active || sender.Value != projectile.owner)
            {
                entry = default;
                return null;
            }
            if (entry.Type == 0) entry = entry with { Type = projectile.type };
        }
        return entry.Type > 0 && entry.Type == projectile.type ? entry.Session : null;
    }

    private void ProjectileSynced(int sender, Projectile projectile)
    {
        if (!dispatcher.IsGameThread) return;
        var owner = CurrentProjectileOwner(projectile, sender);
        if (events.HasSubscribers<ProjectileSynchronizedEvent>())
            Publish(new ProjectileSynchronizedEvent(new(sender), Snapshot(projectile, owner)));
    }

    private void ProjectileRemoved(int sender, Projectile projectile)
    {
        if (!dispatcher.IsGameThread) return;
        bool observed = events.HasSubscribers<ProjectileRemovedEvent>();
        var owner = observed && sender == projectile.owner ? CurrentProjectileOwner(projectile) : null;
        int slot = projectile.whoAmI;
        if (projectileOwners is not null && (uint)slot < (uint)projectileOwners.Length &&
            ReferenceEquals(projectileOwners[slot].Shot, projectile))
            projectileOwners[slot] = default;
        if (observed) Publish(new ProjectileRemovedEvent(new(sender), Snapshot(projectile, owner)));
    }

    private NpcEventSnapshot Snapshot(global::Terraria.NPC npc) => new(world, npc.whoAmI, npc.generation,
        npc.type, new(npc.position.X, npc.position.Y), npc.life, npc.friendly, npc.boss);

    private ProjectileEventSnapshot Snapshot(Projectile projectile) => Snapshot(projectile, CurrentProjectileOwner(projectile));

    private ProjectileEventSnapshot Snapshot(Projectile projectile, PlayerSessionId? owner) => new(world, projectile.whoAmI,
        projectile.key, projectile.type, projectile.owner, new(projectile.position.X, projectile.position.Y)) { OwnerSessionId = owner };

    private void Publish<T>(T value) where T : struct
    {
        try { events.Publish(value); }
        catch (Exception ex) { logger.Log(OperationsLogLevel.Error, "world-events", ServerText("World event publication failed."), ex); }
    }

    private bool Allows<T>(T value) where T : struct
    {
        try { return events.Allows(value); }
        catch (Exception ex)
        {
            logger.Log(OperationsLogLevel.Error, "world-events", ServerText("World policy evaluation failed."), ex);
            return true;
        }
    }
}
