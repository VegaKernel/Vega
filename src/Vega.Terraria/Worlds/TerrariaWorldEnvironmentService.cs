using Terraria.ID;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;

namespace Vega.Terraria.Worlds;

public sealed class TerrariaWorldEnvironmentService(
    IGameThreadDispatcher dispatcher,
    WorldId worldId,
    IWorldClockController? clock = null) : IWorldEnvironmentService
{
    public WorldTilePosition? GetSpawnPosition()
    {
        if (!dispatcher.IsGameThread || global::Terraria.Main.maxTilesX <= 0 || global::Terraria.Main.maxTilesY <= 0) return null;
        return new(global::Terraria.Main.spawnTileX, global::Terraria.Main.spawnTileY);
    }

    public ValueTask<WorldEnvironmentSnapshot?> CaptureAsync(
        WorldId requestedWorldId,
        CancellationToken cancellationToken = default) =>
        DispatchAsync(
            "world.environment.capture",
            () => requestedWorldId == worldId ? Capture() : null,
            cancellationToken);

    public ValueTask<int?> GetBestiaryKillCountAsync(WorldId requestedWorld, int npcNetId, CancellationToken cancellationToken = default) =>
        DispatchAsync<int?>("world.bestiary.kills", () => requestedWorld == worldId && global::Terraria.Main.ActiveWorldFileData is not null &&
            ContentSamples.NpcBestiaryCreditIdsByNpcNetIds.TryGetValue(npcNetId, out string? credit)
            ? global::Terraria.Main.BestiaryTracker?.Kills.GetKillCount(credit) : null, cancellationToken);

    public ValueTask<WorldEnvironmentMutationResult> PatchAsync(
        WorldEnvironmentMutationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return DispatchAsync(
            "world.environment.patch",
            () => Patch(request),
            cancellationToken,
            new WorldEnvironmentMutationResult(
                WorldEnvironmentMutationStatus.DispatcherUnavailable,
                ErrorCode: "world.environment.dispatcher_unavailable"),
            new WorldEnvironmentMutationResult(
                WorldEnvironmentMutationStatus.Cancelled,
                ErrorCode: "world.environment.cancelled"));
    }

    private WorldEnvironmentMutationResult Patch(WorldEnvironmentMutationRequest request)
    {
        dispatcher.AssertGameThread();
        if (request.WorldId != worldId)
        {
            return Invalid("world.environment.wrong_world");
        }

        WorldEnvironmentPatch patch = request.Patch;
        if (patch.StartHardmode) return ApplyHardmode(patch);
        if (patch.NativeEvent is { } nativeEvent)
        {
            if (patch != new WorldEnvironmentPatch(NativeEvent: nativeEvent)) return Invalid("world.environment.combined_native_event");
            return ApplyNativeEvent(nativeEvent);
        }
        if (patch.ClearAnglerPlayer is { } playerName) return ClearAnglerPlayer(patch, playerName);

        // Validate the entire regular patch before making any native mutations.
        if (ValidateRegularPatch(patch) is { } error) return Invalid(error);
        ApplyClockAndWeather(patch);
        ApplyLocationsAndRules(patch);
        ApplySeasonAndAngler(patch);

        if (global::Terraria.Main.netMode == 2)
        {
            global::Terraria.NetMessage.SendData(MessageID.WorldData);
        }

        return new WorldEnvironmentMutationResult(
            WorldEnvironmentMutationStatus.Applied,
            Capture());
    }

    private WorldEnvironmentMutationResult ApplyHardmode(WorldEnvironmentPatch patch)
    {
        if (patch != new WorldEnvironmentPatch(StartHardmode: true)) return Invalid("world.environment.combined_hardmode");
        if (!global::Terraria.Main.hardMode) global::Terraria.WorldGen.StartHardmode(force: false);
        return global::Terraria.Main.hardMode
            ? new(WorldEnvironmentMutationStatus.Applied, Capture())
            : new(WorldEnvironmentMutationStatus.Failed, ErrorCode: "world.hardmode.declined");
    }

    private WorldEnvironmentMutationResult ClearAnglerPlayer(WorldEnvironmentPatch patch, string playerName)
    {
        if (patch != new WorldEnvironmentPatch(ClearAnglerPlayer: playerName) ||
            string.IsNullOrWhiteSpace(playerName) || playerName.Length > 128 || playerName.Any(char.IsControl))
            return Invalid("world.clearangler_invalid_player");
        if (global::Terraria.Main.anglerWhoFinishedToday.RemoveAll(name => name.Equals(playerName, StringComparison.OrdinalIgnoreCase)) == 0)
            return Invalid("world.clearangler_player_not_found");
        if (global::Terraria.Main.netMode == 2)
            for (int slot = 0; slot < global::Terraria.Main.maxPlayers; slot++)
                if (global::Terraria.Netplay.Clients[slot].State == 10 && global::Terraria.Main.player[slot] is { active: true } player &&
                    player.name.Equals(playerName, StringComparison.OrdinalIgnoreCase)) global::Terraria.NetMessage.SendAnglerQuest(slot);
        return new(WorldEnvironmentMutationStatus.Applied, Capture());
    }

    private static string? ValidateRegularPatch(WorldEnvironmentPatch patch)
    {
        bool targetDaytime = patch.IsDaytime ?? global::Terraria.Main.dayTime;
        double maxTime = targetDaytime ? 54000d : 32400d;
        if (patch.TimeTicks is double time && (!double.IsFinite(time) || time < 0d || time > maxTime))
        {
            return "world.environment.invalid_time";
        }

        if (patch.MoonPhase is int moon && (moon < 0 || moon > 7))
        {
            return "world.environment.invalid_moon_phase";
        }

        if (patch.RainIntensity is float rain && (!float.IsFinite(rain) || rain < 0f || rain > 1f))
        {
            return "world.environment.invalid_rain_intensity";
        }

        if (patch.WindSpeed is float wind && (!float.IsFinite(wind) || wind < -1f || wind > 1f))
        {
            return "world.environment.invalid_wind_speed";
        }

        if (patch.Spawn is { } spawn && !InsideWorld(spawn) || patch.Dungeon is { } dungeon && !InsideWorld(dungeon))
            return "world.environment.invalid_position";
        if (patch.DefaultSpawnRate is < 0 or > 60000 || patch.DefaultMaxSpawns is < 0 or > 200)
            return "world.environment.invalid_spawn_settings";
        // Journey characters and worlds have a different admission contract. Keep
        // that mode immutable here instead of breaking connected clients.
        if (patch.GameMode is int mode && (mode is < 0 or > 2 || global::Terraria.Main.GameMode == 3))
            return "world.environment.invalid_game_mode";

        return null;
    }

    private void ApplyClockAndWeather(WorldEnvironmentPatch patch)
    {
        if (patch.IsDaytime is bool daytime) global::Terraria.Main.dayTime = daytime;
        if (patch.TimeTicks is double ticks) global::Terraria.Main.time = ticks;
        if (patch.IsDaytime.HasValue || patch.TimeTicks.HasValue) clock?.Reset(worldId);
        if (patch.MoonPhase is int phase) global::Terraria.Main.moonPhase = phase;
        if (patch.BloodMoon is bool bloodMoon) global::Terraria.Main.bloodMoon = bloodMoon;
        if (patch.Eclipse is bool eclipse) global::Terraria.Main.eclipse = eclipse;
        if (patch.Raining is bool raining)
        {
            if (raining) global::Terraria.Main.StartRain(instant: true, strengthOverride: patch.RainIntensity);
            else global::Terraria.Main.StopRain(instant: true);
        }
        if (patch.RainIntensity is float intensity) global::Terraria.Main.maxRaining = intensity;
        if (patch.WindSpeed is float speed)
        {
            global::Terraria.Main.windSpeedCurrent = speed;
            global::Terraria.Main.windSpeedTarget = speed;
        }
    }

    private static void ApplyLocationsAndRules(WorldEnvironmentPatch patch)
    {
        if (patch.Spawn is { } worldSpawn)
        {
            global::Terraria.Main.spawnTileX = worldSpawn.X;
            global::Terraria.Main.spawnTileY = worldSpawn.Y;
        }
        if (patch.Dungeon is { } dungeonPosition)
        {
            global::Terraria.Main.dungeonX = dungeonPosition.X;
            global::Terraria.Main.dungeonY = dungeonPosition.Y;
        }
        if (patch.DefaultSpawnRate is int rate) global::Terraria.NPC.defaultSpawnRate = rate;
        if (patch.DefaultMaxSpawns is int maximum) global::Terraria.NPC.defaultMaxSpawns = maximum;
        if (patch.GameMode is int gameMode) global::Terraria.Main.GameMode = gameMode;
    }

    private static void ApplySeasonAndAngler(WorldEnvironmentPatch patch)
    {
        if (patch.ForceHalloween is bool halloween)
        {
            global::Terraria.Main.forceHalloweenForever = halloween;
            global::Terraria.Main.checkHalloween();
        }
        if (patch.ForceChristmas is bool christmas)
        {
            global::Terraria.Main.forceXMasForever = christmas;
            global::Terraria.Main.checkXMas();
        }
        if (patch.ClearAnglerCompletion)
        {
            global::Terraria.Main.anglerWhoFinishedToday.Clear();
            global::Terraria.Main.anglerQuestFinished = false;
            if (global::Terraria.Main.netMode == 2)
                for (int slot = 0; slot < global::Terraria.Main.maxPlayers; slot++)
                    if (global::Terraria.Netplay.Clients[slot].State == 10) global::Terraria.NetMessage.SendAnglerQuest(slot);
        }

    }

    private WorldEnvironmentSnapshot Capture()
    {
        dispatcher.AssertGameThread();
        return new WorldEnvironmentSnapshot(
            worldId,
            global::Terraria.Main.maxTilesX,
            global::Terraria.Main.maxTilesY,
            global::Terraria.Main.spawnTileX,
            global::Terraria.Main.spawnTileY,
            global::Terraria.Main.dayTime,
            global::Terraria.Main.time,
            global::Terraria.Main.moonPhase,
            global::Terraria.Main.bloodMoon,
            global::Terraria.Main.eclipse,
            global::Terraria.Main.raining,
            global::Terraria.Main.maxRaining,
            global::Terraria.Main.windSpeedCurrent,
            global::Terraria.Main.hardMode,
            DateTimeOffset.UtcNow)
        {
            FileIdentity = global::Terraria.Main.ActiveWorldFileData?.UniqueId,
            FileCreationTime = global::Terraria.Main.ActiveWorldFileData?.CreationTime,
            NativeWorldId = global::Terraria.Main.ActiveWorldFileData?.WorldId,
            Name = global::Terraria.Main.worldName,
            Seed = global::Terraria.Main.ActiveWorldFileData?.Seed,
            GameMode = global::Terraria.Main.GameMode,
            Dungeon = new(global::Terraria.Main.dungeonX, global::Terraria.Main.dungeonY),
            DefaultSpawnRate = global::Terraria.NPC.defaultSpawnRate,
            DefaultMaxSpawns = global::Terraria.NPC.defaultMaxSpawns,
            ForceHalloween = global::Terraria.Main.forceHalloweenForever,
            ForceChristmas = global::Terraria.Main.forceXMasForever,
            NativeEvents = Enum.GetValues<NativeWorldEvent>().Where(IsNativeEventActive).ToArray()
        };
    }

    private static bool IsNativeEventActive(NativeWorldEvent kind) => kind switch
    {
        NativeWorldEvent.SlimeRain => global::Terraria.Main.slimeRain,
        NativeWorldEvent.Sandstorm => global::Terraria.GameContent.Events.Sandstorm.Happening,
        NativeWorldEvent.PumpkinMoon => global::Terraria.Main.pumpkinMoon,
        NativeWorldEvent.FrostMoon => global::Terraria.Main.snowMoon,
        NativeWorldEvent.Meteor => false, // one-shot native operation
        NativeWorldEvent.LanternNight => global::Terraria.GameContent.Events.LanternNight.ManualLanterns,
        NativeWorldEvent.MeteorShower => global::Terraria.WorldGen.meteorShowerCount > 0,
        NativeWorldEvent.CoinRain => global::Terraria.Main.coinRain > 0,
        NativeWorldEvent.FullMoon => !global::Terraria.Main.dayTime && global::Terraria.Main.moonPhase == 0,
        NativeWorldEvent.BloodMoon => global::Terraria.Main.bloodMoon,
        NativeWorldEvent.Eclipse => global::Terraria.Main.eclipse,
        NativeWorldEvent.Rain => global::Terraria.Main.raining,
        NativeWorldEvent.CurrentInvasion => global::Terraria.Main.invasionSize > 0 || global::Terraria.GameContent.Events.DD2Event.Ongoing,
        _ => global::Terraria.Main.invasionSize > 0 && global::Terraria.Main.invasionType == InvasionType(kind)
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
        if (change.Wave.HasValue && (change.Event is not (NativeWorldEvent.FrostMoon or NativeWorldEvent.PumpkinMoon) || !change.Enabled || change.Wave < 1)) return Invalid("world.event.invalid_wave");
        if (change.EndCurrentInvasionIfActive)
        {
            if (InvasionType(change.Event) < 0 && change.Event is not (NativeWorldEvent.PumpkinMoon or NativeWorldEvent.FrostMoon))
                return Invalid("world.event.unknown");
            if (IsNativeEventActive(NativeWorldEvent.CurrentInvasion))
                return ApplyNativeEvent(new(NativeWorldEvent.CurrentInvasion, false)) with { EndedCurrentInvasion = true };
        }
        if (change.Event is NativeWorldEvent.Meteor or NativeWorldEvent.FullMoon && (!change.Enabled || change.Toggle)) return Invalid("world.event.start_only");
        bool active = IsNativeEventActive(change.Event);
        bool enabled = change.Toggle ? !active : change.Enabled;
        if (change.Event == NativeWorldEvent.CurrentInvasion && (enabled || !active)) return Invalid("world.event.no_invasion");
        if (active == enabled && change.Event != NativeWorldEvent.FullMoon && !change.Wave.HasValue)
            return new(WorldEnvironmentMutationStatus.Applied, Capture());
        switch (change.Event)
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
                if (enabled && global::Terraria.Main.raining) return Invalid("world.event.slime_rain_conflict");
                if (enabled) global::Terraria.Main.StartSlimeRain(announce: true);
                else global::Terraria.Main.StopSlimeRain(announce: true);
                break;
            case NativeWorldEvent.Sandstorm:
                if (enabled) global::Terraria.GameContent.Events.Sandstorm.StartSandstorm();
                else global::Terraria.GameContent.Events.Sandstorm.StopSandstorm();
                break;
            case NativeWorldEvent.Meteor:
                if (!Array.Exists(global::Terraria.Main.player, static p => p is { active: true } && (uint)p.whoAmI < global::Terraria.Main.maxPlayers))
                    return Invalid("world.event.meteor_no_players");
                if (!global::Terraria.WorldGen.dropMeteor()) return new(WorldEnvironmentMutationStatus.Failed, ErrorCode: "world.event.meteor_declined");
                global::Terraria.WorldGen.spawnMeteor = false;
                break;
            case NativeWorldEvent.LanternNight:
                global::Terraria.GameContent.Events.LanternNight.ToggleManualLanterns();
                break;
            case NativeWorldEvent.MeteorShower:
                if (enabled) global::Terraria.WorldGen.StartMeteorShower();
                else global::Terraria.WorldGen.meteorShowerCount = 0;
                break;
            case NativeWorldEvent.CoinRain:
                if (enabled)
                {
                    if (global::Terraria.Main.remixWorld || !global::Terraria.Main.isThereAWorldSurface)
                        return Invalid("world.event.coin_rain_unavailable");
                    // Terraria only rolls for coins when starting a fresh rainstorm.
                    if (global::Terraria.Main.raining) global::Terraria.Main.StopRain();
                    global::Terraria.Main.StartRain(guaranteeCoinRain: true);
                }
                else global::Terraria.Main.StopRain();
                break;
            case NativeWorldEvent.PumpkinMoon:
            case NativeWorldEvent.FrostMoon:
                if (enabled)
                {
                    // BusyWithAnyInvasionOfSorts also includes the native slime-rain
                    // cooldown; that is not an active event for an explicit admin summon.
                    if (global::Terraria.Main.slimeRain || global::Terraria.Main.invasionSize > 0 ||
                        global::Terraria.GameContent.Events.DD2Event.Ongoing)
                        return Invalid("world.event.conflict");
                    ApplyClockAndWeather(new(IsDaytime: false, TimeTicks: 0, Eclipse: false, BloodMoon: false));
                    if (change.Event == NativeWorldEvent.PumpkinMoon) global::Terraria.Main.startPumpkinMoon();
                    else global::Terraria.Main.startSnowMoon();
                    if (change.Wave is { } wave)
                    {
                        global::Terraria.NPC.waveNumber = wave;
                        global::Terraria.NPC.waveKills = 0;
                    }
                }
                else global::Terraria.Main.stopMoonEvent();
                break;
            case NativeWorldEvent.CurrentInvasion:
                if (global::Terraria.GameContent.Events.DD2Event.Ongoing) global::Terraria.GameContent.Events.DD2Event.StopInvasion();
                else global::Terraria.Main.invasionSize = 0;
                break;
            default:
                if (!enabled) global::Terraria.Main.invasionSize = 0;
                else
                {
                    if (IsNativeEventActive(NativeWorldEvent.CurrentInvasion)) return Invalid("world.event.conflict");
                    global::Terraria.Main.StartInvasion(InvasionType(change.Event));
                    if (!IsNativeEventActive(change.Event)) return Invalid("world.event.invasion_unavailable");
                }
                break;
        }
        if (global::Terraria.Main.netMode == 2) global::Terraria.NetMessage.SendData(MessageID.WorldData);
        return change.Event == NativeWorldEvent.Meteor || IsNativeEventActive(change.Event) == enabled
            ? new(WorldEnvironmentMutationStatus.Applied, Capture())
            : new(WorldEnvironmentMutationStatus.Failed, ErrorCode: "world.event.native_not_applied");
    }

    private static bool InsideWorld(WorldTilePosition position) => position.X >= 40 && position.Y >= 40 &&
        position.X < global::Terraria.Main.maxTilesX - 40 && position.Y < global::Terraria.Main.maxTilesY - 40;

    private static WorldEnvironmentMutationResult Invalid(string code) =>
        new(WorldEnvironmentMutationStatus.Invalid, ErrorCode: code);

    private ValueTask<T> DispatchAsync<T>(
        string operation,
        Func<T> action,
        CancellationToken cancellationToken,
        T? unavailable = default,
        T? cancelled = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(cancelled!);
        }

        if (!dispatcher.IsGameThreadKnown)
        {
            return ValueTask.FromResult(unavailable!);
        }

        if (dispatcher.IsGameThread)
        {
            return ValueTask.FromResult(action());
        }

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryPost(
                operation,
                () =>
                {
                    try
                    {
                        completion.TrySetResult(cancellationToken.IsCancellationRequested ? cancelled! : action());
                    }
                    catch (Exception ex)
                    {
                        completion.TrySetException(ex);
                    }
                }))
        {
            return ValueTask.FromResult(unavailable!);
        }

        return new ValueTask<T>(completion.Task);
    }
}
