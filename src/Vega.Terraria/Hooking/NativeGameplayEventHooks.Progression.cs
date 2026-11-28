using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Operations;
using Vega.Contracts.Worlds;
using NativeKillHooks = On.Terraria.GameContent.Bestiary.NPCKillsTracker;

namespace Vega.Terraria.Hooking;

internal sealed partial class NativeGameplayEventHooks
{
    private void BeforeNpcSpawn(object? sender, HookEvents.Terraria.NPC.NewNPCEventArgs args)
    {
        if (!args.ContinueExecution || !dispatcher.IsGameThread || !events.HasPolicies<NpcSpawnIntent>()) return;
        if (Allows(new NpcSpawnIntent(world, args.Type, new(args.X, args.Y)))) return;
        args.HookReturnValue = global::Terraria.Main.maxNPCs;
        args.ContinueExecution = false;
    }

    private void NpcPlayerCount(object? sender, HookEvents.Terraria.NPC.GetActivePlayerCountEventArgs args)
    {
        if (!args.ContinueExecution || !dispatcher.IsGameThread || events.NpcScalingOverride(world) is not { } count) return;
        args.HookReturnValue = count;
        args.ContinueExecution = false;
    }

    private void TrackBestiaryKill(NativeKillHooks.orig_RegisterKill orig,
        global::Terraria.GameContent.Bestiary.NPCKillsTracker tracker, global::Terraria.NPC npc)
    {
        int? previous = null;
        Guid? file = null;
        if (Observed<NpcKillCreditedEvent>() && ReferenceEquals(tracker, global::Terraria.Main.BestiaryTracker?.Kills))
        {
            file = global::Terraria.Main.ActiveWorldFileData?.UniqueId;
            if (file.HasValue) previous = TryReadKillCount(tracker, npc);
        }
        orig(tracker, npc);
        if (previous is { } before && TryReadKillCount(tracker, npc) is { } after && after > before)
            Publish(new NpcKillCreditedEvent(file!.Value, Snapshot(npc), before, after));
    }

    private int? TryReadKillCount(global::Terraria.GameContent.Bestiary.NPCKillsTracker tracker, global::Terraria.NPC npc)
    {
        try { return tracker.GetKillCount(npc); }
        catch (Exception ex)
        {
            logger.Log(OperationsLogLevel.Warning, "world-events", ServerText("Could not read native bestiary kill credit."), ex);
            return null;
        }
    }
}
