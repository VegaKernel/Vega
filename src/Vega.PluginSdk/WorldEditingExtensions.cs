using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.PluginSdk;

/// <summary>Disjoint persistent cell and native-object changes from one observed interaction.</summary>
public sealed record WorldJournalProjection(WorldTileJournalEdit Cells, IReadOnlyList<WorldObjectEdit> Objects, bool Complete);

/// <summary>Convenience operations over the authoritative compare-and-apply world API.</summary>
public static class WorldEditingExtensions
{
    /// <summary>Copies static tiles and native object registrations into a detached clipboard.</summary>
    public static async ValueTask<WorldSectionImage?> CopyAsync(this IPluginWorldTiles tiles, SceneBounds bounds,
        CancellationToken cancellationToken = default) =>
        (await tiles.CaptureSectionAsync(bounds, cancellationToken).ConfigureAwait(false))?.Image;

    /// <summary>Fills a region with a tile, removing registered objects in that area. The exact editor and build policy are rechecked at commit.</summary>
    public static async ValueTask<WorldSectionEditResult> FillAsync(this IPluginWorldTiles tiles, PluginPlayer editor,
        SceneBounds bounds, SceneTile tile, CancellationToken cancellationToken = default)
    {
        var before = await tiles.CaptureSectionAsync(bounds, cancellationToken).ConfigureAwait(false);
        if (before is null) return new(WorldTileMutationStatus.NotFound, ErrorCode: "world.sections.unavailable");
        var replacement = new WorldSectionImage(SceneTileArea.Fill(bounds.Width, bounds.Height, tile), []);
        return await tiles.ReplaceSectionAsync(editor.Snapshot, before, replacement, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Clears tiles and registered objects, subject to the same checked editor policy as FillAsync.</summary>
    public static ValueTask<WorldSectionEditResult> ClearAsync(this IPluginWorldTiles tiles, PluginPlayer editor,
        SceneBounds bounds, CancellationToken cancellationToken = default) =>
        tiles.FillAsync(editor, bounds, SceneTile.Air, cancellationToken);
    /// <summary>Captures the full destination including registrations, then conditionally pastes a static clipboard with editor authorization.</summary>
    public static async ValueTask<WorldSectionEditResult> PasteSectionAsync(this IPluginWorldTiles tiles, PluginPlayer editor,
        int x, int y, WorldSectionImage image, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        var before = await tiles.CaptureSectionAsync(new SceneBounds(x, y, image.Tiles.Width, image.Tiles.Height), cancellationToken).ConfigureAwait(false);
        return before is null ? new(WorldTileMutationStatus.NotFound, ErrorCode: "world.sections.unavailable")
            : await tiles.ReplaceSectionAsync(editor.Snapshot, before, image, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reverses a successful static section edit. Retain the returned receipt to reverse again (redo); stale contents or worlds conflict.</summary>
    public static ValueTask<WorldSectionEditResult> ReverseSectionAsync(this IPluginWorldTiles tiles, PluginPlayer editor,
        WorldSectionEditResult receipt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.Status != WorldTileMutationStatus.Applied || receipt.Before is not { } before || receipt.After is not { } after ||
            before.WorldId != after.WorldId || before.InstanceId != after.InstanceId || before.Bounds != after.Bounds)
            return ValueTask.FromResult(new WorldSectionEditResult(WorldTileMutationStatus.Invalid, ErrorCode: "world.sections.invalid_receipt"));
        return tiles.ReplaceSectionAsync(editor.Snapshot, after, before.Image, cancellationToken);
    }

    /// <summary>Projects an observation for durable History storage. Object footprints are owned by object replay, never duplicated in the ordinary-cell journal. Null means no persistent world identity. Incomplete projections are for inspection, not replay.</summary>
    public static WorldJournalProjection? CreateJournal(this PlayerTileChangesCommittedEvent observation)
    {
        if (observation.WorldFileId is not { } file || file == Guid.Empty) return null;
        var objects = new List<WorldObjectEdit>(observation.ObjectChanges.Count);
        HashSet<(int X, int Y)>? covered = null;
        bool complete = observation.ObjectCaptureComplete;
        foreach (var item in observation.ObjectChanges)
        {
            if (item.WorldId != observation.Intent.WorldId || item.WorldFileId != file ||
                item.Bounds.Width <= 0 || item.Bounds.Height <= 0 ||
                (long)item.Bounds.Width * item.Bounds.Height > WorldTileOperationLimits.MaximumJournalArea)
            { complete = false; continue; }
            objects.Add(item);
            covered ??= [];
            for (int y = 0; y < item.Bounds.Height; y++)
            for (int x = 0; x < item.Bounds.Width; x++)
                if (!covered.Add((checked(item.Bounds.X + x), checked(item.Bounds.Y + y)))) complete = false;
        }
        IReadOnlyList<PlayerTileCellChange> cells = covered is null ? observation.Changes : Array.AsReadOnly(observation.Changes
            .Where(cell => !covered.Contains((cell.Position.X, cell.Position.Y))).ToArray());
        return new(new(observation.Intent.WorldId, file, observation.ObservedBounds, cells), objects.AsReadOnly(), complete);
    }
}
