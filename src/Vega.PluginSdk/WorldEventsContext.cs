using Vega.Contracts.Worlds;
using Vega.Contracts.Regions;
using Vega.Contracts.Players;

namespace Vega.PluginSdk;

/// <summary>World-local World notifications and policies, automatically detached on plugin unload.</summary>
public interface IPluginWorldEvents
{
    /// <summary>Runs after native update work on the owning game thread. Keep callbacks short.</summary>
    void OnTickCompleted(Action<WorldTickCompletedEvent> handler);

    /// <summary>Subscribes to changes in the hosted world's hardmode state.</summary>
    void OnHardmodeChanged(Action<WorldHardmodeChangedEvent> handler);

    /// <summary>Read-only native save result, delivered on the owning game thread. Off-thread save notifications use bounded dispatch.</summary>
    void OnSaveCompleted(Action<WorldSaveCompletedEvent> handler);
    /// <summary>Veto a player projectile creation or update on the game thread after the built-in checks.
    /// A veto removes the predicted projectile on the sender. No client buffers are exposed.</summary>
    void AllowProjectileSync(Func<ProjectileSyncRequest, bool> allow);

    /// <summary>Observe newly synchronized projectiles. Use <see cref="ProjectileEventSnapshot.OwnerSessionId"/>
    /// to distinguish a verified network owner from a reused slot.</summary>
    void OnProjectileSynchronized(Action<ProjectileSynchronizedEvent> handler);

    /// <summary>Observe network removals. The original owner's session is present only while still current.</summary>
    void OnProjectileRemoved(Action<ProjectileRemovedEvent> handler);

    /// <summary>Observe completed damage to a server-owned bot with verified native duel attribution when available.</summary>
    void OnBotHurtCompleted(Action<WorldBotHurtCompletedEvent> handler);
}

/// <summary>World-local Player notifications and policies, automatically detached on plugin unload.</summary>
public interface IPluginPlayerEvents
{
    /// <summary>Net life and mana changes at native tick completion; not individual hits or verified heals.</summary>
    void OnPlayerVitalsChanged(Action<PlayerVitalsChangedEvent> handler);

    /// <summary>Observed alive-to-dead transition for the exact session.</summary>
    void OnPlayerDeathObserved(Action<PlayerDeathObservedEvent> handler);

    /// <summary>Observed dead-to-alive transition for the exact session.</summary>
    void OnPlayerRespawnObserved(Action<PlayerRespawnObservedEvent> handler);

    /// <summary>Subscribes to changes in a player's recorded death counters.</summary>
    void OnPlayerDeathCountersChanged(Action<PlayerDeathCountersChangedEvent> handler);

    /// <summary>Subscribes to observed player hostility or team changes.</summary>
    void OnPlayerPvpChanged(Action<PlayerPvpChangedEvent> handler);

    /// <summary>Subscribes to observed changes in a player's active buffs.</summary>
    void OnPlayerBuffsChanged(Action<PlayerBuffsChangedEvent> handler);

    /// <summary>Observe an individual positive native Hurt completion, with explicit caller provenance.</summary>
    void OnPlayerHurtCompleted(Action<PlayerHurtCompletedEvent> handler);

    /// <summary>Observe validated player hostility/team requests, not committed changes.</summary>
    void OnPlayerPvpChangeRequested(Action<PlayerPvpChangeRequestedEvent> handler);

    /// <summary>Additional deny-only restriction on a player's requested hostility or team change.</summary>
    void AllowPlayerPvpChange(Func<PlayerPvpChangeRequestedEvent, bool> allow);

    /// <summary>Restrict in-world PlayerInfo and inventory slot synchronizations after built-in validation.
    /// Does not run on the initial character upload. Runs synchronously on the game thread.</summary>
    void AllowPlayerStateSync(Func<PlayerStateSyncRequest, bool> allow);

    /// <summary>Registers a predicate that may deny a requested player item change.</summary>
    void AllowPlayerItemChange(Func<PlayerItemChangeRequest, bool> allow);
}

/// <summary>World-local Npc notifications and policies, automatically detached on plugin unload.</summary>
public interface IPluginNpcEvents
{
    /// <summary>Subscribes to native NPC creation observations.</summary>
    void OnNpcCreating(Action<NpcCreatingEvent> handler);

    /// <summary>Reject a native spawn before it allocates a slot or broadcasts the NPC.</summary>
    void AllowNpcSpawn(Func<NpcSpawnIntent, bool> allow);

    /// <summary>Only one provider per world. Return 0..255, or null to preserve the native active-player count.</summary>
    void SetNpcScalingPlayerCount(Func<WorldId, int?> provider);

    /// <summary>Native bestiary credited this NPC. Fired only on an actual count change.</summary>
    void OnNpcKillCredited(Action<NpcKillCreditedEvent> handler);

    /// <summary>Subscribes to native NPC death observations.</summary>
    void OnNpcKilled(Action<NpcKilledEvent> handler);

    /// <summary>Observes successful positive native strike returns. No cancellation or damage override is available.</summary>
    void OnNpcStrikeCompleted(Action<NpcStrikeCompletedEvent> handler);

    /// <summary>Observes the same native completion with detached caller context; does not certify attacker identity.</summary>
    void OnNpcStrikeCompletedWithSource(Action<NpcStrikeCompletedWithSourceEvent> handler);

