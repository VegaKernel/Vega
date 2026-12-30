using Terraria.ID;
using global::Terraria.GameContent.Events;
using Main = global::Terraria.Main;
using NPC = global::Terraria.NPC;
using WorldGen = global::Terraria.WorldGen;
using Vega.Contracts.Worlds;

namespace Vega.Terraria.Worlds;

public sealed partial class TerrariaWorldEnvironmentService
{
    private static bool IsNativeEventActive(NativeWorldEvent kind) => kind switch
    {
        NativeWorldEvent.SlimeRain => Main.slimeRain,
        NativeWorldEvent.Sandstorm => Sandstorm.Happening,
        NativeWorldEvent.PumpkinMoon => Main.pumpkinMoon,
        NativeWorldEvent.FrostMoon => Main.snowMoon,
        NativeWorldEvent.Meteor => false, // one-shot native operation
        NativeWorldEvent.LanternNight => LanternNight.ManualLanterns,
        NativeWorldEvent.MeteorShower => WorldGen.meteorShowerCount > 0,
        NativeWorldEvent.CoinRain => Main.coinRain > 0,
        NativeWorldEvent.FullMoon => !Main.dayTime && Main.moonPhase == 0,
        NativeWorldEvent.BloodMoon => Main.bloodMoon,
        NativeWorldEvent.Eclipse => Main.eclipse,
        NativeWorldEvent.Rain => Main.raining,
        NativeWorldEvent.CurrentInvasion => Main.invasionSize > 0 || DD2Event.Ongoing,
        _ => Main.invasionSize > 0 && Main.invasionType == InvasionType(kind)
    };

    private static int InvasionType(NativeWorldEvent kind) => kind switch
    {
        NativeWorldEvent.GoblinArmy => InvasionID.GoblinArmy,
        NativeWorldEvent.SnowLegion => InvasionID.SnowLegion,
        NativeWorldEvent.PirateInvasion => InvasionID.PirateInvasion,
        NativeWorldEvent.MartianMadness => InvasionID.MartianMadness,
        _ => -1
    };

    private WorldEnvironmentMutationResult ApplyNativeEvent(NativeWorldEventChange change)
    {
        if (!Enum.IsDefined(change.Event)) return Invalid("world.event.unknown");
        if (change.Wave is { } wave && (change.Event is not (NativeWorldEvent.FrostMoon or NativeWorldEvent.PumpkinMoon) ||
            !change.Enabled || wave < 1 || wave >= NPC.MoonEventRequiredPointsPerWaveLookup.Length))
            return Invalid("world.event.invalid_wave");
        if (change.EndCurrentInvasionIfActive)
        {
            if (InvasionType(change.Event) < 0 && change.Event is not (NativeWorldEvent.PumpkinMoon or NativeWorldEvent.FrostMoon))
                return Invalid("world.event.unknown");
            if (IsNativeEventActive(NativeWorldEvent.CurrentInvasion))
                return EndCurrentInvasion() with { EndedCurrentInvasion = true };
        }
        if (change.Event is NativeWorldEvent.Meteor or NativeWorldEvent.FullMoon && (!change.Enabled || change.Toggle)) return Invalid("world.event.start_only");
        bool active = IsNativeEventActive(change.Event);
        bool enabled = change.Toggle ? !active : change.Enabled;
        if (change.Event == NativeWorldEvent.CurrentInvasion && (enabled || !active)) return Invalid("world.event.no_invasion");
        if (active == enabled && change.Event != NativeWorldEvent.FullMoon && !change.Wave.HasValue)
            return new(WorldEnvironmentMutationStatus.Applied, Capture());
        return change.Event switch
        {
            NativeWorldEvent.Meteor => DropMeteor(),
            NativeWorldEvent.PumpkinMoon or NativeWorldEvent.FrostMoon => ApplyMoonInvasion(change.Event, enabled, change.Wave),
            NativeWorldEvent.CurrentInvasion => EndCurrentInvasion(),
            NativeWorldEvent.GoblinArmy or NativeWorldEvent.SnowLegion or NativeWorldEvent.PirateInvasion or NativeWorldEvent.MartianMadness =>
                ApplyInvasion(change.Event, enabled),
            _ => ApplySkyEvent(change.Event, enabled)
        };
    }

