using Multiplicity.Packets;
using NUnit.Framework;
using Vega.Contracts.Networking;
using Vega.Contracts.Worlds;
using Vega.Regions;

namespace Vega.Runtime.Tests;

public sealed partial class RegionBuildAuthorizationPolicyTests
{
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void LobbyUseRespectsRegionsWithoutGrantingBuildOrBypass(bool publicUse, bool canBuild)
    {
        var region = Region() with { Flags = new Dictionary<string, bool> { ["protected"] = true, ["use"] = publicUse } };
        var authorization = new FakeAuthorization([], canBuild);
        var protection = new WorldBuildProtection(() => new(GlobalDisabled: true), _ => Assert.Fail(),
            WorldId.Primary, authorization, () => null);
        var policy = new RegionBuildAuthorizationPolicy(new FakeRegions(region), new FakeDirectory(), authorization,
            worldInteractions: new FakeWorldInteractions(new(12, 14)), worldProtection: protection);
        var expected = publicUse ? PacketDecisionKind.Allow : PacketDecisionKind.Reject;
        Assert.That(Process(policy, new ChestGetContents { TileX = 12, TileY = 14 }).Kind, Is.EqualTo(expected));
        Assert.That(Process(policy, new ChestOpen { ChestId = 3, ChestX = 12, ChestY = 14 }).Kind, Is.EqualTo(expected));
        Assert.That(Process(policy, new ChestItem { ChestId = 3, ItemSlot = 1, ItemNetId = 1 }).Kind, Is.EqualTo(expected));
        Assert.That(Process(policy, new HitSwitch { X = 12, Y = 14 }).Kind, Is.EqualTo(expected));
        Assert.That(Process(policy, new Tile { Action = TileAction.KillTile, TileX = 12, TileY = 14 }).Reason,
            Is.EqualTo(canBuild ? "packet.build.disabled" : "packet.build.permission"));
    }
}
