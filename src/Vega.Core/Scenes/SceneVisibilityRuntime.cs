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
    private readonly Dictionary<(WorldId World, PlayerId Player), PlayerSessionId> sessions = [];
    private long revision;
    private int assignmentCount;

    public long Revision => Volatile.Read(ref revision);
    public bool HasAssignments => Volatile.Read(ref assignmentCount) != 0;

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
                if (previous == opened.SessionId) return;
                RemovePlayer(world, opened.PlayerId);
            }
            sessions[key] = opened.SessionId;
            PublishMutation();
        }
    }

    public void CloseSession(WorldId world, PlayerSessionClosed closed)
    {
        lock (sync)
        {
            var key = (world, closed.PlayerId);
            if (!sessions.TryGetValue(key, out var current) || current != closed.SessionId) return;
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
            if (layers.TryGetValue(id, out var layer)) layer.Entities.Remove(entity);
            PublishMutation();
            return true;
        }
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
        sessions.TryGetValue((world, observer.Player), out var session) && session == observer.Session;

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
                    new HashSet<SceneEntity>(layer.Entities)))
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
            if (!replace && assignments.TryGetValue((world, entity), out var existing)) return existing == id;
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
                    previousLayer.Entities.Remove(entity);
            }

            assignments[key] = id;
            layer.Entities.Add(entity);
            PublishMutation();
        }
    }

    private bool Remove(VisibilityLayerId id, SceneEntity entity)
    {
        lock (sync)
        {
            LayerState layer = Get(id);
            if (!layer.Entities.Remove(entity)) return false;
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

            foreach (SceneEntity entity in layer.Entities)
            {
                if (assignments.TryGetValue((layer.WorldId, entity), out var assigned) && assigned == id)
                    assignments.Remove((layer.WorldId, entity));
            }
            if (layer.Entities.Count != 0) PublishMutation();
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
        public string Name { get; } = name;
        public string Owner { get; } = owner;
        public HashSet<PlayerId> Observers { get; set; } = observers;
        public HashSet<SceneEntity> Entities { get; } = [];
    }
}
