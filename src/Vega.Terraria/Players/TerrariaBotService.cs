using Microsoft.Xna.Framework;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using TerrariaRuntime;
using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Operations;
using Vega.Contracts.Items;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;

namespace Vega.Terraria.Players;

/// <summary>Owns native actors and applies simple movement intentions on their world thread.</summary>
internal sealed class TerrariaBotService : IWorldBotService, IDisposable
{
    private const int Limit = 32;
    // A spawn includes a full native player profile and inventory fan-out.
    private const int CreationsPerTick = 2;
    private uint creationTick;
    private int creationsThisTick;
    private readonly IGameThreadDispatcher dispatcher;
    private readonly WorldId world;
    private readonly TerrariaPlayerBoundary players;
    private readonly IOperationsLogger logger;
    private readonly Func<RestrictedContentKind, int, bool> banned;
    private readonly IContentRestrictionPolicy playerRestrictions;
    private readonly Func<int, int, bool> canMine;
    private readonly List<Bot> bots = [];
    private readonly BotResourceClaims claims = new();
    private int disposed, worldStopped;
    private uint lastRouteSearch;
    private bool searchedRoute;
    private int routeSearchCursor, routeSearchSlot = -1;
    public WorldId World => world;

    public TerrariaBotService(IGameThreadDispatcher dispatcher, WorldId world, TerrariaPlayerBoundary players, IOperationsLogger logger,
        Func<RestrictedContentKind, int, bool> banned, Func<int, int, bool> canMine, IContentRestrictionPolicy playerRestrictions)
    {
        this.dispatcher = dispatcher;
        this.world = world;
        this.players = players;
        this.logger = logger;
        this.banned = banned;
        this.playerRestrictions = playerRestrictions;
        this.canMine = canMine;
        Hooks.Main.DedicatedTickCompleted += Tick;
        Hooks.Main.DedicatedWorldStopping += StopWorld;
    }

    public ValueTask<IWorldBot?> CreateAsync(string name, PlayerPosition? position = null, CancellationToken cancellationToken = default) =>
        Dispatch<IWorldBot?>(() =>
        {
            for (int i = bots.Count - 1; i >= 0; i--)
                if (bots[i].IsRetired || !bots[i].Actor.IsCurrent) { Retire(bots[i]); bots.RemoveAt(i); }
            if (bots.Count >= Limit || players.TryFindExact(name, out _) ||
                bots.Any(bot => string.Equals(bot.Actor.Player.name, name, StringComparison.OrdinalIgnoreCase))) return null;
            uint tick = global::Terraria.Main.GameUpdateCount;
            if (tick != creationTick) { creationTick = tick; creationsThisTick = 0; }
            if (creationsThisTick >= CreationsPerTick) return null;
            creationsThisTick++;
            PlayerPosition location = position ?? new(global::Terraria.Main.spawnTileX * 16 + 8, global::Terraria.Main.spawnTileY * 16 - 21);
            if (!ServerPlayerActors.TryCreate(name, new Vector2(location.X, location.Y), out var actor)) return null;
            var bot = new Bot(this, actor);
            try { bot.Initialize(); }
            catch { Retire(bot); throw; }
            bots.Add(bot);
            return bot;
        }, null, cancellationToken, disposeAbandoned: true);

    public ValueTask<IReadOnlyList<WorldBotSnapshot>> SnapshotAsync(CancellationToken cancellationToken = default) =>
        Dispatch<IReadOnlyList<WorldBotSnapshot>>(() => bots.Where(bot => !bot.IsRetired && bot.Actor.IsCurrent)
            .Select(bot => bot.Snapshot()).ToArray(), [], cancellationToken);

    public ValueTask<IWorldBot?> FindAsync(Guid id, CancellationToken cancellationToken = default) =>
        Dispatch<IWorldBot?>(() => bots.FirstOrDefault(bot => bot.Id == id && !bot.IsRetired && bot.Actor.IsCurrent), null, cancellationToken);

