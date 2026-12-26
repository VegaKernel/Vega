using static Vega.Contracts.Localization.VegaText;
using Terraria.DataStructures;
using Terraria.ID;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Main = Terraria.Main;

namespace Vega.Terraria.Worlds;

public sealed partial class TerrariaWorldTileService
{
    private Func<PlayerSnapshot, SceneBounds, bool>? sectionAuthorization;
    private IWorldGameplayEvents? sectionEvents;
    private bool editingSection;

    internal void ConfigureSectionEditing(Func<PlayerSnapshot, SceneBounds, bool> authorize, IWorldGameplayEvents? events = null)
    {
        sectionAuthorization = authorize;
        sectionEvents = events;
    }

    public ValueTask<bool> CanBuildAsync(PlayerSnapshot editor, SceneBounds bounds, CancellationToken cancellationToken = default) =>
        DispatchAsync("world.sections.can-build", () => CanBuild(editor, bounds), cancellationToken);

    private bool CanBuild(PlayerSnapshot editor, SceneBounds bounds)
    {
        dispatcher.AssertGameThread();
        return editor.WorldId == worldId && editor.SessionId is not null && TryObserveWorld() && ValidateBounds(bounds, out _) &&
            sectionAuthorization?.Invoke(editor, bounds) == true;
    }

    internal bool CanEditSection(PlayerSnapshot editor, SceneBounds bounds)
    {
        if (!CanBuild(editor, bounds)) return false;
        // Queries from a tile policy must never recursively issue another edit intent.
        if (sectionEvents?.HasPolicies<PlayerTileInteractionEvent>() != true) return true;
        var intent = new PlayerTileInteractionEvent(worldId, editor.Id, editor.SessionId!.Value, TileInteractionKind.Other,
            TileInteractionAccess.Build, new(bounds.X, bounds.Y), new(bounds.Right - 1, bounds.Bottom - 1))
            { Details = new("WorldEdit") };
        return sectionEvents.Allows(intent) && CanBuild(editor, bounds);
    }

    public ValueTask<WorldSectionSnapshot?> CaptureSectionAsync(WorldId requestedWorld, SceneBounds bounds, CancellationToken token = default) =>
        DispatchAsync("world.sections.capture", () => CaptureSection(requestedWorld, bounds), token);

    private WorldSectionSnapshot? CaptureSection(WorldId world, SceneBounds bounds)
    {
        if ((long)bounds.Width * bounds.Height > WorldTileOperationLimits.MaximumSectionArea ||
            Capture(world, bounds) is not { WorldInstanceId: { } instance } area) return null;
        var image = ReadSectionImage(bounds, area.Tiles);
        return image is null ? null : new(world, instance, area.Revision, bounds, image);
    }

    private static WorldSectionImage? ReadSectionImage(SceneBounds bounds, SceneTileArea tiles)
    {
        var objects = new List<WorldSectionObject>();
        bool[]? covered = null;
        int encoded = 0;
        for (int y = 0; y < bounds.Height; y++)
        for (int x = 0; x < bounds.Width; x++)
        {
            if (covered is not null && covered[y * bounds.Width + x] || !TerrariaObjectRegistration.IsObject(tiles[x, y])) continue;
            int ax = bounds.X + x, ay = bounds.Y + y;
            if (!TerrariaObjectHistory.TryFootprint(ax, ay, out var footprint) || footprint.X != ax || footprint.Y != ay ||
                footprint.Right > bounds.Right || footprint.Bottom > bounds.Bottom || !TerrariaObjectHistory.ValidFootprint(footprint, true) ||
                TerrariaObjectRegistration.Find(ax, ay) is not { HasTransientNpc: false } registered) return null;
            string payload = registered.Encode();
            encoded += payload.Length;
            if (encoded > 4 * 1024 * 1024) return null;
            objects.Add(new(new(x, y, footprint.Width, footprint.Height), payload)
                { IsEmptyContainerOrSign = registered.IsEmptyContainerOrSign });
            covered ??= new bool[tiles.Tiles.Count];
            for (int row = 0; row < footprint.Height; row++) Array.Fill(covered, true, (y + row) * bounds.Width + x, footprint.Width);
        }
        // A stale anchor can survive independently of its tiles. Refuse to overwrite such a registry.
        int anchors = Main.chest.Count(c => c is not null && bounds.Contains(c.x, c.y)) +
            Main.sign.Count(s => s is not null && bounds.Contains(s.x, s.y)) +
            TileEntity.ByPosition.Keys.Count(p => bounds.Contains(p.X, p.Y));
        if (anchors != objects.Count) return null;
        return new(tiles, objects.AsReadOnly());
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
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(replacement);
        if (token.IsCancellationRequested) return ValueTask.FromResult(new WorldSectionEditResult(WorldTileMutationStatus.Cancelled));
        if (expected.Image.Objects.Count > WorldTileOperationLimits.MaximumJournalArea || replacement.Objects.Count > WorldTileOperationLimits.MaximumJournalArea ||
            placements?.Count > WorldTileOperationLimits.MaximumStyledPlacements)
            return ValueTask.FromResult(new WorldSectionEditResult(WorldTileMutationStatus.Invalid));
        // The caller can keep and edit its supplied list after dispatch. Tiles and payload strings are immutable.
        WorldTilePlacement[] pending = placements?.ToArray() ?? [];
        expected = expected with { Image = expected.Image with { Objects = expected.Image.Objects.ToArray() } };
        replacement = replacement with { Objects = replacement.Objects.OrderBy(o => o.Bounds.Y).ThenBy(o => o.Bounds.X).ToArray() };
        return DispatchAsync("world.sections.replace", () =>
        {
            if (editingSection) return new WorldSectionEditResult(WorldTileMutationStatus.Failed, ErrorCode: "world.sections.busy");
            editingSection = true;
            try { return ReplaceSection(editor, expected, replacement, pending); }
            finally { editingSection = false; }
        }, token,
            new WorldSectionEditResult(WorldTileMutationStatus.Failed, ErrorCode: "world.sections.unavailable"),
            new WorldSectionEditResult(WorldTileMutationStatus.Cancelled));
    }

