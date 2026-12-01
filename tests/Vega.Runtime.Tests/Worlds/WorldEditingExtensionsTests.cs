using NUnit.Framework;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.PluginSdk;

namespace Vega.Runtime.Tests.Worlds;

public sealed class WorldEditingExtensionsTests
{
    [Test]
    public void JournalProjectionDoesNotReplayObjectCellsTwice()
    {
        var world = WorldId.Primary;
        var file = Guid.NewGuid();
        var bounds = new SceneBounds(1, 1, 2, 2);
        var cell = new SceneTile(1, Flags: SceneTileFlags.Active);
        var image = new WorldObjectImage(SceneTileArea.Fill(2, 2, cell), "registration");
        var obj = new WorldObjectEdit(world, file, bounds, image, image with { Registration = null });
        var intent = new PlayerTileInteractionEvent(world, new(1), PlayerSessionId.New(), TileInteractionKind.Tile,
            TileInteractionAccess.Build, new(1,1), new(1,1));
        var outside = new PlayerTileCellChange(new(4, 4), cell, SceneTile.Air);
        var observation = new PlayerTileChangesCommittedEvent(intent, new(0,0,5,5),
            [new(new(1,1), cell, SceneTile.Air), outside]) { WorldFileId = file, ObjectChanges = [obj], ObjectCaptureComplete = true };
        var journal = observation.CreateJournal()!;
        Assert.That(journal.Complete, Is.True);
        Assert.That(journal.Cells.Changes, Is.EqualTo(new[] { outside }));
        Assert.That(journal.Objects.Single(), Is.EqualTo(obj));
        Assert.That((observation with { WorldFileId = null }).CreateJournal(), Is.Null);
        Assert.That((observation with { ObjectChanges = [obj with { WorldFileId = Guid.NewGuid() }] }).CreateJournal()!.Complete, Is.False);
    }
}
