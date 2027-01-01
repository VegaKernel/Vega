using System.Buffers.Binary;
using System.IO.Compression;
using NUnit.Framework;
using TerraRuntime.Schematics;
using Terraria.DataStructures;
using Terraria.GameContent.Tile_Entities;
using Terraria.ID;
using Vega.Modules.Scenes;
using Vega.Terraria.Worlds;

namespace Vega.Runtime.Tests.Worlds;

[TestFixture, NonParallelizable]
public sealed class WorldEditClipboardTests
{
    [Test]
    public void ConvertsPortableEntitiesToLiveSectionWithoutRegisteringThem()
    {
        var oldManager = TileEntity.manager;
        byte oldJar = TEDeadCellsDisplayJar.EntityTypeID, oldKite = TEKiteAnchor._myEntityID, oldCritter = TECritterAnchor._myEntityID;
        try
        {
            TEDeadCellsDisplayJar.EntityTypeID = 0; TEKiteAnchor._myEntityID = 1; TECritterAnchor._myEntityID = 2;
            TileEntity.manager = NativeTestAccess.CreateEntityManager(3, new() {
                [0] = new TEDeadCellsDisplayJar(), [1] = new TEKiteAnchor(), [2] = new TECritterAnchor() });
            SchematicTile Tile(ushort type, short y = 0) => new(type, 0, 0, y, SchematicTileFlags.Active, 0, 0, 0, 0, 0);
            var doc = new SchematicDocument { ContentVersion = global::Terraria.Main.curRelease, Width = 3, Height = 2,
                Tiles = [Tile(TileID.DeadCellsDisplayJar), Tile(TileID.KiteAnchor), Tile(TileID.CritterAnchor), Tile(TileID.DeadCellsDisplayJar, 18), default, default],
                TileEntities = [new SchematicDisplayJar(0,0,default), new SchematicLeashAnchor(1,0,true,ItemID.KiteBunny), new SchematicLeashAnchor(2,0,false,0)] };
            int registered = TileEntity.ByID.Count;
            var image = TerrariaSchematicCapture.CreateSection(doc, SchematicSceneProjection.CreateMaterialization(doc, 0, 0).Tiles);
            Assert.That(image.Objects.Count, Is.EqualTo(3));
            foreach (var entry in image.Objects)
            {
                var type = image.Tiles[entry.Bounds.X, entry.Bounds.Y].TileType;
                Assert.That(TerrariaObjectRegistration.Decode(entry.Registration, entry.Bounds, type, null).Encode(), Is.EqualTo(entry.Registration));
            }
            Assert.That(TileEntity.ByID.Count, Is.EqualTo(registered));
        }
        finally
        {
            TileEntity.manager = oldManager;
            TEDeadCellsDisplayJar.EntityTypeID = oldJar; TEKiteAnchor._myEntityID = oldKite; TECritterAnchor._myEntityID = oldCritter;
        }
    }

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, false)]
    public void ImportsUnversionedWorldEdit(bool compressedHeader, bool byteWalls)
    {
        using var data = new MemoryStream();
        static void Header(BinaryWriter w)
        {
            w.Write(120); w.Write(51); w.Write(2); w.Write(1);
        }
        using var header = new BinaryWriter(data, System.Text.Encoding.UTF8, true);
        if (!compressedHeader) Header(header);
        using (var w = new BinaryWriter(new GZipStream(data, CompressionLevel.Fastest, true)))
        {
            if (compressedHeader) Header(w);
            for (int i = 0; i < 2; i++)
            {
                w.Write((ushort)0x20); w.Write((byte)0); w.Write((byte)0);
                w.Write(TileID.Stone);
                if (byteWalls) w.Write((byte)(10 + i));
                else w.Write((ushort)(300 + i));
                w.Write((byte)0);
            }
            w.Write(1); w.Write(0); w.Write(0); w.Write("legacy");
            w.Write(0); w.Write(0);
        }
        var imported = WorldEditClipboardReader.Read(data.ToArray(), default);
        var saved = SchematicBinary.Deserialize(SchematicBinary.Serialize(imported));
        Assert.That((saved.Width, saved.Height), Is.EqualTo((2, 1)));
        Assert.That(saved.Tiles[1].Type, Is.EqualTo(TileID.Stone));
        Assert.That(saved.Tiles[1].Wall, Is.EqualTo(byteWalls ? 11 : 301));
        Assert.That(saved.Signs.Single(), Is.EqualTo(new SchematicSign(0, 0, "legacy")));
    }

    [TestCase(3)]
    [TestCase(4)]
    public async Task ReadsLegacyColumnOrderAndRegisteredObjects(int version)
    {
        using var data = new MemoryStream();
        using var header = new BinaryWriter(data, System.Text.Encoding.UTF8, true);
        foreach (int value in new[]{ version, 0, 120, 100, 5, 2 }) header.Write(value);
        using (var w = new BinaryWriter(new GZipStream(data, CompressionLevel.Fastest, true)))
        {
            for (int x = 0; x < 5; x++)
            for (int y = 0; y < 2; y++)
            {
                w.Write((ushort)(x == 0 && y == 0 ? 0x1420 : 0)); w.Write((byte)0); w.Write((byte)0); w.Write((byte)0);
                if (x == 0 && y == 0) w.Write(TileID.Stone);
                w.Write((ushort)(x + 10 * y)); w.Write((byte)0);
            }
            w.Write(1); w.Write(3); w.Write(0); w.Write("clipboard sign");
            w.Write(1); w.Write(0); w.Write(0);
            if (version == 4) w.Write(80);
            w.Write(1); w.Write(8); w.Write(3); w.Write((byte)0);
            for (int index = 0; index < 8; index++) w.Write(0);
            w.Write(1); w.Write(1); w.Write(0); w.Write(8); w.Write(1); w.Write((byte)0);
            w.Write(1); w.Write(2); w.Write(0); w.Write(0);
            w.Write(1); w.Write(4); w.Write(0); w.Write(0);
        }
        var bytes = data.ToArray();
        var doc = WorldEditClipboardReader.Read(bytes, default);
        Assert.That(doc.Tiles[0].Shape, Is.EqualTo(1), "Half blocks override stale slope bits in old files.");
        Assert.That(doc.Tiles[8].Wall, Is.EqualTo(13));
        Assert.That(doc.Signs.Single().Text, Is.EqualTo("clipboard sign"));
        Assert.That(doc.Chests.Single().Capacity, Is.EqualTo(version == 4 ? 80 : 40));
        Assert.That(doc.Chests.Single().Items.Single().Stack, Is.EqualTo(3));
        Assert.That(doc.TileEntities, Is.EqualTo(new SchematicTileEntity[] {
            new SchematicDisplayJar(1,0,new(8,1)), new SchematicLeashAnchor(2,0,true,0), new SchematicLeashAnchor(4,0,false,0) }));
        var encoded = SchematicBinary.Serialize(doc);
        var service = new SchematicSnapshotService(Vega.Contracts.Worlds.WorldId.Primary, null!, null!, readWorldEdit: WorldEditClipboardReader.Read);
        await Assert.CatchAsync<OperationCanceledException>(async () => await service.ImportWorldEditAsync(bytes, new(true)));
        Assert.That(await service.ImportWorldEditAsync(bytes), Is.EqualTo(encoded));
        Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(encoded.AsSpan(4)), Is.EqualTo(3));
        Assert.That(SchematicBinary.Deserialize(encoded).TileEntities, Is.EqualTo(doc.TileEntities));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), int.MaxValue);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await service.ImportWorldEditAsync(bytes));
        Assert.Throws<InvalidDataException>(() => WorldEditClipboardReader.Read(bytes, default));
    }
}
