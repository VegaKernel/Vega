using static Vega.Contracts.Localization.VegaText;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using TerraRuntime.Schematics;
using Vega.Contracts.Worlds;

namespace Vega.Terraria.Worlds;

/// <summary>WorldEdit clipboard and undo files, including the two unversioned XYWH layouts.</summary>
public static class WorldEditClipboardReader
{
    internal const int MaxBytes = 64 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static SchematicDocument Read(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        if (data.Length is < 18 or > MaxBytes) throw new InvalidDataException(GetText("Invalid WorldEdit clipboard length."));
        token.ThrowIfCancellationRequested();
        var header = data.Span;
        // Pre-versioned files either gzip the entire stream or leave XYWH outside it.
        static bool Gzip(ReadOnlySpan<byte> bytes) => bytes is [0x1f, 0x8b, 8, ..];
        int offset = Gzip(header) ? 0 : Gzip(header[16..]) ? 16 : 24;
        int major = offset switch { 0 => 1, 16 => 2, _ => BinaryPrimitives.ReadInt32LittleEndian(header) };
        if (data.Length < offset + 18 || offset == 24 && (major is not (3 or 4) ||
            BinaryPrimitives.ReadInt32LittleEndian(header[4..]) != 0 || !Gzip(header[24..])))
            throw new InvalidDataException(GetText("Invalid WorldEdit clipboard length."));
        int rawLength = BinaryPrimitives.ReadInt32LittleEndian(header[^4..]);
        int start = offset == 0 ? 16 : 0;
        if (rawLength < start || rawLength > MaxBytes) throw new InvalidDataException(GetText("Invalid clipboard payload length."));
        using var compressed = new MemoryStream(data[offset..].ToArray(), writable: false);
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        byte[] raw = GC.AllocateUninitializedArray<byte>(rawLength);
        gzip.ReadExactly(raw);
        if (gzip.ReadByte() != -1) throw new InvalidDataException(GetText("Clipboard payload exceeds its declared length."));
        ReadOnlySpan<byte> xywh = offset == 0 ? raw : header[(offset - 16)..];
        int width = BinaryPrimitives.ReadInt32LittleEndian(xywh[8..]);
        int height = BinaryPrimitives.ReadInt32LittleEndian(xywh[12..]);
        if (width is < 1 or > SchematicLimits.MaxWidthTiles || height is < 1 or > SchematicLimits.MaxHeightTiles ||
            (long)width * height > WorldTileOperationLimits.MaximumTiles)
            throw new InvalidDataException(GetText("Clipboard dimensions exceed the world edit limit."));
        try { return ReadBody(raw, start, width, height, major, token); }
        catch (Exception e) when (major == 1 && e is InvalidDataException or EndOfStreamException or
            FormatException or OverflowException or DecoderFallbackException)
        {
            // Original Terraria 1.3 exports used byte walls. Some forks kept the
            // compressed header after moving to 16-bit walls.
            return ReadBody(raw, start, width, height, 2, token);
        }
    }

