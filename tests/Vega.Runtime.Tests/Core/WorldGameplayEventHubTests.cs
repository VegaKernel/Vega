using NUnit.Framework;
using Vega.Contracts.Networking;
using Vega.Contracts.Worlds;
using Vega.Core.Events;

namespace Vega.Runtime.Tests.Core;

public sealed class WorldGameplayEventHubTests
{
    [Test]
    public void FixedAndGeneralSlotsKeepIdenticalRegistrationAndLifetimeSemantics()
    {
        AssertEventSlot<InboundPacketRate>();
        AssertEventSlot<WorldBroadcast>();
        AssertEventSlot<PlayerTileChangesCommittedEvent>();
        AssertEventSlot<FallingBlockLandedEvent>();
        AssertEventSlot<NpcKilledEvent>();
    }

    [Test]
    public void SharedLootRequiresALiveRegistrationInTheSameWorld()
    {
        var world = new WorldGameplayEventHub();
        var other = new WorldGameplayEventHub();
        using var first = world.EnableSharedChestLoot();
        using var second = world.EnableSharedChestLoot();
        first.Dispose();
        first.Dispose();
        Assert.That(other.SharedChestLootEnabled, Is.False);
        Assert.That(world.SharedChestLootEnabled, Is.True);
        second.Dispose();
        Assert.That(world.SharedChestLootEnabled, Is.False);
    }

    private static void AssertEventSlot<T>() where T : struct
    {
        var world = new WorldGameplayEventHub();
        var other = new WorldGameplayEventHub();
        List<int> observed = [];
        T value = default;
        Assert.That(world.HasSubscribers<T>(), Is.False);
        Assert.That(world.HasPolicies<T>(), Is.False);
        Assert.That(world.Allows(value), Is.True);

        using var first = world.Subscribe<T>(_ => observed.Add(1));
        using var second = world.Subscribe<T>(_ => observed.Add(2));
        Assert.That(world.HasSubscribers<T>(), Is.True);
        Assert.That(other.HasSubscribers<T>(), Is.False);
        other.Publish(value);
        world.Publish(value);
        Assert.That(observed, Is.EqualTo(new[] { 1, 2 }));
        first.Dispose();
        world.Publish(value);
        Assert.That(observed, Is.EqualTo(new[] { 1, 2, 2 }));
        first.Dispose();
        second.Dispose();
        Assert.That(world.HasSubscribers<T>(), Is.False);

        observed.Clear();
        using var veto = world.SubscribePolicy<T>(_ => { observed.Add(1); return false; });
        using var allow = world.SubscribePolicy<T>(_ => { observed.Add(2); return true; });
        Assert.That(world.HasPolicies<T>(), Is.True);
        Assert.That(other.HasPolicies<T>(), Is.False);
        Assert.That(other.Allows(value), Is.True);
        Assert.That(world.Allows(value), Is.False);
        Assert.That(observed, Is.EqualTo(new[] { 1 }));
        veto.Dispose();
        Assert.That(world.Allows(value), Is.True);
        Assert.That(observed, Is.EqualTo(new[] { 1, 2 }));
        allow.Dispose();
        Assert.That(world.HasPolicies<T>(), Is.False);
    }

    [Test]
    public void FixedSlotRegistrationMutationDoesNotChangeAnExecutingPolicySnapshot()
    {
        var world = new WorldGameplayEventHub();
        List<int> observed = [];
        IDisposable? following = null;
        using var first = world.SubscribePolicy<InboundPacketRate>(_ =>
        {
            observed.Add(1);
            following?.Dispose();
            return true;
        });
        following = world.SubscribePolicy<InboundPacketRate>(_ =>
        {
            observed.Add(2);
            return true;
        });
        using var specific = world.SubscribeInboundPolicy(13, _ =>
        {
            observed.Add(3);
            return true;
        });
        var rate = new InboundPacketRate(new(0), 13, 1, 1);
        Assert.That(world.AllowsInbound(new(rate, 16)), Is.True);
        Assert.That(observed, Is.EqualTo(new[] { 1, 2, 3 }));
        observed.Clear();
        Assert.That(world.AllowsInbound(new(rate, 16)), Is.True);
        Assert.That(observed, Is.EqualTo(new[] { 1, 3 }));
    }

    [Test]
    public void NativeTileGateReflectsBothWorldLocalRegistrationsAndTheirDisposal()
    {
        IWorldGameplayEvents world = new WorldGameplayEventHub();
        IWorldGameplayEvents other = new WorldGameplayEventHub();
        Assert.That(world.HasNativeTileObservers(), Is.False);
        using var committed = world.Subscribe<PlayerTileChangesCommittedEvent>(_ => { });
        Assert.That(world.HasNativeTileObservers(), Is.True);
        using var falling = world.Subscribe<FallingBlockLandedEvent>(_ => { });
        Assert.That(other.HasNativeTileObservers(), Is.False);
        committed.Dispose();
        Assert.That(world.HasNativeTileObservers(), Is.True);
        falling.Dispose();
        Assert.That(world.HasNativeTileObservers(), Is.False);
    }
}
