using Vega.Contracts.Networking;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.Core.Scenes;

public sealed partial class SceneRuntime : ISceneGestureRuntime
{
    private readonly SceneGestureTracker gestures = new();

    public bool HasGestureTargets => gestures.HasTargets;
    public bool HasPendingGestures { get { lock (sync) return gestures.HasCaptures; } }

    public bool SetGestureTargets(SceneId scene, OverlayId overlay, IReadOnlyList<SceneGestureTarget> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count > MaximumVirtualObjectsPerOverlay) throw new ArgumentOutOfRangeException(nameof(targets));
        var selected = targets.ToArray();
        if (selected.Length > MaximumVirtualObjectsPerOverlay) throw new ArgumentOutOfRangeException(nameof(targets));
        lock (sync)
        {
            if (!scenes.TryGetValue(scene, out var owner) || !owner.Overlays.TryGetValue(overlay, out var state)) return false;
            gestures.SetTargets(scene, state.Definition, selected);
            return true;
        }
    }

    public bool ObserveGesturePosition(PlayerSnapshot player, int projectileSlot, int projectileKey, WorldTilePosition position, DateTimeOffset now)
    {
        if (projectileSlot < 0) return false;
        if (!TryGetGestureObserver(player, position, out var observer))
        {
            CancelGesture(player, projectileSlot, projectileKey, now);
            return false;
        }
        lock (sync)
        {
            var capture = gestures.Find(player.WorldId, player.Id);
            if (capture is not null && capture.Observer == observer)
            {
                if (capture.MatchesProjectile(projectileSlot, projectileKey)) return UpdateGesture(capture, position, now);
                if (!capture.Finished) { capture.Cancel(now); return false; }
                if (capture.HasPendingEvents || capture.AwaitingRelease(now)) return false;
            }
            if (!TryResolveGestureLocked(player.WorldId, observer, position, out var hit)) return false;
            gestures.Begin(player.WorldId, observer, projectileSlot, projectileKey, hit, position, now);
            return true;
        }
    }

    private bool UpdateGesture(SceneGestureTracker.Capture capture, WorldTilePosition position, DateTimeOffset now)
    {
        if (capture.Finished) return false;
        if (capture.Expired(now) || !IsVisibleGesture(capture, capture.Hit.Target.CaptureOutside ? capture.Origin : position))
        {
            capture.Cancel(now);
            return false;
        }
        capture.Observe(position, now);
        return true;
    }

    public void CancelGesture(PlayerSnapshot player, int projectileSlot, int projectileKey, DateTimeOffset now)
    {
        lock (sync)
            if (gestures.Find(player.WorldId, player.Id) is { Finished: false } capture &&
                capture.Observer.Session == player.SessionId && capture.MatchesProjectile(projectileSlot, projectileKey))
                capture.Cancel(now);
    }

    public bool TryCompleteGesture(PlayerSnapshot player, WorldTilePosition origin, WorldTilePosition position, bool toolHeld, DateTimeOffset now)
    {
        lock (sync)
        {
            var capture = gestures.Find(player.WorldId, player.Id);
            if (capture is null || capture.Observer.Session != player.SessionId) return false;
            if (capture.Finished) return capture.ConsumeLateRelease(origin);
            bool accepted = toolHeld && !capture.Expired(now) && capture.OriginNear(origin) &&
                TryGetGestureObserver(player, origin, out var observer) && observer == capture.Observer &&
                TryGetGestureObserver(player, position, out _) && IsVisibleGesture(capture, origin) &&
                (capture.Hit.Target.CaptureOutside || IsVisibleGesture(capture, position));
            capture.Release(position, accepted, now);
            return true;
        }
    }

    public void TickGestures(IPlayerDirectory players, ISceneGestureToolState tool, DateTimeOffset now)
    {
        lock (sync)
        {
            foreach (var capture in gestures.Captures)
            {
                if (!players.TryGet(capture.Observer.Player, out var player) || player is null ||
                    player.WorldId != capture.World || player.SessionId != capture.Observer.Session)
                {
                    gestures.ForgetPlayer(capture.World, capture.Observer.Player);
                    continue;
                }
                if (!IsVisibleGesture(capture, capture.Origin)) { gestures.Retire(capture, now); continue; }
                if (capture.Finished)
                {
                    if (capture.IsStale(now)) gestures.ForgetPlayer(capture.World, capture.Observer.Player);
                    continue;
                }
                if (capture.Expired(now) || !TryGetGestureObserver(player, capture.Position, out _) || !tool.IsHoldingGestureTool(player) ||
                    !capture.Hit.Target.CaptureOutside && !IsVisibleGesture(capture, capture.Position)) capture.Cancel(now);
            }
        }
    }

    public bool TryTakeGesture(SceneId scene, OverlayId overlay, out SceneGestureEvent? input)
    {
        lock (sync)
        {
            foreach (var capture in gestures.Captures)
            {
                if (capture.Hit.Scene != scene || capture.Hit.Overlay != overlay) continue;
                var now = DateTimeOffset.UtcNow;
                if (!IsVisibleGesture(capture, capture.Origin) || capture.IsStale(now))
                {
                    gestures.Retire(capture, now);
                    continue;
                }
                if ((input = capture.TakeNext()) is not null) return true;
            }
        }
        input = null;
        return false;
    }

    public bool IsCurrentGesture(PlayerSnapshot player, SceneGestureEvent input)
    {
        if (player.WorldId != input.WorldId || player.Id != input.Observer.Player || player.SessionId != input.Observer.Session) return false;
        lock (sync)
        {
            if (!TryResolveGestureLocked(input.WorldId, input.Observer, input.Origin, out var origin) || !origin.Matches(input)) return false;
            if (input.Phase == SceneGesturePhase.Cancel) return true;
            return TryGetGestureObserver(player, input.Position, out _) && (input.Target.CaptureOutside || input.Position == input.Origin ||
                TryResolveGestureLocked(input.WorldId, input.Observer, input.Position, out var position) && position.SameTarget(origin));
        }
    }

    private static bool TryGetGestureObserver(PlayerSnapshot player, WorldTilePosition position, out SceneSessionObserver observer) =>
        TryGetInteractionObserver(player, position.X, position.Y, out observer) &&
        (player.Connection?.LoginPhase is not { } phase || phase == ConnectionLoginPhase.FullyConnected) && WithinObjectReach(player, position.X, position.Y);

    private bool IsVisibleGesture(SceneGestureTracker.Capture capture, WorldTilePosition position) =>
        TryResolveGestureLocked(capture.World, capture.Observer, position, out var hit) && hit.SameTarget(capture.Hit);

    private bool TryResolveGestureLocked(WorldId world, SceneSessionObserver observer, WorldTilePosition position, out SceneGestureTracker.Hit hit)
    {
        hit = default;
        return gestures.HasTargets && sessions.TryGetValue((world, observer.Player), out var session) && session == observer.Session &&
            ReadLookup().TryGetValue(world, out var lookup) && VisibleProvider(lookup, observer.Player, position.X, position.Y) is { } overlay &&
            gestures.TryHit(overlay, position, out hit);
    }
}