    private static SchematicDocument ReadBody(byte[] raw, int start, int width, int height, int major, CancellationToken token)
    {
        int minimum = major switch { 1 => 6, 2 => 7, _ => 8 };
        if (raw.Length - start < (long)width * height * minimum)
            throw new InvalidDataException(GetText("Invalid clipboard payload length."));
        using var body = new MemoryStream(raw, writable: false) { Position = start };
        using var r = new BinaryReader(body, Utf8);
        var tiles = new SchematicTile[width * height];
        var scratch = NativeTileAccess.CreateCodecScratch();
        for (int x = 0; x < width; x++)
        {
            token.ThrowIfCancellationRequested();
            for (int y = 0; y < height; y++) tiles[y * width + x] = ReadTile(r, scratch, major);
        }

        int Count(int max)
        {
            int value = r.ReadInt32();
            if ((uint)value > max) throw new InvalidDataException(GetText("Invalid WorldEdit record count."));
            return value;
        }
        T[] ReadArray<T>(int max, Func<T> read)
        {
            var values = new T[Count(max)];
            for (int i = 0; i < values.Length; i++) values[i] = read();
            return values;
        }
        SchematicItemStack Item() => new(r.ReadInt32(), r.ReadInt32(), r.ReadByte());
        SchematicItemStack[] Equipment() => ReadArray(SchematicLimits.MaxTileEntityItems, Item);
        string SignText()
        {
            int length = r.Read7BitEncodedInt();
            if ((uint)length > SchematicLimits.MaxSignTextUtf8Bytes || length > body.Length - body.Position)
                throw new InvalidDataException(GetText("Invalid WorldEdit sign length."));
            return Utf8.GetString(r.ReadBytes(length));
        }
        SchematicChest Chest()
        {
            int x = r.ReadInt32(), y = r.ReadInt32();
            int? capacity = major == 4 ? r.ReadInt32() : null;
            var items = ReadArray(SchematicLimits.MaxChestItems, Item);
            return new(x, y, "", items) { Capacity = capacity ?? Math.Max(SchematicLimits.DefaultChestCapacity, items.Length) };
        }
        bool More() => body.Position < body.Length;
        var signs = More() ? ReadArray(SchematicLimits.MaxSigns, () => new SchematicSign(r.ReadInt32(), r.ReadInt32(), SignText())) : [];
        var chests = More() ? ReadArray(SchematicLimits.MaxChests, Chest) : [];
        var entities = new List<SchematicTileEntity>();
        void Entities(Func<int, int, SchematicTileEntity> read)
        {
            if (!More()) return;
            int count = Count(SchematicLimits.MaxTileEntities - entities.Count);
            for (int i = 0; i < count; i++)
            {
                int x = r.ReadInt32(), y = r.ReadInt32();
                if ((uint)x >= width || (uint)y >= height) throw new InvalidDataException(GetText("Tile entity outside clipboard."));
                entities.Add(read(x, y));
            }
        }
        Entities((x,y) => new SchematicItemFrameTileEntity(x,y,Item()));
        Entities((x,y) => new SchematicLogicSensorTileEntity(x,y,checked((byte)r.ReadInt32()),tiles[y * width + x].FrameX == 18));
        Entities((x,y) => new SchematicTrainingDummyTileEntity(x,y));
        Entities((x,y) => new SchematicWeaponsRackTileEntity(x,y,Item()));
        Entities((x,y) => new SchematicTeleportationPylonTileEntity(x,y));
        Entities((x,y) => new SchematicDisplayDollTileEntity(x,y,Equipment(),Equipment()));
        Entities((x,y) => new SchematicHatRackTileEntity(x,y,Equipment(),Equipment()));
        Entities((x,y) => new SchematicFoodPlatterTileEntity(x,y,Item()));
        Entities((x,y) => new SchematicDisplayJar(x,y,Item()));
        Entities((x,y) => new SchematicLeashAnchor(x,y,true,r.ReadInt32()));
        Entities((x,y) => new SchematicLeashAnchor(x,y,false,r.ReadInt32()));
        if (More()) throw new InvalidDataException(GetText("Unexpected trailing WorldEdit records."));
        var doc = new SchematicDocument { ContentVersion = global::Terraria.Main.curRelease, Width = width, Height = height,
            Tiles = tiles, Chests = chests, Signs = signs, TileEntities = entities.ToArray() };
        doc.Validate();
        return doc;
    }

    private static SchematicTile ReadTile(BinaryReader reader, global::Terraria.Tile tile, int major)
    {
        tile.sTileHeader = reader.ReadUInt16();
        tile.bTileHeader = reader.ReadByte();
        tile.bTileHeader2 = reader.ReadByte();
        tile.bTileHeader3 = major >= 3 ? reader.ReadByte() : (byte)0;
        tile.type = 0;
        tile.frameX = tile.frameY = 0;
        if (tile.active())
        {
            tile.type = reader.ReadUInt16();
            if (tile.type >= global::Terraria.Main.tileFrameImportant.Length) throw new InvalidDataException(GetText("Unknown clipboard tile type."));
            if (global::Terraria.Main.tileFrameImportant[tile.type] && !(major == 1 && tile.type == global::Terraria.ID.TileID.WaterCandle))
            {
                tile.frameX = reader.ReadInt16();
                tile.frameY = reader.ReadInt16();
            }
        }
        tile.wall = major == 1 ? reader.ReadByte() : reader.ReadUInt16();
        tile.liquid = reader.ReadByte();
        // Legacy edits could leave a slope on a half block. Preserve its visible half-block shape.
        if (tile.halfBrick() && tile.slope() is >= 1 and <= 4) tile.slope(0);
        return TerrariaSchematicCapture.ToSchematicTile(TerrariaWorldTileService.Snapshot(tile));
    }
}
