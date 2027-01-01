using static Vega.Contracts.Localization.VegaText;
using TerraRuntime.Schematics;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;

namespace Vega.Modules.Scenes;

/// <summary>Shares the bounded schematic lane with operator commands.</summary>
public sealed class SchematicSnapshotService(WorldId worldId, ISchematicCaptureSource source,
    IGameThreadDispatcher dispatcher, Func<SchematicDocument, SceneTileArea, SceneBounds, WorldSchematicPlacementResult>? place = null,
    Func<ReadOnlyMemory<byte>, CancellationToken, SchematicDocument>? readWorldEdit = null,
    Func<SchematicDocument, SceneTileArea, WorldSectionImage>? projectClipboard = null,
    Func<PlayerSnapshot, SceneBounds, bool>? authorizePlacement = null) : IWorldSchematicService
{
    public async ValueTask<byte[]> ImportWorldEditAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (readWorldEdit is null) throw new NotSupportedException();
        if (data.Length < 4 || data.Length > SchematicLimits.MaxFileBytes) throw new InvalidDataException(GetText("Invalid clipboard length."));
        if (!SchematicOperations.Gate.Wait(0, cancellationToken)) throw new InvalidOperationException(GetText("Another schematic operation is active."));
        try
        {
            return await Task.Run(() =>
            {
                var document = readWorldEdit(data, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return SchematicBinary.Serialize(document);
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { SchematicOperations.Gate.Release(); }
    }

    public async ValueTask<WorldSectionImage> ReadClipboardAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (projectClipboard is null || readWorldEdit is null) throw new NotSupportedException();
        if (data.Length < 4 || data.Length > SchematicLimits.MaxFileBytes) throw new InvalidDataException(GetText("Invalid clipboard length."));
        if (!await SchematicOperations.Gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException(GetText("Another schematic operation is active."));
        try
        {
            var (document, tiles) = await Task.Run(() =>
            {
                var doc = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(data.Span) == SchematicBinary.Magic
                    ? SchematicBinary.Deserialize(data.Span, WorldTileOperationLimits.MaximumTiles) : readWorldEdit(data, cancellationToken);
                if (doc.Tiles.Length > WorldTileOperationLimits.MaximumTiles) throw new InvalidDataException(GetText("Clipboard exceeds the edit limit."));
                return (doc, SchematicSceneProjection.CreateMaterialization(doc, 0, 0).Tiles);
            }, cancellationToken).ConfigureAwait(false);
            return await DispatchAsync<WorldSectionImage?>(() => projectClipboard(document, tiles), null, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException(GetText("Game thread unavailable."));
        }
        finally { SchematicOperations.Gate.Release(); }
    }

    public async ValueTask<WorldSchematicCaptureResult> CaptureAsync(WorldId requestedWorld, SceneBounds bounds, bool includeActors = true,
        CancellationToken cancellationToken = default)
    {
        if (requestedWorld != worldId) return new(WorldSchematicCaptureStatus.Invalid, Error: GetText("World is not owned by this process."));
        cancellationToken.ThrowIfCancellationRequested();
        if (!SchematicOperations.Gate.Wait(0)) return new(WorldSchematicCaptureStatus.Busy);
        try
        {
            var document = await CaptureDocumentAsync(new(bounds.X, bounds.Y, bounds.Width, bounds.Height), cancellationToken, includeActors).ConfigureAwait(false);
            if (document is null) return new(WorldSchematicCaptureStatus.Unavailable);
            byte[] encoded = await Task.Run(() => SchematicBinary.Serialize(document), cancellationToken).ConfigureAwait(false);
            return new(WorldSchematicCaptureStatus.Captured, encoded);
        }
        catch (Exception ex) when (ex is ArgumentException or SchematicFormatException or OverflowException)
        { return new(WorldSchematicCaptureStatus.Invalid, Error: ex.Message); }
        finally { SchematicOperations.Gate.Release(); }
    }

    public ValueTask<WorldSchematicPlacementResult> PlaceAsync(WorldId requestedWorld, ReadOnlyMemory<byte> data,
        int x, int y, CancellationToken cancellationToken = default)
        => PlaceDataAsync(requestedWorld, null, data, x, y, cancellationToken);

    public ValueTask<WorldSchematicPlacementResult> PlaceAsync(WorldId requestedWorld, PlayerSnapshot editor, ReadOnlyMemory<byte> data,
        int x, int y, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(editor);
        return PlaceDataAsync(requestedWorld, editor, data, x, y, cancellationToken);
    }

    private async ValueTask<WorldSchematicPlacementResult> PlaceDataAsync(WorldId requestedWorld, PlayerSnapshot? editor, ReadOnlyMemory<byte> data,
        int x, int y, CancellationToken cancellationToken)
    {
        if (requestedWorld != worldId)
            return new(WorldSchematicPlacementStatus.Unavailable, Error: GetText("World is not owned by this process."));
        if (editor is not null && (editor.WorldId != worldId || editor.SessionId is null || authorizePlacement is null))
            return new(WorldSchematicPlacementStatus.Invalid, Error: GetText("Editor is not authorized to place the schematic."));
        if (data.Length > SchematicLimits.MaxFileBytes) return new(WorldSchematicPlacementStatus.Invalid, Error: GetText("Schematic exceeds its file-size limit."));
        return await PlaceCoreAsync(() => SchematicBinary.Deserialize(data.Span, WorldTileOperationLimits.MaximumTiles), x, y, cancellationToken, editor).ConfigureAwait(false);
    }

    internal ValueTask<WorldSchematicPlacementResult> PlaceFileAsync(string path, int x, int y, CancellationToken cancellationToken) =>
        PlaceCoreAsync(() => SchematicFile.Load(path), x, y, cancellationToken);

    /// <summary>Reserve the exact decoded rectangle on the game thread before editing any tiles.
    /// A failed paste releases the reservation in the same turn.</summary>
    public ValueTask<WorldSchematicPlacementResult> PlaceRoomAsync(string path, int x, int y,
        Func<SceneBounds, ISandboxScene> reserve, CancellationToken cancellationToken) =>
        PlaceCoreAsync(() => SchematicFile.Load(path), x, y, cancellationToken, reserve: reserve);

    public ValueTask<WorldSchematicPlacementResult> CopyRoomAsync(SceneBounds template, int x, int y,
        Func<SceneBounds, ISandboxScene> reserve, CancellationToken cancellationToken) =>
        PlaceCoreAsync(null, x, y, cancellationToken, reserve: reserve, template: template);

    private async ValueTask<WorldSchematicPlacementResult> PlaceCoreAsync(Func<SchematicDocument>? load,
        int x, int y, CancellationToken cancellationToken, PlayerSnapshot? editor = null,
        Func<SceneBounds, ISandboxScene>? reserve = null, SceneBounds? template = null)
    {
        if (place is null)
            return new(WorldSchematicPlacementStatus.Unavailable, Error: GetText("Native placement is unavailable."));
        cancellationToken.ThrowIfCancellationRequested();
        if (!SchematicOperations.Gate.Wait(0)) return new(WorldSchematicPlacementStatus.Busy);
        try
        {
            if (template is { } area)
            {
                if ((long)area.Width * area.Height > WorldTileOperationLimits.MaximumTiles)
                    return new(WorldSchematicPlacementStatus.Invalid, Error: GetText("Schematic exceeds the native region operation limit."));
                var captured = await CaptureDocumentAsync(new(area.X, area.Y, area.Width, area.Height), cancellationToken,
                    includeActors: false).ConfigureAwait(false);
                if (captured is null) return new(WorldSchematicPlacementStatus.Unavailable);
                if (captured.Chests.Length > 0 || captured.TileEntities.Length > 0)
                    return new(WorldSchematicPlacementStatus.Invalid, Error: GetText("Room templates cannot contain chests or tile entities."));
                load = () => captured;
            }
            var prepared = await Task.Run(() =>
            {
                // As with other async memory APIs, the caller retains the input until completion.
                var document = load!();
                if (document.Tiles.Length > WorldTileOperationLimits.MaximumTiles)
                    throw new SchematicFormatException(GetText("Schematic exceeds the native region operation limit."));
                var projection = SchematicSceneProjection.CreateMaterialization(document, x, y);
                return (Document: document, projection.Tiles, projection.Bounds);
            }, cancellationToken).ConfigureAwait(false);
            return await DispatchAsync(() =>
            {
                if (editor is not null && authorizePlacement?.Invoke(editor, prepared.Bounds) != true)
                    return new(WorldSchematicPlacementStatus.Invalid, Error: GetText("Editor is not authorized to place the schematic."));
                var room = reserve?.Invoke(prepared.Bounds);
                try
                {
                    var result = place(prepared.Document, prepared.Tiles, prepared.Bounds);
                    if (result.Status == WorldSchematicPlacementStatus.Applied) room = null;
                    return result;
                }
                finally { room?.Dispose(); }
            }, new WorldSchematicPlacementResult(WorldSchematicPlacementStatus.Unavailable), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or SchematicFormatException or OverflowException or IOException or UnauthorizedAccessException)
        { return new(WorldSchematicPlacementStatus.Invalid, Error: ex.Message); }
        finally { SchematicOperations.Gate.Release(); }
    }

    // Caller owns the single operation admission for capture plus downstream encoding or file output.
    internal ValueTask<SchematicDocument?> CaptureDocumentAsync(SchematicBounds bounds, CancellationToken cancellationToken, bool includeActors = true)
    {
        bounds.Validate();
        return DispatchAsync<SchematicDocument?>(() => source.Capture(bounds, includeActors), null, cancellationToken);
    }

    private ValueTask<T> DispatchAsync<T>(Func<T> action, T unavailable, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!dispatcher.IsGameThreadKnown) return ValueTask.FromResult(unavailable);
        if (dispatcher.IsGameThread) return ValueTask.FromResult(action());
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryPost("schematic.world-operation", () =>
        {
            if (cancellationToken.IsCancellationRequested) completion.TrySetCanceled(cancellationToken);
            else
            {
                try { completion.TrySetResult(action()); }
                catch (Exception ex) { completion.TrySetException(ex); }
            }
        })) return ValueTask.FromResult(unavailable);
        return new(completion.Task);
    }
}
