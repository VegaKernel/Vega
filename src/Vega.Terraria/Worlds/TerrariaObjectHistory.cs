using static Vega.Contracts.Localization.VegaText;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ObjectData;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Main = Terraria.Main;
using NetMessage = Terraria.NetMessage;
using Netplay = Terraria.Netplay;

namespace Vega.Terraria.Worlds;

internal sealed class TerrariaObjectHistory
{
    private const int MaxFootprintSide = 8;
    private readonly Dictionary<SceneBounds, string> registrations = [];
    private readonly HashSet<SceneBounds> excluded = [];
    private int encodedSize;
    private bool exhausted;
    internal bool Complete => !exhausted && excluded.Count == 0;

    internal static void ObserveCell(ref TerrariaObjectHistory? observation, SceneBounds bounds, int x, int y, SceneTile tile)
    {
        if (!tile.Flags.HasFlag(SceneTileFlags.Active) || !TerrariaObjectRegistration.IsObject(tile.TileType)) return;
        observation ??= new();
        if (observation.exhausted) return;
        var footprint = new SceneBounds(x,y,1,1);
        try
        {
            if (!TryFootprint(x, y, out var found)) { observation.Exclude(footprint); return; }
            footprint = found;
            if (!bounds.Contains(footprint.X, footprint.Y) || !bounds.Contains(footprint.Right - 1, footprint.Bottom - 1))
            { observation.Exclude(footprint); return; }
            if (x != footprint.X || y != footprint.Y) return;
            var registration = TerrariaObjectRegistration.Find(x, y);
            if (registration is null || registration.HasTransientNpc) { observation.Exclude(footprint); return; }
            if (observation.registrations.Count >= 128) { observation.exhausted = true; return; }
            var encoded = registration.Encode();
            observation.encodedSize += encoded.Length;
            if (observation.encodedSize > 512 * 1024) { observation.exhausted = true; return; }
            observation.registrations.Add(footprint, encoded);
        }
        catch (Exception) { observation.Exclude(footprint); }
    }

    private void Exclude(SceneBounds uncertain)
    {
        excluded.Add(uncertain);
        if (excluded.Count >= 128) exhausted = true;
    }

    internal static bool TryFootprint(int x, int y, out SceneBounds bounds)
    {
        bounds = default;
        if (!TileObjectData.TryGetTileBounds(x, y, out var rect) ||
            rect.Width is < 1 or > MaxFootprintSide || rect.Height is < 1 or > MaxFootprintSide) return false;
        bounds = new(rect.X, rect.Y, rect.Width, rect.Height);
        return true;
    }

    internal static IReadOnlyList<WorldObjectEdit> Changes(WorldId world, Guid file, SceneBounds area, SceneTile[] initial,
        TerrariaObjectHistory? before, TerrariaObjectHistory? after, bool tilesChanged = true)
    {
        if (before is null && after is null || before?.exhausted == true || after?.exhausted == true) return [];
        var bounds = new HashSet<SceneBounds>();
        if (before is not null) bounds.UnionWith(before.registrations.Keys);
        if (after is not null) bounds.UnionWith(after.registrations.Keys);
        List<WorldObjectEdit> edits = [];
        foreach (var footprint in bounds)
        {
            var oldData = before?.registrations.GetValueOrDefault(footprint);
            var newData = after?.registrations.GetValueOrDefault(footprint);
            if (!tilesChanged && oldData == newData) continue;
            if (before?.excluded.Any(footprint.Intersects) == true || after?.excluded.Any(footprint.Intersects) == true) continue;
            if ((oldData is null || newData is null) && bounds.Any(other => other != footprint && other.Intersects(footprint)))
            {
                before?.Exclude(footprint);
                after?.Exclude(footprint);
                continue;
            }
            var oldTiles = SceneTileArea.Create(footprint.Width, footprint.Height, initial, (dest, source) =>
            {
                for (int row = 0; row < footprint.Height; row++)
                {
                    int offset = (footprint.Y - area.Y + row) * area.Width + footprint.X - area.X;
                    source.AsSpan(offset, footprint.Width).CopyTo(dest[(row * footprint.Width)..]);
                }
            });
            var newTiles = TerrariaWorldTileService.CaptureArea(Main.tile, footprint).Area;
            if (oldData != newData || !oldTiles.Tiles.SequenceEqual(newTiles.Tiles))
                edits.Add(new(world, file, footprint, new(oldTiles, oldData), new(newTiles, newData)));
        }
        return edits.AsReadOnly();
    }

