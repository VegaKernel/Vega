using System.Runtime.CompilerServices;
using System.Collections.Frozen;
using Vega.Contracts.Modules;
using Vega.Contracts.Players;
using Vega.Contracts.Regions;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.PluginSdk;

internal static partial class VegaPluginRuntime
{
    private sealed class PluginSchematics(IPluginWorldContext context) : IPluginWorldSchematics
    {
        public ValueTask<byte[]> ImportWorldEditAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
            context.RunWorldOperation(bound => (context.WorldServices.Schematics ?? throw new NotSupportedException()).ImportWorldEditAsync(data, bound), cancellationToken);

        public ValueTask<WorldSectionImage> ReadClipboardAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
            context.RunWorldOperation(bound => (context.WorldServices.Schematics ?? throw new NotSupportedException()).ReadClipboardAsync(data, bound), cancellationToken);

        public ValueTask<WorldSchematicCaptureResult> CaptureAsync(SceneBounds bounds, CancellationToken cancellationToken = default) =>
            Capture(bounds, true, cancellationToken);
        public ValueTask<WorldSchematicCaptureResult> CaptureStaticAsync(SceneBounds bounds, CancellationToken cancellationToken = default) =>
            Capture(bounds, false, cancellationToken);
        private ValueTask<WorldSchematicCaptureResult> Capture(SceneBounds bounds, bool includeActors, CancellationToken cancellationToken)
        {
            VegaPluginRuntimeServices current = context.WorldServices;
            return current.Schematics is { } schematics
                ? context.RunWorldOperation(bound => schematics.CaptureAsync(current.WorldId, bounds, includeActors, bound), cancellationToken) :
                ValueTask.FromResult(new WorldSchematicCaptureResult(WorldSchematicCaptureStatus.Unavailable));
        }
        public ValueTask<WorldSchematicPlacementResult> PlaceAsync(ReadOnlyMemory<byte> data, int x, int y, CancellationToken cancellationToken = default)
        {
            VegaPluginRuntimeServices current = context.WorldServices;
            return current.Schematics is { } schematics
                ? context.RunWorldOperation(bound => schematics.PlaceAsync(current.WorldId, data, x, y, bound), cancellationToken) :
                ValueTask.FromResult(new WorldSchematicPlacementResult(WorldSchematicPlacementStatus.Unavailable));
        }
        public ValueTask<WorldSchematicPlacementResult> PlaceAsync(PlayerSnapshot editor, ReadOnlyMemory<byte> data, int x, int y,
            CancellationToken cancellationToken = default)
        {
            var current = context.WorldServices;
            return current.Schematics is { } schematics
                ? context.RunWorldOperation(bound => schematics.PlaceAsync(current.WorldId, editor, data, x, y, bound), cancellationToken)
                : ValueTask.FromResult(new WorldSchematicPlacementResult(WorldSchematicPlacementStatus.Unavailable));
        }
    }

    private sealed class PluginEnvironment(IPluginWorldContext context) : IPluginWorldEnvironment
    {
        public ValueTask<int?> GetBestiaryKillCountAsync(int npcNetId, CancellationToken cancellationToken = default)
        {
            var current = context.WorldServices;
            return current.Environment is { } environment
                ? context.RunWorldOperation(bound => environment.GetBestiaryKillCountAsync(current.WorldId, npcNetId, bound), cancellationToken) : ValueTask.FromResult<int?>(null);
        }
        public ValueTask<WorldEnvironmentSnapshot?> CaptureAsync(CancellationToken cancellationToken = default)
        {
            VegaPluginRuntimeServices current = context.WorldServices;
            return current.Environment is { } environment
                ? context.RunWorldOperation(bound => environment.CaptureAsync(current.WorldId, bound), cancellationToken) :
                ValueTask.FromResult<WorldEnvironmentSnapshot?>(null);
        }

        public ValueTask<WorldEnvironmentMutationResult> PatchAsync(
            WorldEnvironmentPatch patch,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(patch);
            VegaPluginRuntimeServices current = context.WorldServices;
            return current.Environment is { } environment
                ? context.RunWorldOperation(bound => environment.PatchAsync(
                new WorldEnvironmentMutationRequest(current.WorldId, patch, Actor(context)),
                bound), cancellationToken) :
                ValueTask.FromResult(new WorldEnvironmentMutationResult(
                    WorldEnvironmentMutationStatus.DispatcherUnavailable,
                    ErrorCode: "world.environment.unavailable"));
        }
    }

    private sealed class PluginTiles(IPluginWorldContext context) : IPluginWorldTiles
    {
        public IPluginTileEvents Events => context.WorldEvents;

