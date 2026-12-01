using System.Runtime.InteropServices;
using Terraria;
using TileGrid = TerrariaRuntime.ICollection<Terraria.ITile>;

namespace Vega.Terraria.Worlds;

/// <summary>
/// Experimental value-assignment storage with coordinate-bound native Tile adapters.
/// Page arrays own the canonical payload. A retained adapter keeps its page alive.
/// </summary>
internal sealed class CompactNativeTileCollection : TileGrid
{
    private const int Side = 64;
    private const int CellsPerPage = Side * Side;
    private const int CacheSize = 65_536;
    private readonly Page?[] pages;
    private readonly int pageRows;
    // A bounded cache retains hot coordinate adapters, never rebinds an issued one.
    private readonly TileReference?[] cache = new TileReference?[CacheSize];

    public CompactNativeTileCollection(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Width = width;
        Height = height;
        pageRows = (height - 1) / Side + 1;
        pages = new Page?[checked(((width - 1) / Side + 1) * pageRows)];
    }

    public int Width { get; }
    public int Height { get; }

    private sealed class Page
    {
        internal readonly Cell[] Data = new Cell[CellsPerPage];
        internal readonly long[] Present = new long[CellsPerPage / 64];

        internal bool Contains(int index) =>
            (Volatile.Read(ref Present[index >> 6]) & (1L << (index & 63))) != 0;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct Cell
    {
        internal ushort Type, Wall, Header;
        internal short FrameX, FrameY;
        internal byte Liquid, Header1, Header2, Header3;

        internal static Cell Read(ITile tile) => tile is TileReference reference
            ? reference.Value
            : new Cell
            {
                Type = tile.type, Wall = tile.wall, Header = tile.sTileHeader,
                FrameX = tile.frameX, FrameY = tile.frameY, Liquid = tile.liquid,
                Header1 = tile.bTileHeader, Header2 = tile.bTileHeader2, Header3 = tile.bTileHeader3
            };
    }

    public ITile this[int x, int y]
    {
        get
        {
            var page = FindPage(x, y, false);
            int index = CellIndex(x, y);
            if (page is null || !page.Contains(index)) return null!;
            int slot = (x * Height + y) & (CacheSize - 1);
            var cached = Volatile.Read(ref cache[slot]);
            if (cached is not null && cached.Matches(page.Data, index)) return cached;
            var reference = new TileReference(page.Data, index);
            Volatile.Write(ref cache[slot], reference);
            return reference;
        }
        set
        {
            var page = FindPage(x, y, value is not null);
            if (page is null) return;
            int index = CellIndex(x, y);
            if (value is null)
            {
                page.Data[index] = default;
                Interlocked.And(ref page.Present[index >> 6], ~(1L << (index & 63)));
                return;
            }
            page.Data[index] = Cell.Read(value);
            Interlocked.Or(ref page.Present[index >> 6], 1L << (index & 63));
        }
    }

    private Page? FindPage(int x, int y, bool create)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) throw new IndexOutOfRangeException();
        ref var slot = ref pages[(x / Side) * pageRows + y / Side];
        var page = Volatile.Read(ref slot);
        if (page is not null || !create) return page;
        var fresh = new Page();
        return Interlocked.CompareExchange(ref slot, fresh, null) ?? fresh;
    }

    private static int CellIndex(int x, int y) => (x & (Side - 1)) * Side + (y & (Side - 1));

    private sealed class TileReference(Cell[] cells, int index) : Tile
    {
        internal ref Cell Value => ref cells[index];
        internal bool Matches(Cell[] data, int offset) => ReferenceEquals(cells, data) && index == offset;

        public override ushort type { get => Value.Type; set => Value.Type = value; }
        public override ushort wall { get => Value.Wall; set => Value.Wall = value; }
        public override ushort sTileHeader { get => Value.Header; set => Value.Header = value; }
        public override short frameX { get => Value.FrameX; set => Value.FrameX = value; }
        public override short frameY { get => Value.FrameY; set => Value.FrameY = value; }
        public override byte liquid { get => Value.Liquid; set => Value.Liquid = value; }
        public override byte bTileHeader { get => Value.Header1; set => Value.Header1 = value; }
        public override byte bTileHeader2 { get => Value.Header2; set => Value.Header2 = value; }
        public override byte bTileHeader3 { get => Value.Header3; set => Value.Header3 = value; }

        // The generated Tile constructor calls Initialise before the adapter fields are assigned.
        public override void Initialise() { }
        public override void ClearEverything() => Value = default;
        public override void CopyFrom(ITile source) => Value = Cell.Read(source);
        public override object Clone()
        {
            var result = new Tile();
            PackedTile.From(this).CopyTo(result);
            return result;
        }
    }
}
