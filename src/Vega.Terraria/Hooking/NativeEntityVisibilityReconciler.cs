using System.Collections;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.Terraria.Hooking;

internal readonly record struct NativeEntityLifetime(SceneEntity Entity, object Instance, int WireIdentity, long Epoch, int Owner = -1)
{
    internal bool Matches(NativeEntityLifetime other) => Entity == other.Entity &&
        ReferenceEquals(Instance, other.Instance) && WireIdentity == other.WireIdentity && Epoch == other.Epoch;
}

internal readonly record struct NativeEntityVisibilityTransition(
    NativeEntityLifetime Subject, SceneSessionObserver Observer, bool Visible);

/// <summary>
/// Game-thread entity delivery state. Only assigned NPC/projectile slots
/// allocate observer bit sets; queued entries contain no mutable native state.
/// The native lifetime is checked before every actual transition.
/// </summary>
internal sealed class NativeEntityVisibilityReconciler
{
    private const int NpcSlots = 200;
    private const int ProjectileSlots = 1000;
    private const int ObserverSlots = 255;
    internal const int HideBudget = 128;
    internal const int RevealBudget = 32;

    private readonly State?[] states = new State?[NpcSlots + ProjectileSlots];
    private readonly bool[] assigned = new bool[NpcSlots + ProjectileSlots];
    private readonly PlayerSessionId?[] sessions = new PlayerSessionId?[ObserverSlots];
    private readonly PlayerSessionId?[] nextSessions = new PlayerSessionId?[ObserverSlots];
    private readonly Queue<int> hides = new();
    private readonly Queue<int> reveals = new();
    private long revision = -1;
    private int stateCount;

    internal bool HasHistory => stateCount != 0;
    internal bool HasPending => hides.Count != 0 || reveals.Count != 0;
    internal bool NeedsPlan(long currentRevision) => revision != currentRevision;

    internal void ResetUnrestricted(long currentRevision)
    {
        if (HasHistory) throw new InvalidOperationException("Restricted native entities must be reconciled.");
        hides.Clear();
        reveals.Clear();
        revision = currentRevision;
    }

    internal void Plan(long currentRevision, WorldId world, IReadOnlyList<PlayerSnapshot> online,
        IReadOnlyList<VisibilityLayerSnapshot> layers, Func<SceneEntity, NativeEntityLifetime?> capture)
    {
        RefreshObservers(world, online);
        Array.Clear(assigned);
        foreach (var layer in layers)
        {
            if (layer.WorldId != world) continue;
            foreach (var entity in layer.Entities)
            {
                if (!TryRow(entity, out int row) || capture(entity) is not { } live) continue;
                State? state = states[row];
                if (state is null || !state.Lifetime.Matches(live))
                {
                    if (state is null) stateCount++;
                    states[row] = state = new(live);
                }

                assigned[row] = true;
                state.Desired.SetAll(false);
                for (int observer = 0; observer < ObserverSlots; observer++)
                {
                    // The owner of a client-spawned projectile retains its
                    // authoritative local simulation, just like a player.
                    state.Desired[observer] = sessions[observer] is not null &&
                        observer != live.Owner && !layer.Observers.Contains(new PlayerId(observer));
                }
            }
        }

        hides.Clear();
        reveals.Clear();
        revision = currentRevision;
        for (int row = 0; row < states.Length; row++)
        {
            if (states[row] is not { } state) continue;
            if (!assigned[row])
            {
                // Never send an old NPC generation's removal after its replacement
                // has already been spawned, or reveal a retired projectile key.
                if (capture(state.Lifetime.Entity) is not { } live || !state.Lifetime.Matches(live))
                {
                    Drop(row);
                    continue;
                }
                state.Desired.SetAll(false);
            }
            bool hasHistory = false;
            for (int observer = 0; observer < ObserverSlots; observer++)
            {
                int entry = row * ObserverSlots + observer;
                if (state.Desired[observer])
                {
                    state.NeedsReveal[observer] = true;
                    if (!state.HideDelivered[observer]) hides.Enqueue(entry);
                }
                else if (state.NeedsReveal[observer]) reveals.Enqueue(entry);
                hasHistory |= state.NeedsReveal[observer];
            }
            if (!assigned[row] && !hasHistory) Drop(row);
        }
    }

    internal void Drain(Func<NativeEntityLifetime, bool> isCurrent, Func<NativeEntityVisibilityTransition, bool> apply)
    {
        Drain(hides, false, HideBudget, isCurrent, apply);
        Drain(reveals, true, RevealBudget, isCurrent, apply);
    }

    private void Drain(Queue<int> pending, bool visible, int budget, Func<NativeEntityLifetime, bool> isCurrent,
        Func<NativeEntityVisibilityTransition, bool> apply)
    {
        int attempts = Math.Min(budget, pending.Count);
        for (int attempt = 0; attempt < attempts && pending.TryDequeue(out int entry); attempt++)
        {
            int row = entry / ObserverSlots, observer = entry % ObserverSlots;
            if (states[row] is not { } state || sessions[observer] is not { } session) continue;
            if (!isCurrent(state.Lifetime))
            {
                Drop(row);
                continue;
            }
            if (!apply(new(state.Lifetime, new(new PlayerId(observer), session), visible)))
            {
                pending.Enqueue(entry);
                continue;
            }
            if (visible)
            {
                state.NeedsReveal[observer] = false;
                state.HideDelivered[observer] = false;
                if (!assigned[row] && !state.NeedsReveal.HasAnySet()) Drop(row);
            }
            else state.HideDelivered[observer] = true;
        }
    }

    private void RefreshObservers(WorldId world, IReadOnlyList<PlayerSnapshot> online)
    {
        Array.Clear(nextSessions);
        foreach (var player in online)
            if (player.WorldId == world && (uint)player.Id.Slot < ObserverSlots)
                nextSessions[player.Id.Slot] = player.SessionId;
        for (int observer = 0; observer < ObserverSlots; observer++)
        {
            if (sessions[observer] == nextSessions[observer]) continue;
            foreach (var state in states)
            {
                if (state is null) continue;
                state.NeedsReveal[observer] = false;
                state.HideDelivered[observer] = false;
                state.Desired[observer] = false;
            }
            sessions[observer] = nextSessions[observer];
        }
    }

    private void Drop(int row)
    {
        if (states[row] is null) return;
        states[row] = null;
        stateCount--;
    }

    private static bool TryRow(SceneEntity entity, out int row)
    {
        if (entity.Kind == SceneEntityKind.Npc && (uint)entity.Id < NpcSlots)
        { row = entity.Id; return true; }
        if (entity.Kind == SceneEntityKind.Projectile && (uint)entity.Id < ProjectileSlots)
        { row = NpcSlots + entity.Id; return true; }
        row = -1;
        return false;
    }

    private sealed class State(NativeEntityLifetime lifetime)
    {
        public NativeEntityLifetime Lifetime { get; } = lifetime;
        public BitArray Desired { get; } = new(ObserverSlots);
        public BitArray NeedsReveal { get; } = new(ObserverSlots);
        public BitArray HideDelivered { get; } = new(ObserverSlots);
    }
}
