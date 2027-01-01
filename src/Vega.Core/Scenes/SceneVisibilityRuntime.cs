using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.Core.Scenes;

public sealed class SceneVisibilityRuntime : ISceneVisibilityRuntime
{
    private readonly object sync = new();
    private readonly Dictionary<VisibilityLayerId, LayerState> layers = [];
    private readonly Dictionary<(WorldId WorldId, SceneEntity Entity), VisibilityLayerId> assignments = [];
    private readonly Dictionary<(WorldId World, PlayerId Player), (PlayerSessionId Id, long Admission)> sessions = [];
    private readonly HashSet<(WorldId World, SceneSessionObserver Observer)> entering = [];
    private readonly List<LayerState> arenas = [];
    // Native entity checks read only geometry. Rebuild this small index on lease changes,
    // never on ordinary player, projectile or observer updates.
    private (WorldId World, SceneBounds Bounds, VisibilityLayerId Id)[] geometry = [];
    private long revision;
    private int assignmentCount;

    public long Revision => Volatile.Read(ref revision);
    public bool HasAssignments => Volatile.Read(ref assignmentCount) != 0;
    public bool HasArenas => Volatile.Read(ref geometry).Length != 0;

    public VisibilityLayerId GetArenaAt(WorldId world, int x, int y)
    {
        foreach (ref readonly var entry in Volatile.Read(ref geometry).AsSpan())
            if (entry.Bounds.Contains(x, y) && entry.World == world) return entry.Id;
        return default;
    }

    private void PublishGeometry()
    {
        Volatile.Write(ref geometry, arenas.Select(a => (a.WorldId, a.Sandbox!.Bounds, a.Id)).ToArray());
        PublishMutation();
    }

    public long GetArenaAdmission(WorldId world, PlayerId player)
    {
        if (!HasArenas) return 0;
        lock (sync) return sessions.GetValueOrDefault((world, player)).Admission;
    }

    // Every mutation below holds sync. Publish the cheap empty fast path before
    // exposing the revision consumed by the game-thread projection.
    private void PublishMutation()
    {
        Volatile.Write(ref assignmentCount, assignments.Count);
        Interlocked.Increment(ref revision);
    }

    public void OpenSession(WorldId world, PlayerSessionOpened opened)
    {
        lock (sync)
        {
            var key = (world, opened.PlayerId);
            if (sessions.TryGetValue(key, out var previous))
            {
                if (previous.Id == opened.SessionId) return;
                RemovePlayer(world, opened.PlayerId);
            }
            sessions[key] = (opened.SessionId, 0);
            PublishMutation();
        }
    }

    public void CloseSession(WorldId world, PlayerSessionClosed closed)
    {
        lock (sync)
        {
            var key = (world, closed.PlayerId);
            if (!sessions.TryGetValue(key, out var current) || current.Id != closed.SessionId) return;
            sessions.Remove(key);
            RemovePlayer(world, closed.PlayerId);
            PublishMutation();
        }
    }

    private void RemovePlayer(WorldId world, PlayerId player)
    {
        foreach (var layer in layers.Values)
            if (layer.WorldId == world) layer.Observers.Remove(player);
        var entity = new SceneEntity(SceneEntityKind.Player, player.Slot);
        if (assignments.Remove((world, entity), out var layerId) && layers.TryGetValue(layerId, out var owner))
            owner.Entities.Remove(entity);
    }

    public bool RetireEntity(WorldId worldId, SceneEntity entity)
    {
        if (!HasAssignments) return false;
        lock (sync)
        {
            if (!assignments.Remove((worldId, entity), out var id)) return false;
            if (layers.TryGetValue(id, out var layer))
            {
                layer.Entities.Remove(entity);
                EndAdmission(layer, entity);
            }
            PublishMutation();
            return true;
        }
    }

