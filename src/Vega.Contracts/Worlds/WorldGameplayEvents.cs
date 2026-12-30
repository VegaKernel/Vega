using Vega.Contracts.Players;
using Vega.Contracts.Networking;
using Vega.Contracts.Scenes;

namespace Vega.Contracts.Worlds;

/// <summary>Bounded effects of a verified Ice Rod impact. The default preserves vanilla behaviour.</summary>
public enum IceRodEffect { None, Boulder, BouncyBoulder, RollingCactus, Explosion }

public enum PlayerItemChangeKind { InventorySlot, NewWorldDrop, ChestSlot }
/// <summary>Validated client intent in an entered world. Slot is the player slot, proposed world item index, or chest slot.</summary>
public readonly record struct PlayerItemChangeRequest(WorldId WorldId, PlayerId PlayerId, PlayerSessionId SessionId,
    PlayerItemChangeKind Kind, int Slot, int ItemType, int Stack, byte Prefix, int? ChestId = null)
{
    /// <summary>Squared distance in tiles from the current player position. Only meaningful for NewWorldDrop.</summary>
    public double DropDistanceSquared { get; init; }
}

/// <summary>Native generation identity, not an optimistic mutation revision.</summary>
public readonly record struct NpcEventSnapshot(WorldId WorldId, int Slot, int Generation, int Type,
    PlayerPosition Position, int Life, bool Friendly, bool Boss);

/// <summary>Observed allocation request, before the native NPC is created; not a successful-spawn notification.</summary>
public readonly record struct NpcCreatingEvent(WorldId WorldId, int Slot, int Generation, int Type, PlayerPosition RequestedPosition);
/// <summary>Native NewNPC request before any slot allocation. Position uses pixels.</summary>
public readonly record struct NpcSpawnIntent(WorldId WorldId, int Type, PlayerPosition RequestedPosition);
/// <summary>Completion of a native world bestiary credit, including its persistent count on either side of the write.</summary>
public readonly record struct NpcKillCreditedEvent(Guid WorldFileId, NpcEventSnapshot Npc, int PreviousCount, int CurrentCount)
{
    public bool IsFirstKill => PreviousCount == 0 && CurrentCount > 0;
}
public readonly record struct NpcScalingCount(int? PlayerCount);
public readonly record struct NpcKilledEvent(NpcEventSnapshot Npc);
/// <summary>Native completed strike with the NPC snapshot after the native finally block.
/// NativeDamage is StrikeNPC's returned damage, not necessarily the exact life decrement (e.g. shared-life NPCs).</summary>
public readonly record struct NpcStrikeCompletedEvent(NpcEventSnapshot Npc, int RequestedDamage, int NativeDamage, bool Critical);
/// <summary>Observed native caller category; not authoritative attack attribution.</summary>
public enum NpcStrikeSourceKind { Unknown, Player, Projectile, Other }

/// <summary>Detached native caller context. PlayerId and SessionId are populated together only for an exact
/// active local player session acting directly. For a projectile, inspect <see cref="ProjectileEventSnapshot.OwnerSessionId"/>.
/// A caller context does not establish who caused, authorized or owns the damage.</summary>
public readonly record struct NpcStrikeSourceSnapshot(NpcStrikeSourceKind Kind, PlayerId? PlayerId = null,
    PlayerSessionId? SessionId = null, ProjectileEventSnapshot? Projectile = null);

public readonly record struct NpcStrikeCompletedWithSourceEvent(NpcStrikeCompletedEvent Strike, NpcStrikeSourceSnapshot Source);
public readonly record struct NpcTransformingEvent(NpcEventSnapshot Npc, int RequestedType);
public readonly record struct NpcLootCreatingEvent(NpcEventSnapshot Npc, int ItemType, int Stack, int Prefix,
    PlayerPosition RequestedPosition);
public readonly record struct NpcLootDroppedEvent(NpcEventSnapshot Npc, int ItemSlot, int ItemType, int Stack, byte Prefix);

/// <summary>Opaque signature of a validated in-world character update, useful for short-lived duplicate detection.
/// InventorySlot is null for PlayerInfo. Never persist signatures or use them for authorization.</summary>
public readonly record struct PlayerStateSyncRequest(WorldId WorldId, PlayerId PlayerId, PlayerSessionId SessionId,
    int? InventorySlot, ulong Fingerprint);

/// <summary>Native projectile classification. MinionSlots is zero for ordinary projectiles.</summary>
public readonly record struct ProjectileTraits(bool IsWireKite, float MinionSlots, bool IsSentry);

/// <summary>Detached projectile state in pixels, with velocity in pixels per tick. Key identifies the network
/// projectile. Owner is a reusable player slot and does not establish the current player's session.</summary>
public readonly record struct WorldProjectileSnapshot(int Key, int Type, int Owner, PlayerPosition Position,
    float VelocityX, float VelocityY, int Damage, float KnockBack, float AI0, float AI1, float AI2, ProjectileTraits Traits)
{
    /// <summary>Native slot in a captured world snapshot. A client request has no assigned slot.</summary>
    public int? Slot { get; init; }
}

