using Terraria;
using TileGrid = TerrariaRuntime.ICollection<Terraria.ITile>;
using Native = Terraria.Main;
#if NATIVE_TILE_DATA
using PageCell = Terraria.TileData;
#else
using PageCell = Vega.Terraria.Worlds.PackedTile;
#endif

namespace Vega.Terraria.Worlds;

/// <summary>Unexposed cells are values. Once a native reference escapes, it owns the cell until replacement.</summary>
internal sealed class PackedNativeTileCollection : TileGrid
#if NATIVE_TILE_DATA
    , global::Terraria.ITileDataReads, global::Terraria.ITileDataRuns, global::Terraria.ITileDataSnapshots, global::Terraria.ITileDataMutations
#endif
{
    private const int Shift = 6;
    private const int Side = 1 << Shift;
    private const int Mask = Side - 1;
    private const int Count = Side * Side;
    private readonly int pageRows;
    private readonly Page?[] pages;
    private bool hasCustomTiles;

    internal PackedNativeTileCollection(int width, int height
#if NATIVE_TILE_DATA
        , bool nativeValuesOnly = false
#endif
        )
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        Width = width;
        Height = height;
#if NATIVE_TILE_DATA
        this.nativeValuesOnly = nativeValuesOnly;
#endif
        pageRows = PagesFor(height);
        pages = new Page?[checked(PagesFor(width) * pageRows)];
    }

    public int Width { get; }
    public int Height { get; }

