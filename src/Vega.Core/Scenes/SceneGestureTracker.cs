using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.Core.Scenes;

// SceneRuntime serializes changes with its session and overlay state under the same lock.
internal sealed class SceneGestureTracker
{
    // Overlay IDs are local to a scene. The visibility lookup returns the exact published definition.
    private readonly Dictionary<SceneOverlayDefinition, (Configuration Config, SceneGestureTarget[] Items)> targetsByOverlay =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(WorldId World, PlayerId Player), Capture> captures = [];
    private int targetSetCount;

    public bool HasTargets => Volatile.Read(ref targetSetCount) != 0;
    public bool HasCaptures => captures.Count != 0;
    public Dictionary<(WorldId World, PlayerId Player), Capture>.ValueCollection Captures => captures.Values;

    public void SetTargets(SceneId scene, SceneOverlayDefinition overlay, SceneGestureTarget[] targets)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < targets.Length; i++)
        {
            var target = targets[i];
            if (target is null || string.IsNullOrWhiteSpace(target.Key) || target.Key.Length > 64 || target.Key.Any(char.IsControl) ||
                !Fits(target.LocalBounds, overlay.Bounds) || !keys.Add(target.Key) || OverlapsEarlier(targets, i))
                throw new ArgumentException(GetText("Gesture targets must be uniquely keyed, nonoverlapping rectangles within the provider."), nameof(targets));
        }

        RetireCaptures(scene, overlay.Id);
        if (targets.Length == 0) targetsByOverlay.Remove(overlay);
        else targetsByOverlay[overlay] = (new(scene, overlay.Id, Guid.NewGuid()), targets);
        Volatile.Write(ref targetSetCount, targetsByOverlay.Count);
    }

    private static bool OverlapsEarlier(SceneGestureTarget[] targets, int index)
    {
        for (int i = 0; i < index; i++)
            if (targets[i].LocalBounds.Intersects(targets[index].LocalBounds)) return true;
        return false;
    }

    private static bool Fits(SceneBounds local, SceneBounds provider) =>
        local.X >= 0 && local.Y >= 0 && local.Width > 0 && local.Height > 0 &&
        (long)local.X + local.Width <= provider.Width && (long)local.Y + local.Height <= provider.Height;

    public bool TryHit(SceneOverlayDefinition overlay, WorldTilePosition position, out Hit hit)
    {
        if (targetsByOverlay.TryGetValue(overlay, out var set))
        {
            foreach (var target in set.Items)
            {
                if (!Fits(target.LocalBounds, overlay.Bounds) ||
                    !target.LocalBounds.Contains(position.X - overlay.Bounds.X, position.Y - overlay.Bounds.Y)) continue;
                hit = new(set.Config, target);
                return true;
            }
        }
        hit = default;
        return false;
    }

    public Capture? Find(WorldId world, PlayerId player) => captures.TryGetValue((world, player), out var capture) ? capture : null;
    public void ForgetPlayer(WorldId world, PlayerId player) => captures.Remove((world, player));

    public void Begin(WorldId world, SceneSessionObserver observer, int slot, int key, Hit hit, WorldTilePosition origin, DateTimeOffset now) =>
        captures[(world, observer.Player)] = new(world, observer, slot, key, hit, origin, now);

    public void UpdateOverlay(SceneId scene, SceneOverlayDefinition previous, SceneOverlayDefinition current)
    {
        if (targetsByOverlay.Count == 0 || !targetsByOverlay.Remove(previous, out var set)) return;
        if (current.Bounds != previous.Bounds || current.Enabled != previous.Enabled)
        {
            RetireCaptures(scene, previous.Id);
            set.Config = new(scene, current.Id, Guid.NewGuid());
        }
        targetsByOverlay.Add(current, set);
    }

    public void Remove(SceneId scene, SceneOverlayDefinition? overlay = null)
    {
        RetireCaptures(scene, overlay?.Id);
        if (overlay is not null) targetsByOverlay.Remove(overlay);
        else
        {
            foreach (var (definition, set) in targetsByOverlay)
                if (set.Config.Scene == scene) targetsByOverlay.Remove(definition);
        }
        Volatile.Write(ref targetSetCount, targetsByOverlay.Count);
    }

    private void RetireCaptures(SceneId scene, OverlayId? overlay)
    {
        foreach (var capture in captures.Values)
            if (capture.Hit.Scene == scene && (overlay is null || capture.Hit.Overlay == overlay))
                Retire(capture, DateTimeOffset.UtcNow);
    }

    public void Retire(Capture capture, DateTimeOffset now)
    {
        // A moved or hidden drag preview may still owe the client one release over the original tiles.
        if (capture.AwaitingRelease(now)) capture.SuppressEvents(now);
        else ForgetPlayer(capture.World, capture.Observer.Player);
    }

    internal sealed record Configuration(SceneId Scene, OverlayId Overlay, Guid Generation);
    internal readonly record struct Hit(Configuration Config, SceneGestureTarget Target)
    {
        public SceneId Scene => Config.Scene;
        public OverlayId Overlay => Config.Overlay;
        public Guid Generation => Config.Generation;
        public bool SameTarget(Hit other) => ReferenceEquals(Config, other.Config) && ReferenceEquals(Target, other.Target);
        public bool Matches(SceneGestureEvent input) => Scene == input.SceneId && Overlay == input.OverlayId &&
            Generation == input.ConfigurationId && Target == input.Target;
    }

    internal sealed class Capture(WorldId world, SceneSessionObserver observer, int projectileSlot, int projectileKey,
        Hit hit, WorldTilePosition origin, DateTimeOffset startedAt)
    {
        private static readonly TimeSpan MaximumLifetime = TimeSpan.FromSeconds(20);
        private readonly Guid id = Guid.NewGuid();
        private bool beginPending = true, movePending, terminalPending, releaseConsumed;
        private SceneGesturePhase? terminal;
        public WorldId World => world;
        public SceneSessionObserver Observer => observer;
        public Hit Hit => hit;
        public WorldTilePosition Origin { get; } = origin;
        private DateTimeOffset StartedAt { get; } = startedAt;
        public WorldTilePosition Position { get; private set; } = origin;
        public DateTimeOffset LastSeenAt { get; private set; } = startedAt;
        public bool Finished => terminal.HasValue;
        public bool HasPendingEvents => beginPending || movePending || terminalPending;
        public bool MatchesProjectile(int slot, int key) => projectileSlot == slot && projectileKey == key;
        public bool IsStale(DateTimeOffset now) => now - LastSeenAt > SceneRuntime.VirtualInteractionLifetime;
        public bool Expired(DateTimeOffset now) => IsStale(now) || now - StartedAt > MaximumLifetime;
        public bool AwaitingRelease(DateTimeOffset now) => hit.Target.CaptureOutside && !releaseConsumed && !IsStale(now);
        public bool OriginNear(WorldTilePosition point) =>
            Math.Abs((long)Origin.X - point.X) <= 1 && Math.Abs((long)Origin.Y - point.Y) <= 1;

        public void Observe(WorldTilePosition point, DateTimeOffset now)
        {
            LastSeenAt = now;
            if (Position == point) return;
            Position = point;
            movePending = true;
        }

        public void Cancel(DateTimeOffset now)
        {
            terminal = SceneGesturePhase.Cancel;
            terminalPending = true;
            LastSeenAt = now;
            movePending = false;
        }

        public bool ConsumeLateRelease(WorldTilePosition point)
        {
            if (releaseConsumed || !OriginNear(point)) return false;
            releaseConsumed = true;
            return true;
        }

        public void Release(WorldTilePosition point, bool accepted, DateTimeOffset now)
        {
            releaseConsumed = true;
            if (!accepted) { Cancel(now); return; }
            Position = point;
            terminal = SceneGesturePhase.End;
            terminalPending = true;
            LastSeenAt = now;
        }

        public void SuppressEvents(DateTimeOffset now)
        {
            if (!Finished) Cancel(now);
            beginPending = movePending = terminalPending = false;
        }

        public SceneGestureEvent? TakeNext()
        {
            SceneGesturePhase phase;
            if (beginPending) { beginPending = false; phase = SceneGesturePhase.Begin; }
            else if (movePending) { movePending = false; phase = SceneGesturePhase.Move; }
            else if (terminalPending) { terminalPending = false; phase = terminal!.Value; }
            else return null;
            return new(id, hit.Scene, hit.Overlay, world, observer, hit.Target, phase, Origin,
                phase == SceneGesturePhase.Begin ? Origin : Position,
                phase == SceneGesturePhase.Begin ? StartedAt : LastSeenAt) { ConfigurationId = hit.Generation };
        }
    }
}
