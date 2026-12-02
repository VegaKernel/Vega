using System.IO.Compression;
using Vega.Contracts.Modules;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.PluginSdk;

namespace Vega.SourceSoA.TestPlugin;

[ApiVersion(1, 0)]
public sealed class SourceSoAFixture : VegaPlugin
{
    public override VegaModuleDescriptor Descriptor { get; } = new("SourceSoAFixture", "1.0.0", ["Vega.PluginSdk"]);

    protected override void Configure()
    {
        Commands.Register("soa-fixture", "fixture.soa", async (command, token) =>
        {
            var source = new SceneBounds(200, 30, 3, 3);
            var destination = new SceneBounds(210, 30, 3, 3);
            var before = await World.Tiles.CaptureAsync(source, token);
            var beforeDestination = await World.Tiles.CaptureAsync(destination, token);
            if (before is null || beforeDestination is null)
                return PluginReply.Error("fixture.capture", "Fixture native snapshot unavailable.");
            var stone = new SceneTile(1, TileColor: 2, Flags: SceneTileFlags.Active | SceneTileFlags.WireRed);
            var fill = SceneTileArea.Fill(3, 3, stone);
            var changed = await World.Tiles.ReplaceAsync(before, fill, token);
            var afterEdit = await World.Tiles.CaptureAsync(source, token);
            if (!changed.IsSuccess || afterEdit is null || !afterEdit.Tiles.Tiles.All(t => t == stone))
                return PluginReply.Error("fixture.edit", $"Fixture native edit did not apply: {changed.Status}");
            if (before.Tiles.Tiles.All(t => t == stone))
                return PluginReply.Error("fixture.identity", "Fixture did not produce a distinct detached before snapshot.");

            var schematic = await World.Schematics.CaptureAsync(source, token);
            if (schematic.Status != WorldSchematicCaptureStatus.Captured || schematic.Data.IsEmpty)
                return PluginReply.Error("fixture.schematic", $"Schematic capture failed: {schematic.Status}");
            var pasted = await World.Schematics.PlaceAsync(schematic.Data, destination.X, destination.Y, token);
            var afterPaste = await World.Tiles.CaptureAsync(destination, token);
            if (pasted.Status != WorldSchematicPlacementStatus.Applied || afterPaste is null ||
                !afterPaste.Tiles.Tiles.All(t => t.TileType == 1 && t.Flags.HasFlag(SceneTileFlags.Active) && t.Flags.HasFlag(SceneTileFlags.WireRed)))
                return PluginReply.Error("fixture.schematic", $"Schematic paste failed: {pasted.Status} {pasted.Error}");

            var clip = await World.Schematics.ReadClipboardAsync(CreateWorldEditClipboard(), token);
            if (clip.Tiles.Width != 1 || clip.Tiles.Height != 1 || clip.Tiles[0, 0].TileType != 1 ||
                !clip.Tiles[0, 0].Flags.HasFlag(SceneTileFlags.WireRed))
                return PluginReply.Error("fixture.clipboard", "Detached WorldEdit clipboard did not decode.");

            using (var overlay = World.FakeProvider.CreateGlobal("fixture overlay", destination,
                       SceneTileArea.Fill(3, 3, new SceneTile(2, Flags: SceneTileFlags.Active))))
            {
                overlay.Draw();
                var canonical = await World.Tiles.CaptureAsync(destination, token);
                if (canonical is null || !canonical.Tiles.Tiles.SequenceEqual(afterPaste.Tiles.Tiles))
                    return PluginReply.Error("fixture.overlay", "FakeProvider must not modify canonical storage.");
            }

            var undo = await World.Tiles.UndoAsync(changed, token);
            var restored = await World.Tiles.CaptureAsync(source, token);
            if (!undo.IsSuccess || restored is null || !restored.Tiles.Tiles.SequenceEqual(before.Tiles.Tiles))
                return PluginReply.Error("fixture.undo", "Native tile undo failed.");
            var restoreDestination = await World.Tiles.ReplaceAsync(afterPaste, beforeDestination.Tiles, token);
            if (!restoreDestination.IsSuccess)
                return PluginReply.Error("fixture.restore", $"Native destination restore failed: {restoreDestination.Status}");
            return PluginReply.Success("SOA_FIXTURE_PASS");
        });
    }

    private static byte[] CreateWorldEditClipboard()
    {
        using var output = new MemoryStream();
        using (var header = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            header.Write(4); header.Write(0); header.Write(0); header.Write(0); header.Write(1); header.Write(1);
        }
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new BinaryWriter(gzip))
        {
            writer.Write((ushort)0xA0); // native active + red wire
            writer.Write((byte)0); writer.Write((byte)0); writer.Write((byte)0);
            writer.Write((ushort)1); // ordinary stone, no frame data
            writer.Write((ushort)0); // wall
            writer.Write((byte)0); // liquid
        }
        return output.ToArray();
    }
}