    private bool TrySearchRoute(int slot, uint tick)
    {
        if (slot != routeSearchSlot || searchedRoute && lastRouteSearch == tick) return false;
        searchedRoute = true;
        lastRouteSearch = tick;
        return true;
    }

    private void Tick(TimeSpan _)
    {
        if (Volatile.Read(ref disposed) != 0) { StopWorld(); return; }
        if (bots.Count == 0) return;
        bool profile = BotTickEvents.Log.IsEnabled();
        long started = profile ? Stopwatch.GetTimestamp() : 0;
        int count = bots.Count;
        // One eligible slot per tick, cyclically; a persistent search cannot monopolize the world.
        routeSearchCursor %= bots.Count;
        int scheduled = routeSearchCursor;
        for (int offset = 0; offset < bots.Count; offset++)
        {
            int candidate = (routeSearchCursor + offset) % bots.Count;
            if (!bots[candidate].NeedsRouteSearch) continue;
            scheduled = candidate;
            break;
        }
        routeSearchSlot = bots[scheduled].Actor.Slot;
        routeSearchCursor = (scheduled + 1) % bots.Count;
        for (int i = bots.Count - 1; i >= 0; i--)
        {
            Bot bot = bots[i];
            if (bot.IsRetired || !bot.Actor.IsCurrent)
            {
                Retire(bot);
                bots.RemoveAt(i);
                continue;
            }
            try { bot.ApplyIntent(); }
            catch (Exception ex)
            {
                logger.Log(OperationsLogLevel.Warning, "bots", ServerText($"Bot {bot.Id} retired after navigation failed."), ex);
                Retire(bot);
                bots.RemoveAt(i);
            }
        }
        if (profile) BotTickEvents.Log.Updated(count, Stopwatch.GetTimestamp() - started);
    }

    [EventSource(Name = "Vega-Bots")]
    private sealed class BotTickEvents : EventSource
    {
        internal static readonly BotTickEvents Log = new();
        [Event(1, Level = EventLevel.Verbose)]
        public void Updated(int count, long elapsedTicks) => WriteEvent(1, count, elapsedTicks);
    }

    private void StopWorld()
    {
        foreach (Bot bot in bots) Retire(bot);
        bots.Clear();
        Volatile.Write(ref worldStopped, 1);
        if (Volatile.Read(ref disposed) != 0) Detach();
    }

    private void Retire(Bot bot)
    {
        bot.Dispose();
        try
        {
            try { bot.ReleaseActions(); }
            finally { bot.Actor.Remove(); }
        }
        catch (Exception ex)
        { logger.Log(OperationsLogLevel.Warning, "bots", ServerText($"Bot {bot.Id} could not be synchronized during removal."), ex); }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        if (dispatcher.IsGameThread) StopWorld();
        else if (!dispatcher.IsGameThreadKnown || Volatile.Read(ref worldStopped) != 0) Detach();
        // If the control queue is full, the next native tick or world stop still
        // owns cleanup; detaching both hooks here would leave live actors behind.
        else dispatcher.TryPostControl("bots.stop-world", StopWorld);
    }

    private void Detach()
    {
        Hooks.Main.DedicatedTickCompleted -= Tick;
        Hooks.Main.DedicatedWorldStopping -= StopWorld;
    }

