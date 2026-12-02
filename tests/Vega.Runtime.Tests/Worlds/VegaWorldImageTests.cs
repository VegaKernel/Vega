using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;
using Vega.Operations;
using Vega.Operations.Logging;
using Vega.Terraria.Worlds;
using TileGrid = Terraria.TileMap;

namespace Vega.Runtime.Tests.Worlds;

[TestFixture]
public sealed class VegaWorldImageTests
{
    [Test]
    public void WorldImageDefaultsOnAndCanBeDisabledBeforeNativeLaunch()
    {
        WorldImageOptions defaults = WorldImageOptionsParser.Parse(["-world", "world.wld"]);
        WorldImageOptions disabled = WorldImageOptionsParser.Parse(
            ["-world", "world.wld", "--vega-world-image=off"]);

        Assert.Multiple(() =>
        {
            Assert.That(defaults.Enabled, Is.True);
            Assert.That(disabled.Enabled, Is.False);
            Assert.That(disabled.DirectImageRequested, Is.False);
            Assert.That(disabled.ServerArguments, Is.EqualTo(new[] { "-world", "world.wld" }));
        });
    }

    [Test]
    public void DirectWorldImageSelectionEnablesCacheAndPreservesWldAsSaveTarget()
    {
        WorldImageOptions options = WorldImageOptionsParser.Parse(
            ["-world", "world.vworld", "-port", "7777"]);

        Assert.Multiple(() =>
        {
            Assert.That(options.Enabled, Is.True);
            Assert.That(options.DirectImageRequested, Is.True);
            Assert.That(
                options.ServerArguments,
                Is.EqualTo(new[] { "-world", "world.wld", "-port", "7777" }));
        });
    }