        public ValueTask<WorldObjectRepairResult> RepairObjectsAsync(PlayerSnapshot editor, SceneBounds bounds,
            WorldObjectRepairMode mode, WorldObjectKind kind = WorldObjectKind.All, CancellationToken token = default)
        {
            ArgumentNullException.ThrowIfNull(editor);
            var current = context.WorldServices;
            if (editor.WorldId != current.WorldId)
                return ValueTask.FromResult(new WorldObjectRepairResult(WorldTileMutationStatus.Invalid, ErrorCode: "world.sections.wrong_world"));
            return current.Tiles is { } tiles
                ? context.RunWorldOperation(bound => tiles.RepairObjectsAsync(editor, bounds, mode, kind, bound), token)
                : ValueTask.FromResult(new WorldObjectRepairResult(WorldTileMutationStatus.Failed, ErrorCode: "world.sections.unavailable"));
        }

        public ValueTask<WorldObjectRepairResult> RepairObjectsAsServerAsync(SceneBounds bounds, WorldObjectRepairMode mode,
            WorldObjectKind kind = WorldObjectKind.All, CancellationToken token = default) =>
            context.WorldServices.Tiles is { } tiles
                ? context.RunWorldOperation(bound => tiles.RepairObjectsAsServerAsync(bounds, mode, kind, bound), token)
                : ValueTask.FromResult(new WorldObjectRepairResult(WorldTileMutationStatus.Failed, ErrorCode: "world.sections.unavailable"));

        public ValueTask<WorldTileMutationResult> PlaceStyledTileAsync(PlayerSnapshot editor, WorldTileAreaSnapshot expected,
            int tileType, int style = 0, CancellationToken token = default)
        {
            var current = context.WorldServices;
            if (expected.WorldId != current.WorldId || editor.WorldId != current.WorldId)
                return ValueTask.FromResult(new WorldTileMutationResult(WorldTileMutationStatus.Invalid, ErrorCode: "world.tiles.wrong_world"));
            return current.Tiles is { } tiles
                ? context.RunWorldOperation(bound => tiles.PlaceStyledTileAsync(editor, expected, tileType, style, bound), token) :
                ValueTask.FromResult(new WorldTileMutationResult(WorldTileMutationStatus.Failed, ErrorCode: "world.tiles.unavailable"));
        }
        public ValueTask<WorldSectionSnapshot?> CaptureSectionAsync(SceneBounds bounds, CancellationToken token = default)
        {
            var current = context.WorldServices;
            return current.Tiles is { } tiles
                ? context.RunWorldOperation(bound => tiles.CaptureSectionAsync(current.WorldId, bounds, bound), token) : ValueTask.FromResult<WorldSectionSnapshot?>(null);
        }

        public ValueTask<WorldSectionEditResult> ReplaceSectionAsync(PlayerSnapshot editor, WorldSectionSnapshot expected,
            WorldSectionImage replacement, CancellationToken token = default, IReadOnlyList<WorldTilePlacement>? placements = null)
        {
            ArgumentNullException.ThrowIfNull(editor);
            return EditSectionAsync(editor, expected, replacement, token, placements);
        }

        public ValueTask<WorldSectionEditResult> ReplaceSectionAsServerAsync(WorldSectionSnapshot expected,
            WorldSectionImage replacement, CancellationToken token = default, IReadOnlyList<WorldTilePlacement>? placements = null) =>
            EditSectionAsync(null, expected, replacement, token, placements);

        private ValueTask<WorldSectionEditResult> EditSectionAsync(PlayerSnapshot? editor, WorldSectionSnapshot expected,
            WorldSectionImage replacement, CancellationToken token, IReadOnlyList<WorldTilePlacement>? placements)
        {
            var current = context.WorldServices;
            if (expected.WorldId != current.WorldId || editor is not null && editor.WorldId != current.WorldId)
                return ValueTask.FromResult(new WorldSectionEditResult(WorldTileMutationStatus.Invalid, ErrorCode: "world.sections.wrong_world"));
            return current.Tiles is { } tiles
                ? context.RunWorldOperation(bound => editor is null
                    ? tiles.ReplaceSectionAsServerAsync(expected, replacement, bound, placements)
                    : tiles.ReplaceSectionAsync(editor, expected, replacement, bound, placements), token) :
                ValueTask.FromResult(new WorldSectionEditResult(WorldTileMutationStatus.Failed, ErrorCode: "world.sections.unavailable"));
        }
        public ValueTask<WorldTileMutationResult> ReplayTilesAsync(WorldTileJournalEdit edit, bool undo, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(edit);
            var current = context.WorldServices;
            if (edit.WorldId != current.WorldId)
                return ValueTask.FromResult(new WorldTileMutationResult(WorldTileMutationStatus.Invalid, ErrorCode: "world.tiles.wrong_world"));
            return current.Tiles is { } tiles
                ? context.RunWorldOperation(bound => tiles.ReplayTilesAsync(edit, undo, bound), cancellationToken) :
                ValueTask.FromResult(new WorldTileMutationResult(WorldTileMutationStatus.Failed, ErrorCode: "world.tiles.unavailable"));
        }

