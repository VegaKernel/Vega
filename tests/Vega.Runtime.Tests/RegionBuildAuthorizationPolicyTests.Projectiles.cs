using Multiplicity.Packets;
using NUnit.Framework;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Core.Events;
using Vega.Core.Modules;
using Vega.Operations.Logging;
using Vega.PluginSdk;
using Vega.Regions;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Vega.Terraria.Worlds;

namespace Vega.Runtime.Tests;

public sealed partial class RegionBuildAuthorizationPolicyTests
{
    [Test]
    public void PacketGuardPoliciesAreScopedAndReceiveOnlyCurrentWorldState()
    {
        var source = new PlayerSnapshot(new(4), "Editor", false, 100, 100, 20, 20, new(160, 160), false, 0)
        {
            SessionId = PlayerSessionId.New(),
            Connection = new(new(4), null, null, ConnectionForwardingProvenance.Direct, ClientPlatformInfo.Unknown, null, ConnectionLoginPhase.FullyConnected)
        };
        var events = new WorldGameplayEventHub();
        int classified = 0;
        PlayerGameplayIntentPolicy Policy(WorldId world) => new(new FakeDirectory(source),
            new FakeWorldInteractions(new(10, 10)), events, new TilePolicyThread(), world,
            p => new(p.Position, p.IsHostile, p.Team, 3, 2), new TilePolicyLogger(),
            projectileDefaults: type => { classified++; return new(false, 0.5f, false); });
        var policy = Policy(WorldId.Primary);
        var shot = new ProjectileNew { Key = new(4, 8, 1), Type = 5, VelocityX = 12 };
        Assert.That(Process(policy, shot).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(classified, Is.Zero);
        ProjectileSyncRequest request = default;
        using (events.SubscribePolicy<ProjectileSyncRequest>(candidate => { request = candidate; return false; }))
        {
            Assert.That(Process(Policy(new("other")), shot).Kind, Is.EqualTo(PacketDecisionKind.Reject));
            Assert.That(classified, Is.Zero);
            Assert.That(Process(policy, shot).Reason, Is.EqualTo("packet.projectile_policy.denied"));
            Assert.That(request.SessionId, Is.EqualTo(source.SessionId));
            Assert.That(request.Projectile.Type, Is.EqualTo(5));
            Assert.That(request.Projectile.VelocityX, Is.EqualTo(12));
            Assert.That(request.Projectile.Traits.MinionSlots, Is.EqualTo(0.5f));
            Assert.That(request.MaxMinions, Is.EqualTo(3));
        }
        Assert.That(Process(policy, shot).Kind, Is.EqualTo(PacketDecisionKind.Allow));
        Assert.That(classified, Is.EqualTo(1));

        var inventory = new PlayerSlot { PlayerId = 4, SlotId = 3, ItemNetId = 8, Stack = 1 };
        var history = new List<PlayerStateSyncRequest>();
        using (events.SubscribePolicy<PlayerStateSyncRequest>(s => { history.Add(s); return false; }))
        {
            Assert.That(Process(policy, inventory).Kind, Is.EqualTo(PacketDecisionKind.Handled));
            Process(policy, inventory);
            inventory.Stack = 2;
            Process(policy, inventory);
            Process(policy, new PlayerInfo { PlayerId = 4, Name = "Editor" });
        }
        Assert.That(history.Count, Is.EqualTo(4));
        Assert.That(history[0].InventorySlot, Is.EqualTo(3));
        Assert.That(history[0].Fingerprint, Is.EqualTo(history[1].Fingerprint));
        Assert.That(history[1].Fingerprint, Is.Not.EqualTo(history[2].Fingerprint));
        Assert.That(history[3].InventorySlot, Is.Null);
        Assert.That(Process(policy, inventory).Kind, Is.EqualTo(PacketDecisionKind.Allow));
    }

    [Test]
    public async Task ProjectileAndStatePoliciesRetireWithTheirPlugin()
    {
        var events = new WorldGameplayEventHub();
        await using var plugin = new HotModuleRegistrationScope(
            new(new CommandDispatcher([]), new StructuredOperationsLogger([]))
            {
                World = new(Events: events),
                NativeWorld = VegaPluginRuntimeServices.Empty with { CopyProjectiles = (_, _) => 7 }
            }, new("Fixture.Projectiles", Path.GetTempPath()));
        plugin.World.Events.AllowProjectileSync(_ => false);
        plugin.Players.Events.AllowPlayerStateSync(_ => false);
        var api = plugin.World;
        Assert.That(api.CopyProjectiles([]), Is.EqualTo(7));
        Assert.That(events.Allows(default(ProjectileSyncRequest)), Is.False);
        Assert.That(events.Allows(default(PlayerStateSyncRequest)), Is.False);
        await plugin.DisposeAsync();
        Assert.That(events.HasPolicies<ProjectileSyncRequest>(), Is.False);
        Assert.That(events.HasPolicies<PlayerStateSyncRequest>(), Is.False);
        Assert.Throws<ObjectDisposedException>(() => api.CopyProjectiles([]));
    }

    [Test, NonParallelizable]
    public void ProjectileSnapshotIsBoundedDetachedAndScoped()
    {
        var old = global::Terraria.Main.projectile;
        try
        {
            var thread = new TilePolicyThread();
            using var players = new TerrariaPlayerBoundary(thread, new TerrariaConnectionMetadataRegistry());
            var service = new TerrariaWorldEntityMaintenance(thread, WorldId.Primary, players);
            var active = new global::Terraria.Projectile { active = true, type = 5, damage = 19 };
            global::Terraria.Main.projectile = [new() { active = false }, active, new() { active = true }];
            var buffer = new WorldProjectileSnapshot[1];
            Assert.Throws<NotSupportedException>(() => service.CopyProjectiles(new("other"), buffer));
            Assert.That(service.CopyProjectiles(WorldId.Primary, buffer), Is.EqualTo(2));
            active.damage++;
            Assert.That(buffer[0].Damage, Is.EqualTo(19));
            Assert.That(buffer[0].Type, Is.EqualTo(5));
        }
        finally { global::Terraria.Main.projectile = old; }
    }
}