/// <summary>Validated projectile creation or update, before native mutation. Only a later synchronization confirms it.</summary>
public readonly record struct ProjectileSyncRequest(WorldId WorldId, PlayerId PlayerId, PlayerSessionId SessionId,
    WorldProjectileSnapshot Projectile, int MaxMinions, int MaxSentries);

/// <summary>Detached native projectile at synchronization, removal or impact. Owner is a reusable player slot.</summary>
public readonly record struct ProjectileEventSnapshot(WorldId WorldId, int Slot, int Key, int Type, int Owner,
    PlayerPosition Position)
{
    /// <summary>
    /// Network player session observed at allocation and confirmed by the first accepted synchronization.
    /// Absent for a replaced or disconnected player, server-spawned effects and unobserved allocations.
    /// The binding identifies the projectile's owner, not the weapon, parent effect or validity of a hit.
    /// </summary>
    public PlayerSessionId? OwnerSessionId { get; init; }
}
public readonly record struct ProjectileSynchronizedEvent(PlayerId Sender, ProjectileEventSnapshot Projectile);
public readonly record struct ProjectileRemovedEvent(PlayerId Sender, ProjectileEventSnapshot Projectile);

/// <summary>Native falling-block placement and optional accompanying change to the supporting cell.
/// SourceInteraction is the accepted native player action in progress at allocation, if its session is still current.</summary>
public readonly record struct FallingBlockLandedEvent(ProjectileEventSnapshot Projectile, Guid? WorldFileId,
    PlayerTileCellChange Landing, PlayerTileCellChange? Support, PlayerTileInteractionEvent? SourceInteraction);

/// <summary>Elapsed native dedicated update work observed at its completion hook, before server pacing sleep.</summary>
public readonly record struct WorldTickCompletedEvent(WorldId WorldId, TimeSpan Duration);

/// <summary>Observed authoritative hardmode transition within the same loaded world, after a completed native tick.</summary>
public readonly record struct WorldHardmodeChangedEvent(WorldId WorldId, Guid? WorldFileId, bool PreviousHardmode, bool Hardmode);

/// <summary>Observed native save result; not a before-save policy or a guarantee of backup completion.
/// FailureType contains only the exception type name when available, never a mutable exception or stack trace.</summary>
public readonly record struct WorldSaveCompletedEvent(WorldId WorldId, bool Succeeded, string? FailureType);

/// <summary>Host-owned event transport; plugins receive only the curated registration facade.</summary>
public interface IWorldGameplayEvents
{
    IDisposable RegisterNpcScaling(Func<WorldId, NpcScalingCount> provider);
    int? NpcScalingOverride(WorldId world);
    /// <summary>The only active adjustment of player hits in this world, or null.</summary>
    Func<PlayerHitRequest, PlayerHitAdjustment>? PlayerHitPolicy { get; }
    IDisposable RegisterPlayerHitPolicy(Func<PlayerHitRequest, PlayerHitAdjustment> policy);
    IDisposable Subscribe<T>(Action<T> handler) where T : struct;
    bool HasSubscribers<T>() where T : struct;
    void Publish<T>(T value) where T : struct;
    IDisposable SubscribePolicy<T>(Func<T, bool> allow) where T : struct;
    bool HasPolicies<T>() where T : struct;
    bool Allows<T>(T value) where T : struct;
    /// <summary>Subscribes a restrictive policy for one inbound message ID in the current world.</summary>
    IDisposable SubscribeInboundPolicy(byte packetId, Func<InboundPacketFrame, bool> allow);
    /// <summary>Checks global ingress policies and then the policies for this message ID. Any veto stops evaluation.</summary>
    bool AllowsInbound(in InboundPacketFrame frame);
    /// <summary>Fast native probe before decoding optional inbound frame metadata.</summary>
    bool HasInboundPolicies(byte packetId);
    /// <summary>Fast native probe for a restrictive broadcast filter.</summary>
    bool AllowsBroadcast(WorldBroadcast message);
    /// <summary>Opt into shared loot for the lifetime of this world-local registration.</summary>
    IDisposable EnableSharedChestLoot();
    bool SharedChestLootEnabled { get; }
    /// <summary>World-local opt-in. Null bounds probe the preview. A placement must also pass all area checks.</summary>
    Func<PlayerSnapshot, SceneBounds?, bool>? AdditionalPylonPolicy { get; }
    IDisposable RegisterAdditionalPylons(Func<PlayerSnapshot, SceneBounds?, bool> policy);
    Func<PlayerSnapshot, SceneBounds, IceRodEffect>? IceRodPolicy { get; }
    IDisposable RegisterIceRod(Func<PlayerSnapshot, SceneBounds, IceRodEffect> policy);
    /// <summary>Native ingress probe: committed tile sampling or falling-block attribution is requested.</summary>
    bool HasNativeTileObservers() => HasSubscribers<PlayerTileChangesCommittedEvent>() || HasSubscribers<FallingBlockLandedEvent>();
}
