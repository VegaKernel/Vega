using Microsoft.Xna.Framework;
using Terraria;
using Vega.Contracts.Threading;
using NpcHooks = HookEvents.Terraria.NPC;

namespace Vega.Terraria.Worlds;

public sealed record TownNpcSettings(bool Freeze = false, bool GodMode = true);

/// <summary>Owned by one world. Only active while that world enables town NPC controls.</summary>
internal sealed class TownNpcControl(IGameThreadDispatcher dispatcher, TownNpcSettings settings) : IDisposable
{
    private readonly record struct Original(NPC Npc, int Generation, int Type, bool Lava, bool Immortal,
        bool Protected, float Knockback, float Multiplier)
    {
        public bool Matches(NPC npc) => ReferenceEquals(Npc, npc) && Generation == npc.generation && Type == npc.type;
    }

    private readonly Original?[] originals = new Original?[Main.maxNPCs];
    internal TownNpcSettings Settings { get; private set; } = settings;

    internal void Attach()
    {
        NpcHooks.AI += OnAi;
        NpcHooks.StrikeNPC += OnStrike;
    }

    public void Dispose()
    {
        NpcHooks.StrikeNPC -= OnStrike;
        NpcHooks.AI -= OnAi;
        if (dispatcher.IsGameThread) Apply(new(false, false));
    }

    private void OnStrike(NPC npc, NpcHooks.StrikeNPCEventArgs args)
    {
        if (!Settings.GodMode || !npc.townNPC || !npc.active || !dispatcher.IsGameThread) return;
        args.HookReturnValue = 0;
        args.ContinueExecution = false;
    }

    private void OnAi(NPC npc, NpcHooks.AIEventArgs args)
    {
        if (npc.townNPC && npc.active && dispatcher.IsGameThread && Update(npc))
            args.ContinueExecution = false;
    }

    internal void Apply(TownNpcSettings next)
    {
        dispatcher.AssertGameThread();
        bool changed = Settings.Freeze != next.Freeze;
        Settings = next;
        foreach (var npc in Main.npc)
        {
            if (npc is not { active: true, townNPC: true }) continue;
            Update(npc);
            if (changed) npc.netUpdate = true;
        }
    }

    internal bool Update(NPC npc)
    {
        if ((uint)npc.whoAmI >= (uint)originals.Length || !npc.active || !npc.townNPC) return false;
        ref var saved = ref originals[npc.whoAmI];
        if (saved is { } old && !old.Matches(npc)) saved = null;
        if (Settings.GodMode)
        {
            if (saved is null)
            {
                saved = new Original(npc, npc.generation, npc.type, npc.lavaImmune, npc.immortal,
                    npc.dontTakeDamage, npc.knockBackResist, npc.takenDamageMultiplier);
                npc.netUpdate = true;
            }
            npc.dontTakeDamage = npc.immortal = npc.lavaImmune = true;
            npc.knockBackResist = npc.takenDamageMultiplier = 0;
            npc.breath = 200;
            npc.breathCounter = 0;
            if (npc.life != npc.lifeMax)
            {
                npc.life = npc.lifeMax;
                npc.netUpdate = true;
            }
        }
        else if (saved is { } before)
        {
            npc.dontTakeDamage = before.Protected;
            npc.lavaImmune = before.Lava;
            npc.immortal = before.Immortal;
            npc.knockBackResist = before.Knockback;
            npc.takenDamageMultiplier = before.Multiplier;
            npc.netUpdate = true;
            saved = null;
        }

        if (!float.IsFinite(npc.position.X) || !float.IsFinite(npc.position.Y) ||
            npc.position.X < 0 || npc.position.Y < 0 || npc.position.X > Main.maxTilesX * 16f - npc.width ||
            npc.position.Y > Main.maxTilesY * 16f - npc.height)
            Move(npc, false);

        if (!Settings.Freeze || npc.CurrentlyShimmerTransparent()) return false;
        if (npc.velocity.X != 0)
        {
            npc.velocity.X = 0; // Keep gravity, including accumulated vertical speed.
            npc.netUpdate = true;
        }
        return true;
    }

    internal (int Housed, int Homeless) Home()
    {
        dispatcher.AssertGameThread();
        int housed = 0, homeless = 0;
        foreach (var npc in Main.npc)
        {
            if (npc is not { active: true, townNPC: true }) continue;
            bool hasHome = !npc.homeless && npc.homeTileX > 0 && npc.homeTileY > 0 &&
                npc.homeTileX < Main.maxTilesX && npc.homeTileY < Main.maxTilesY;
            Move(npc, hasHome);
            if (hasHome) housed++; else homeless++;
        }
        return (housed, homeless);
    }

    private static void Move(NPC npc, bool home)
    {
        float x = (home ? npc.homeTileX : Main.spawnTileX) * 16f - npc.width / 2f;
        float y = home ? npc.homeTileY * 16f - npc.height : (Main.spawnTileY - 3) * 16f;
        npc.position = npc.oldPosition = new Vector2(
            Math.Clamp(x, 16f, Math.Max(16, Main.maxTilesX * 16 - npc.width - 16)),
            Math.Clamp(y, 16f, Math.Max(16, Main.maxTilesY * 16 - npc.height - 16)));
        npc.velocity = Vector2.Zero;
        npc.netUpdate = true;
    }
}
