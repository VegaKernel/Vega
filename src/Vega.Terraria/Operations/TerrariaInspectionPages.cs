using static Vega.Contracts.Localization.VegaText;
using Terraria;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;

namespace Vega.Terraria.Operations;

public static class TerrariaInspectionPages
{
    public static OperatorPage[] Create(IGameThreadDispatcher dispatcher, IPlayerDirectory players) =>
    [
        new("Players", () =>
        {
            var online = players.SnapshotOnlinePlayers();
            return online.Count == 0 ? GetText("  no connected players") : string.Join(Environment.NewLine, online.Select(p =>
                GetText($"  [{p.Id.Slot,3}] {p.Name,-20} HP {p.Life,4}/{p.MaxLife,-4} MP {p.Mana,3}/{p.MaxMana,-3} team={p.Team} pvp={p.IsHostile}")));
        }, [])
            { LocalizeTitle = () => GetText("Players"), InspectionKind = WorldInspectionKind.Players },
        Page("NPCs", WorldInspectionKind.Npcs, dispatcher, () => Main.npc.Take(Main.maxNPCs).Where(n => n is { active: true })
            .Select(n => (n.whoAmI, n.type, Name: Lang.GetNPCNameValue(n.netID), n.life, n.lifeMax,
                X: (int)n.position.X / 16, Y: (int)n.position.Y / 16)).ToArray(),
            npcs => npcs.Select(n => GetText($"#{n.whoAmI}  {n.Name} ({n.type})  HP {n.life}/{n.lifeMax}  tile {n.X}, {n.Y}"))),
        Page("Projectiles", WorldInspectionKind.Projectiles, dispatcher, () => Main.projectile.Take(Main.maxProjectiles).Where(p => p is { active: true })
            .Select(p => (p.type, Name: Lang.GetProjectileName(p.type).Value, p.owner)).ToArray(),
            shots => shots.GroupBy(p => p).OrderByDescending(g => g.Count())
                .Select(g => GetText($"{g.Count(),4} × {g.Key.Name} ({g.Key.type})  owner {g.Key.owner}"))),
        Page("Dropped items", WorldInspectionKind.DroppedItems, dispatcher, () => Main.item.Take(Main.maxItems).Where(i => i is { active: true })
            .Select(i => (i.type, Name: Lang.GetItemNameValue(i.type), i.stack)).ToArray(),
            items => items.GroupBy(i => (i.type, i.Name)).OrderByDescending(g => g.Sum(i => (long)i.stack))
                .Select(g => GetText($"{g.Sum(i => (long)i.stack),6} × {g.Key.Name} ({g.Key.type})  stacks {g.Count()}"))),
        Page("World", WorldInspectionKind.World, dispatcher, () => new[] { (Main.worldName, Main.worldID, Main.maxTilesX, Main.maxTilesY,
                Main.spawnTileX, Main.spawnTileY, Main.dayTime, Main.raining) },
            worlds => worlds.Select(w => GetText($"{w.worldName}  ID {w.worldID}\nSize {w.maxTilesX} × {w.maxTilesY} tiles\n") +
                GetText($"Spawn {w.spawnTileX}, {w.spawnTileY}\n{(w.dayTime ? GetText("Day") : GetText("Night"))} · {(w.raining ? GetText("Rain") : GetText("Clear"))}")))
    ];

    private static OperatorPage Page<T>(string title, WorldInspectionKind kind, IGameThreadDispatcher dispatcher, Func<T[]> capture,
        Func<T[], IEnumerable<string>> format)
    {
        T[]? snapshot = null, displayed = null;
        long nextRead = 0;
        int pending = 0;
        string text = GetText("Waiting for the game thread…");
        string Read()
        {
            long now = Environment.TickCount64;
            if (now >= nextRead && Interlocked.CompareExchange(ref pending, 1, 0) == 0)
            {
                nextRead = now + 1000;
                if (!dispatcher.TryPost("operator-" + title, () =>
                {
                    try { Volatile.Write(ref snapshot, capture()); }
                    finally { Volatile.Write(ref pending, 0); }
                })) Volatile.Write(ref pending, 0);
            }
            var current = Volatile.Read(ref snapshot);
            if (current is not null && current != displayed)
            {
                text = current.Length == 0 ? GetText($"No active {GetText(title).ToLowerInvariant()}.")
                    : string.Join(Environment.NewLine, format(current));
                displayed = current;
            }
            return text;
        }
        return new(title, Read, []) { LocalizeTitle = () => GetText(title), InspectionKind = kind };
    }
}
