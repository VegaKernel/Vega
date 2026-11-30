using Terraria;
using TileGrid = TerrariaRuntime.ICollection<Terraria.ITile>;
using Native = Terraria.Main;

namespace Vega.Terraria.Worlds;

/// <summary>Unexposed cells are values. Once a native reference escapes, it owns the cell until replacement.</summary>
internal sealed class PackedNativeTileCollection : TileGrid
{
    private const int Shift = 6;
    private const int Side = 1 << Shift;
    private const int Mask = Side - 1;
    private const int Count = Side * Side;
    private readonly int pageRows;
    private readonly Page?[] pages;
    private bool hasCustomTiles;

    internal PackedNativeTileCollection(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        Width = width;
        Height = height;
        pageRows = PagesFor(height);
        pages = new Page?[checked(PagesFor(width) * pageRows)];
    }

    public int Width { get; }
    public int Height { get; }

    private sealed class Page
    {
        internal readonly Lock Gate = new();
        internal readonly ulong[] Private = new ulong[Count / 64];
        internal PackedTile[]? Values;
        internal ITile?[]? References;

        internal bool IsPrivate(int i) => (Private[i >> 6] & (1ul << (i & 63))) != 0;
        internal void SetValue(int i, PackedTile value)
        {
            Private[i >> 6] |= 1ul << (i & 63);
            if (Values is not null || value != default)
                (Values ??= new PackedTile[Count])[i] = value;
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
                (page.Values?[i] ?? default).CopyTo(tile);
                var references = page.References ??= new ITile?[Count];
                Volatile.Write(ref references[i], tile);
                page.Private[i >> 6] &= ~(1ul << (i & 63));
                return tile;
            }
        }
        set
        {
            var page = Find(x, y, value is not null);
            if (page is null) return;
            int i = Cell(x, y);
            lock (page.Gate)
            {
                if (value is not null && value.GetType() != typeof(Tile)) Volatile.Write(ref hasCustomTiles, true);
                if (page.References is not null || value is not null)
                {
                    var references = page.References ??= new ITile?[Count];
                    Volatile.Write(ref references[i], value);
                }
                page.Private[i >> 6] &= ~(1ul << (i & 63));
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
            value = page.Values?[i] ?? default;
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
            var value = page.Values?[i] ?? default;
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
            if (!first.IsPrivate(head) || (first.Values?[head] ?? default) != default) return false;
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
        for (int y = top; y <= bottom; y++)
        {
            if (!Inspect(x, y, out var reference, out var value)) return false;
            if (reference is not null)
            {
                if (reference.active() && !reference.inActive() && Native.tileSolid[reference.type] &&
                    !Native.tileSolidTop[reference.type]) return true;
            }
            else if ((value.STileHeader & 0x60) == 0x20 && Native.tileSolid[value.Type] && !Native.tileSolidTop[value.Type])
                return true;
        }
        return false;
    }
}
