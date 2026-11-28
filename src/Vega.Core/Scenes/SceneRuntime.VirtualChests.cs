using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.Core.Scenes;

public sealed partial class SceneRuntime : IVirtualChestTransferAuthority
{
    private const int MaximumVirtualObjectsPerOverlay = 256;
    private const double VirtualObjectReachPixels = 8 * 16;
    private static readonly TimeSpan VirtualInteractionLifetime = TimeSpan.FromSeconds(5);
    // Latest intent per exact live player slot; never a growing packet/event queue.
    private readonly Dictionary<(WorldId World, PlayerId Player), SceneVirtualChestOpenRequest> pendingVirtualChestOpens = [];
    public bool SupportsVirtualChests => true;

    private static bool HasVirtualObjects(SceneOverlayDefinition definition) => definition.VirtualChests.Count != 0 || definition.VirtualSigns.Count != 0 || definition.VirtualItemFrames.Count != 0 || definition.VirtualDisplays.Count != 0;

    private static SceneOverlayDefinition FreezeVirtualObjects(SceneOverlayDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var chests = definition.VirtualChests;
        var signs = definition.VirtualSigns;
        var frames = definition.VirtualItemFrames;
        var displays = definition.VirtualDisplays;
        if (chests.Count == 0 && signs.Count == 0 && frames.Count == 0 && displays.Count == 0)
            return ReferenceEquals(chests, Array.Empty<SceneVirtualChestDefinition>()) && ReferenceEquals(signs, Array.Empty<SceneVirtualSignDefinition>()) &&
                ReferenceEquals(frames, Array.Empty<SceneVirtualItemFrameDefinition>()) && ReferenceEquals(displays, Array.Empty<SceneVirtualDisplayDefinition>())
                ? definition : definition with { VirtualChests = Array.Empty<SceneVirtualChestDefinition>(), VirtualSigns = Array.Empty<SceneVirtualSignDefinition>(), VirtualItemFrames = Array.Empty<SceneVirtualItemFrameDefinition>(), VirtualDisplays = Array.Empty<SceneVirtualDisplayDefinition>() };
        if ((long)chests.Count + signs.Count + frames.Count + displays.Count > MaximumVirtualObjectsPerOverlay)
            throw new ArgumentException(GetText("Too many virtual objects or invalid provider bounds."), nameof(definition));
        var frozenChests = chests.ToArray();
        var frozenSigns = signs.ToArray();
        var frozenFrames = frames.ToArray();
        var frozenDisplays = displays.ToArray();
        if ((long)frozenChests.Length + frozenSigns.Length + frozenFrames.Length + frozenDisplays.Length > MaximumVirtualObjectsPerOverlay)
            throw new ArgumentException(GetText("Too many virtual objects in one provider."), nameof(definition));
        var chestIds = new HashSet<VirtualChestId>();
        var signIds = new HashSet<VirtualSignId>();
        HashSet<VirtualItemFrameId>? frameIds = null;
        HashSet<VirtualDisplayId>? displayIds = null;
        var occupied = new HashSet<(int X, int Y)>();
        foreach (var chest in frozenChests)
        {
            if (chest is null || !chestIds.Add(chest.Id)) throw new ArgumentException(GetText("Virtual chest identity must be unique."), nameof(definition));
            ValidateFootprint(definition.Bounds, chest.LocalX, chest.LocalY, occupied);
        }
        foreach (var sign in frozenSigns)
        {
            if (sign is null || !signIds.Add(sign.Id)) throw new ArgumentException(GetText("Virtual sign identity must be unique."), nameof(definition));
            ValidateFootprint(definition.Bounds, sign.LocalX, sign.LocalY, occupied);
        }
        foreach (var frame in frozenFrames)
        {
            if (frame is null || !(frameIds ??= []).Add(frame.Id)) throw new ArgumentException(GetText("Virtual item frame identity must be unique."), nameof(definition));
            ValidateFootprint(definition.Bounds, frame.LocalX, frame.LocalY, occupied);
            if (!ValidItemFrameTiles(definition.Tiles, frame.LocalX, frame.LocalY))
                throw new ArgumentException(GetText("Virtual item frames require a complete native item-frame tile footprint."), nameof(definition));
        }
        foreach (var display in frozenDisplays)
        {
            if (display is null || !(displayIds ??= []).Add(display.Id)) throw new ArgumentException(GetText("Virtual display identity must be unique."), nameof(definition));
            ValidateFootprint(definition.Bounds, display.LocalX, display.LocalY, occupied, display.Width, display.Height);
            if (!ValidDisplayTiles(definition.Tiles, display.LocalX, display.LocalY, display.TileType, display.Width, display.Height))
                throw new ArgumentException(GetText("Virtual displays require a complete native furniture footprint."), nameof(definition));
        }
        return definition with
        {
            VirtualChests = frozenChests.Length == 0 ? Array.Empty<SceneVirtualChestDefinition>() : Array.AsReadOnly(frozenChests),
            VirtualSigns = frozenSigns.Length == 0 ? Array.Empty<SceneVirtualSignDefinition>() : Array.AsReadOnly(frozenSigns),
            VirtualItemFrames = frozenFrames.Length == 0 ? Array.Empty<SceneVirtualItemFrameDefinition>() : Array.AsReadOnly(frozenFrames),
            VirtualDisplays = frozenDisplays.Length == 0 ? Array.Empty<SceneVirtualDisplayDefinition>() : Array.AsReadOnly(frozenDisplays)
        };
    }

