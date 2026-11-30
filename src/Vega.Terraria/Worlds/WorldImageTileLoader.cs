using static Vega.Contracts.Localization.VegaText;
using System.Buffers;
using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace Vega.Terraria.Worlds;

internal static class WorldImageTileLoader
{
    private const int MaximumDecoderWorkers = 4;
    private const int ChunkHeaderSize = sizeof(int) * 3;
    private const int TileRunSize =
        sizeof(ushort) +
        sizeof(ushort) +
        sizeof(byte) +
        sizeof(ushort) +
        sizeof(byte) +
        sizeof(byte) +
        sizeof(byte) +
        sizeof(short) +
        sizeof(short) +
        sizeof(ushort);

    public static void Load(string imagePath, VegaWorldImageManifest manifest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imagePath);
        ArgumentNullException.ThrowIfNull(manifest);

        if (global::Terraria.Main.maxTilesX != manifest.MaxTilesX ||
            global::Terraria.Main.maxTilesY != manifest.MaxTilesY)
        {
            throw new InvalidDataException(GetText("Vega world-image dimensions do not match the loaded Terraria header."));
        }

        if (manifest.TileRuns.Length is <= 0 or > int.MaxValue)
        {
            throw new InvalidDataException(GetText("Vega world-image tile section is too large to decode."));
        }

        int sectionLength = checked((int)manifest.TileRuns.Length);
        using var file = File.OpenHandle(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        long sectionStart = manifest.TileRuns.Offset;
        if (sectionLength < sizeof(int) || sectionStart < 0 || sectionStart > RandomAccess.GetLength(file) - sectionLength)
            throw new InvalidDataException(GetText("Vega world-image tile section is truncated."));

        var chunks = ParseChunks(file, sectionStart, sectionLength, manifest.MaxTilesX, manifest.MaxTilesY);
        DecodeChunks(file, chunks, manifest.MaxTilesY);

        global::Terraria.WorldGen.AddUpAlignmentCounts(clearCounts: true);
        if (manifest.TerrariaVersion < 105)
        {
            global::Terraria.WorldGen.FixHearts();
        }
    }

    private static ChunkDescriptor[] ParseChunks(
        SafeFileHandle file,
        long sectionStart,
        int sectionLength,
        int maxTilesX,
        int maxTilesY)
    {
        Span<byte> header = stackalloc byte[ChunkHeaderSize];
        ReadExactlyAt(file, header[..sizeof(int)], sectionStart);
        int chunkCount = BinaryPrimitives.ReadInt32LittleEndian(header);
        int offset = sizeof(int);
        int expectedChunks = (maxTilesX + VegaWorldImageFormat.TileChunkColumns - 1) /
            VegaWorldImageFormat.TileChunkColumns;
        if (chunkCount != expectedChunks)
        {
            throw new InvalidDataException(GetText("Vega world-image tile chunk count is invalid."));
        }

        var chunks = new ChunkDescriptor[chunkCount];
        for (int chunk = 0; chunk < chunkCount; chunk++)
        {
            if (offset > sectionLength - ChunkHeaderSize)
            {
                throw new InvalidDataException(GetText("Vega world-image tile chunk header is truncated."));
            }

            ReadExactlyAt(file, header, sectionStart + offset);
            int startX = BinaryPrimitives.ReadInt32LittleEndian(header);
            int columnCount = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            int recordCount = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
            offset += ChunkHeaderSize;
            int expectedStartX = chunk * VegaWorldImageFormat.TileChunkColumns;
            int expectedColumns = Math.Min(
                VegaWorldImageFormat.TileChunkColumns,
                maxTilesX - expectedStartX);
            int maximumRecords = checked(expectedColumns * maxTilesY);
            if (startX != expectedStartX ||
                columnCount != expectedColumns ||
                recordCount <= 0 ||
                recordCount > maximumRecords)
            {
                throw new InvalidDataException(GetText("Vega world-image tile chunk header is invalid."));
            }

            int recordBytes = checked(recordCount * TileRunSize);
            if (offset > sectionLength - recordBytes)
            {
                throw new InvalidDataException(GetText("Vega world-image tile chunk exceeds its manifest section."));
            }

            chunks[chunk] = new ChunkDescriptor(
                startX,
                columnCount,
                recordCount,
                sectionStart + offset,
                recordBytes);
            offset += recordBytes;
        }

        if (offset != sectionLength)
        {
            throw new InvalidDataException(GetText("Vega world-image tile section length does not match its manifest."));
        }

        return chunks;
    }