    private ValueTask<T> Dispatch<T>(Func<T> action, T unavailable, CancellationToken token, bool disposeAbandoned = false)
    {
        if (Volatile.Read(ref disposed) != 0 || Volatile.Read(ref worldStopped) != 0 || token.IsCancellationRequested || !dispatcher.IsGameThreadKnown)
            return ValueTask.FromResult(unavailable);
        if (dispatcher.IsGameThread) return ValueTask.FromResult(action());
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryPost("bots.operation", () =>
        {
            if (completion.Task.IsCompleted || token.IsCancellationRequested || Volatile.Read(ref disposed) != 0 || Volatile.Read(ref worldStopped) != 0)
            { completion.TrySetResult(unavailable); return; }
            try
            {
                T result = action();
                if (!completion.TrySetResult(result) && disposeAbandoned && result is IDisposable abandoned) abandoned.Dispose();
            }
            catch (Exception ex) { completion.TrySetException(ex); }
        })) return ValueTask.FromResult(unavailable);
        return Await();
        async ValueTask<T> Await()
        {
            using var registration = token.Register(() => completion.TrySetCanceled(token));
            return await completion.Task.ConfigureAwait(false);
        }
    }

    private sealed class Bot(TerrariaBotService owner, ServerPlayerActor actor) : IWorldBot
    {
        internal ServerPlayerActor Actor { get; } = actor;
        internal bool NeedsRouteSearch => !IsRetired && navigation.WantsSearch;
        private readonly BotRouteNavigation navigation = new();
        private readonly BotRecall recall = new(actor, owner.banned);
        private static readonly Func<Vector2, int, int, bool, bool> solidCollision = static (p, w, h, acceptTop) =>
            !global::Terraria.WorldGen.InWorld((int)(p.X / 16), (int)(p.Y / 16), 10) ||
            !global::Terraria.WorldGen.InWorld((int)((p.X + w) / 16), (int)((p.Y + h) / 16), 10) ||
            p.X < global::Terraria.Main.leftWorld + 640 || p.Y < global::Terraria.Main.topWorld + 640 ||
            p.X + w > global::Terraria.Main.rightWorld - 640 || p.Y + h >= global::Terraria.Main.bottomWorld - 640 ||
            global::Terraria.Collision.SolidCollision(p, w, h, acceptTop);
        private readonly Func<uint, bool> searchBudget = tick => owner.TrySearchRoute(actor.Slot, tick);
        private readonly BotActions actions = new(actor, owner.banned, owner.canMine, owner.claims);
        private WorldBotMode mode;
        private BotWeaponPolicy weapon;
        private BotMiningArea? miningArea;
        private PlayerPosition? guardHome;
        private WorldBotBehavior activity;
        private PlayerSnapshot? follow, duelPlayer;
        private PlayerPosition? destination;
        private bool blocked;
        private int retired;
        public Guid Id => Actor.Id;
        public bool IsRetired => Volatile.Read(ref retired) != 0;
        public void Dispose() => Interlocked.Exchange(ref retired, 1);

        public ValueTask<WorldBotSnapshot?> CaptureAsync(CancellationToken cancellationToken = default) =>
            owner.Dispatch<WorldBotSnapshot?>(() => IsCurrent ? Snapshot() : null, null, cancellationToken);

        internal WorldBotSnapshot Snapshot() => new(Id, owner.world, Actor.Slot, Actor.Player.name,
            new(Actor.Player.Center.X, Actor.Player.Center.Y), Actor.Player.dead)
        { Life = Actor.Player.statLife, MaxLife = Actor.Player.statLifeMax2, Mana = Actor.Player.statMana, MaxMana = Actor.Player.statManaMax2, GodMode = Actor.GodMode, DuelOpponent = Actor.DuelOpponent?.Id, DuelPlayerSession = Actor.HumanDuelOpponent is not null ? duelPlayer?.SessionId : null, Behavior = Actor.Player.dead ? WorldBotBehavior.Idle : blocked ? WorldBotBehavior.Blocked : mode != WorldBotMode.Idle ? activity : follow is not null ? WorldBotBehavior.Following :
            destination is not null ? WorldBotBehavior.Moving : WorldBotBehavior.Idle };

        public ValueTask<bool> MoveAsync(PlayerPosition position, CancellationToken cancellationToken = default) =>
            owner.Dispatch(() =>
            {
                if (!IsCurrent || !float.IsFinite(position.X) || !float.IsFinite(position.Y) ||
                    !global::Terraria.WorldGen.InWorld((int)(position.X / 16), (int)(position.Y / 16), 10)) return false;
                ResetMode();
                destination = position;
                follow = null;
                navigation.Reset();
                blocked = false;
                return true;
            }, false, cancellationToken);

        public ValueTask<bool> FollowAsync(PlayerSnapshot player, CancellationToken cancellationToken = default) =>
            owner.Dispatch(() =>
            {
                if (!IsCurrent || player.WorldId != owner.world || !owner.players.TryGetSessionPlayer(player, out _)) return false;
                ResetMode();
                follow = player;
                destination = null;
                navigation.Reset();
                blocked = false;
                return true;
            }, false, cancellationToken);

        public ValueTask<bool> StopAsync(CancellationToken cancellationToken = default) =>
            Change(() => { ResetMode(); follow = null; destination = null; navigation.Reset(); blocked = false; Actor.SetMovement(false, false, false); }, cancellationToken);

        public ValueTask<bool> ConfigureAsync(WorldBotMode requested, PlayerSnapshot? target = null, BotMiningArea? area = null, BotWeaponPolicy weapon = BotWeaponPolicy.Automatic,
            CancellationToken cancellationToken = default) => owner.Dispatch(() =>
        {
            if (!IsCurrent || requested == WorldBotMode.Duel || !Enum.IsDefined(requested) || !Enum.IsDefined(weapon) ||
                target is not null && (target.WorldId != owner.world || !owner.players.TryGetSessionPlayer(target, out _)) ||
                requested == WorldBotMode.Return && target is null ||
                requested == WorldBotMode.Mine && (area is not { Width: > 0 and <= 64, Height: > 0 and <= 64 } a ||
                    (a.OreType is { } ore && ((uint)ore >= (uint)global::Terraria.ID.TileID.Sets.Ore.Length || !global::Terraria.ID.TileID.Sets.Ore[ore])) ||
                    !global::Terraria.WorldGen.InWorld(a.X, a.Y, 10) ||
                    !global::Terraria.WorldGen.InWorld(a.X + a.Width - 1, a.Y + a.Height - 1, 10))) return false;
            ResetMode();
            mode = requested;
            this.weapon = weapon;
            guardHome = requested == WorldBotMode.Guard && target is null ? new(Actor.Player.Center.X, Actor.Player.Center.Y) : null;
            miningArea = requested == WorldBotMode.Mine ? area : null;
            follow = requested is WorldBotMode.Guard or WorldBotMode.Return ? target : null;
            destination = null;
            navigation.Reset();
            blocked = false;
            return true;
        }, false, cancellationToken);

        public ValueTask<IReadOnlyList<BotInventoryItem>> InventoryAsync(CancellationToken cancellationToken = default) =>
            owner.Dispatch<IReadOnlyList<BotInventoryItem>>(() => IsCurrent ? actions.Inventory() : [], [], cancellationToken);

        public ValueTask<bool> DuelAsync(Guid opponent, BotWeaponPolicy requestedWeapon = BotWeaponPolicy.Automatic, CancellationToken cancellationToken = default) =>
            owner.Dispatch(() =>
            {
                if (!IsCurrent || Actor.Player.dead || !Enum.IsDefined(requestedWeapon) || requestedWeapon == BotWeaponPolicy.Summon) return false;
                var other = owner.bots.FirstOrDefault(bot => bot.Id == opponent && bot.IsCurrent && !bot.Actor.Player.dead);
                if (other is null || ReferenceEquals(this, other)) return false;
                PrepareDuel(requestedWeapon);
                other.PrepareDuel(requestedWeapon);
                if (Actor.StartDuel(other.Actor)) return true;
                ResetMode();
                other.ResetMode();
                return false;
            }, false, cancellationToken);

        public ValueTask<bool> DuelPlayerAsync(PlayerSnapshot opponent, BotWeaponPolicy requestedWeapon = BotWeaponPolicy.Melee, CancellationToken cancellationToken = default) =>
            owner.Dispatch(() =>
            {
                if (!IsCurrent || Actor.Player.dead || !Enum.IsDefined(requestedWeapon) || requestedWeapon == BotWeaponPolicy.Summon || opponent.SessionId is null || opponent.WorldId != owner.world ||
                    !owner.players.TryGetSessionPlayer(opponent, out var live) || !live.hostile || live.dead || live.ghost) return false;
                // Capture the exact native player and the current session, not just a recyclable slot.
                bool SessionCurrent() => IsCurrent && owner.players.TryGetSessionPlayer(opponent, out var current) &&
                    ReferenceEquals(current, live) && current.hostile && !current.dead && !current.ghost;
                PrepareDuel(requestedWeapon);
                if (Actor.StartHumanDuel(live, SessionCurrent,
                    type => owner.playerRestrictions.IsAllowed(opponent.Id, RestrictedContentKind.Item, type)))
                {
                    duelPlayer = opponent;
                    return true;
                }
                ResetMode();
                return false;
            }, false, cancellationToken);

        private void PrepareDuel(BotWeaponPolicy requestedWeapon)
        {
            ResetMode();
            follow = null;
            destination = null;
            navigation.Reset();
            blocked = false;
            mode = WorldBotMode.Duel;
            weapon = requestedWeapon;
            activity = WorldBotBehavior.Dueling;
        }

        public ValueTask<bool> SetGodModeAsync(bool enabled, CancellationToken cancellationToken = default) =>
            owner.Dispatch(() => IsCurrent && Actor.SetGodMode(enabled), false, cancellationToken);

        public ValueTask<bool> EquipAsync(BotInventoryItem item, CancellationToken cancellationToken = default) =>
            owner.Dispatch(() => IsCurrent && actions.Equip(item), false, cancellationToken);

        internal void Initialize() => actions.Initialize();
        internal void ReleaseActions()
        {
            actions.Reset();
            navigation.Reset();
            recall.Reset();
        }

        private void ResetMode()
        {
            recall.Reset();
            Actor.StopDuel();
            duelPlayer = null;
            mode = WorldBotMode.Idle;
            miningArea = null;
            guardHome = null;
            activity = WorldBotBehavior.Idle;
            actions.Reset();
        }

        private bool IsCurrent => !IsRetired && Actor.IsCurrent;
        private ValueTask<bool> Change(Action change, CancellationToken token) =>
            owner.Dispatch(() => { if (!IsCurrent) return false; change(); return true; }, false, token);

        internal void ApplyIntent()
        {
            if (!IsCurrent) return;
            actions.ValidateEquipment();
            if (Actor.Player.dead) { Actor.StopDuel(); Actor.SetMovement(false, false, false); ReleaseActions(); blocked = false; return; }
            PlayerPosition? target = destination;
            int distance = 12;
            if (follow is { } expected)
            {
                if (owner.players.TryGetSessionPlayer(expected, out var current))
                    target = new(current.Center.X, current.Center.Y);
                else { follow = null; target = null; ResetMode(); }
                distance = 64;
            }
            if (mode == WorldBotMode.Idle) actions.TryHeal();
            var duelTarget = Actor.DuelOpponent?.Player ?? Actor.HumanDuelOpponent;
            if (mode == WorldBotMode.Duel && duelTarget is not { dead: false }) ResetMode();
            if (mode != WorldBotMode.Idle)
            {
                var intent = mode == WorldBotMode.Duel
                    ? actions.Duel(duelTarget!, weapon)
                    : actions.Step(mode, (target ?? guardHome) is { } anchor ? new Vector2(anchor.X, anchor.Y) : null, miningArea, weapon);
                activity = intent.State;
                target = intent.Goal;
                distance = intent.Distance;
            }
            if (target is not { } goal) { recall.Reset(); navigation.Reset(); blocked = false; Actor.SetMovement(false, false, false); return; }
            var player = Actor.Player;
            var steering = navigation.Step(player.position, player.velocity, player.width, player.height, new(goal.X, goal.Y),
                distance, player.releaseJump, global::Terraria.Main.GameUpdateCount, solidCollision, actions.FlightTicks(), searchBudget);
            blocked = steering.Blocked;
            if (mode is not (WorldBotMode.Collect or WorldBotMode.Mine or WorldBotMode.Duel) && recall.Step(blocked, new(goal.X, goal.Y), global::Terraria.Main.GameUpdateCount))
            {
                navigation.Reset();
                return;
            }
            if (steering.Reached && mode == WorldBotMode.Idle && follow is null) destination = null;
            Actor.SetMovement(steering.Left, steering.Right, steering.Jump);
        }
    }
}