    private static void ValidateFootprint(SceneBounds bounds, int localX, int localY, HashSet<(int X, int Y)> occupied, int width = 2, int height = 2)
    {
        if (localX > bounds.Width - width || localY > bounds.Height - height)
            throw new ArgumentException(GetText("Virtual object footprint must fit inside its provider."));
        for (int x = localX; x < localX + width; x++)
        for (int y = localY; y < localY + height; y++)
            if (!occupied.Add((x, y))) throw new ArgumentException(GetText("Virtual object footprints cannot overlap."));
    }

    private static bool SameVisualProvider(SceneOverlayDefinition a, SceneOverlayDefinition b) =>
        a.Bounds == b.Bounds && a.Order == b.Order && a.Enabled == b.Enabled && a.FillOutsideWithAir == b.FillOutsideWithAir &&
        ReferenceEquals(a.Tiles, b.Tiles) && a.Observers.IsGlobal == b.Observers.IsGlobal &&
        a.Observers.Players.SetEquals(b.Observers.Players) && a.VirtualItemFrames.SequenceEqual(b.VirtualItemFrames) && a.VirtualDisplays.SequenceEqual(b.VirtualDisplays);

    public bool TryResolveVirtualChest(WorldId worldId, SceneSessionObserver observer, int tileX, int tileY,
        out SceneVirtualChestSnapshot? chest)
    {
        lock (sync) return TryResolveVirtualChestLocked(worldId, observer, tileX, tileY, out chest);
    }

    private bool TryResolveVirtualChestLocked(WorldId worldId, SceneSessionObserver observer, int tileX, int tileY,
        out SceneVirtualChestSnapshot? chest)
    {
        chest = null;
        if (!sessions.TryGetValue((worldId, observer.Player), out var current) || current != observer.Session ||
            !ReadLookup().TryGetValue(worldId, out var world)) return false;
        var definition = VisibleProvider(world, observer.Player, tileX, tileY);
        if (definition is null || definition.VirtualChests.Count == 0) return false;
        int localX = tileX - definition.Bounds.X, localY = tileY - definition.Bounds.Y;
        for (int i = 0; i < definition.VirtualChests.Count; i++)
        {
            var candidate = definition.VirtualChests[i];
            if (localX < candidate.LocalX || localX >= candidate.LocalX + 2 || localY < candidate.LocalY || localY >= candidate.LocalY + 2) continue;
            if (!FootprintVisible(world, observer.Player, definition, candidate.LocalX, candidate.LocalY) ||
                !TryFindOwningScene(worldId, definition, out SceneId scene)) return false;
            chest = new(scene, definition.Id, new(worldId, definition.Bounds.X + candidate.LocalX, definition.Bounds.Y + candidate.LocalY), candidate);
            return true;
        }
        return false;
    }

    private static bool FootprintVisible(WorldLookup world, PlayerId observer, SceneOverlayDefinition definition, int localX, int localY, int width = 2, int height = 2)
    {
        int x = definition.Bounds.X + localX, y = definition.Bounds.Y + localY;
        for (int dx = 0; dx < width; dx++)
        for (int dy = 0; dy < height; dy++)
            if (!ReferenceEquals(VisibleProvider(world, observer, x + dx, y + dy), definition) ||
                (definition.Tiles[localX + dx, localY + dy].Flags & SceneTileFlags.Active) == 0) return false;
        return true;
    }

    private bool TryFindOwningScene(WorldId worldId, SceneOverlayDefinition definition, out SceneId id)
    {
        // Match the actual published definition, not a raw overlay ID shared by another scene.
        // ponytail: scan scene owners only for object interactions; index definition -> scene if measurements warrant it.
        foreach (var scene in scenes.Values)
        {
            if (scene.WorldId != worldId || !scene.Overlays.TryGetValue(definition.Id, out var state) ||
                !ReferenceEquals(state.Definition, definition)) continue;
            id = scene.Id;
            return true;
        }
        id = default;
        return false;
    }

    private static SceneOverlayDefinition? VisibleProvider(WorldLookup world, PlayerId observer, int x, int y)
    {
        bool masked = world.AirMasks?.ContainsKey(observer) == true;
        SceneOverlayDefinition[] candidates = world.All;
        if (world.Chunks is { } chunks && !chunks.TryGetValue((x >> ChunkShift, y >> ChunkShift), out candidates!)) return null;
        foreach (var candidate in candidates)
            if ((!masked || !candidate.Observers.IsGlobal) && candidate.Bounds.Contains(x, y) && candidate.Observers.Contains(observer))
                return candidate;
        return null;
    }