    private static void DecodeChunks(
        SafeFileHandle file,
        ChunkDescriptor[] chunks,
        int maxTilesY)
    {
        int[] globalCounts = global::Terraria.WorldGen.tileCounts;
        if (!SupportsParallelTileWrites() || chunks.Length < 2 || Environment.ProcessorCount < 2)
        {
            foreach (ChunkDescriptor chunk in chunks)
            {
                DecodeChunk(file, chunk, maxTilesY, globalCounts);
            }

            return;
        }

        var chunkCounts = new int[chunks.Length][];
        try
        {
            Parallel.For(
                0,
                chunks.Length,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(
                        MaximumDecoderWorkers,
                        Math.Min(Environment.ProcessorCount, chunks.Length))
                },
                chunkIndex =>
                {
                    int[] localCounts = ArrayPool<int>.Shared.Rent(globalCounts.Length);
                    Array.Clear(localCounts, 0, globalCounts.Length);
                    chunkCounts[chunkIndex] = localCounts;
                    DecodeChunk(file, chunks[chunkIndex], maxTilesY, localCounts);
                });

            foreach (int[] localCounts in chunkCounts)
            {
                for (int type = 0; type < globalCounts.Length; type++)
                {
                    globalCounts[type] += localCounts[type];
                }
            }
        }
        finally
        {
            foreach (int[]? localCounts in chunkCounts)
            {
                if (localCounts is not null)
                {
                    ArrayPool<int>.Shared.Return(localCounts);
                }
            }
        }
    }

    private static bool SupportsParallelTileWrites()
    {
        Type collectionType = global::Terraria.Main.tile.GetType();
        return collectionType.IsGenericType &&
            string.Equals(
                collectionType.GetGenericTypeDefinition().FullName,
                "TerrariaRuntime.DefaultCollection`1",
                StringComparison.Ordinal);
    }

    private static void DecodeChunk(SafeFileHandle file, ChunkDescriptor chunk, int maxTilesY, int[] tileCounts)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(chunk.RecordBytes);
        try
        {
            ReadExactlyAt(file, buffer.AsSpan(0, chunk.RecordBytes), chunk.RecordOffset);
            DecodeRuns(buffer, chunk, maxTilesY, tileCounts);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void DecodeRuns(
        byte[] section,
        ChunkDescriptor chunk,
        int maxTilesY,
        int[] tileCounts)
    {
        int x = chunk.StartX;
        int y = 0;
        int offset = 0;
        for (int record = 0; record < chunk.RecordCount; record++)
        {
            TileRun run = ReadTileRun(section, ref offset);
            if (x >= chunk.StartX + chunk.ColumnCount || run.RunLength >= maxTilesY - y)
            {
                throw new InvalidDataException(GetText("Vega world-image tile run crosses a chunk boundary."));
            }

            ApplyRun(x, y, run, tileCounts);
            y += run.RunLength + 1;
            if (y == maxTilesY)
            {
                x++;
                y = 0;
            }
        }

        if (offset != chunk.RecordBytes || x != chunk.StartX + chunk.ColumnCount || y != 0)
        {
            throw new InvalidDataException(GetText("Vega world-image tile chunk is incomplete."));
        }
    }

    private static TileRun ReadTileRun(byte[] source, ref int offset)
    {
        ushort type = ReadUInt16(source, ref offset);
        ushort wall = ReadUInt16(source, ref offset);
        byte liquid = source[offset++];
        ushort sTileHeader = ReadUInt16(source, ref offset);
        byte bTileHeader = source[offset++];
        byte bTileHeader2 = source[offset++];
        byte bTileHeader3 = source[offset++];
        short frameX = unchecked((short)ReadUInt16(source, ref offset));
        short frameY = unchecked((short)ReadUInt16(source, ref offset));
        ushort runLength = ReadUInt16(source, ref offset);

        return new TileRun(
            type,
            wall,
            liquid,
            sTileHeader,
            bTileHeader,
            bTileHeader2,
            bTileHeader3,
            frameX,
            frameY,
            runLength);
    }

    private static void ReadExactlyAt(SafeFileHandle file, Span<byte> destination, long offset)
    {
        while (!destination.IsEmpty)
        {
            int read = RandomAccess.Read(file, destination, offset);
            if (read == 0) throw new EndOfStreamException();
            destination = destination[read..];
            offset += read;
        }
    }

    private static ushort ReadUInt16(byte[] source, ref int offset)
    {
        ushort value = BinaryPrimitives.ReadUInt16LittleEndian(source.AsSpan(offset, sizeof(ushort)));
        offset += sizeof(ushort);
        return value;
    }

    private static void ApplyRun(int x, int y, TileRun run, int[] tileCounts)
    {
        if (global::Terraria.Main.tile is not PackedNativeTileCollection packed ||
            !packed.TryApplyImageRun(x, y, run.RunLength, new PackedTile(run.Type, run.Wall,
                run.Liquid, run.STileHeader, run.BTileHeader, run.BTileHeader2, run.BTileHeader3, run.FrameX, run.FrameY)))
            ApplyReferenceRun(x, y, run);

        if ((run.STileHeader & 0x20) != 0)
        {
            if (y <= global::Terraria.Main.worldSurface)
            {
                if (y + run.RunLength <= global::Terraria.Main.worldSurface)
                {
                    tileCounts[run.Type] += (run.RunLength + 1) * 5;
                }
                else
                {
                    int surfaceTiles = (int)(global::Terraria.Main.worldSurface - y + 1);
                    int undergroundTiles = run.RunLength + 1 - surfaceTiles;
                    tileCounts[run.Type] += surfaceTiles * 5 + undergroundTiles;
                }
            }
            else
            {
                tileCounts[run.Type] += run.RunLength + 1;
            }
        }
    }

    private static void ApplyReferenceRun(int x, int y, TileRun run)
    {
        global::Terraria.ITile tile = global::Terraria.Main.tile[x, y];
        if (run.Type != 0) tile.type = run.Type;
        if (run.Wall != 0) tile.wall = run.Wall;
        if (run.Liquid != 0) tile.liquid = run.Liquid;
        if (run.STileHeader != 0) tile.sTileHeader = run.STileHeader;
        if (run.BTileHeader != 0) tile.bTileHeader = run.BTileHeader;
        if (run.BTileHeader2 != 0) tile.bTileHeader2 = run.BTileHeader2;
        if (run.BTileHeader3 != 0) tile.bTileHeader3 = run.BTileHeader3;
        if (run.FrameX != 0) tile.frameX = run.FrameX;
        if (run.FrameY != 0) tile.frameY = run.FrameY;

        for (int runOffset = 1; runOffset <= run.RunLength; runOffset++)
        {
            global::Terraria.Main.tile[x, y + runOffset].CopyFrom(tile);
        }
    }

    private readonly record struct ChunkDescriptor(
        int StartX,
        int ColumnCount,
        int RecordCount,
        long RecordOffset,
        int RecordBytes);

    private readonly record struct TileRun(
        ushort Type,
        ushort Wall,
        byte Liquid,
        ushort STileHeader,
        byte BTileHeader,
        byte BTileHeader2,
        byte BTileHeader3,
        short FrameX,
        short FrameY,
        ushort RunLength);
}
