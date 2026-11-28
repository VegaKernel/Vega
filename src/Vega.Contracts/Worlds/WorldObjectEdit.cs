using Vega.Contracts.Scenes;

namespace Vega.Contracts.Worlds;

/// <summary>Detached persistent state at one object footprint. Registration is host-encoded and may
/// be stored verbatim by a plugin. A null registration describes the footprint after removal or before placement.</summary>
public sealed record WorldObjectImage(SceneTileArea Tiles, string? Registration);

public sealed record WorldObjectEdit(WorldId WorldId, Guid WorldFileId, SceneBounds Bounds,
    WorldObjectImage Before, WorldObjectImage After);

public sealed record WorldObjectReplayResult(WorldTileMutationStatus Status, string? ErrorCode = null);