    private WorldSectionEditResult ReplaceSection(PlayerSnapshot? editor, WorldSectionSnapshot expected, WorldSectionImage next,
        WorldTilePlacement[] placements)
    {
        dispatcher.AssertGameThread();
        var bounds = expected.Bounds;
        if (editor is not null && editor.WorldId != worldId || expected.WorldId != worldId || !TryObserveWorld() || !ValidateBounds(bounds, out _) ||
            (long)bounds.Width * bounds.Height > WorldTileOperationLimits.MaximumSectionArea ||
            next.Tiles.Width != bounds.Width || next.Tiles.Height != bounds.Height || !next.Tiles.Tiles.All(IsValid))
            return new(WorldTileMutationStatus.Invalid, ErrorCode: "world.sections.invalid_area");
        if (editor is not null && !CanEditSection(editor, bounds))
            return new(WorldTileMutationStatus.Invalid, ErrorCode: "world.sections.build_denied");
        var before = CaptureSection(worldId, bounds);
        if (before is null || before.InstanceId != expected.InstanceId || before.Revision != expected.Revision ||
            !Matches(before.Image, expected.Image)) return new(WorldTileMutationStatus.RevisionConflict, before, ErrorCode: "world.sections.conflict");
        if (placements.Length == 0 && Matches(before.Image, next)) return new(WorldTileMutationStatus.Applied, before, before);
        if (placements.Length > 0 && !ValidatePlacements(bounds, next.Tiles, placements))
            return new(WorldTileMutationStatus.Invalid, before, ErrorCode: "world.tiles.invalid_placement");
        var removed = new List<(SceneBounds Bounds, ushort Type, TerrariaObjectRegistration Object)>();
        foreach (var old in before.Image.Objects)
        {
            var location = Offset(bounds, old.Bounds);
            var registration = TerrariaObjectRegistration.Find(location.X, location.Y)!;
            if (registration.IsBusy) return new(WorldTileMutationStatus.RevisionConflict, before, ErrorCode: "world.sections.in_use");
            removed.Add((location, before.Image.Tiles[old.Bounds.X,old.Bounds.Y].TileType, registration));
        }
        long size = 0;
        foreach (var obj in next.Objects)
        {
            var b = obj.Bounds;
            if (b.X < 0 || b.Y < 0 || b.Width is < 1 or > 8 || b.Height is < 1 or > 8 ||
                (long)b.X + b.Width > bounds.Width || (long)b.Y + b.Height > bounds.Height ||
                obj.Registration is null || (size += obj.Registration.Length) > 4 * 1024 * 1024)
                return new(WorldTileMutationStatus.Invalid, ErrorCode: "world.sections.invalid_object");
        }
        var installed = new List<TerrariaObjectRegistration>();
        WorldSectionSnapshot after;
        try
        {
            foreach (var old in removed) old.Object.Remove();
            ApplyArea(Main.tile, bounds, next.Tiles, before.Image.Tiles);
            if (placements.Length > 0 && !PlaceAll(bounds, editor?.Id.Slot ?? -1, placements))
                throw new InvalidDataException(GetText("Native styled tile placement failed."));
            foreach (var obj in next.Objects)
            {
                var location = Offset(bounds, obj.Bounds);
                if (!TerrariaObjectHistory.ValidFootprint(location, true) || TerrariaObjectRegistration.Find(location.X, location.Y) is not null)
                    throw new InvalidDataException(GetText("Invalid or overlapping clipboard object."));
                var registration = TerrariaObjectRegistration.Decode(obj.Registration, location, next.Tiles[obj.Bounds.X,obj.Bounds.Y].TileType, null);
                installed.Add(registration);
                registration.Install();
            }
            // Verify before publishing the revision so a rolled-back edit preserves valid receipts.
            var (applied, fingerprint) = CaptureArea(Main.tile, bounds);
            var verified = ReadSectionImage(bounds, applied);
            if (verified is null || !ObjectsMatch(verified, next) ||
                !(placements.Length == 0 ? TileContentsEqual(verified.Tiles, next.Tiles) : PlacementsMatch(verified.Tiles, next.Tiles, placements)))
                throw new InvalidDataException(GetText("Incomplete clipboard image after installation."));
            after = new(worldId, before.InstanceId, TrackRevision(bounds, fingerprint), bounds, verified);
        }
        catch (Exception applyError)
        {
            try
            {
                foreach (var added in installed.AsEnumerable().Reverse()) if (added.Installed) added.Remove();
                ApplyArea(Main.tile, bounds, before.Image.Tiles);
                foreach (var old in removed) if (!old.Object.Installed) old.Object.Install(restoreOriginal: true);
                if (CaptureSection(worldId, bounds) is not { } restored || !Matches(restored.Image, before.Image))
                    throw new InvalidOperationException(GetText("Original section could not be restored."));
            }
            catch (Exception restoreError) { throw new InvalidOperationException(GetText("World section rollback failed."), new AggregateException(applyError, restoreError)); }
            return new(WorldTileMutationStatus.Failed, before, ErrorCode: "world.sections.apply_failed");
        }
        try
        {
            if (Main.netMode == 2) SyncSection(bounds, removed, before.Image, after.Image);
        }
        catch (Exception) { return new(WorldTileMutationStatus.Applied, before, after, "world.sections.broadcast_failed"); }
        return new(WorldTileMutationStatus.Applied, before, after);
    }

