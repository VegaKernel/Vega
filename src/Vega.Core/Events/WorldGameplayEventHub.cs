using static Vega.Contracts.Localization.VegaText;
using System.Collections.Concurrent;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.Core.Events;

/// <summary>Per-world typed notification hub. Registration mutations never hold a lock during callbacks.</summary>
public sealed class WorldGameplayEventHub : IWorldGameplayEvents
{
    private readonly ConcurrentDictionary<Type, object> slots = new();
    // These fixed event types are consulted by the native packet hooks on every
    // received frame, including worlds without any plugins. Resolve their slots
    // directly; all other event types still use the existing world-local table.
    private readonly EventSlot<InboundPacketRate> inboundRates = new();
    private readonly EventSlot<WorldBroadcast> broadcasts = new();
    private readonly EventSlot<PlayerTileChangesCommittedEvent> committedTiles = new();
    private readonly EventSlot<FallingBlockLandedEvent> fallingBlocks = new();
    private readonly EventSlot<InboundPacketFrame>?[] inboundPolicies = new EventSlot<InboundPacketFrame>[256];
    private Func<WorldId, NpcScalingCount>? npcScaling;
    private Func<PlayerSnapshot, SceneBounds?, bool>? pylonPolicy;
    private Func<PlayerSnapshot, SceneBounds, IceRodEffect>? rodPolicy;
    public Func<PlayerSnapshot, SceneBounds, IceRodEffect>? IceRodPolicy => Volatile.Read(ref rodPolicy);

    public IDisposable RegisterIceRod(Func<PlayerSnapshot, SceneBounds, IceRodEffect> policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (Interlocked.CompareExchange(ref rodPolicy, policy, null) is not null)
            throw new InvalidOperationException(GetText("An Ice Rod policy is already active."));
        return new RodRegistration(this, policy);
    }

    private sealed class RodRegistration(WorldGameplayEventHub owner, Func<PlayerSnapshot, SceneBounds, IceRodEffect> policy) : IDisposable
    {
        public void Dispose() => Interlocked.CompareExchange(ref owner.rodPolicy, null, policy);
    }
    private Func<PlayerHitRequest, PlayerHitAdjustment>? hitPolicy;
    public Func<PlayerHitRequest, PlayerHitAdjustment>? PlayerHitPolicy => Volatile.Read(ref hitPolicy);

    public IDisposable RegisterPlayerHitPolicy(Func<PlayerHitRequest, PlayerHitAdjustment> policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (Interlocked.CompareExchange(ref hitPolicy, policy, null) is not null)
            throw new InvalidOperationException(GetText("Another plugin already adjusts player hits."));
        return new HitRegistration(this, policy);
    }

    private sealed class HitRegistration(WorldGameplayEventHub owner, Func<PlayerHitRequest, PlayerHitAdjustment> policy) : IDisposable
    {
        public void Dispose() => Interlocked.CompareExchange(ref owner.hitPolicy, null, policy);
    }
    private int sharedChestUsers;

    public bool SharedChestLootEnabled => Volatile.Read(ref sharedChestUsers) > 0;

    public Func<PlayerSnapshot, SceneBounds?, bool>? AdditionalPylonPolicy => Volatile.Read(ref pylonPolicy);

    public IDisposable RegisterAdditionalPylons(Func<PlayerSnapshot, SceneBounds?, bool> policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (Interlocked.CompareExchange(ref pylonPolicy, policy, null) is not null)
            throw new InvalidOperationException(GetText("A placement policy for additional pylons is already active."));
        return new PylonRegistration(this, policy);
    }

    private sealed class PylonRegistration(WorldGameplayEventHub owner, Func<PlayerSnapshot, SceneBounds?, bool> policy) : IDisposable
    {
        public void Dispose() => Interlocked.CompareExchange(ref owner.pylonPolicy, null, policy);
    }

    public IDisposable EnableSharedChestLoot()
    {
        Interlocked.Increment(ref sharedChestUsers);
        return new SharedLootRegistration(this);
    }

