using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Worlds;
using Vega.Contracts.Players;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope
{
    private sealed class PluginWorldEvents(HotModuleRegistrationScope owner, IWorldGameplayEvents? events) : IPluginWorldEventRegistry
    {
        public void ConfigureIceRod(string permission, Func<PlayerSessionId, IceRodEffect> select)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(permission);
            SynchronousCallback.Validate(select);
            if (events is null || owner.worldServices.Tiles is not { } tiles)
                throw new NotSupportedException(GetText("World gameplay events are unavailable in this host."));
            owner.RegisterOwned(() => events.RegisterIceRod((player, area) =>
            {
                if (player.SessionId is not { } session || owner.stopping.IsCancellationRequested ||
                    !owner.Identity.TryHasAuthenticatedPermission(player, permission, out bool allowed) || !allowed)
                    return IceRodEffect.None;
                var check = tiles.CanBuildAsync(player, area, owner.stopping);
                return check.IsCompletedSuccessfully && check.Result
                    ? owner.executionGuard.InvokePolicy("world.ice-rod", select, session) : IceRodEffect.None;
            }));
        }

        public void AllowAdditionalPylons(string permission)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(permission);
            if (events is null || owner.worldServices.Tiles is not { } tiles)
                throw new NotSupportedException(GetText("World gameplay events are unavailable in this host."));
            owner.RegisterOwned(() => events.RegisterAdditionalPylons((player, area) =>
            {
                if (!owner.executionGuard.AcceptsCallbacks || owner.stopping.IsCancellationRequested ||
                    !owner.Identity.TryHasAuthenticatedPermission(player, permission, out bool allowed) || !allowed) return false;
                if (area is null) return true;
                // Both placement packets are processed synchronously on this world's game thread.
                var check = tiles.CanBuildAsync(player, area.Value, owner.stopping);
                return check.IsCompletedSuccessfully && check.Result;
            }));
        }

        public void EnableSharedChestLoot() =>
            owner.RegisterOwned(() => (events ?? throw new NotSupportedException(GetText("World gameplay events are unavailable in this host.")))
                .EnableSharedChestLoot());

        private readonly object selectionSync = new();
        private readonly Dictionary<PlayerId, (PlayerSessionId Session, WorldId World, Action<WorldTilePosition> Callback)> selections = [];
        private bool selectionAttached;

        public bool SelectNextTile(PluginPlayer player, Action<WorldTilePosition> selected)
        {
            ArgumentNullException.ThrowIfNull(player);
            SynchronousCallback.Validate(selected);
            if (events is null || player.SessionId is not { } session || !owner.executionGuard.AcceptsCallbacks ||
                !owner.Players.TryGetSession(player.Id, session, player.WorldId, out _)) return false;
            lock (selectionSync)
            {
                if (!selectionAttached)
                {
                    owner.RegisterOwned(() => events.SubscribePolicy<PlayerTileInteractionEvent>(Select));
                    owner.RegisterOwned(() => events.Subscribe<PlayerTileInteractionEvent>(intent =>
                    {
                        if (intent.BlockedByProtection) Select(intent);
                    }));
                    owner.Players.OnLeft(closed =>
                    {
                        lock (selectionSync)
                            if (selections.TryGetValue(closed.PlayerId, out var pending) && pending.Session == closed.SessionId)
                                selections.Remove(closed.PlayerId);
                    });
                    owner.Resources.OnCleanup(() => { lock (selectionSync) selections.Clear(); });
                    selectionAttached = true;
                }
                selections[player.Id] = (session, player.WorldId, selected);
                return true;
            }
        }

        public bool CancelTileSelection(PluginPlayer player)
        {
            ArgumentNullException.ThrowIfNull(player);
            lock (selectionSync)
                return selections.TryGetValue(player.Id, out var pending) && pending.Session == player.SessionId &&
                    pending.World == player.WorldId && selections.Remove(player.Id);
        }

        private bool Select(PlayerTileInteractionEvent intent)
        {
            if (!owner.executionGuard.AcceptsCallbacks || owner.stopping.IsCancellationRequested ||
                intent.Access != TileInteractionAccess.Build || intent.Start != intent.End ||
                intent.Kind is not (TileInteractionKind.Tile or TileInteractionKind.Wiring)) return true;
            Action<WorldTilePosition> callback;
            lock (selectionSync)
            {
                if (!selections.TryGetValue(intent.PlayerId, out var pending) || pending.Session != intent.SessionId ||
                    pending.World != intent.WorldId) return true;
                selections.Remove(intent.PlayerId);
                callback = pending.Callback;
            }
            if (!owner.Players.TryGetSession(intent.PlayerId, intent.SessionId, intent.WorldId, out var player)) return true;
            // Selection is a deny-only policy: never let an inspection click edit the world,
            // even when the callback fails. Native prediction is refreshed for the exact session.
            _ = player.RefreshTileAsync(intent.Start.X, intent.Start.Y);
            owner.executionGuard.TryInvoke("world.tile.selection", callback, intent.Start);
            return false;
        }
        public void OnTickCompleted(Action<WorldTickCompletedEvent> handler) => Register("world.tick.completed", handler);
        public void OnHardmodeChanged(Action<WorldHardmodeChangedEvent> handler) => Register("world.hardmode.changed", handler);
        public void OnSaveCompleted(Action<WorldSaveCompletedEvent> handler) => Register("world.save.completed", handler);
        public void OnPlayerVitalsChanged(Action<PlayerVitalsChangedEvent> handler) => Register("world.player.vitals.changed", handler);
        public void OnPlayerDeathObserved(Action<PlayerDeathObservedEvent> handler) => Register("world.player.death.observed", handler);
        public void OnPlayerRespawnObserved(Action<PlayerRespawnObservedEvent> handler) => Register("world.player.respawn.observed", handler);
        public void OnPlayerDeathCountersChanged(Action<PlayerDeathCountersChangedEvent> handler) => Register("world.player.death-counters.changed", handler);
        public void OnPlayerPvpChanged(Action<PlayerPvpChangedEvent> handler) => Register("world.player.pvp.changed", handler);
        public void OnPlayerBuffsChanged(Action<PlayerBuffsChangedEvent> handler) => Register("world.player.buffs.changed", handler);
        public void OnPlayerHurtCompleted(Action<PlayerHurtCompletedEvent> handler) => Register("world.player.hurt.completed", handler);
        public void OnBotHurtCompleted(Action<WorldBotHurtCompletedEvent> handler) => Register("world.bot.hurt.completed", handler);
        public void OnTileInteractionRequested(Action<PlayerTileInteractionEvent> handler) => Register("world.tile.requested", handler);
        public void OnPlayerTileChangesCommitted(Action<PlayerTileChangesCommittedEvent> handler) => Register("world.tile.changes.committed", handler);
        public void AllowTileInteraction(Func<PlayerTileInteractionEvent, bool> allow) => RegisterPolicy("world.tile.policy", allow);
        public void AdjustPlayerHits(Func<PlayerHitRequest, PlayerHitAdjustment> adjust)
        {
            ArgumentNullException.ThrowIfNull(adjust);
            if (events is null) throw new NotSupportedException(GetText("World gameplay events are unavailable in this host."));
            owner.RegisterOwned(() => events.RegisterPlayerHitPolicy(hit => owner.stopping.IsCancellationRequested ? default :
                owner.executionGuard.InvokePolicy("world.player.hit.adjust", adjust, hit)));
        }
        public void OnPlayerPvpChangeRequested(Action<PlayerPvpChangeRequestedEvent> handler) => Register("world.player.pvp.requested", handler);
        public void AllowPlayerPvpChange(Func<PlayerPvpChangeRequestedEvent, bool> allow) => RegisterPolicy("world.player.pvp.policy", allow);
        public void ResolveInspectionName(Func<string, string?> resolve)
        {
            SynchronousCallback.Validate(resolve);
            Register<Vega.Contracts.Regions.RegionInspectionLookup>("world.region.lookup", query =>
            {
                if (query.WorldId == owner.worldServices.WorldId && resolve(query.Name) is { } name)
                    query.Match(name);
            });
        }

        public void OnRegionEntered(Action<Vega.Contracts.Regions.RegionEnteredEvent> handler) => Register("world.region.entered", handler);
        public void OnRegionLeft(Action<Vega.Contracts.Regions.RegionLeftEvent> handler) => Register("world.region.left", handler);
        public void OnRegionChanged(Action<Vega.Contracts.Regions.RegionChangedEvent> handler) => Register("world.region.changed", handler);
        public void OnNpcCreating(Action<NpcCreatingEvent> handler) => Register("world.npc.creating", handler);
        public void AllowNpcSpawn(Func<NpcSpawnIntent, bool> allow) => RegisterPolicy("world.npc.spawn.policy", allow);
        public void OnNpcKillCredited(Action<NpcKillCreditedEvent> handler) => Register("world.npc.kill.credited", handler);
        public void SetNpcScalingPlayerCount(Func<WorldId, int?> provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
            if (events is null) throw new NotSupportedException(GetText("World gameplay events are unavailable in this host."));
            Func<WorldId, NpcScalingCount> guarded = world => new(provider(world));
            owner.RegisterOwned(() => events.RegisterNpcScaling(world => owner.stopping.IsCancellationRequested ? default :
                owner.executionGuard.InvokePolicy("world.npc.scaling", guarded, world)));
        }
        public void AllowProjectileSync(Func<ProjectileSyncRequest, bool> allow) => RegisterPolicy("world.projectile.policy", allow);
        public void AllowPlayerStateSync(Func<PlayerStateSyncRequest, bool> allow) => RegisterPolicy("world.player.sync.policy", allow);
        public void AllowPlayerItemChange(Func<PlayerItemChangeRequest, bool> allow) => RegisterPolicy("world.item.policy", allow);
        public void OnNpcKilled(Action<NpcKilledEvent> handler) => Register("world.npc.killed", handler);
        public void OnNpcStrikeCompleted(Action<NpcStrikeCompletedEvent> handler) => Register("world.npc.strike-completed", handler);
        public void OnNpcStrikeCompletedWithSource(Action<NpcStrikeCompletedWithSourceEvent> handler) => Register("world.npc.strike-completed.source", handler);
        public void OnNpcTransforming(Action<NpcTransformingEvent> handler) => Register("world.npc.transforming", handler);
        public void OnNpcLootDropped(Action<NpcLootDroppedEvent> handler) => Register("world.npc.loot", handler);
        public void OnProjectileSynchronized(Action<ProjectileSynchronizedEvent> handler) => Register("world.projectile.sync", handler);
        public void OnProjectileRemoved(Action<ProjectileRemovedEvent> handler) => Register("world.projectile.removed", handler);
        public void OnFallingBlockLanded(Action<FallingBlockLandedEvent> handler) => Register("world.falling-block.landed", handler);
        public void OnNpcActorInteracted(Action<NpcActorInteractedEvent> handler) => Register("world.npc.actor.interacted", handler);
        public void OnNpcActorPurchased(Action<NpcActorPurchasedEvent> handler) => Register("world.npc.actor.purchased", handler);
        public void OnNpcActorDialogueChoice(Action<NpcActorDialogueChoiceEvent> handler) => Register("world.npc.actor.dialogue", handler);
        public void OnNpcActorQuest(Action<NpcActorQuestEvent> handler) => Register("world.npc.actor.quest", handler);
        public void OnNpcActorThink(Action<NpcActorThinkEvent> handler) => Register("world.npc.actor.think", handler);
        public void AllowNpcTransform(Func<NpcTransformingEvent, bool> allow) => RegisterPolicy("world.npc.transform.policy", allow);
        public void AllowNpcLoot(Func<NpcLootCreatingEvent, bool> allow) => RegisterPolicy("world.npc.loot.policy", allow);

        private void RegisterPolicy<T>(string operation, Func<T, bool> allow) where T : struct
        {
            ArgumentNullException.ThrowIfNull(allow);
            if (events is null) throw new NotSupportedException(GetText("World gameplay events are unavailable in this host."));
            owner.RegisterOwned(() => events.SubscribePolicy<T>(value =>
                owner.stopping.IsCancellationRequested || owner.executionGuard.Allows(operation, allow, value)));
        }

        private void Register<T>(string operation, Action<T> handler) where T : struct
        {
            SynchronousCallback.Validate(handler);
            if (events is null) throw new NotSupportedException(GetText("World gameplay events are unavailable in this host."));
            owner.RegisterOwned(() => events.Subscribe<T>(value =>
            {
                if (!owner.stopping.IsCancellationRequested) owner.executionGuard.TryInvoke(operation, handler, value);
            }));
        }
    }
}
