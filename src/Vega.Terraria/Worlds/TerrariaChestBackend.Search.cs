using Terraria;
using Terraria.ID;
using Vega.Contracts.Worlds;

namespace Vega.Terraria.Worlds;

public sealed partial class TerrariaChestBackend
{
    public ValueTask<ChestSearchMatch?> FindAtAsync(WorldId world, int x, int y, CancellationToken cancellationToken = default) =>
        DispatchAsync("chest.find", () => world == worldId ? FindAt(x, y) : null, cancellationToken);

    private ChestSearchMatch? FindAt(int x, int y)
    {
        dispatcher.AssertGameThread();
        // Chest and dresser frames have different widths; resolve the selected
        // native tile's own origin rather than finding a neighboring registration.
        return NativeContainerRegistry.TryOriginAt(x, y, out var origin) &&
            TryFind(new(worldId, origin.X, origin.Y), out _, out var chest) && chest is not null
            ? Describe(chest) : null;
    }

    public ValueTask<ChestSearchPage?> SearchAsync(WorldId world, ChestSearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegative(query.Offset);
        if (query.Limit is < 1 or > 256 || query.ItemType is int type && (type <= 0 || type >= ItemID.Count) ||
            query.Bounds is { } bounds && (bounds.Width <= 0 || bounds.Height <= 0))
            throw new ArgumentException("Invalid chest search query.", nameof(query));
        return DispatchAsync("chest.search", () => world == worldId ? Search(query) : null, cancellationToken);
    }

    private ChestSearchPage Search(ChestSearchQuery query)
    {
        dispatcher.AssertGameThread();
        var matches = new List<ChestSearchMatch>(query.Limit);
        int skip = query.Offset;
        foreach (var chest in Main.chest)
        {
            if (chest is null || !NativeContainerRegistry.TryResolveSlot(chest.index, out var registered) ||
                !ReferenceEquals(registered, chest) || !NativeContainerRegistry.ValidStorage(chest) || query.Bounds is { } bounds &&
                (chest.x < bounds.X || chest.x >= (long)bounds.X + bounds.Width ||
                 chest.y < bounds.Y || chest.y >= (long)bounds.Y + bounds.Height) ||
                query.NameContains is { } name && !(chest.name ?? string.Empty).Contains(name, StringComparison.OrdinalIgnoreCase) ||
                query.ItemType is int type && !ContainsItem(chest, type)) continue;
            if (skip > 0) { skip--; continue; }
            if (matches.Count == query.Limit)
                return new(matches.AsReadOnly(), checked(query.Offset + matches.Count));
            matches.Add(Describe(chest));
        }
        return new(matches.AsReadOnly(), null);
    }

    private static bool ContainsItem(Chest chest, int type)
    {
        if (chest.item is not { } items) return false;
        foreach (var item in items)
            if (item is { stack: > 0 } && item.type == type) return true;
        return false;
    }

    private ChestSearchMatch Describe(Chest chest) => new(new(worldId, chest.x, chest.y), chest.name ?? string.Empty);
}