    private sealed class SharedLootRegistration(WorldGameplayEventHub hub) : IDisposable
    {
        private WorldGameplayEventHub? owner = hub;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref owner, null) is { } current)
                Interlocked.Decrement(ref current.sharedChestUsers);
        }
    }

    public WorldGameplayEventHub()
    {
        // Generic registration and unregistration operate on the same slots.
        // The common native probes below can use these references directly,
        // without introducing special cases into the generic event path.
        slots[typeof(InboundPacketRate)] = inboundRates;
        slots[typeof(WorldBroadcast)] = broadcasts;
        slots[typeof(PlayerTileChangesCommittedEvent)] = committedTiles;
        slots[typeof(FallingBlockLandedEvent)] = fallingBlocks;
    }

    public IDisposable RegisterNpcScaling(Func<WorldId, NpcScalingCount> provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (Interlocked.CompareExchange(ref npcScaling, provider, null) is not null)
            throw new InvalidOperationException(GetText("Another plugin already supplies the world NPC player count."));
        return new ScalingRegistration(this, provider);
    }

    public int? NpcScalingOverride(WorldId world)
    {
        int? count = Volatile.Read(ref npcScaling)?.Invoke(world).PlayerCount;
        return count is >= 0 and <= 255 ? count : null;
    }

    private sealed class ScalingRegistration(WorldGameplayEventHub owner, Func<WorldId, NpcScalingCount> provider) : IDisposable
    {
        public void Dispose() => Interlocked.CompareExchange(ref owner.npcScaling, null, provider);
    }

    public IDisposable Subscribe<T>(Action<T> handler) where T : struct
    {
        ArgumentNullException.ThrowIfNull(handler);
        return ((EventSlot<T>)slots.GetOrAdd(typeof(T), static _ => new EventSlot<T>())).Subscribe(handler);
    }

    public bool HasSubscribers<T>() where T : struct =>
        slots.TryGetValue(typeof(T), out object? slot) && ((EventSlot<T>)slot).HasSubscribers;

    public void Publish<T>(T value) where T : struct
    {
        if (slots.TryGetValue(typeof(T), out object? slot)) ((EventSlot<T>)slot).Publish(value);
    }

    public IDisposable SubscribePolicy<T>(Func<T, bool> allow) where T : struct
    {
        ArgumentNullException.ThrowIfNull(allow);
        return ((EventSlot<T>)slots.GetOrAdd(typeof(T), static _ => new EventSlot<T>())).SubscribePolicy(allow);
    }

    public bool HasPolicies<T>() where T : struct =>
        slots.TryGetValue(typeof(T), out object? slot) && ((EventSlot<T>)slot).HasPolicies;

    public bool Allows<T>(T value) where T : struct =>
        !slots.TryGetValue(typeof(T), out object? slot) || ((EventSlot<T>)slot).Allows(value);

    public IDisposable SubscribeInboundPolicy(byte packetId, Func<InboundPacketFrame, bool> allow)
    {
        ArgumentNullException.ThrowIfNull(allow);
        var slot = LazyInitializer.EnsureInitialized(ref inboundPolicies[packetId], static () => new EventSlot<InboundPacketFrame>());
        return slot.SubscribePolicy(allow);
    }

    public bool HasInboundPolicies(byte packetId) =>
        inboundRates.HasPolicies || Volatile.Read(ref inboundPolicies[packetId])?.HasPolicies == true;

    public bool AllowsInbound(in InboundPacketFrame frame) =>
        inboundRates.Allows(frame.Rate) && (Volatile.Read(ref inboundPolicies[frame.Rate.PacketId])?.Allows(frame) ?? true);

    public bool AllowsBroadcast(WorldBroadcast message) => broadcasts.Allows(message);

    public bool HasNativeTileObservers() => committedTiles.HasSubscribers || fallingBlocks.HasSubscribers;

    private sealed class EventSlot<T>
    {
        private readonly object sync = new();
        private Action<T>? handlers;
        private Func<T, bool>[] policies = [];
        public bool HasSubscribers => Volatile.Read(ref handlers) is not null;
        public bool HasPolicies => Volatile.Read(ref policies).Length != 0;
        public IDisposable Subscribe(Action<T> handler)
        {
            lock (sync) Volatile.Write(ref handlers, handlers + handler);
            return new Registration(this, handler);
        }
        public void Publish(T value) => Volatile.Read(ref handlers)?.Invoke(value);
        public IDisposable SubscribePolicy(Func<T, bool> allow)
        {
            lock (sync) Volatile.Write(ref policies, [.. policies, allow]);
            return new PolicyRegistration(this, allow);
        }
        public bool Allows(T value)
        {
            foreach (Func<T, bool> allow in Volatile.Read(ref policies)) if (!allow(value)) return false;
            return true;
        }
        private void RemovePolicy(Func<T, bool> allow)
        {
            lock (sync)
            {
                int index = Array.IndexOf(policies, allow);
                if (index >= 0) Volatile.Write(ref policies, [.. policies.AsSpan(0, index), .. policies.AsSpan(index + 1)]);
            }
        }
        private sealed class PolicyRegistration(EventSlot<T> slot, Func<T, bool> allow) : IDisposable
        {
            private EventSlot<T>? owner = slot;
            public void Dispose() => Interlocked.Exchange(ref owner, null)?.RemovePolicy(allow);
        }
        private void Remove(Action<T> handler)
        {
            lock (sync) Volatile.Write(ref handlers, handlers - handler);
        }
        private sealed class Registration(EventSlot<T> slot, Action<T> handler) : IDisposable
        {
            private EventSlot<T>? owner = slot;
            public void Dispose() => Interlocked.Exchange(ref owner, null)?.Remove(handler);
        }
    }
}