    public ISandboxScene CreateSandbox(WorldId world, string name, string owner, Guid activation, SceneBounds bounds,
        int capacity, CancellationToken stopping)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        if (activation == Guid.Empty) throw new ArgumentException(nameof(activation));
        if (capacity is < 1 or > 255) throw new ArgumentOutOfRangeException(nameof(capacity));
        if (bounds.X < 0 || bounds.Y < 0 || bounds.Width <= 0 || bounds.Height <= 0 ||
            bounds.X > int.MaxValue - bounds.Width || bounds.Y > int.MaxValue - bounds.Height)
            throw new ArgumentOutOfRangeException(nameof(bounds));
        lock (sync)
        {
            stopping.ThrowIfCancellationRequested();
            foreach (var existing in arenas)
                if (existing.WorldId == world && existing.Sandbox is { } room && room.Bounds.Intersects(bounds))
                    throw new InvalidOperationException(GetText("Level 1 arena overlaps an active reservation."));
            var layer = new LayerState(VisibilityLayerId.New(), world, name, owner, []);
            layer.Sandbox = new(this, layer.Id, activation, bounds, capacity, stopping);
            layers.Add(layer.Id, layer);
            arenas.Add(layer);
            PublishGeometry();
            return layer.Sandbox;
        }
    }

    internal SceneBounds? RoomArea(WorldId world, VisibilityLayerId id)
    {
        lock (sync)
            return layers.TryGetValue(id, out var layer) && layer.WorldId == world ? layer.Sandbox?.Bounds : null;
    }

    internal ISandboxScene? OwnedRoom(VisibilityLayerId id, Guid activation)
    {
        lock (sync)
            return layers.TryGetValue(id, out var layer) && layer.Sandbox?.Activation == activation ? layer.Sandbox : null;
    }

    internal bool CloseEmptyRoom(VisibilityLayerId id, Guid activation)
    {
        lock (sync)
        {
            if (OwnedRoom(id, activation) is not Sandbox room || room.PlayerCount != 0 || room.Reserved != 0) return false;
            RemoveLayer(id);
            return true;
        }
    }

    public void ReleaseSandboxes(Guid activation)
    {
        lock (sync)
            foreach (var layer in arenas.Where(l => l.Sandbox?.Activation == activation).ToArray())
                RemoveLayer(layer.Id);
    }

    public bool CanAccessArea(WorldId world, PlayerId player, SceneBounds area)
    {
        if (!HasArenas) return true;
        if (area.Width <= 0 || area.Height <= 0 || area.X > int.MaxValue - area.Width || area.Y > int.MaxValue - area.Height)
            return false;
        lock (sync)
        {
            if (assignments.TryGetValue((world, new(SceneEntityKind.Player, player.Slot)), out var id) &&
                layers[id].Sandbox is { } room)
                return room.Bounds.Contains(area.X, area.Y) && room.Bounds.Contains(area.Right - 1, area.Bottom - 1);
            foreach (var arena in arenas)
                if (arena.WorldId == world && arena.Sandbox!.Bounds.Intersects(area)) return false;
            return true;
        }
    }

    public bool CanInteract(WorldId world, PlayerId source, PlayerId target)
    {
        if (source == target) return true;
        lock (sync)
        {
            assignments.TryGetValue((world, new(SceneEntityKind.Player, source.Slot)), out var from);
            assignments.TryGetValue((world, new(SceneEntityKind.Player, target.Slot)), out var to);
            return from == to || (layers.GetValueOrDefault(from)?.Sandbox is null && layers.GetValueOrDefault(to)?.Sandbox is null);
        }
    }

    private Sandbox? LocalChatRoom(WorldId world, PlayerId player)
    {
        if (assignments.TryGetValue((world, new(SceneEntityKind.Player, player.Slot)), out var id)
            && layers[id].Sandbox is { SharesChat: false } room) return room;
        return null;
    }

    internal bool UsesSharedChat(WorldId world, PlayerId player, PlayerSessionId session)
    {
        lock (sync) return IsCurrent(world, new(player, session)) && LocalChatRoom(world, player) is null;
    }

    // Snapshot both sides together. A concurrent move must never address two rooms in one message.
    internal IReadOnlyList<PlayerSnapshot>? ChatAudience(WorldId world, PlayerSnapshot sender,
        IReadOnlyList<PlayerSnapshot> candidates, out bool roomLocal)
    {
        roomLocal = false;
        bool Current(PlayerSnapshot p) => p.WorldId == world && p.SessionId is { } id && IsCurrent(world, new(p.Id, id));
        lock (sync)
        {
            if (!arenas.Any(a => a.WorldId == world && !a.Sandbox!.SharesChat)) return candidates;
            if (!Current(sender)) return null;
            var room = LocalChatRoom(world, sender.Id);
            roomLocal = room is not null;
            return candidates.Where(p => Current(p) && LocalChatRoom(world, p.Id) == room).ToArray();
        }
    }

    internal async ValueTask<PlayerOperationResult> EnterAsync(ISandboxScene destination, Guid activation,
        PlayerSnapshot player, PlayerPosition spawn, IPlayerNavigation navigation, CancellationToken token, VisibilityLayerId? expectedOrigin = null)
    {
        if (destination is not Sandbox room || room.Activation != activation || player.SessionId is null)
            return PlayerOperationResult.Failed("sandbox.scene.owner");
        var observer = SceneSessionObserver.From(player);
        var key = (player.WorldId, observer);
        var entity = (player.WorldId, new SceneEntity(SceneEntityKind.Player, player.Id.Slot));
        VisibilityLayerId previous;
        bool reserve;
        lock (sync)
        {
            if (!layers.TryGetValue(room.Id, out var layer) || layer.Sandbox != room || layer.WorldId != player.WorldId ||
                room.Stopping || !IsCurrent(player.WorldId, observer)) return PlayerOperationResult.NotFound();
            if (!float.IsFinite(spawn.X) || !float.IsFinite(spawn.Y) ||
                !room.Bounds.Contains((int)MathF.Floor(spawn.X / 16), (int)MathF.Floor(spawn.Y / 16)))
                return PlayerOperationResult.Failed("sandbox.scene.invalid_spawn");
            if (assignments.TryGetValue(entity, out previous) && Get(previous).Sandbox?.Activation != activation)
                return PlayerOperationResult.Failed("sandbox.scene.owner");
            if (expectedOrigin is { } expected && previous != expected) return PlayerOperationResult.NotFound();
            reserve = previous != room.Id;
            if (reserve && room.Full) return PlayerOperationResult.Failed("sandbox.scene.full");
            if (!entering.Add(key)) return PlayerOperationResult.Failed("sandbox.scene.busy");
            if (reserve) room.Reserved++;
        }

        // No scene lock while dispatching, performing native I/O or calling the game engine.
        try { return await navigation.ToSceneAsync(player, spawn, room.Bounds, Commit, token).ConfigureAwait(false); }
        finally
        {
            lock (sync)
            {
                entering.Remove(key);
                if (reserve) room.Reserved--;
            }
        }

        bool Commit()
        {
            lock (sync)
            {
                if (token.IsCancellationRequested || room.Stopping || !layers.ContainsKey(room.Id) || !IsCurrent(player.WorldId, observer) ||
                    assignments.GetValueOrDefault(entity) != previous || !entering.Contains(key)) return false;
                if (reserve) { room.Reserved--; reserve = false; }
                return room.EnterLocked(observer);
            }
        }
    }

    private sealed class Sandbox(SceneVisibilityRuntime runtime, VisibilityLayerId id, Guid activation,
        SceneBounds bounds, int capacity, CancellationToken stopping) : ISandboxScene
    {
        public VisibilityLayerId Id => id;
        public int Reserved { get; set; }
        public bool Stopping => stopping.IsCancellationRequested;
        public int Capacity { get; } = capacity;
        public bool Full => runtime.Get(id).Observers.Count + Reserved >= Capacity;
        public Guid Activation { get; } = activation;
        public SceneBounds Bounds { get; } = bounds;
        public bool SharesChat { get; private set; } = true;
        public bool SharedChat
        {
            get { lock (runtime.sync) return SharesChat; }
            set { lock (runtime.sync) { runtime.Get(id); SharesChat = value; } }
        }
        public int PlayerCount { get { lock (runtime.sync) return runtime.Get(id).Observers.Count; } }
        public bool TryEnter(SceneSessionObserver player)
        {
            lock (runtime.sync)
            {
                return !runtime.entering.Contains((runtime.Get(id).WorldId, player)) && EnterLocked(player);
            }
        }

        public bool EnterLocked(SceneSessionObserver player)
        {
            var room = runtime.Get(id);
            if (Stopping || !runtime.IsCurrent(room.WorldId, player)) return false;
            if (room.Observers.Contains(player.Player)) return true;
            if (Full) return false;
            // Validate the destination before detaching. One revision publishes both sides.
            var entity = new SceneEntity(SceneEntityKind.Player, player.Player.Slot);
            var key = (room.WorldId, entity);
            if (runtime.assignments.TryGetValue(key, out var previous))
            {
                var old = runtime.Get(previous);
                if (old.Sandbox?.Activation != Activation) return false;
                old.Observers.Remove(player.Player);
                old.Entities.Remove(entity);
            }
            room.Observers.Add(player.Player);
            room.Entities.Add(entity);
            runtime.assignments[key] = id;
            // A new stay must invalidate shots even on re-entry into the same room and slot.
            runtime.sessions[(room.WorldId, player.Player)] = (player.Session, runtime.revision + 1);
            runtime.PublishMutation();
            return true;
        }

        public bool Leave(SceneSessionObserver player) => runtime.RemovePlayerSession(id, player);
        public void Dispose() => runtime.RemoveLayer(id);
    }

    public IVisibilityLayerLease CreateLayer(
        WorldId worldId,
        string name,
        string owner,
        IEnumerable<PlayerId> observers)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(owner))
        {
            throw new ArgumentException(GetText("Visibility layer name and owner are required."));
        }

        var state = new LayerState(
            VisibilityLayerId.New(),
            worldId,
            name.Trim(),
            owner.Trim(),
            new HashSet<PlayerId>(observers));
        lock (sync)
        {
            layers.Add(state.Id, state);
        }

        return new Lease(this, state.Id);
    }

    public IVisibilityLayerLease CreateSessionLayer(WorldId worldId, string name, string owner,
        IEnumerable<SceneSessionObserver> observers)
    {
        lock (sync)
            return CreateLayer(worldId, name, owner, ActiveObservers(worldId, observers));
    }

    private IEnumerable<PlayerId> ActiveObservers(WorldId world, IEnumerable<SceneSessionObserver> observers) =>
        observers.Where(observer => IsCurrent(world, observer)).Select(static observer => observer.Player);

    private bool IsCurrent(WorldId world, SceneSessionObserver observer) =>
        sessions.TryGetValue((world, observer.Player), out var session) && session.Id == observer.Session;

    public bool CanObserve(WorldId worldId, PlayerId observer, SceneEntity entity)
    {
        // A layer must never hide the connected player's own authoritative state.
        if (entity.Kind == SceneEntityKind.Player && entity.Id == observer.Slot) return true;
        lock (sync)
        {
            return !assignments.TryGetValue((worldId, entity), out VisibilityLayerId layerId) ||
                !layers.TryGetValue(layerId, out LayerState? layer) ||
                layer.Observers.Contains(observer);
        }
    }

    public int FilterObservers(WorldId worldId, SceneEntity entity, Span<PlayerId> candidates)
    {
        lock (sync)
        {
            if (!assignments.TryGetValue((worldId, entity), out var id) || !layers.TryGetValue(id, out var layer))
                return candidates.Length;

            int allowed = 0;
            foreach (var player in candidates)
                if ((entity.Kind == SceneEntityKind.Player && entity.Id == player.Slot) ||
                    layer.Observers.Contains(player)) candidates[allowed++] = player;
            return allowed;
        }
    }

    public bool MayRestrictObservers(WorldId worldId, SceneEntity entity)
    {
        lock (sync) return assignments.Count != 0 && assignments.ContainsKey((worldId, entity));
    }

    public IReadOnlyList<VisibilityLayerSnapshot> SnapshotLayers()
    {
        lock (sync)
        {
            return Array.AsReadOnly(layers.Values
                .OrderBy(static layer => layer.WorldId.Value, StringComparer.Ordinal)
                .ThenBy(static layer => layer.Name, StringComparer.Ordinal)
                .Select(static layer => new VisibilityLayerSnapshot(
                    layer.Id,
                    layer.WorldId,
                    layer.Name,
                    layer.Owner,
                    new HashSet<PlayerId>(layer.Observers),
                    new HashSet<SceneEntity>(layer.Entities))
                {
                    RoomBounds = layer.Sandbox?.Bounds,
                    RoomCapacity = layer.Sandbox?.Capacity ?? 0
                })
                .ToArray());
        }
    }

    private void SetObservers(VisibilityLayerId id, IEnumerable<PlayerId> observers)
    {
        lock (sync)
        {
            ChangeObservers(Get(id), new HashSet<PlayerId>(observers));
        }
    }

    private void SetSessionObservers(VisibilityLayerId id, IEnumerable<SceneSessionObserver> observers)
    {
        lock (sync)
        {
            LayerState layer = Get(id);
            ChangeObservers(layer, new HashSet<PlayerId>(ActiveObservers(layer.WorldId, observers)));
        }
    }

    private void ChangeObservers(LayerState layer, HashSet<PlayerId> observers)
    {
        if (layer.Observers.SetEquals(observers)) return;
        layer.Observers = observers;
        if (layer.Entities.Count != 0) PublishMutation();
    }

    private bool AssignPlayerSession(VisibilityLayerId id, SceneSessionObserver observer, bool replace = true)
    {
        lock (sync)
        {
            var world = Get(id).WorldId;
            if (!IsCurrent(world, observer)) return false;
            var entity = new SceneEntity(SceneEntityKind.Player, observer.Player.Slot);
            if (assignments.TryGetValue((world, entity), out var existing) &&
                (!replace || Get(existing).Sandbox is not null)) return existing == id;
            Assign(id, entity);
            return true;
        }
    }

    private bool RemovePlayerSession(VisibilityLayerId id, SceneSessionObserver observer)
    {
        lock (sync)
            return IsCurrent(Get(id).WorldId, observer) && Remove(id, new SceneEntity(SceneEntityKind.Player, observer.Player.Slot));
    }

    private void Assign(VisibilityLayerId id, SceneEntity entity)
    {
        if (entity.Id < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(entity));
        }

        lock (sync)
        {
            LayerState layer = Get(id);
            var key = (layer.WorldId, entity);
            if (assignments.TryGetValue(key, out VisibilityLayerId previous))
            {
                if (previous == id) return;
                if (layers.TryGetValue(previous, out LayerState? previousLayer))
                {
                    if (previousLayer.Sandbox is not null)
                        throw new InvalidOperationException("Player belongs to a Level 1 arena.");
                    previousLayer.Entities.Remove(entity);
                }
            }

            assignments[key] = id;
            layer.Entities.Add(entity);
            PublishMutation();
        }
    }

    private void EndAdmission(LayerState layer, SceneEntity entity)
    {
        if (layer.Sandbox is null || entity.Kind != SceneEntityKind.Player) return;
        var player = new PlayerId(entity.Id);
        layer.Observers.Remove(player);
        var key = (layer.WorldId, player);
        if (sessions.TryGetValue(key, out var session)) sessions[key] = (session.Id, 0);
    }

    private bool Remove(VisibilityLayerId id, SceneEntity entity)
    {
        lock (sync)
        {
            LayerState layer = Get(id);
            if (!layer.Entities.Remove(entity)) return false;
            EndAdmission(layer, entity);
            if (assignments.TryGetValue((layer.WorldId, entity), out var assigned) && assigned == id)
                assignments.Remove((layer.WorldId, entity));
            PublishMutation();
            return true;
        }
    }

    private void RemoveLayer(VisibilityLayerId id)
    {
        lock (sync)
        {
            if (!layers.Remove(id, out LayerState? layer))
            {
                return;
            }
            if (layer.Sandbox is not null)
            {
                arenas.Remove(layer);
            }

            foreach (SceneEntity entity in layer.Entities)
            {
                EndAdmission(layer, entity);
                if (assignments.TryGetValue((layer.WorldId, entity), out var assigned) && assigned == id)
                    assignments.Remove((layer.WorldId, entity));
            }
            if (layer.Sandbox is not null) PublishGeometry();
            else if (layer.Entities.Count != 0) PublishMutation();
        }
    }

    private LayerState Get(VisibilityLayerId id) => layers.TryGetValue(id, out LayerState? layer)
        ? layer
        : throw new ObjectDisposedException(GetText($"Visibility layer {id.Value}"));

    private sealed class Lease(SceneVisibilityRuntime owner, VisibilityLayerId id) : IVisibilityLayerLease
    {
        private int disposed;

        public VisibilityLayerId Id => id;

        public void SetObservers(IEnumerable<PlayerId> observers)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            owner.SetObservers(id, observers);
        }

        public void Assign(SceneEntity entity)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            owner.Assign(id, entity);
        }

        public void SetSessionObservers(IEnumerable<SceneSessionObserver> observers)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            owner.SetSessionObservers(id, observers);
        }

        public bool AssignPlayerSession(SceneSessionObserver observer)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            return owner.AssignPlayerSession(id, observer);
        }

        public bool TryAssignPlayerIfUnassigned(SceneSessionObserver observer)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            return owner.AssignPlayerSession(id, observer, replace: false);
        }

        public bool RemovePlayerSession(SceneSessionObserver observer)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            return owner.RemovePlayerSession(id, observer);
        }

        public bool Remove(SceneEntity entity)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            return owner.Remove(id, entity);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                owner.RemoveLayer(id);
            }
        }
    }

    private sealed class LayerState(
        VisibilityLayerId id,
        WorldId worldId,
        string name,
        string owner,
        HashSet<PlayerId> observers)
    {
        public VisibilityLayerId Id { get; } = id;
        public WorldId WorldId { get; } = worldId;
        public Sandbox? Sandbox { get; set; }
        public string Name { get; } = name;
        public string Owner { get; } = owner;
        public HashSet<PlayerId> Observers { get; set; } = observers;
        public HashSet<SceneEntity> Entities { get; } = [];
    }
}
