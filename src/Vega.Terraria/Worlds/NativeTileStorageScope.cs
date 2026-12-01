using static Vega.Contracts.Localization.VegaText;
using TileGrid = TerrariaRuntime.ICollection<Terraria.ITile>;

namespace Vega.Terraria.Worlds;

/// <summary>Installs the selected grid during native world construction.</summary>
public sealed class NativeTileStorageScope : IDisposable
{
    private const string CanonicalSource = "System.Void Terraria.Main::.cctor()";
    private readonly bool packed;
    private readonly bool compact;
    private TileGrid? created;
    private bool attached = true;

    public NativeTileStorageScope(bool packed = false, bool compact = false)
    {
        if (packed && compact) throw new ArgumentException("Packed and compact tile storage cannot both be selected.");
        this.packed = packed;
        this.compact = compact;
        global::TerrariaRuntime.DefaultCollection<global::Terraria.ITile>.OnCreateCollection += OnCreate;
    }

    public TileGrid Complete()
    {
        try
        {
            // The caller must set the native save path first. If Main was initialized by
            // another owner, do not replace its collection or silently report success.
            var canonical = global::Terraria.Main.tile;
            if (created is null || !ReferenceEquals(created, canonical))
                throw new InvalidOperationException(GetText("Paged tile storage could not be installed before native Main.tile initialization."));
            return created;
        }
        finally { Dispose(); }
    }

    public void Dispose()
    {
        if (!attached) return;
        attached = false;
        global::TerrariaRuntime.DefaultCollection<global::Terraria.ITile>.OnCreateCollection -= OnCreate;
    }

    private TileGrid OnCreate(int width, int height, string source)
    {
        if (!string.Equals(source, CanonicalSource, StringComparison.Ordinal)) return null!;
        if (created is not null) throw new InvalidOperationException(GetText("Native canonical tile collection was requested twice."));
        if (compact)
        {
            created = new CompactNativeTileCollection(width, height);
            return created;
        }
#if NATIVE_TILE_DATA
        if (packed && global::TerrariaRuntime.Hooks.Tile.Create is not null)
            throw new NotSupportedException("A structural world requires a native tile factory.");
        created = packed ? new PackedNativeTileCollection(width, height, nativeValuesOnly: true) : new PagedNativeTileCollection(width, height);
#else
        created = packed ? new PackedNativeTileCollection(width, height) : new PagedNativeTileCollection(width, height);
#endif
        return created;
    }
}