    internal static WorldObjectReplayResult Replay(SceneBounds bounds, WorldObjectImage expected, WorldObjectImage next)
    {
        if (bounds.Width is < 1 or > MaxFootprintSide || bounds.Height is < 1 or > MaxFootprintSide ||
            !TerrariaWorldTileService.ValidateBounds(bounds, out _) ||
            !Fits(expected, bounds) || !Fits(next, bounds) || expected.Registration is null && next.Registration is null)
            return new(WorldTileMutationStatus.Invalid, "world.objects.invalid_footprint");

        var tiles = TerrariaWorldTileService.CaptureArea(Main.tile, bounds).Area;
        if (!tiles.Tiles.SequenceEqual(expected.Tiles.Tiles) || !ValidFootprint(bounds, expected.Registration is not null) ||
            HasOtherRegistrations(bounds)) return new(WorldTileMutationStatus.RevisionConflict, "world.objects.conflict");
        var current = TerrariaObjectRegistration.Find(bounds.X, bounds.Y);
        if (current?.Encode() != expected.Registration) return new(WorldTileMutationStatus.RevisionConflict, "world.objects.conflict");
        if (current?.IsBusy == true) return new(WorldTileMutationStatus.RevisionConflict, "world.objects.in_use");
        TerrariaObjectRegistration? replacement;
        try
        {
            replacement = next.Registration is null ? null :
                TerrariaObjectRegistration.Decode(next.Registration, bounds, next.Tiles[0, 0].TileType, current);
        }
        catch (Exception) { return new(WorldTileMutationStatus.Invalid, "world.objects.invalid_registration"); }
        try
        {
            current?.Remove();
            ApplyTiles(bounds, next.Tiles);
            if (!ValidFootprint(bounds, replacement is not null))
                throw new InvalidDataException(GetText("Registration does not match the replacement tiles."));
            replacement?.Install();
            if (!TerrariaWorldTileService.CaptureArea(Main.tile, bounds).Area.Tiles.SequenceEqual(next.Tiles.Tiles) ||
                TerrariaObjectRegistration.Find(bounds.X, bounds.Y)?.Encode() != next.Registration)
                throw new InvalidDataException(GetText("Native registration or tiles differ after replay."));
        }
        catch
        {
            if (replacement?.Installed == true) replacement.Remove();
            if (current?.Installed != true && TerrariaObjectRegistration.Find(bounds.X, bounds.Y) is not null)
                throw new InvalidOperationException(GetText("Native object registration changed during rollback."));
            ApplyTiles(bounds, tiles);
            if (current is not null && !current.Installed) current.Install(restoreOriginal: true);
            if (TerrariaObjectRegistration.Find(bounds.X, bounds.Y)?.Encode() != expected.Registration ||
                !TerrariaWorldTileService.CaptureArea(Main.tile, bounds).Area.Tiles.SequenceEqual(tiles.Tiles))
                throw new InvalidOperationException(GetText("Native object rollback failed."));
            return new(WorldTileMutationStatus.Failed, "world.objects.apply_failed");
        }

        try
        {
            if (Main.netMode == 2) Synchronize(bounds, current, expected.Tiles[0,0].TileType,
                replacement, expected.Tiles[0,0].TileType != next.Tiles[0,0].TileType);
        }
        catch { return new(WorldTileMutationStatus.Applied, "world.objects.broadcast_failed"); }
        return new(WorldTileMutationStatus.Applied);
    }

    private static bool Fits(WorldObjectImage image, SceneBounds bounds) =>
        image?.Tiles is { } tiles && tiles.Width == bounds.Width && tiles.Height == bounds.Height &&
        tiles.Tiles.All(TerrariaWorldTileService.IsValid) && image.Registration?.Length is not > TerrariaObjectRegistration.MaxPayloadLength;

    private static bool HasOtherRegistrations(SceneBounds bounds)
    {
        bool Other(int x, int y) => bounds.Contains(x, y) && (x != bounds.X || y != bounds.Y);
        if (Main.sign.Any(s => s is not null && Other(s.x, s.y))) return true;
        for (int y = bounds.Y; y < bounds.Bottom; y++)
        for (int x = bounds.X; x < bounds.Right; x++)
            if ((x != bounds.X || y != bounds.Y) && (global::Terraria.Chest.FindChest(x,y) >= 0 || TileEntity.ByPosition.ContainsKey(new Point16(x,y))))
                return true;
        return false;
    }

    internal static bool ValidFootprint(SceneBounds bounds, bool registered)
    {
        for (int y = bounds.Y; y < bounds.Bottom; y++)
        for (int x = bounds.X; x < bounds.Right; x++)
        {
            var tile = Main.tile[x,y];
            bool objectTile = tile.active() && TerrariaObjectRegistration.IsObject(tile.type);
            if (objectTile != registered || objectTile && (tile.type != TerrariaObjectRegistration.RowType(
                Main.tile[bounds.X,bounds.Y].type, y - bounds.Y, Main.tile[bounds.X,y].type) ||
                !TryFootprint(x, y, out var actual) || actual != bounds)) return false;
        }
        return true;
    }

    private static void ApplyTiles(SceneBounds bounds, SceneTileArea tiles)
    {
        for (int y = 0; y < bounds.Height; y++)
        for (int x = 0; x < bounds.Width; x++)
            TerrariaWorldTileService.Apply(Main.tile[bounds.X + x, bounds.Y + y], tiles[x, y]);
    }

    private static void Synchronize(SceneBounds bounds, TerrariaObjectRegistration? removed, ushort originalType,
        TerrariaObjectRegistration? replacement, bool typeChanged)
    {
        for (int slot = 0; slot < Main.maxPlayers; slot++)
        {
            if (Netplay.Clients[slot] is not {IsActive: true} client || Main.player[slot] is not {active: true}) continue;
            for (int sx = Netplay.GetSectionX(bounds.X); sx <= Netplay.GetSectionX(bounds.Right - 1); sx++)
            for (int sy = Netplay.GetSectionY(bounds.Y); sy <= Netplay.GetSectionY(bounds.Bottom - 1); sy++)
            {
                if (sx >= client.TileSections.GetLength(0) || sy >= client.TileSections.GetLength(1) || !client.TileSections[sx, sy]) continue;
                var section = new SceneBounds(sx * Main.sectionWidth, sy * Main.sectionHeight, Main.sectionWidth, Main.sectionHeight);
                if (!section.TryIntersect(bounds, out var changed)) continue;
                bool hasAnchor = changed.Contains(bounds.X, bounds.Y);
                if (hasAnchor && (removed?.EntityId >= 0 || replacement is null || typeChanged))
                    removed?.NotifyRemoval(slot, bounds, originalType);
                // Packet 10 carries chest/sign/entity registrations as well as the tiles. Serialize
                // just this footprint inside the already loaded section; the loaded bitmap stays valid.
                NetMessage.SendData(MessageID.TileSection, slot, number: changed.X, number2: changed.Y,
                    number3: changed.Width, number4: changed.Height);
            }
        }
    }
}