        public ValueTask<WorldObjectReplayResult> ReplayObjectAsync(WorldObjectEdit edit, bool undo, CancellationToken token = default)
        {
            ArgumentNullException.ThrowIfNull(edit);
            var current = context.WorldServices;
            if (edit.WorldId != current.WorldId)
                return ValueTask.FromResult(new WorldObjectReplayResult(WorldTileMutationStatus.Invalid, "world.objects.wrong_world"));
            return current.Tiles is { } tiles
                ? context.RunWorldOperation(bound => tiles.ReplayObjectAsync(edit, undo, bound), token) :
                ValueTask.FromResult(new WorldObjectReplayResult(WorldTileMutationStatus.Failed, "world.objects.unavailable"));
        }

        public ValueTask<WorldTileAreaSnapshot?> CaptureAsync(
            SceneBounds bounds,
            CancellationToken cancellationToken = default)
        {
            VegaPluginRuntimeServices current = context.WorldServices;
            return current.Tiles is { } tiles
                ? context.RunWorldOperation(bound => tiles.CaptureAsync(current.WorldId, bounds, bound), cancellationToken) :
                ValueTask.FromResult<WorldTileAreaSnapshot?>(null);
        }

        public ValueTask<WorldTileMutationResult> ReplaceAsync(
            WorldTileAreaSnapshot expected,
            SceneTileArea replacement,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(expected);
            ArgumentNullException.ThrowIfNull(replacement);
            VegaPluginRuntimeServices current = context.WorldServices;
            if (expected.WorldId != current.WorldId)
            {
                return ValueTask.FromResult(new WorldTileMutationResult(
                    WorldTileMutationStatus.Invalid,
                    ErrorCode: "world.tiles.wrong_world"));
            }

            return current.Tiles is { } tiles
                ? context.RunWorldOperation(bound => tiles.ReplaceAsync(
                new WorldTileMutationRequest(
                    current.WorldId,
                    expected.Bounds,
                    expected.Revision,
                    replacement,
                    Actor(context)) { ExpectedTiles = expected.Tiles, ExpectedWorldInstanceId = expected.WorldInstanceId },
                bound), cancellationToken) :
                ValueTask.FromResult(new WorldTileMutationResult(
                    WorldTileMutationStatus.Failed,
                    ErrorCode: "world.tiles.unavailable"));
        }
    }

    private sealed class PluginChests(IPluginWorldContext context) : IPluginWorldChests
    {
        public void EnableSharedLoot() => context.WorldEvents.EnableSharedChestLoot();

        public ValueTask<ChestSearchMatch?> FindAtAsync(int x, int y, CancellationToken cancellationToken = default)
        {
            var current = context.WorldServices;
            return current.Chests is { } chests
                ? context.RunWorldOperation(bound => chests.FindAtAsync(current.WorldId, x, y, bound), cancellationToken)
                : ValueTask.FromResult<ChestSearchMatch?>(null);
        }

        public ValueTask<ChestSearchPage?> SearchAsync(ChestSearchQuery query, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(query);
            var current = context.WorldServices;
            return current.Chests is { } chests
                ? context.RunWorldOperation(bound => chests.SearchAsync(current.WorldId, query, bound), cancellationToken)
                : ValueTask.FromResult<ChestSearchPage?>(null);
        }

        public ValueTask<ChestMutationResult> PlaceAsync(ChestPlacementRequest request, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            var current = context.WorldServices;
            return current.Chests is { } chests
                ? context.RunWorldOperation(bound => chests.PlaceAsync(current.WorldId, request, bound), cancellationToken)
                : ValueTask.FromResult(new ChestMutationResult(ChestMutationStatus.Failed, ErrorCode: "chest.unavailable"));
        }

        public ValueTask<ChestSnapshot?> CaptureAsync(
            int x,
            int y,
            CancellationToken cancellationToken = default)
        {
            VegaPluginRuntimeServices current = context.WorldServices;
            return current.Chests is { } chests
                ? context.RunWorldOperation(bound => chests.CaptureAsync(
                new ChestIdentity(current.WorldId, x, y),
                bound), cancellationToken) : ValueTask.FromResult<ChestSnapshot?>(null);
        }

        public ValueTask<ChestMutationResult> ReplaceAsync(
            ChestSnapshot expected,
            IReadOnlyList<ChestItemSnapshot> items,
            string? name = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(expected);
            ArgumentNullException.ThrowIfNull(items);
            VegaPluginRuntimeServices current = context.WorldServices;
            if (expected.Identity.WorldId != current.WorldId)
            {
                return ValueTask.FromResult(new ChestMutationResult(
                    ChestMutationStatus.Invalid,
                    ErrorCode: "chest.wrong_world"));
            }

            return current.Chests is { } chests
                ? context.RunWorldOperation(bound => chests.ReplaceAsync(
                new ChestMutationRequest(
                    expected.Identity,
                    expected.Revision,
                    items,
                    Actor(context),
                    Name: name),
                bound), cancellationToken) :
                ValueTask.FromResult(new ChestMutationResult(
                    ChestMutationStatus.Failed,
                    ErrorCode: "chest.unavailable"));
        }
    }
}
