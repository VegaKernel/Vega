using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.Terraria.Worlds;

public sealed partial class TerrariaWorldTileService
{
    public ValueTask<WorldTileMutationResult> ReplayTilesAsync(WorldTileJournalEdit edit, bool undo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        long area = (long)edit.Bounds.Width * edit.Bounds.Height;
        if (edit.WorldId != worldId || edit.WorldFileId == Guid.Empty || edit.Bounds.Width <= 0 || edit.Bounds.Height <= 0 ||
            area > WorldTileOperationLimits.MaximumJournalArea || edit.Changes is not { Count: > 0 } || edit.Changes.Count > area)
            return ValueTask.FromResult(new WorldTileMutationResult(WorldTileMutationStatus.Invalid, ErrorCode: "world.tiles.invalid_journal"));

        // The plugin can reuse its own list as soon as the request is posted.
        var changes = edit.Changes.ToArray();
        return DispatchAsync("world.tiles.replay", () => Replay(edit.WorldFileId, edit.Bounds, changes, undo), cancellationToken,
            new(WorldTileMutationStatus.Failed, ErrorCode: "world.tiles.dispatcher_unavailable"),
            new(WorldTileMutationStatus.Cancelled, ErrorCode: "world.tiles.cancelled"));
    }

    private WorldTileMutationResult Replay(Guid file, SceneBounds bounds, PlayerTileCellChange[] changes, bool undo)
    {
        if (!ValidateBounds(bounds, out string? error))
            return new(WorldTileMutationStatus.Invalid, ErrorCode: error);
        var current = Capture(worldId, bounds);
        if (current is null || current.WorldFileId != file)
            return new(WorldTileMutationStatus.RevisionConflict, ErrorCode: "world.tiles.world_file_changed");

        var cells = current.Tiles.Tiles.ToArray();
        var touched = new bool[cells.Length];
        foreach (var change in changes)
        {
            var (x, y) = change.Position;
            if (!bounds.Contains(x, y) || !IsValid(change.Before) || !IsValid(change.After))
                return new(WorldTileMutationStatus.Invalid, ErrorCode: "world.tiles.invalid_journal_cell");
            if (TerrariaObjectRegistration.IsObject(change.Before) || TerrariaObjectRegistration.IsObject(change.After))
                return new(WorldTileMutationStatus.Invalid, ErrorCode: "world.tiles.object_requires_replay");
            int index = (y - bounds.Y) * bounds.Width + x - bounds.X;
            if (touched[index]) return new(WorldTileMutationStatus.Invalid, ErrorCode: "world.tiles.duplicate_cell");
            if (cells[index] != (undo ? change.After : change.Before))
                return new(WorldTileMutationStatus.RevisionConflict, current, ErrorCode: "world.tiles.revision_conflict");
            touched[index] = true;
            cells[index] = undo ? change.Before : change.After;
        }

        return ApplyReplacement(current, new(bounds.Width, bounds.Height, cells));
    }
}