#if NATIVE_TILE_DATA
    private volatile bool exposedTile;
    private readonly bool nativeValuesOnly;
    public bool CanLoadTileRuns => !exposedTile && global::TerrariaRuntime.Hooks.Tile.Create is null;
    public bool CanEncodeTileValues => nativeValuesOnly;

    public bool TryMutateTileData(int x, int y, global::Terraria.TileDataMutation operation, int argument)
    {
        if (!nativeValuesOnly) return false;
        var page = Find(x, y, false);
        if (page is null) return false;
        int i = Cell(x, y);
        // Published references remain authoritative. The native caller handles them.
        var references = Volatile.Read(ref page.References);
        if (references is not null && Volatile.Read(ref references[i]) is not null) return false;
        lock (page.Gate)
        {
            if (!page.IsPrivate(i)) return false;
            PageCell empty = default;
            ref var value = ref (page.Values is null ? ref empty : ref page.Values[i]);
            bool enabled = argument != 0;
            switch (operation)
            {
                case TileDataMutation.Type: value.Type = (ushort)argument; break;
                case TileDataMutation.Wall: value.Wall = (ushort)argument; break;
                case TileDataMutation.Liquid: value.Liquid = (byte)argument; break;
                case TileDataMutation.FrameX: value.FrameX = (short)argument; break;
                case TileDataMutation.FrameY: value.FrameY = (short)argument; break;
                case TileDataMutation.STileHeader: value.STileHeader = (ushort)argument; break;
                case TileDataMutation.BTileHeader: value.BTileHeader = (byte)argument; break;
                case TileDataMutation.BTileHeader2: value.BTileHeader2 = (byte)argument; break;
                case TileDataMutation.BTileHeader3: value.BTileHeader3 = (byte)argument; break;
                case TileDataMutation.Active: value.active(enabled); break;
                case TileDataMutation.Inactive: value.inActive(enabled); break;
                case TileDataMutation.Actuator: value.actuator(enabled); break;
                case TileDataMutation.Wire: value.wire(enabled); break;
                case TileDataMutation.Wire2: value.wire2(enabled); break;
                case TileDataMutation.Wire3: value.wire3(enabled); break;
                case TileDataMutation.Wire4: value.wire4(enabled); break;
                case TileDataMutation.Slope: value.slope((byte)argument); break;
                case TileDataMutation.HalfBrick: value.halfBrick(enabled); break;
                case TileDataMutation.Color: value.color((byte)argument); break;
                case TileDataMutation.WallColor: value.wallColor((byte)argument); break;
                case TileDataMutation.Lava: value.lava(enabled); break;
                case TileDataMutation.Honey: value.honey(enabled); break;
                case TileDataMutation.Shimmer: value.shimmer(enabled); break;
                case TileDataMutation.CheckingLiquid: value.checkingLiquid(enabled); break;
                case TileDataMutation.SkipLiquid: value.skipLiquid(enabled); break;
                case TileDataMutation.InvisibleBlock: value.invisibleBlock(enabled); break;
                case TileDataMutation.InvisibleWall: value.invisibleWall(enabled); break;
                case TileDataMutation.FullbrightBlock: value.fullbrightBlock(enabled); break;
                case TileDataMutation.FullbrightWall: value.fullbrightWall(enabled); break;
                default: throw new ArgumentOutOfRangeException(nameof(operation));
            }
            if (page.Values is null && empty != default)
                (page.Values = new PageCell[Count])[i] = empty;
            return true;
        }
    }

    public bool TryReadTileData(int x, int y, out PageCell value)
    {
        var page = Find(x, y, false);
        value = default;
        if (page is null) return false;
        ITile? reference;
        int i = Cell(x, y);
        var refs = Volatile.Read(ref page.References);
        if (refs is not null && Volatile.Read(ref refs[i]) is { } published)
        {
            value = published.GetType() == typeof(Tile) ? ((Tile)published).ReadNativeData() : ToCell(PackedTile.From(published));
            return true;
        }
        lock (page.Gate)
        {
            if (page.IsPrivate(i))
            {
                value = page.Values?[i] ?? default;
                return true;
            }
            reference = page.References?[i];
        }
        if (reference is null) return false;
        value = reference.GetType() == typeof(Tile) ? ((Tile)reference).ReadNativeData() : ToCell(PackedTile.From(reference));
        return true;
    }

    public PageCell ReadTileForLoad(int x, int y)
    {
        return TryReadTileData(x, y, out var value) ? value : throw new NullReferenceException();
    }

    public void WriteTileRun(int x, int y, int repeats, in PageCell value)
    {
        int end = checked(y + Math.Max(0, repeats));
        while (y <= end)
        {
            var page = Find(x, y, false) ?? throw new NullReferenceException();
            int start = Cell(x, y);
            int length = Math.Min(Math.Min(end - y + 1, Height - y), Side - (y & Mask));
            ITile? exposed = null;
            lock (page.Gate)
            {
                int count = 0;
                while (count < length && page.IsPrivate(start + count)) ++count;
                if (count > 0 && (page.Values is not null || value != default))
                    (page.Values ??= new PageCell[Count]).AsSpan(start, count).Fill(value);
                y += count;
                if (count < length) exposed = page.References?[start + count] ?? throw new NullReferenceException();
            }
            if (exposed is not null)
            {
                SnapshotOf(in value).CopyTo(exposed);
                ++y;
            }
        }
    }

    private static PageCell ToCell(in PackedTile tile) => new(tile.Type, tile.Wall, tile.Liquid,
        tile.STileHeader, tile.BTileHeader, tile.BTileHeader2, tile.BTileHeader3, tile.FrameX, tile.FrameY);
    private static PackedTile SnapshotOf(in PageCell tile) => new(tile.Type, tile.Wall, tile.Liquid,
        tile.STileHeader, tile.BTileHeader, tile.BTileHeader2, tile.BTileHeader3, tile.FrameX, tile.FrameY);

    private enum Scalar { Type, Wall, Liquid, Active }
    public ushort ReadType(int x, int y) => ReadScalar(x, y, Scalar.Type);
    public ushort ReadWall(int x, int y) => ReadScalar(x, y, Scalar.Wall);
    public byte ReadLiquid(int x, int y) => (byte)ReadScalar(x, y, Scalar.Liquid);
    public bool ReadActive(int x, int y) => ReadScalar(x, y, Scalar.Active) != 0;

    private ushort ReadScalar(int x, int y, Scalar scalar)
    {
        var page = Find(x, y, false) ?? throw new NullReferenceException();
        int i = Cell(x, y);
        ITile reference;
        var refs = Volatile.Read(ref page.References);
        if (refs is not null && Volatile.Read(ref refs[i]) is { } published)
            return ReadPublishedScalar(published, scalar);
        lock (page.Gate)
        {
            if (page.IsPrivate(i))
            {
                if (page.Values is null) return 0;
                return GetScalar(in page.Values[i], scalar);
            }
            reference = page.References?[i] ?? throw new NullReferenceException();
        }
        return ReadPublishedScalar(reference, scalar);
    }

    private ushort ReadPublishedScalar(ITile reference, Scalar scalar)
    {
        if (nativeValuesOnly) return GetScalar(in ((Tile)reference).ReadNativeData(), scalar);
        return scalar switch
        {
            Scalar.Type => reference.type,
            Scalar.Wall => reference.wall,
            Scalar.Liquid => reference.liquid,
            _ => (ushort)(reference.active() ? 1 : 0)
        };
    }

    private static ushort GetScalar(in PageCell tile, Scalar scalar) => scalar switch
    {
        Scalar.Type => tile.Type,
        Scalar.Wall => tile.Wall,
        Scalar.Liquid => tile.Liquid,
        _ => (ushort)(tile.STileHeader & 0x20)
    };