    /// <summary>Subscribes to observations of an NPC about to transform.</summary>
    void OnNpcTransforming(Action<NpcTransformingEvent> handler);

    /// <summary>Subscribes to observations of items dropped as NPC loot.</summary>
    void OnNpcLootDropped(Action<NpcLootDroppedEvent> handler);

    /// <summary>Subscribes to player interactions with plugin-managed NPC actors.</summary>
    void OnNpcActorInteracted(Action<NpcActorInteractedEvent> handler);

    /// <summary>Subscribes to purchases from plugin-managed NPC actors.</summary>
    void OnNpcActorPurchased(Action<NpcActorPurchasedEvent> handler);

    /// <summary>Subscribes to dialogue choices made during NPC actor interactions.</summary>
    void OnNpcActorDialogueChoice(Action<NpcActorDialogueChoiceEvent> handler);

    /// <summary>Subscribes to quest events from plugin-managed NPC actors.</summary>
    void OnNpcActorQuest(Action<NpcActorQuestEvent> handler);

    /// <summary>Subscribes to NPC actor behavior updates.</summary>
    void OnNpcActorThink(Action<NpcActorThinkEvent> handler);

    /// <summary>Return false to prevent the requested native transformation. Faulting callbacks do not veto.</summary>
    void AllowNpcTransform(Func<NpcTransformingEvent, bool> allow);

    /// <summary>Return false to suppress a requested NPC loot drop. Faulting callbacks do not veto.</summary>
    void AllowNpcLoot(Func<NpcLootCreatingEvent, bool> allow);
}

/// <summary>World-local Region notifications and policies, automatically detached on plugin unload.</summary>
public interface IPluginRegionEvents
{
    /// <summary>Resolve a missing /region info or /region tp name in the current world.
    /// Return the exact stored name or null. Conflicting answers are ignored. Never used for edits.</summary>
    void ResolveInspectionName(Func<string, string?> resolve);

    /// <summary>After a player session enters any containing region (not just the top region).</summary>
    void OnRegionEntered(Action<RegionEnteredEvent> handler);

    /// <summary>After a player session leaves a region, including disconnect, deletion and resize.</summary>
    void OnRegionLeft(Action<RegionLeftEvent> handler);

    /// <summary>Committed local region changes, deferred to the game thread. Re-read on revision conflict.</summary>
    void OnRegionChanged(Action<RegionChangedEvent> handler);
}

/// <summary>World-local Tile notifications and policies, automatically detached on plugin unload.</summary>
public interface IPluginTileEvents
{
    /// <summary>Allows authenticated holders of the named permission to place additional pylons of a type
    /// in this world. The host rechecks build rights and item restrictions. Ends on plugin unload.</summary>
    void AllowAdditionalPylons(string permission);

    /// <summary>Choose an effect for authenticated Ice Rod users with the named permission. The host checks
    /// the session, item, projectile, build area and cooldown. Return None to preserve ordinary ice placement.</summary>
    void ConfigureIceRod(string permission, Func<PlayerSessionId, IceRodEffect> select);

    /// <summary>Observe an interaction attempt. BlockedByProtection marks rejected tile clicks and wire selections. Use OnPlayerTileChangesCommitted to track edits.</summary>
    void OnTileInteractionRequested(Action<PlayerTileInteractionEvent> handler);

    /// <summary>Detached actual changed tile cells within the observed native interaction bounds; not a complete world-edit journal.</summary>
    void OnPlayerTileChangesCommitted(Action<PlayerTileChangesCommittedEvent> handler);

    /// <summary>Restrict an action after built-in checks. For nearby chests, Details.Action is
    /// CraftFromChest, QuickStack or SmartStack. Returning false excludes that chest only.
    /// Returning true cannot override a built-in restriction.</summary>
    void AllowTileInteraction(Func<PlayerTileInteractionEvent, bool> allow);
    /// <summary>Return false to omit the missing build permission warning for a tile click used as
    /// game input. Does not grant access, cancel the resync or suppress region warnings.</summary>
    void AllowBuildPermissionWarning(Func<BuildPermissionWarning, bool> allow);

    /// <summary>Consumes the next validated single-tile build interaction from this exact session, refreshes the predicted cell and invokes the callback on the game thread. Replaces an earlier selection owned by this plugin; cleared on disconnect or unload.</summary>
    bool SelectNextTile(PluginPlayer player, Action<WorldTilePosition> selected);

    /// <summary>Cancels this plugin's pending selection for the observed session.</summary>
    bool CancelTileSelection(PluginPlayer player);





    /// <summary>Observed falling-block placements, including natural falls. Source is present only while the
    /// player session observed at native projectile creation is still current.</summary>
    void OnFallingBlockLanded(Action<FallingBlockLandedEvent> handler);

    /// <summary>Observes actual cells removed or placed by native projectiles. Check OwnerSessionId before attributing an edit.</summary>
    void OnProjectileTerrainChanged(Action<ProjectileTerrainChangedEvent> handler);
}

internal interface IPluginWorldEventRegistry : IPluginWorldEvents, IPluginPlayerEvents, IPluginNpcEvents, IPluginRegionEvents, IPluginTileEvents
{
    void EnableSharedChestLoot();
}
