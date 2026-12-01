using Vega.Contracts.Scenes;

namespace Vega.Contracts.Worlds;

/// <summary>Detached RGB24 map pixels in row-major order, using the native map palette at full brightness.</summary>
/// <param name="WorldId">Hosted world.</param>
/// <param name="WorldFileId">Persistent identity of the world whose pixels were sampled.</param>
/// <param name="Bounds">Sampled tile rectangle.</param>
/// <param name="Rgb24">Three bytes per tile: red, green, blue.</param>
public sealed record WorldMapColorSnapshot(WorldId WorldId, Guid? WorldFileId, SceneBounds Bounds, ReadOnlyMemory<byte> Rgb24);

public interface IWorldMapColors
{
    ValueTask<WorldMapColorSnapshot?> CaptureAsync(WorldId world, SceneBounds bounds, CancellationToken cancellationToken = default);
}
