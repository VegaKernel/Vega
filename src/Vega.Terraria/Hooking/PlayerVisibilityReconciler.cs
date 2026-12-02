using System.Collections;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.Terraria.Hooking;

internal readonly record struct PlayerVisibilityTransition(
    SceneSessionObserver Subject,
    SceneSessionObserver Observer,
    bool Visible);

/// <summary>
/// Game-thread-owned delivery state for explicitly restricted native players.
/// A fixed slot matrix bounds memory. A slot reuse clears both directions before
/// any transitions can be delivered to a different session.
/// </summary>
internal sealed class PlayerVisibilityReconciler
{
    private const int Slots = 255;
    internal const int HideBudget = 256;
    internal const int RevealBudget = 4;

    private readonly PlayerSessionId?[] sessions = new PlayerSessionId?[Slots];
    private readonly PlayerSessionId?[] nextSessions = new PlayerSessionId?[Slots];
    // A pair can miss native join/equipment packets while restricted even
    // before its proactive hide packet is emitted. It still needs a full
    // reveal sync when the restriction is removed.
    private readonly BitArray needsReveal = new(Slots * Slots);
    private readonly BitArray hideDelivered = new(Slots * Slots);
    private readonly BitArray desired = new(Slots * Slots);
    private readonly Queue<int> hides = new();
    private readonly Queue<int> reveals = new();
    private int restrictedHistoryCount;
    private long revision = -1;

    internal bool HasHidden => restrictedHistoryCount != 0;
    internal bool HasPending => hides.Count != 0 || reveals.Count != 0;
    internal bool NeedsPlan(long currentRevision) => currentRevision != revision;

    internal void ResetUnrestricted(long currentRevision)
    {
        // The caller may skip a native directory/layer snapshot if nothing
        // was ever hidden. Invalidate pending hides from the superseded plan.
        if (restrictedHistoryCount != 0) throw new InvalidOperationException("Hidden players must be reconciled.");
        hides.Clear();
        reveals.Clear();
        revision = currentRevision;
    }

    internal void Plan(long currentRevision, WorldId world, IReadOnlyList<PlayerSnapshot> online,
        IReadOnlyList<VisibilityLayerSnapshot> layers)
    {
        Array.Clear(nextSessions);
        foreach (var player in online)
            if (player.WorldId == world && (uint)player.Id.Slot < Slots)
                nextSessions[player.Id.Slot] = player.SessionId;

        for (int slot = 0; slot < Slots; slot++)
        {
            if (sessions[slot] == nextSessions[slot]) continue;
            // Old delivery state is only meaningful for the exact pair of sessions.
            for (int peer = 0; peer < Slots; peer++)
            {
                ClearPair(slot * Slots + peer);
                ClearPair(peer * Slots + slot);
            }
            sessions[slot] = nextSessions[slot];
        }

        desired.SetAll(false);
        bool hasDesired = false;
        foreach (var layer in layers)
        {
            if (layer.WorldId != world) continue;
            foreach (var entity in layer.Entities)
            {
                if (entity.Kind != SceneEntityKind.Player || (uint)entity.Id >= Slots || sessions[entity.Id] is null)
                    continue;
                for (int observer = 0; observer < Slots; observer++)
                {
                    if (observer == entity.Id || sessions[observer] is null || layer.Observers.Contains(new PlayerId(observer)))
                        continue;
                    desired[entity.Id * Slots + observer] = true;
                    hasDesired = true;
                }
            }
        }

        hides.Clear();
        reveals.Clear();
        revision = currentRevision;
        if (!hasDesired && restrictedHistoryCount == 0) return;

        for (int pair = 0; pair < needsReveal.Length; pair++)
        {
            if (desired[pair])
            {
                SetNeedsReveal(pair, true);
                if (!hideDelivered[pair]) hides.Enqueue(pair);
            }
            else if (needsReveal[pair]) reveals.Enqueue(pair);
        }
    }

    internal void Drain(Func<PlayerVisibilityTransition, bool> apply)
    {
        Drain(hides, visible: false, HideBudget, apply);
        Drain(reveals, visible: true, RevealBudget, apply);
    }

    private void Drain(Queue<int> pending, bool visible, int budget, Func<PlayerVisibilityTransition, bool> apply)
    {
        // A temporarily unready peer may become ready without a policy change.
        // Rotate failed transitions rather than dropping them or retrying one
        // pair repeatedly within the same tick. A revision discards stale plans.
        int attempts = Math.Min(budget, pending.Count);
        for (int sent = 0; sent < attempts && pending.TryDequeue(out int pair); sent++)
        {
            int subject = pair / Slots, observer = pair % Slots;
            if (sessions[subject] is not { } subjectSession || sessions[observer] is not { } observerSession)
                continue;
            var transition = new PlayerVisibilityTransition(
                new(new PlayerId(subject), subjectSession), new(new PlayerId(observer), observerSession), visible);
            if (!apply(transition))
            {
                pending.Enqueue(pair);
                continue;
            }
            if (visible) ClearPair(pair);
            else hideDelivered[pair] = true;
        }
    }

    private void ClearPair(int pair)
    {
        SetNeedsReveal(pair, false);
        hideDelivered[pair] = false;
    }

    private void SetNeedsReveal(int pair, bool value)
    {
        if (needsReveal[pair] == value) return;
        needsReveal[pair] = value;
        restrictedHistoryCount += value ? 1 : -1;
    }
}
