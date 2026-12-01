using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ObjectData;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.Terraria.Worlds;

public sealed partial class TerrariaChestBackend
{
    public ValueTask<ChestMutationResult> PlaceAsync(WorldId world, ChestPlacementRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Items?.Count > Chest.DefaultMaxItems || request.Name?.Trim().Length > Chest.MaxNameLength)
            return ValueTask.FromResult(InvalidPlacement());
        // The caller may mutate its list while the operation waits on the game thread.
        request = request with { Items = request.Items?.ToArray() ?? [] };
        if (!ValidItems(request.Items!, Chest.DefaultMaxItems)) return ValueTask.FromResult(InvalidPlacement());
        return DispatchAsync("chest.place", () => Place(world, request), cancellationToken,
            new(ChestMutationStatus.Failed, ErrorCode: "chest.dispatcher_unavailable"),
            new(ChestMutationStatus.Cancelled, ErrorCode: "chest.cancelled"));
    }

    private ChestMutationResult Place(WorldId world, ChestPlacementRequest request)
    {
        dispatcher.AssertGameThread();
        if (world != worldId || request.TileType is not (TileID.Containers or TileID.Containers2) || request.Style < 0 ||
            !WorldGen.InWorld(request.X, request.Y, 5) ||
            request.Style > 0 && !ContentSamples.ItemsByType.Values.Any(item => item.createTile == request.TileType && item.placeStyle == request.Style) ||
            TileObjectData.GetTileData(request.TileType, request.Style, 0) is not { Width: 2, Height: 2 } data)
            return InvalidPlacement();

        int x = request.X, y = request.Y;
        var identity = new ChestIdentity(world, x, y);
        var grid = Main.tile;
        bool free = false;
        foreach (var existing in Main.chest)
        {
            if (existing is null) { free = true; continue; }
            if (existing.x <= x + 1 && existing.x + 1 >= x && existing.y <= y + 1 && existing.y + 1 >= y)
                return InvalidPlacement();
        }
        if (!free || grid[x, y + 2] is null || grid[x + 1, y + 2] is null) return InvalidPlacement();
        var before = new PackedTile[4];
        for (int dy = 0; dy < 2; dy++)
        for (int dx = 0; dx < 2; dx++)
        {
            if (grid[x + dx, y + dy] is not { } tile || tile.active())
                return InvalidPlacement();
            before[dy * 2 + dx] = PackedTile.From(tile);
        }

        int slot = -1;
        ChestSnapshot after;
        try
        {
            slot = WorldGen.PlaceChest(x + data.Origin.X, y + data.Origin.Y, request.TileType, false, request.Style);
            if ((uint)slot >= (uint)Main.chest.Length || Main.chest[slot] is not { } chest || chest.x != x || chest.y != y)
                return Rollback();
            for (int dy = 0; dy < 2; dy++)
            for (int dx = 0; dx < 2; dx++)
                if (grid[x + dx, y + dy] is not { } tile || !tile.active() || tile.type != request.TileType)
                    return Rollback();
            if (!ValidItems(request.Items!, chest.item.Length)) return Rollback();
            ApplyContents(chest, request.Items!, request.Name);
            long fingerprint = Fingerprint(chest);
            // A re-created chest at identical coordinates/content must not reuse the previous revision.
            var version = versions.AddOrUpdate(identity, static (_, value) => new VersionState(1, value),
                static (_, old, value) => new VersionState(checked(old.Revision + 1), value), fingerprint);
            after = Snapshot(identity, chest, version.Revision);
        }
        catch
        {
            return Rollback();
        }

        // Notify only after the native registry, tiles, contents and revision have committed.
        try
        {
            if (Main.netMode == 2) TerrariaWorldTileService.SyncSection(new SceneBounds(x, y, 2, 2), []);
        }
        catch
        {
            return new(ChestMutationStatus.Applied, After: after, ErrorCode: "chest.sync_failed");
        }
        return new(ChestMutationStatus.Applied, After: after);

        ChestMutationResult Rollback()
        {
            int registered = Chest.FindChest(x, y);
            if ((uint)registered < (uint)Main.chest.Length && Main.chest[registered] is { } chest && chest.x == x && chest.y == y)
                Chest.RemoveChest(registered);
            for (int dy = 0; dy < 2; dy++)
            for (int dx = 0; dx < 2; dx++) before[dy * 2 + dx].CopyTo(grid[x + dx, y + dy]);
            return new(ChestMutationStatus.Rejected, ErrorCode: "chest.placement_failed");
        }
    }

    private static ChestMutationResult InvalidPlacement() => new(ChestMutationStatus.Invalid, ErrorCode: "chest.invalid_placement");
}
