using static Vega.Contracts.Localization.VegaText;
using System.Buffers;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Terraria.Worlds;
using NativeMessageHooks = On.Terraria.MessageBuffer;

namespace Vega.Terraria.Hooking;

internal sealed partial class NativeGameplayEventHooks
{
    internal const int MaximumObservedTileCells = 4096;
    private IDisposable? tileAcceptedSubscription;
    private bool tileChangesAttached;
    private TileObservation tileObservation;
    internal bool TileChangesObservationAvailable => tileChangesAttached;

    private struct TileObservation(int slot)
    {
        public int Slot { get; } = slot;
        public bool Active { get; } = true;
        public PlayerTileInteractionEvent? Intent { get; set; }
        public SceneBounds Bounds { get; set; }
        public SceneTile[]? Before { get; set; }
        public TerrariaObjectHistory? Objects;
        public object? Grid { get; set; }
        public Guid? WorldFile { get; set; }
    }

    private void AttachTileChangesHooks()
    {
        if (players is null) return;
        try
        {
            NativeMessageHooks.GetData += ObserveNativeTileInteraction;
            tileChangesAttached = true;
            tileAcceptedSubscription = events.Subscribe<PlayerTileInteractionAcceptedEvent>(CaptureAcceptedTileInteraction);
        }
        catch (Exception ex)
        {
            DetachTileChangesHooks();
            logger.Log(OperationsLogLevel.Warning, "world-events", ServerText("Native committed tile observation is unavailable."), ex);
        }
    }

    private void DetachTileChangesHooks()
    {
        tileAcceptedSubscription?.Dispose();
        tileAcceptedSubscription = null;
        if (tileChangesAttached)
        {
            tileChangesAttached = false;
            try { NativeMessageHooks.GetData -= ObserveNativeTileInteraction; }
            catch (Exception ex) { logger.Log(OperationsLogLevel.Warning, "world-events", ServerText("Unable to detach committed tile observation."), ex); }
        }
        // Off-thread shutdown must not return storage that the game thread
        // might still be reading. At worst that rare discarded image is GC-owned.
        if (dispatcher.IsGameThread) ReturnBeforeImage(tileObservation);
        tileObservation = default;
    }

    internal void ObserveNativeTileInteraction(NativeMessageHooks.orig_GetData orig, global::Terraria.MessageBuffer buffer,
        int start, int length, out int messageType)
    {
        // No copies, frame objects or tile scans on the ordinary no-subscriber path.
        if (!Volatile.Read(ref attached) || !dispatcher.IsGameThread || !events.HasNativeTileObservers())
        {
            orig(buffer, start, length, out messageType);
            return;
        }
        TileObservation prior = tileObservation;
        TileObservation frame = default;
        tileObservation = new TileObservation(buffer.whoAmI);
        try
        {
            try { orig(buffer, start, length, out messageType); }
            finally
            {
                frame = tileObservation;
                tileObservation = prior;
            }
            // The accepted intent was captured by the existing last policy, inside this native call.
            // A cancelled or ineffective interaction leaves no changed cells and emits no commit event.
            try { PublishTileChanges(frame); }
            catch (Exception ex) { logger.Log(OperationsLogLevel.Warning, "world-events", ServerText("Committed tile observation failed."), ex); }
        }
        finally
        {
            // The before image is private scratch. Published cell changes are values,
            // and object footprints are copied into detached areas. Never rent large
            // journal selections, which would retain unnecessary memory in each world.
            ReturnBeforeImage(frame);
        }
    }

    private static void ReturnBeforeImage(in TileObservation frame)
    {
        if (frame.Before is { } before && frame.Bounds.Width * frame.Bounds.Height <= MaximumObservedTileCells)
            ArrayPool<SceneTile>.Shared.Return(before);
    }

    private void CaptureAcceptedTileInteraction(PlayerTileInteractionAcceptedEvent accepted)
    {
        var intent = accepted.Intent;
        if (intent is { Operation: TileEditOperation.PlaceTile, ContentType: global::Terraria.ID.TileID.MagicalIceBlock } &&
            dispatcher.IsGameThread && intent.WorldId == world && players is not null && events.IceRodPolicy is not null)
            (iceRod ??= new NativeIceRod(players, events)).Arm(intent);
        if (pylonPlacement is not null && dispatcher.IsGameThread && intent.WorldId == world)
            pylonPlacement.Accept(intent);
        ref var frame = ref tileObservation;
        if (!frame.Active || frame.Intent.HasValue || frame.Slot != intent.PlayerId.Slot || intent.WorldId != world ||
            !IsExactTileSession(intent) || global::Terraria.Main.tile is not { } grid) return;
        frame.Intent = intent;
        frame.Grid = grid;
        frame.WorldFile = global::Terraria.Main.ActiveWorldFileData?.UniqueId;
        if (!Observed<PlayerTileChangesCommittedEvent>() || !TryGetObservedBounds(intent, out var bounds)) return;
        bool pooled = false;
        SceneTile[]? cells = null;
        try
        {
            int length = checked(bounds.Width * bounds.Height);
            pooled = length <= MaximumObservedTileCells;
            cells = pooled ? ArrayPool<SceneTile>.Shared.Rent(length) : new SceneTile[length];
            int i = 0;
            for (int y = bounds.Y; y < bounds.Bottom; y++)
                for (int x = bounds.X; x < bounds.Right; x++)
                {
                    var tile = cells[i++] = TerrariaWorldTileService.Snapshot(grid[x, y]);
                    TerrariaObjectHistory.ObserveCell(ref frame.Objects, bounds, x, y, tile);
                }
            frame.Bounds = bounds;
            frame.Before = cells;
            cells = null; // Ownership transfers to the native call's observation frame.
        }
        catch (Exception ex) { logger.Log(OperationsLogLevel.Warning, "world-events", ServerText("Unable to capture bounded tile interaction."), ex); }
        finally
        {
            if (pooled && cells is not null) ArrayPool<SceneTile>.Shared.Return(cells);
        }
    }