    [Test]
    public void DirectWorldImageSelectionCannotBeCombinedWithDisabledCache()
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() =>
            WorldImageOptionsParser.Parse(
                ["-world=world.vworld", "--vega-world-image=off"]))!;

        Assert.That(error.Message, Does.Contain("cannot be selected"));
    }

    [Test]
    public void BuildProducesValidatedSectionedImage()
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = Path.Combine(directory.Path, "world.wld");
        string imagePath = Path.Combine(directory.Path, "world.vworld");
        File.WriteAllBytes(sourcePath, CreateWorld(maxTilesX: 4, maxTilesY: 5));

        // Terraria's world-list reader holds this read/write handle while it inspects the header.
        WorldImageBuildResult result;
        using (var menuReader = new FileStream(sourcePath, FileMode.Open))
        {
            result = VegaWorldImageCompiler.Build(sourcePath, imagePath);
        }
        WorldImageValidationResult validation = VegaWorldImageReader.Validate(sourcePath, imagePath);

        Assert.Multiple(() =>
        {
            Assert.That(validation.IsValid, Is.True, validation.Reason);
            Assert.That(validation.Manifest?.SchemaVersion, Is.EqualTo(VegaWorldImageFormat.SchemaVersion));
            Assert.That(validation.Manifest?.MaxTilesX, Is.EqualTo(4));
            Assert.That(validation.Manifest?.MaxTilesY, Is.EqualTo(5));
            Assert.That(validation.Manifest?.SourceWorld.Offset, Is.Zero);
            Assert.That(validation.Manifest?.TileRuns.Offset, Is.EqualTo(result.SourceBytes));
            Assert.That(validation.Manifest?.TileRuns.Length, Is.EqualTo(80));
            Assert.That(validation.Manifest?.LiquidState.Length, Is.Zero);
            Assert.That(validation.Manifest?.SnapshotFlags, Is.EqualTo(WorldImageSnapshotFlags.None));
            Assert.That(result.ImageBytes, Is.GreaterThan(result.SourceBytes));
            Assert.That(File.ReadAllBytes(imagePath).AsSpan(0, (int)result.SourceBytes).ToArray(),
                Is.EqualTo(File.ReadAllBytes(sourcePath)));
        });
    }

    [Test]
    [NonParallelizable]
    public async Task NativeSnapshotEncodesDetachedRunsOnWorkerAndPreservesExactLegacyBytes()
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = Path.Combine(directory.Path, "snapshot.wld");
        File.WriteAllBytes(sourcePath, [1, 2, 3]);
        var oldTiles = global::Terraria.Main.tile;
        int oldX = global::Terraria.Main.maxTilesX, oldY = global::Terraria.Main.maxTilesY;
        int oldLiquid = global::Terraria.Liquid.numLiquid, oldBuffer = global::Terraria.LiquidBuffer.numLiquidBuffer;
        try
        {
            const int width = 3, height = 5;
            var native = NativeTileTestGrid.Create(width, height);
            NativeTileTestGrid.Set(native);
            global::Terraria.Main.maxTilesX = width;
            global::Terraria.Main.maxTilesY = height;
            global::Terraria.Liquid.numLiquid = global::Terraria.LiquidBuffer.numLiquidBuffer = 0;
            for (int x = 0; x < width; x++)
                for (int y = 0; y < height; y++)
                {
                    native[x, y].type = (ushort)(x + (y < 3 ? 1 : 2));
                    native[x, y].wall = 4;
                }
            using var expected = new MemoryStream();
            using (var writer = new BinaryWriter(expected, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(1); writer.Write(0); writer.Write(width); writer.Write(width * 2);
                for (int x = 0; x < width; x++)
                {
                    WriteRun(native[x, 0], 2); WriteRun(native[x, 3], 1);
                }
                void WriteRun(global::Terraria.Tile tile, ushort run)
                {
                    writer.Write(tile.type); writer.Write(tile.wall); writer.Write(tile.liquid); writer.Write(tile.sTileHeader);
                    writer.Write(tile.bTileHeader); writer.Write(tile.bTileHeader2); writer.Write(tile.bTileHeader3);
                    writer.Write(tile.frameX); writer.Write(tile.frameY); writer.Write(run);
                }
            }
            var snapshot = WorldImageRuntimeSnapshot.Capture(sourcePath);
            Assert.That(snapshot.TileRuns, Is.Empty, "Live capture must not materialize the binary section on the world thread.");
            Assert.That(snapshot.TileBytes, Is.EqualTo(expected.Length));
            for (int x = 0; x < width; x++) for (int y = 0; y < height; y++) native[x, y].type = 99;
            byte[] actual = await Task.Run(() =>
            {
                using var output = new MemoryStream(); snapshot.WriteTileRuns(output); return output.ToArray();
            });
            Assert.That(actual, Is.EqualTo(expected.ToArray()));
        }
        finally
        {
            NativeTileTestGrid.Set(oldTiles);
            global::Terraria.Main.maxTilesX = oldX;
            global::Terraria.Main.maxTilesY = oldY;
            global::Terraria.Liquid.numLiquid = oldLiquid;
            global::Terraria.LiquidBuffer.numLiquidBuffer = oldBuffer;
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RuntimeSnapshotPublishesLiquidStateBoundToCanonicalSource(bool native329)
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = Path.Combine(directory.Path, "world.wld");
        string imagePath = Path.Combine(directory.Path, "world.vworld");
        File.WriteAllBytes(sourcePath, CreateWorld(maxTilesX: 4, maxTilesY: 5));
        VegaWorldImageCompiler.Build(sourcePath, imagePath);
        VegaWorldImageManifest fileManifest =
            VegaWorldImageReader.Validate(sourcePath, imagePath).Manifest!;
        byte[] imageBytes = File.ReadAllBytes(imagePath);
        byte[] tileRuns = imageBytes.AsSpan(
            checked((int)fileManifest.TileRuns.Offset),
            checked((int)fileManifest.TileRuns.Length)).ToArray();
        byte[] liquidState = CreateEmptyLiquidState();
        if (native329)
        {
            byte[] source = File.ReadAllBytes(sourcePath);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(source, 329);
            File.WriteAllBytes(sourcePath, source);
            Assert.Throws<InvalidDataException>(() => VegaWorldImageCompiler.Build(sourcePath, imagePath));
        }
        var runtimeSnapshot = new WorldImageRuntimeSnapshot(
            VegaWorldImageReader.HashFile(sourcePath),
            4,
            5,
            tileRuns,
            liquidState);

        VegaWorldImageCompiler.Build(sourcePath, imagePath, runtimeSnapshot);
        WorldImageValidationResult validation = VegaWorldImageReader.Validate(sourcePath, imagePath);

        Assert.Multiple(() =>
        {
            Assert.That(validation.IsValid, Is.True, validation.Reason);
            Assert.That(
                validation.Manifest?.SnapshotFlags,
                Is.EqualTo(
                    WorldImageSnapshotFlags.RuntimeTiles |
                    WorldImageSnapshotFlags.LiquidRuntimeState));
            Assert.That(validation.Manifest?.LiquidState.Length, Is.EqualTo(liquidState.Length));
        });
    }

    [Test]
    public void ValidationRejectsChangedSourceContentEvenWhenSizeAndTimestampMatch()
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = Path.Combine(directory.Path, "world.wld");
        string imagePath = Path.Combine(directory.Path, "world.vworld");
        byte[] source = CreateWorld(maxTilesX: 2, maxTilesY: 3);
        File.WriteAllBytes(sourcePath, source);
        DateTime timestamp = File.GetLastWriteTimeUtc(sourcePath);
        VegaWorldImageCompiler.Build(sourcePath, imagePath);

        source[^1] ^= 0x5A;
        File.WriteAllBytes(sourcePath, source);
        File.SetLastWriteTimeUtc(sourcePath, timestamp);

        WorldImageValidationResult validation = VegaWorldImageReader.Validate(sourcePath, imagePath);
        Assert.That(validation.Reason, Is.EqualTo("source-fingerprint"));
    }

    [Test]
    public void ValidationDetectsTileSectionCorruption()
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = Path.Combine(directory.Path, "world.wld");
        string imagePath = Path.Combine(directory.Path, "world.vworld");
        File.WriteAllBytes(sourcePath, CreateWorld(maxTilesX: 3, maxTilesY: 4));
        VegaWorldImageCompiler.Build(sourcePath, imagePath);
        VegaWorldImageManifest manifest = VegaWorldImageReader.Validate(sourcePath, imagePath).Manifest!;

        using (var stream = new FileStream(imagePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            stream.Position = manifest.TileRuns.Offset + 4;
            int value = stream.ReadByte();
            stream.Position--;
            stream.WriteByte((byte)(value ^ 0xFF));
        }

        WorldImageValidationResult validation = VegaWorldImageReader.Validate(sourcePath, imagePath);
        Assert.That(validation.Reason, Is.EqualTo("tile-section-checksum"));
    }

    [Test]
    public void FailedBuildPreservesPreviousValidImage()
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = Path.Combine(directory.Path, "world.wld");
        string imagePath = Path.Combine(directory.Path, "world.vworld");
        File.WriteAllBytes(sourcePath, CreateWorld(maxTilesX: 2, maxTilesY: 2));
        VegaWorldImageCompiler.Build(sourcePath, imagePath);
        byte[] previousImageHash = SHA256.HashData(File.ReadAllBytes(imagePath));

        File.WriteAllBytes(sourcePath, [1, 0, 0, 0]);
        Assert.Throws<InvalidDataException>(() => VegaWorldImageCompiler.Build(sourcePath, imagePath));

        Assert.That(SHA256.HashData(File.ReadAllBytes(imagePath)), Is.EqualTo(previousImageHash));
        Assert.That(File.Exists(imagePath + ".tmp"), Is.False);
    }

    [Test]
    public void SuccessfulWorldSaveRequestRebuildsTheImageFingerprint()
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = Path.Combine(directory.Path, "world.wld");
        string imagePath = Path.Combine(directory.Path, "world.vworld");
        byte[] source = CreateWorld(maxTilesX: 3, maxTilesY: 4);
        File.WriteAllBytes(sourcePath, source);
        VegaWorldImageCompiler.Build(sourcePath, imagePath);

        source[^1] ^= 0x2A;
        File.WriteAllBytes(sourcePath, source);
        Assert.That(
            VegaWorldImageReader.Validate(sourcePath, imagePath).Reason,
            Is.EqualTo("source-fingerprint"));

        var lifecycle = new RuntimeLifecycleTracker(Stopwatch.GetTimestamp());
        var logger = new StructuredOperationsLogger([new BoundedOperationsLogStore()]);
        using var service = new TerrariaWorldImageService(logger, lifecycle, enabled: true);
        service.RebuildAfterSave(sourcePath);
        service.FlushPendingBuilds();

        Assert.That(VegaWorldImageReader.Validate(sourcePath, imagePath).IsValid, Is.True);
    }

    [Test]
    [NonParallelizable]
    public void LoaderReadsLastPartialChunkAtItsFileOffset()
    {
        const int width = VegaWorldImageFormat.TileChunkColumns + 1, height = 3;
        using var directory = new TemporaryDirectory();
        string source = Path.Combine(directory.Path, "world.wld");
        string image = Path.ChangeExtension(source, ".vworld");
        File.WriteAllBytes(source, CreateWorld(width, height, wallAtLastColumn: true));
        VegaWorldImageCompiler.Build(source, image);
        var manifest = VegaWorldImageReader.Validate(source, image).Manifest!;
        var oldTiles = global::Terraria.Main.tile;
        int oldWidth = global::Terraria.Main.maxTilesX, oldHeight = global::Terraria.Main.maxTilesY;
        try
        {
            TileGrid tiles = NativeTileTestGrid.Create(width, height);
            for (int x = 0; x < width; x++)
                for (int y = 0; y < height; y++)
                    tiles[x, y].ClearEverything();
            NativeTileTestGrid.Set(tiles);
            global::Terraria.Main.maxTilesX = width;
            global::Terraria.Main.maxTilesY = height;
            WorldImageTileLoader.Load(image, manifest);
            Assert.That(tiles[width - 2, height - 1].wall, Is.Zero);
            Assert.That(tiles[width - 1, height - 1].wall, Is.EqualTo(2));
            using (var truncated = File.OpenWrite(image)) truncated.SetLength(manifest.TileRuns.Offset + manifest.TileRuns.Length - 1);
            Assert.Throws<InvalidDataException>(() => WorldImageTileLoader.Load(image, manifest));
        }
        finally
        {
            NativeTileTestGrid.Set(oldTiles);
            global::Terraria.Main.maxTilesX = oldWidth;
            global::Terraria.Main.maxTilesY = oldHeight;
        }
    }

    [Test]
    [NonParallelizable]
    public void RuntimeTileCodecPreservesAllFieldsAndRetainedDescriptorsAcrossChunkBoundaries()
    {
        const int width = 65, height = 67;
        using var directory = new TemporaryDirectory();
        string source = Path.Combine(directory.Path, "world.wld");
        string image = Path.ChangeExtension(source, ".vworld");
        File.WriteAllBytes(source, CreateWorld(width, height));
        var oldTiles = global::Terraria.Main.tile;
        int oldX = global::Terraria.Main.maxTilesX, oldY = global::Terraria.Main.maxTilesY;
        try
        {
            TileGrid grid = NativeTileTestGrid.Create(width, height);
            NativeTileTestGrid.Set(grid);
            global::Terraria.Main.maxTilesX = width;
            global::Terraria.Main.maxTilesY = height;
            var expected = new PackedTile[width, height];
            var identities = new global::Terraria.Tile[width, height];
            for (int x = 0; x < width; x++)
            for (int y = 0; y < height; y++)
            {
                // A long repeated run crosses a page boundary; the final
                // column is in the image's last partial chunk.
                int band = y < 66 ? 1 : 2;
                var tile = grid[x, y];
                tile.type = (ushort)(x + band); tile.wall = (ushort)(x + 2);
                tile.liquid = (byte)(band + 7); tile.sTileHeader = (ushort)(0x20 | band);
                tile.bTileHeader = 0x81; tile.bTileHeader2 = 0x42; tile.bTileHeader3 = 0x24;
                tile.frameX = (short)(-33 * band); tile.frameY = (short)(x + 300);
                expected[x, y] = PackedTile.From(tile);
            }

            // Construct schema-v2 bytes independently through the original
            // little-endian scalar codec, including all signed/unsigned fields.
            using var legacy = new MemoryStream();
            using (var writer = new BinaryWriter(legacy, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(2);
                for (int startX = 0; startX < width; startX += 64)
                {
                    int columns = Math.Min(64, width - startX);
                    writer.Write(startX); writer.Write(columns); writer.Write(columns * 2);
                    for (int x = startX; x < startX + columns; x++)
                    {
                        WriteLegacy(expected[x, 0], 65);
                        WriteLegacy(expected[x, 66], 0);
                    }
                }
                void WriteLegacy(PackedTile value, ushort repeat)
                {
                    writer.Write(value.Type); writer.Write(value.Wall); writer.Write(value.Liquid);
                    writer.Write(value.STileHeader); writer.Write(value.BTileHeader); writer.Write(value.BTileHeader2);
                    writer.Write(value.BTileHeader3); writer.Write(value.FrameX); writer.Write(value.FrameY);
                    writer.Write(repeat);
                }
            }

            var snapshot = WorldImageRuntimeSnapshot.FromLoadedTiles(VegaWorldImageReader.HashFile(source));
            using var encoded = new MemoryStream();
            snapshot.WriteTileRuns(encoded);
            Assert.That(encoded.ToArray(), Is.EqualTo(legacy.ToArray()));
            VegaWorldImageCompiler.Build(source, image, snapshot);

            for (int x = 0; x < width; x++)
            for (int y = 0; y < height; y++)
            {
                identities[x, y] = grid[x, y];
                grid[x, y].ClearEverything();
            }

            var manifest = VegaWorldImageReader.Validate(source, image).Manifest!;
            WorldImageTileLoader.Load(image, manifest);
            for (int x = 0; x < width; x++)
            for (int y = 0; y < height; y++)
            {
                Assert.That(PackedTile.From(grid[x, y]), Is.EqualTo(expected[x, y]));
                Assert.That(identities[x, y].Snapshot(), Is.EqualTo(grid[x, y].Snapshot()));
            }
        }
        finally
        {
            NativeTileTestGrid.Set(oldTiles);
            global::Terraria.Main.maxTilesX = oldX;
            global::Terraria.Main.maxTilesY = oldY;
        }
    }

    private static byte[] CreateWorld(int maxTilesX, int maxTilesY, bool wallAtLastColumn = false)
    {
        const int version = 279;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(version);
        writer.Write(0x6369676F6C6572L | (2UL << 56));
        writer.Write(0U);
        writer.Write(0UL);
        writer.Write((short)3);
        long positionsOffset = stream.Position;
        writer.Write(0);
        writer.Write(0);
        writer.Write(0);
        writer.Write((ushort)1);
        writer.Write((byte)0);

        int headerStart = (int)stream.Position;
        writer.Write("benchmark-world");
        writer.Write("seed");
        writer.Write(0UL);
        writer.Write(Guid.Empty.ToByteArray());
        writer.Write(42);
        writer.Write(0);
        writer.Write(maxTilesX * 16);
        writer.Write(0);
        writer.Write(maxTilesY * 16);
        writer.Write(maxTilesY);
        writer.Write(maxTilesX);

        int tileStart = (int)stream.Position;
        for (int x = 0; x < maxTilesX; x++)
        {
            bool wall = wallAtLastColumn && x == maxTilesX - 1;
            writer.Write((byte)((wall ? 4 : 0) | (maxTilesY == 1 ? 0 : 0x40)));
            if (wall) writer.Write((byte)2);
            if (maxTilesY != 1) writer.Write((byte)(maxTilesY - 1));
        }

        int tileEnd = (int)stream.Position;
        writer.Write((byte)0xA5);
        long end = stream.Position;
        stream.Position = positionsOffset;
        writer.Write(headerStart);
        writer.Write(tileStart);
        writer.Write(tileEnd);
        stream.Position = end;
        writer.Flush();
        return stream.ToArray();
    }

    private static byte[] CreateEmptyLiquidState()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(VegaWorldImageFormat.LiquidStateMagic);
        writer.Write(VegaWorldImageFormat.LiquidStateVersion);
        writer.Write(25000); // maxLiquid
        writer.Write(0); // skipCount
        writer.Write(0); // stuckCount
        writer.Write(0); // stuckAmount
        writer.Write(10); // cycles
        writer.Write(25000); // curMaxLiquid
        writer.Write(false); // stuck
        writer.Write(false); // quickFall
        writer.Write(0); // wetCounter
        writer.Write(0); // panicCounter
        writer.Write(false); // panicMode
        writer.Write(0); // panicY
        writer.Write(0); // liquidCount
        writer.Write(0); // bufferCount
        writer.Flush();
        return stream.ToArray();
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "vega-world-image-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