#else
    private static PageCell ToCell(in PackedTile tile) => tile;
    private static PackedTile SnapshotOf(in PageCell tile) => tile;
#endif

    private sealed class Page
    {
        internal readonly Lock Gate = new();
        internal readonly ulong[] Private = new ulong[Count / 64];
        internal PageCell[]? Values;
        internal ITile?[]? References;

        internal bool IsPrivate(int i) => (Private[i >> 6] & (1ul << (i & 63))) != 0;
        internal void SetValue(int i, PackedTile value)
        {
            Private[i >> 6] |= 1ul << (i & 63);
            if (Values is not null || value != default)
                (Values ??= new PageCell[Count])[i] = ToCell(value);
        }

        internal PackedTile Snapshot(int i) => Values is null ? default : SnapshotOf(in Values[i]);

        internal void UnpublishValue(int i)
        {
            if (Values is not null) Values[i] = default;
            Private[i >> 6] &= ~(1ul << (i & 63));
        }
    }

    private static int PagesFor(int n) => n == 0 ? 0 : ((n - 1) >> Shift) + 1;
    private static int Cell(int x, int y) => ((x & Mask) << Shift) | (y & Mask);

    private Page? Find(int x, int y, bool create)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) throw new IndexOutOfRangeException();
        ref Page? slot = ref pages[(x >> Shift) * pageRows + (y >> Shift)];
        var page = Volatile.Read(ref slot);
        if (page is not null || !create) return page;
        var fresh = new Page();
        return Interlocked.CompareExchange(ref slot, fresh, null) ?? fresh;
    }

    public ITile this[int x, int y]
    {
        get
        {
            var page = Find(x, y, false);
            if (page is null) return null!;
            int i = Cell(x, y);
            var refs = Volatile.Read(ref page.References);
            if (refs is not null && Volatile.Read(ref refs[i]) is { } published) return published;
            lock (page.Gate)
            {
                if (!page.IsPrivate(i)) return page.References?[i]!;
                var tile = new Tile();
                page.Snapshot(i).CopyTo(tile);
                var references = page.References ??= new ITile?[Count];
#if NATIVE_TILE_DATA
                if (!exposedTile) exposedTile = true;
#endif
                Volatile.Write(ref references[i], tile);
                page.UnpublishValue(i);
                return tile;
            }
        }
        set
        {
#if NATIVE_TILE_DATA
            if (nativeValuesOnly && value is not null && value.GetType() != typeof(Tile))
                throw new NotSupportedException("Structural worlds accept native tile values. Install custom behavior on the storage provider.");
#endif
            var page = Find(x, y, value is not null);
            if (page is null) return;
            int i = Cell(x, y);
            lock (page.Gate)
            {
#if NATIVE_TILE_DATA
                if (value is not null && !exposedTile) exposedTile = true;
#endif
                if (value is not null && value.GetType() != typeof(Tile)) Volatile.Write(ref hasCustomTiles, true);
                if (page.References is not null || value is not null)
                {
                    var references = page.References ??= new ITile?[Count];
                    Volatile.Write(ref references[i], value);
                }
                if (page.IsPrivate(i)) page.UnpublishValue(i);
            }
        }
    }

    internal void ClearCell(int x, int y)
    {
        var page = Find(x, y, true)!;
        int i = Cell(x, y);
        ITile? reference;
        lock (page.Gate)
        {
            reference = page.References?[i];
            if (reference is null)
            {
                page.SetValue(i, default);
                return;
            }
        }
        reference.ClearEverything();
    }

    private bool Inspect(int x, int y, out ITile? reference, out PackedTile value)
    {
        reference = null;
        value = default;
        var page = Find(x, y, false);
        if (page is null) return false;
        int i = Cell(x, y);
        lock (page.Gate)
        {
            if (!page.IsPrivate(i))
            {
                reference = page.References?[i];
                return reference is not null;
            }
            value = page.Snapshot(i);
            return true;
        }
    }

    internal bool TryReadPrivate(int x, int y, out PackedTile value) =>
        Inspect(x, y, out var reference, out value) && reference is null;

    internal bool CompleteDryWaterCheck(int x, int y)
    {
        var page = Find(x, y, false);
        if (page is null) return false;
        int i = Cell(x, y);
        lock (page.Gate)
        {
            if (!page.IsPrivate(i)) return false;
            var value = page.Snapshot(i);
            if (value.Liquid != 0) return false;
            if ((value.BTileHeader3 & 8) != 0)
                page.SetValue(i, value with { BTileHeader3 = (byte)(value.BTileHeader3 & ~8) });
            return true;
        }
    }

    internal PackedTile Read(int x, int y)
    {
        if (!Inspect(x, y, out var reference, out var value)) throw new NullReferenceException();
        return reference is null ? value : PackedTile.From(reference);
    }

    internal ITile ReadForSave(int x, int y, ref Tile? scratch)
    {
        if (Volatile.Read(ref hasCustomTiles)) return this[x, y];
        if (!Inspect(x, y, out var reference, out var value)) return null!;
        if (reference is not null) return reference;
        scratch ??= new Tile();
        value.CopyTo(scratch);
        return scratch;
    }

    // Image headers omit zero fields. Preserve the native merge on pre-existing or exposed cells.
    internal bool TryApplyImageRun(int x, int y, int repeats, PackedTile value)
    {
        var first = Find(x, y, false);
        if (first is null) return false;
        int head = Cell(x, y);
        lock (first.Gate)
        {
            if (!first.IsPrivate(head) || first.Snapshot(head) != default) return false;
            first.SetValue(head, value);
        }
        ITile? source = null;
        for (int offset = 1; offset <= repeats; offset++)
        {
            var page = Find(x, y + offset, false) ?? throw new NullReferenceException();
            int i = Cell(x, y + offset);
            lock (page.Gate)
            {
                if (source is null && page.IsPrivate(i))
                {
                    page.SetValue(i, value);
                    continue;
                }
            }
            source ??= this[x, y];
            CopyCell(x, y + offset, source);
        }
        return true;
    }

    internal void CopyCell(int x, int y, ITile source)
    {
        var page = Find(x, y, false) ?? throw new NullReferenceException();
        int i = Cell(x, y);
        var value = source.GetType() == typeof(Tile) ? PackedTile.From(source) : default;
        lock (page.Gate)
        {
            if (source.GetType() == typeof(Tile) && page.IsPrivate(i))
            {
                page.SetValue(i, value);
                return;
            }
        }
        this[x, y].CopyFrom(source);
    }

    internal bool SolidTiles(int left, int right, int top, int bottom)
    {
        if (left < 0 || right >= Native.maxTilesX || top < 0 || bottom >= Native.maxTilesY - 40) return true;
        for (int x = left; x <= right; x++)
        for (int y = top; y <= bottom;)
        {
            var page = Find(x, y, false);
            if (page is null) return false;
            ITile? reference = null;
            int remaining = Math.Min(Math.Min(bottom - y + 1, Height - y), Side - (y & Mask));
            int start = Cell(x, y);
            lock (page.Gate)
            {
                ReadOnlySpan<PageCell> cells = page.Values.AsSpan();
                for (int i = start; i < start + remaining; i++)
                {
                    ++y;
                    if (!page.IsPrivate(i))
                    {
                        reference = page.References?[i];
                        if (reference is null) return false;
                        break;
                    }
                    if (cells.IsEmpty) continue;
                    ref readonly var cell = ref cells[i];
                    if ((cell.STileHeader & 0x60) == 0x20 && Native.tileSolid[cell.Type] &&
                        !Native.tileSolidTop[cell.Type]) return true;
                }
            }
            // A plugin tile can call back into the grid. Never invoke it under the page lock.
            if (reference is not null && reference.active() && !reference.inActive() &&
                Native.tileSolid[reference.type] && !Native.tileSolidTop[reference.type]) return true;
        }
        return false;
    }
}
