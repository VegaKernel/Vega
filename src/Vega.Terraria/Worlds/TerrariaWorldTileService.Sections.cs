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
    private bool editingSection;

    internal void ConfigureSectionEditing(Func<PlayerSnapshot, SceneBounds, bool> authorize) => sectionAuthorization = authorize;

    internal bool CanEditSection(PlayerSnapshot editor, SceneBounds bounds)
    {
        dispatcher.AssertGameThread();
        return editor.WorldId == worldId && editor.SessionId is not null && ValidateBounds(bounds, out _) &&
            sectionAuthorization?.Invoke(editor, bounds) == true;
    }

    public ValueTask<WorldSectionSnapshot?> CaptureSectionAsync(WorldId requestedWorld, SceneBounds bounds, CancellationToken token = default) =>
        DispatchAsync("world.sections.capture", () => CaptureSection(requestedWorld, bounds), token);

    private WorldSectionSnapshot? CaptureSection(WorldId world, SceneBounds bounds)
    {
        if ((long)bounds.Width * bounds.Height > WorldTileOperationLimits.MaximumJournalArea ||
            Capture(world, bounds) is not { WorldInstanceId: { } instance } area) return null;
        var image = ReadSectionImage(bounds, area.Tiles);
        return image is null ? null : new(world, instance, area.Revision, bounds, image);
    }

    private static WorldSectionImage? ReadSectionImage(SceneBounds bounds, SceneTileArea tiles)
    {
        var objects = new List<WorldSectionObject>();
        var covered = new bool[tiles.Tiles.Count];
        int encoded = 0;
        for (int y = 0; y < bounds.Height; y++)
        for (int x = 0; x < bounds.Width; x++)
        {
            if (covered[y * bounds.Width + x] || !TerrariaObjectRegistration.IsObject(tiles[x, y])) continue;
            int ax = bounds.X + x, ay = bounds.Y + y;
            if (!TerrariaObjectHistory.TryFootprint(ax, ay, out var footprint) || footprint.X != ax || footprint.Y != ay ||
                footprint.Right > bounds.Right || footprint.Bottom > bounds.Bottom || !TerrariaObjectHistory.ValidFootprint(footprint, true) ||
                TerrariaObjectRegistration.Find(ax, ay) is not { HasTransientNpc: false } registered) return null;
            string payload = registered.Encode();
            encoded += payload.Length;
            if (encoded > 4 * 1024 * 1024) return null;
            objects.Add(new(new(x, y, footprint.Width, footprint.Height), payload));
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
        WorldSectionImage replacement, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(editor);
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(replacement);
        if (expected.Image.Objects.Count > WorldTileOperationLimits.MaximumJournalArea || replacement.Objects.Count > WorldTileOperationLimits.MaximumJournalArea)
            return ValueTask.FromResult(new WorldSectionEditResult(WorldTileMutationStatus.Invalid));
        // The caller can keep and edit its supplied list after dispatch. Tiles and payload strings are immutable.
        expected = expected with { Image = expected.Image with { Objects = expected.Image.Objects.ToArray() } };
        replacement = replacement with { Objects = replacement.Objects.OrderBy(o => o.Bounds.Y).ThenBy(o => o.Bounds.X).ToArray() };
        return DispatchAsync("world.sections.replace", () =>
        {
            if (editingSection) return new WorldSectionEditResult(WorldTileMutationStatus.Failed, ErrorCode: "world.sections.busy");
            editingSection = true;
            try { return ReplaceSection(editor, expected, replacement); }
            finally { editingSection = false; }
        }, token,
            new WorldSectionEditResult(WorldTileMutationStatus.Failed, ErrorCode: "world.sections.unavailable"),
            new WorldSectionEditResult(WorldTileMutationStatus.Cancelled));
    }

    private WorldSectionEditResult ReplaceSection(PlayerSnapshot editor, WorldSectionSnapshot expected, WorldSectionImage next)
    {
        var bounds = expected.Bounds;
        if (editor.WorldId != worldId || expected.WorldId != worldId || !ValidateBounds(bounds, out _) ||
            (long)bounds.Width * bounds.Height > WorldTileOperationLimits.MaximumJournalArea ||
            next.Tiles.Width != bounds.Width || next.Tiles.Height != bounds.Height || !next.Tiles.Tiles.All(IsValid))
            return new(WorldTileMutationStatus.Invalid, ErrorCode: "world.sections.invalid_area");
        if (!CanEditSection(editor, bounds))
            return new(WorldTileMutationStatus.Invalid, ErrorCode: "world.sections.build_denied");
        var before = CaptureSection(worldId, bounds);
        if (before is null || before.InstanceId != expected.InstanceId || before.Revision != expected.Revision ||
            !Matches(before.Image, expected.Image)) return new(WorldTileMutationStatus.RevisionConflict, before, ErrorCode: "world.sections.conflict");
        if (Matches(before.Image, next)) return new(WorldTileMutationStatus.Applied, before, before);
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
            if (verified is null || !Matches(verified, next)) throw new InvalidDataException(GetText("Incomplete clipboard image after installation."));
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
            if (Main.netMode == 2) SyncSection(bounds, removed);
        }
        catch (Exception) { return new(WorldTileMutationStatus.Applied, before, after, "world.sections.broadcast_failed"); }
        return new(WorldTileMutationStatus.Applied, before, after);
    }

    private static SceneBounds Offset(SceneBounds area, SceneBounds local) => new(area.X + local.X, area.Y + local.Y, local.Width, local.Height);
    private static bool Matches(WorldSectionImage actual, WorldSectionImage expected) =>
        TileContentsEqual(actual.Tiles, expected.Tiles) && actual.Objects.SequenceEqual(expected.Objects);

    internal static void SyncSection(SceneBounds bounds, List<(SceneBounds Bounds, ushort Type, TerrariaObjectRegistration Object)> removed)
    {
        for (int slot = 0; slot < Main.maxPlayers; slot++)
        {
            if (global::Terraria.Netplay.Clients[slot] is not { IsActive: true } client || Main.player[slot] is not { active: true }) continue;
            bool Loaded(int sx, int sy) => sx < client.TileSections.GetLength(0) && sy < client.TileSections.GetLength(1) && client.TileSections[sx, sy];
            foreach (var old in removed)
                if (Loaded(old.Bounds.X / Main.sectionWidth, old.Bounds.Y / Main.sectionHeight)) old.Object.NotifyRemoval(slot, old.Bounds, old.Type);
            for (int sx = bounds.X / Main.sectionWidth; sx <= (bounds.Right - 1) / Main.sectionWidth; sx++)
            for (int sy = bounds.Y / Main.sectionHeight; sy <= (bounds.Bottom - 1) / Main.sectionHeight; sy++)
            {
                if (!Loaded(sx, sy) || !bounds.TryIntersect(new(sx * Main.sectionWidth, sy * Main.sectionHeight, Main.sectionWidth, Main.sectionHeight), out var part)) continue;
                for (int x = part.X; x < part.Right; x += 16)
                for (int y = part.Y; y < part.Bottom; y += 16)
                    global::Terraria.NetMessage.SendData(MessageID.TileSection, slot, number: x, number2: y,
                        number3: Math.Min(16, part.Right - x), number4: Math.Min(16, part.Bottom - y));
            }
        }
    }
}