    private static SceneBounds Offset(SceneBounds area, SceneBounds local) => new(area.X + local.X, area.Y + local.Y, local.Width, local.Height);
    private static bool Matches(WorldSectionImage actual, WorldSectionImage expected) =>
        TileContentsEqual(actual.Tiles, expected.Tiles) && ObjectsMatch(actual, expected);

    private static bool ObjectsMatch(WorldSectionImage actual, WorldSectionImage expected)
    {
        if (actual.Objects.Count != expected.Objects.Count) return false;
        for (int i = 0; i < actual.Objects.Count; i++)
        {
            var a = actual.Objects[i];
            var b = expected.Objects[i];
            if (a.Bounds != b.Bounds || a.Registration != b.Registration) return false;
        }
        return true;
    }

    // A section packet also carries object registrations. Tile equality alone is sufficient
    // for skipping a packet only when neither version contains registered objects.
    internal static List<SceneBounds> SectionPackets(SceneBounds bounds, WorldSectionImage? before, WorldSectionImage? after)
    {
        var packets = new List<SceneBounds>();
        bool compare = before is { Objects.Count: 0 } && after is { Objects.Count: 0 };
        // Plain tiles fit even when compression is ineffective. Keep the smaller limit where
        // the native stream may also contain variable-size signs, chests or entity metadata.
        int side = compare ? 32 : 16;
        for (int sx = bounds.X / Main.sectionWidth; sx <= (bounds.Right - 1) / Main.sectionWidth; sx++)
        for (int sy = bounds.Y / Main.sectionHeight; sy <= (bounds.Bottom - 1) / Main.sectionHeight; sy++)
        {
            if (!bounds.TryIntersect(new(sx * Main.sectionWidth, sy * Main.sectionHeight, Main.sectionWidth, Main.sectionHeight), out var part)) continue;
            for (int x = part.X; x < part.Right; x += side)
            for (int y = part.Y; y < part.Bottom; y += side)
            {
                var chunk = new SceneBounds(x, y, Math.Min(side, part.Right - x), Math.Min(side, part.Bottom - y));
                if (!compare || Changed(chunk)) packets.Add(chunk);
            }
        }
        return packets;

        bool Changed(SceneBounds chunk)
        {
            for (int y = chunk.Y - bounds.Y; y < chunk.Bottom - bounds.Y; y++)
            for (int x = chunk.X - bounds.X; x < chunk.Right - bounds.X; x++)
                if (before!.Tiles[x, y] != after!.Tiles[x, y]) return true;
            return false;
        }
    }

    internal static void SyncSection(SceneBounds bounds, List<(SceneBounds Bounds, ushort Type, TerrariaObjectRegistration Object)> removed,
        WorldSectionImage? before = null, WorldSectionImage? after = null)
    {
        List<SceneBounds>? packets = null;
        for (int slot = 0; slot < Main.maxPlayers; slot++)
        {
            if (global::Terraria.Netplay.Clients[slot] is not { IsActive: true } client || Main.player[slot] is not { active: true }) continue;
            bool Loaded(int sx, int sy) => sx < client.TileSections.GetLength(0) && sy < client.TileSections.GetLength(1) && client.TileSections[sx, sy];
            foreach (var old in removed)
                if (Loaded(old.Bounds.X / Main.sectionWidth, old.Bounds.Y / Main.sectionHeight)) old.Object.NotifyRemoval(slot, old.Bounds, old.Type);
            packets ??= SectionPackets(bounds, before, after);
            foreach (var chunk in packets)
                if (Loaded(chunk.X / Main.sectionWidth, chunk.Y / Main.sectionHeight))
                    global::Terraria.NetMessage.SendData(MessageID.TileSection, slot, number: chunk.X, number2: chunk.Y,
                        number3: chunk.Width, number4: chunk.Height);
        }
    }
}
