using Vega.Contracts.Players;
using Vega.Contracts.Scenes;

namespace Vega.Contracts.Worlds;

public enum WorldSchematicCaptureStatus { Captured, Busy, Unavailable, Invalid }

/// <summary>Detached encoded schematic data owned by the caller.</summary>
public sealed record WorldSchematicCaptureResult(WorldSchematicCaptureStatus Status,
    ReadOnlyMemory<byte> Data = default, string? Error = null);

public enum WorldSchematicPlacementStatus { Applied, Busy, Unavailable, Invalid, Failed }
public sealed record WorldSchematicPlacementResult(WorldSchematicPlacementStatus Status, int NpcsPlaced = 0, string? Error = null)
{
    /// <summary>Previously active NPCs displaced by a committed paste.</summary>
    public int NpcsRemoved { get; init; }
    /// <summary>Previously active dropped items displaced by a committed paste.</summary>
    public int WorldItemsRemoved { get; init; }
}

public interface IWorldSchematicService
{
    ValueTask<byte[]> ImportWorldEditAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
    ValueTask<WorldSectionImage> ReadClipboardAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
    ValueTask<WorldSchematicCaptureResult> CaptureAsync(WorldId worldId, SceneBounds bounds, bool includeActors,
        CancellationToken cancellationToken = default);
    ValueTask<WorldSchematicPlacementResult> PlaceAsync(WorldId worldId, ReadOnlyMemory<byte> data, int x, int y,
        CancellationToken cancellationToken = default) => ValueTask.FromResult(new WorldSchematicPlacementResult(WorldSchematicPlacementStatus.Unavailable));
    ValueTask<WorldSchematicPlacementResult> PlaceAsync(WorldId worldId, PlayerSnapshot editor, ReadOnlyMemory<byte> data, int x, int y,
        CancellationToken cancellationToken = default) => ValueTask.FromResult(new WorldSchematicPlacementResult(WorldSchematicPlacementStatus.Unavailable));
}