    public bool TryRequestVirtualChestOpen(PlayerSnapshot player, int tileX, int tileY)
    {
        if (!TryGetInteractionObserver(player, tileX, tileY, out var observer)) return false;
        lock (sync)
        {
            if (!TryResolveVirtualChestLocked(player.WorldId, observer, tileX, tileY, out var resolved) || resolved is not { } chest) return false;
            if (!WithinObjectReach(player, chest.Identity.X, chest.Identity.Y)) return false;
            pendingVirtualChestOpens[(player.WorldId, player.Id)] = new(chest, observer, DateTimeOffset.UtcNow);
            return true;
        }
    }

    private static bool TryGetInteractionObserver(PlayerSnapshot player, int tileX, int tileY, out SceneSessionObserver observer)
    {
        observer = default;
        if (player.SessionId is not { } session || player.IsDead || tileX < 0 || tileY < 0 ||
            !float.IsFinite(player.Position.X) || !float.IsFinite(player.Position.Y)) return false;
        observer = new(player.Id, session);
        return true;
    }

    private static bool WithinObjectReach(PlayerSnapshot player, int x, int y) =>
        Math.Abs(player.Position.X - (x * 16d + 16)) <= VirtualObjectReachPixels &&
        Math.Abs(player.Position.Y - (y * 16d + 16)) <= VirtualObjectReachPixels;

    public bool TryTakeVirtualChestOpen(SceneId scene, OverlayId overlay, VirtualChestId chest,
        out SceneVirtualChestOpenRequest? request)
    {
        lock (sync)
        {
            while (true)
            {
                SceneVirtualChestOpenRequest? pending = null;
                foreach (var value in pendingVirtualChestOpens.Values)
                    if (value.Chest.SceneId == scene && value.Chest.OverlayId == overlay && value.Chest.Definition.Id == chest)
                    { pending = value; break; }
                if (pending is not { } intent) break;
                var identity = intent.Chest.Identity;
                pendingVirtualChestOpens.Remove((identity.WorldId, intent.Observer.Player));
                if (DateTimeOffset.UtcNow - intent.RequestedAt > VirtualInteractionLifetime ||
                    !TryResolveVirtualChestLocked(identity.WorldId, intent.Observer, identity.X, identity.Y, out var resolved) ||
                    resolved is not { } current || current.SceneId != scene || current.OverlayId != overlay || current.Definition.Id != chest ||
                    current.Identity != identity) continue;
                request = intent with { Chest = current };
                return true;
            }
            request = null;
            return false;
        }
    }

    private void RemoveVirtualChestOpens(SceneId scene, OverlayId? overlay = null)
    {
        if (pendingVirtualChestOpens.Count == 0) return;
        List<(WorldId World, PlayerId Player)>? removed = null;
        foreach (var pair in pendingVirtualChestOpens)
            if (pair.Value.Chest.SceneId == scene && (overlay is null || pair.Value.Chest.OverlayId == overlay.Value))
                (removed ??= []).Add(pair.Key);
        if (removed is not null)
            foreach (var key in removed) pendingVirtualChestOpens.Remove(key);
    }

    public bool TryCommitVirtualChestTransfer(PlayerSnapshot player, SceneVirtualChestOpenRequest open,
        SceneVirtualChestDefinition replacement, Action commitInventory)
    {
        var identity = open.Chest.Identity;
        if (player.WorldId != identity.WorldId || player.SessionId != open.Observer.Session ||
            player.Id != open.Observer.Player || !TryGetInteractionObserver(player, identity.X, identity.Y, out var observer) ||
            !WithinObjectReach(player, identity.X, identity.Y) || DateTimeOffset.UtcNow - open.RequestedAt > VirtualInteractionLifetime)
            return false;
        lock (sync)
        {
            if (!TryResolveVirtualChestLocked(identity.WorldId, observer, identity.X, identity.Y, out var resolved) ||
                resolved is not { } current || current.SceneId != open.Chest.SceneId || current.OverlayId != open.Chest.OverlayId ||
                current.Identity != identity || !ReferenceEquals(current.Definition, open.Chest.Definition) ||
                replacement.Id != current.Definition.Id || replacement.Revision != current.Definition.Revision + 1 ||
                replacement.LocalX != current.Definition.LocalX || replacement.LocalY != current.Definition.LocalY ||
                replacement.Name != current.Definition.Name)
                return false;

            var scene = scenes[current.SceneId];
            var previous = scene.Overlays[current.OverlayId];
            var definitions = previous.Definition.VirtualChests.Select(chest => chest.Id == replacement.Id ? replacement : chest).ToArray();
            var next = previous with { Definition = previous.Definition with { VirtualChests = Array.AsReadOnly(definitions) } };
            // Allocate and validate all scene state before the non-throwing native assignment.
            // No tile redraw is required for a logical item movement.
            commitInventory();
            scene.Overlays[current.OverlayId] = next;
            Volatile.Write(ref lookup, null);
            return true;
        }
    }
}