    private bool IsExactTileSession(PlayerTileInteractionEvent intent) => players is not null &&
        players.TryGet(intent.PlayerId, out var player) && player is { SessionId: { } session } && session == intent.SessionId && player.WorldId == world &&
        players.TryGetSessionPlayer(player, out _);

    private static bool TryGetObservedBounds(PlayerTileInteractionEvent intent, out SceneBounds bounds)
    {
        bounds = default;
        if (global::Terraria.Main.maxTilesX <= 0 || global::Terraria.Main.maxTilesY <= 0) return false;
        int padding = intent.Kind is TileInteractionKind.Tile or TileInteractionKind.Paint or TileInteractionKind.Liquid ? 2 : 4;
        long left = Math.Min(intent.Start.X, intent.End.X), top = Math.Min(intent.Start.Y, intent.End.Y);
        long right = Math.Max(intent.Start.X, intent.End.X), bottom = Math.Max(intent.Start.Y, intent.End.Y);
        if (left < 0 || top < 0 || right >= global::Terraria.Main.maxTilesX || bottom >= global::Terraria.Main.maxTilesY) return false;
        if (intent.Kind == TileInteractionKind.Tile &&
            NativeTileAccess.TryGet(global::Terraria.Main.tile, intent.Start.X, intent.Start.Y, out var anchor) && anchor.active() &&
            (uint)anchor.type < (uint)global::Terraria.Main.tileFrameImportant.Length && global::Terraria.Main.tileFrameImportant[anchor.type])
            padding = 4;
        var requested = new SceneBounds((int)left, (int)top, (int)(right - left + 1), (int)(bottom - top + 1));
        left = Math.Max(0, left - padding); top = Math.Max(0, top - padding);
        right = Math.Min(global::Terraria.Main.maxTilesX - 1, right + padding);
        bottom = Math.Min(global::Terraria.Main.maxTilesY - 1, bottom + padding);
        long width = right - left + 1, height = bottom - top + 1;
        if (width * height > MaximumObservedTileCells)
        {
            // History samples the inclusive mass-wire rectangle. Preserve its far endpoint even
            // for a long thin selection without multiplying the cost by a four-tile halo.
            if (intent.Kind != TileInteractionKind.Wiring ||
                (long)requested.Width * requested.Height > WorldTileOperationLimits.MaximumJournalArea) return false;
            bounds = requested;
            return true;
        }
        bounds = new((int)left, (int)top, (int)width, (int)height);
        return true;
    }

    private void PublishTileChanges(TileObservation frame)
    {
        if (frame.Intent is not { } intent || frame.Before is not { } before || !Observed<PlayerTileChangesCommittedEvent>() ||
            !IsExactTileSession(intent) || global::Terraria.Main.tile is not { } grid || !ReferenceEquals(grid, frame.Grid) ||
            global::Terraria.Main.ActiveWorldFileData?.UniqueId != frame.WorldFile) return;
        var bounds = frame.Bounds;
        List<PlayerTileCellChange>? changes = null;
        TerrariaObjectHistory? objects = null;
        int i = 0;
        for (int y = bounds.Y; y < bounds.Bottom; y++)
            for (int x = bounds.X; x < bounds.Right; x++)
            {
                var original = before[i++];
                var after = TerrariaWorldTileService.Snapshot(grid[x, y]);
                TerrariaObjectHistory.ObserveCell(ref objects, bounds, x, y, after);
                if (original != after) (changes ??= []).Add(new(new(x, y), original, after));
            }
        bool hasFile = frame.WorldFile is { } file && file != Guid.Empty;
        var edits = hasFile ? TerrariaObjectHistory.Changes(intent.WorldId, frame.WorldFile!.Value, bounds, before, frame.Objects, objects, changes is not null) : [];
        bool complete = hasFile && frame.Objects?.Complete != false && objects?.Complete != false;
        if (changes is not null || edits.Count > 0 || !complete && (frame.Objects is not null || objects is not null))
            Publish(new PlayerTileChangesCommittedEvent(intent, bounds, changes?.AsReadOnly() ?? (IReadOnlyList<PlayerTileCellChange>)[])
                { WorldFileId = frame.WorldFile, ObjectChanges = edits, ObjectCaptureComplete = complete });
    }
}
