using Terraria.DataStructures;
using Terraria.ID;
using TerrariaRuntime;
using Vega.Contracts.Regions;
using Vega.Contracts.Scenes;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Native = global::Terraria;
using Main = global::Terraria.Main;
using SpawnHooks = HookEvents.Terraria.NPC;
using FrameHooks = HookEvents.Terraria.WorldGen;

namespace Vega.Terraria.Worlds;

/// <summary>Owns one plugin's region policies. No plugin callbacks run in native entity loops.</summary>
public sealed class TerrariaRegionEnvironment(IGameThreadDispatcher dispatcher, WorldId world, IWorldGameplayEvents events)
    : IRegionEnvironment
{
    private readonly object gate = new();
    private volatile RegionEnvironment[] rules = [];
    private bool disposed, frames, tick, spawning;
    private bool banHostile, clearItems, scale;
    private long nextClear;

    public void Replace(ReadOnlySpan<RegionEnvironment> areas)
    {
        dispatcher.AssertGameThread();
        var copy = areas.ToArray();
        for (int i = 0; i < copy.Length; i++)
        {
            var area = copy[i];
            var b = area.Bounds;
            if (b.X < 0 || b.Y < 0 || b.Width <= 0 || b.Height <= 0 ||
                b.Width > Main.maxTilesX - b.X || b.Height > Main.maxTilesY - b.Y ||
                area.SpawnFactor is float ratio && (!float.IsFinite(ratio) || ratio < 0))
                throw new ArgumentOutOfRangeException(nameof(areas));
            if (area.Spawns is not { Count: > 0 } options) continue;
            var spawn = options.ToArray();
            foreach (var entry in spawn)
                if (entry.Type <= 0 || !ContentSamples.NpcsByNetId.TryGetValue(entry.Type, out var npc) ||
                    npc.boss || npc.friendly || npc.townNPC || !double.IsFinite(entry.Weight) || entry.Weight <= 0)
                    throw new ArgumentException("Invalid natural spawn replacement.", nameof(areas));
            if (!double.IsFinite(spawn.Sum(x => x.Weight))) throw new ArgumentOutOfRangeException(nameof(areas));
            copy[i] = area with { Spawns = spawn };
        }
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            banHostile = copy.Any(a => a.BanHostile);
            clearItems = copy.Any(a => a.ClearItems);
            scale = copy.Any(a => a.SpawnFactor.HasValue);
            rules = copy;
            UpdateHooks(copy.Any(a => a.BlockTileFrame), banHostile || clearItems || scale,
                banHostile || scale || copy.Any(a => a.Spawns is { Count: > 0 }));
        }
    }

    private void UpdateHooks(bool frame, bool update, bool spawn)
    {
        if (frame != frames)
        {
            if (frame) FrameHooks.TileFrame += Frame; else FrameHooks.TileFrame -= Frame;
            frames = frame;
        }
        if (update != tick)
        {
            if (update) Hooks.Main.DedicatedTickCompleted += Tick; else Hooks.Main.DedicatedTickCompleted -= Tick;
            tick = update;
        }
        if (spawn != spawning)
        {
            if (spawn) SpawnHooks.NewNPC += Spawn; else SpawnHooks.NewNPC -= Spawn;
            spawning = spawn;
        }
    }

    private void Frame(object? sender, FrameHooks.TileFrameEventArgs e)
    {
        if (!e.ContinueExecution || !dispatcher.IsGameThread || Native.WorldGen.generatingWorld) return;
        foreach (var area in rules)
            if (area.BlockTileFrame && area.Bounds.Contains(e.i, e.j)) { e.ContinueExecution = false; return; }
    }

    private void Spawn(object? sender, SpawnHooks.NewNPCEventArgs e)
    {
        if (!e.ContinueExecution || !dispatcher.IsGameThread || e.source is not EntitySource_SpawnNPC ||
            !ContentSamples.NpcsByNetId.TryGetValue(e.Type, out var npc) || npc.boss || npc.townNPC || npc.friendly) return;
        int type = e.Type;
        bool selected = false;
        foreach (var area in rules)
        {
            if (!area.Bounds.Contains(e.X / 16, e.Y / 16)) continue;
            if (area.BanHostile && npc.damage > 0 || area.SpawnFactor == 0)
            {
                e.HookReturnValue = Main.maxNPCs;
                e.ContinueExecution = false;
                return;
            }
            if (!selected && area.Spawns is RegionSpawn[] { Length: > 0 } pool)
            {
                selected = true;
                double total = 0;
                foreach (var choice in pool) total += choice.Weight;
                double pick = Main.rand.NextDouble() * total;
                foreach (var choice in pool)
                    if ((pick -= choice.Weight) < 0) { type = choice.Type; break; }
            }
        }
        if (type != e.Type && (!events.HasPolicies<NpcSpawnIntent>() || events.Allows(new NpcSpawnIntent(world, type, new(e.X, e.Y)))))
            e.Type = type;
    }

    private void Tick(TimeSpan _)
    {
        var current = rules;
        if (current.Length == 0 || !dispatcher.IsGameThread) return;
        if (banHostile) Protect(current);
        if (scale)
        {
            for (int i = 0; i < Main.maxPlayers; i++)
            {
                if (Main.player[i] is not { active: true } player) continue;
                foreach (var area in current)
                {
                    if (area.SpawnFactor is not float factor || !area.Bounds.Contains((int)player.position.X / 16, (int)player.position.Y / 16)) continue;
                    player.nearbyActiveNPCs = factor == 0 ? int.MaxValue : Math.Min(int.MaxValue, player.nearbyActiveNPCs * factor);
                    break;
                }
            }
        }
        if (!clearItems || Environment.TickCount64 < nextClear) return;
        nextClear = Environment.TickCount64 + 2000;
        for (int i = 0; i < Main.maxItems; i++)
        {
            if (Main.item[i] is not { active: true } item) continue;
            foreach (var area in current)
                if (area.ClearItems && area.Bounds.Contains((int)item.position.X / 16, (int)item.position.Y / 16))
                { item.TurnToAirAndSync(); break; }
        }
    }

    private static void Protect(RegionEnvironment[] current)
    {
        for (int i = 0; i < Main.maxNPCs; i++)
        {
            if (Main.npc[i] is not { active: true, friendly: false, townNPC: false } npc || npc.type == NPCID.TargetDummy) continue;
            bool boss = npc.boss || (uint)npc.realLife < Main.maxNPCs && Main.npc[npc.realLife] is { active: true, boss: true };
            if (!boss && (npc.damage <= 0 || npc.dontCountMe)) continue;
            foreach (var area in current)
            {
                if (!area.BanHostile || !Overlaps(area.Bounds, npc)) continue;
                if (!boss)
                {
                    npc.active = false;
                    Native.NetMessage.SendData(MessageID.SyncNPC, number: i);
                    break;
                }
                var b = area.Bounds;
                var pos = npc.position;
                float left = b.X * 16 - npc.width, right = b.Right * 16;
                float top = b.Y * 16 - npc.height, bottom = b.Bottom * 16;
                float x = pos.X - left < right - pos.X ? left : right;
                float y = pos.Y - top < bottom - pos.Y ? top : bottom;
                if (Math.Abs(x - pos.X) < Math.Abs(y - pos.Y)) { npc.position.X = x; npc.velocity.X = 0; }
                else { npc.position.Y = y; npc.velocity.Y = 0; }
                npc.netUpdate = true;
            }
        }
        for (int i = 0; i < Main.maxProjectiles; i++)
        {
            if (Main.projectile[i] is not { active: true, hostile: true } shot) continue;
            foreach (var area in current)
            {
                if (!area.BanHostile || !Overlaps(area.Bounds, shot)) continue;
                // Do not call Kill: hostile death effects can generate more projectiles.
                shot.active = false;
                shot.timeLeft = 0;
                Native.NetMessage.SendData(29, number: shot.key, number2: shot.position.X, number3: shot.position.Y);
                break;
            }
        }
    }

    private static bool Overlaps(SceneBounds b, Native.Entity e) =>
        e.position.X < b.Right * 16 && e.position.X + Math.Max(e.width, 1) > b.X * 16 &&
        e.position.Y < b.Bottom * 16 && e.position.Y + Math.Max(e.height, 1) > b.Y * 16;

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            rules = [];
            UpdateHooks(false, false, false);
        }
    }
}