    private WorldEnvironmentMutationResult ApplySkyEvent(NativeWorldEvent kind, bool enabled)
    {
        switch (kind)
        {
            case NativeWorldEvent.FullMoon:
                ApplyClockAndWeather(new(IsDaytime: false, TimeTicks: 0, MoonPhase: 0));
                break;
            case NativeWorldEvent.BloodMoon:
                ApplyClockAndWeather(new(IsDaytime: enabled ? false : null, TimeTicks: enabled ? 0 : null,
                    BloodMoon: enabled, Eclipse: enabled ? false : null));
                break;
            case NativeWorldEvent.Eclipse:
                ApplyClockAndWeather(new(IsDaytime: enabled ? true : null, TimeTicks: enabled ? 0 : null,
                    Eclipse: enabled, BloodMoon: enabled ? false : null));
                break;
            case NativeWorldEvent.Rain:
                ApplyClockAndWeather(new(Raining: enabled));
                break;
            case NativeWorldEvent.SlimeRain:
                if (enabled && Main.raining) return Invalid("world.event.slime_rain_conflict");
                if (enabled) Main.StartSlimeRain(announce: true);
                else Main.StopSlimeRain(announce: true);
                break;
            case NativeWorldEvent.Sandstorm:
                if (enabled) Sandstorm.StartSandstorm();
                else Sandstorm.StopSandstorm();
                break;
            case NativeWorldEvent.LanternNight:
                LanternNight.ToggleManualLanterns();
                break;
            case NativeWorldEvent.MeteorShower:
                if (enabled) WorldGen.StartMeteorShower();
                else WorldGen.meteorShowerCount = 0;
                break;
            case NativeWorldEvent.CoinRain:
                if (enabled)
                {
                    if (Main.remixWorld || !Main.isThereAWorldSurface)
                        return Invalid("world.event.coin_rain_unavailable");
                    // Terraria only rolls for coins when starting a fresh rainstorm.
                    if (Main.raining) Main.StopRain();
                    Main.StartRain(guaranteeCoinRain: true);
                }
                else Main.StopRain();
                break;
            default:
                return Invalid("world.event.unknown");
        }
        return SyncEventResult(kind, enabled);
    }

    private WorldEnvironmentMutationResult DropMeteor()
    {
        if (!Array.Exists(Main.player, static p => p is { active: true } && (uint)p.whoAmI < Main.maxPlayers))
            return Invalid("world.event.meteor_no_players");
        if (!WorldGen.dropMeteor()) return new(WorldEnvironmentMutationStatus.Failed, ErrorCode: "world.event.meteor_declined");
        WorldGen.spawnMeteor = false;
        return SyncEventResult(NativeWorldEvent.Meteor, true);
    }

    private WorldEnvironmentMutationResult ApplyMoonInvasion(NativeWorldEvent kind, bool enabled, int? requestedWave)
    {
        if (enabled)
        {
            // BusyWithAnyInvasionOfSorts also includes the native slime-rain
            // cooldown; that is not an active event for an explicit admin summon.
            if (Main.slimeRain || Main.invasionSize > 0 ||
                DD2Event.Ongoing)
                return Invalid("world.event.conflict");
            ApplyClockAndWeather(new(IsDaytime: false, TimeTicks: 0, Eclipse: false, BloodMoon: false));
            if (kind == NativeWorldEvent.PumpkinMoon) Main.startPumpkinMoon();
            else Main.startSnowMoon();
            if (requestedWave is { } wave)
            {
                NPC.waveNumber = wave;
                NPC.waveKills = 0;
            }
        }
        else Main.stopMoonEvent();
        return SyncEventResult(kind, enabled);
    }

    private WorldEnvironmentMutationResult EndCurrentInvasion()
    {
        if (DD2Event.Ongoing) DD2Event.StopInvasion();
        else Main.invasionSize = 0;
        return SyncEventResult(NativeWorldEvent.CurrentInvasion, false);
    }

    private WorldEnvironmentMutationResult ApplyInvasion(NativeWorldEvent kind, bool enabled)
    {
        if (!enabled) Main.invasionSize = 0;
        else
        {
            if (IsNativeEventActive(NativeWorldEvent.CurrentInvasion)) return Invalid("world.event.conflict");
            Main.StartInvasion(InvasionType(kind));
            if (!IsNativeEventActive(kind)) return Invalid("world.event.invasion_unavailable");
        }
        return SyncEventResult(kind, enabled);
    }

    private WorldEnvironmentMutationResult SyncEventResult(NativeWorldEvent kind, bool enabled)
    {
        if (Main.netMode == 2) global::Terraria.NetMessage.SendData(MessageID.WorldData);
        return kind == NativeWorldEvent.Meteor || IsNativeEventActive(kind) == enabled
            ? new(WorldEnvironmentMutationStatus.Applied, Capture())
            : new(WorldEnvironmentMutationStatus.Failed, ErrorCode: "world.event.native_not_applied");
    }
}
