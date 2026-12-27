using Terraria.GameContent.Creative;
using Terraria.GameContent.NetModules;
using Terraria.Net;
using Terraria.ID;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Ores = Terraria.WorldGen.SavedOreTiers;

namespace Vega.Terraria.Worlds;

public sealed partial class TerrariaWorldEnvironmentService(
    IGameThreadDispatcher dispatcher,
    WorldId worldId,
    IWorldClockController? clock = null) : IWorldEnvironmentService
{
    internal ValueTask<(string Path, WorldEnvironmentSnapshot World)?> CaptureForResetAsync(WorldId requestedWorld, CancellationToken token) =>
        DispatchAsync<(string, WorldEnvironmentSnapshot)?>("world.reset.capture", () =>
            requestedWorld == worldId && global::Terraria.Main.ActiveWorldFileData is { IsCloudSave: false } file
                ? (file.Path, Capture()) : null, token, readOnly: true);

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
            cancellationToken, readOnly: true);

    public ValueTask<int?> GetBestiaryKillCountAsync(WorldId requestedWorld, int npcNetId, CancellationToken cancellationToken = default) =>
        DispatchAsync<int?>("world.bestiary.kills", () => requestedWorld == worldId && global::Terraria.Main.ActiveWorldFileData is not null &&
            ContentSamples.NpcBestiaryCreditIdsByNpcNetIds.TryGetValue(npcNetId, out string? credit)
            ? global::Terraria.Main.BestiaryTracker?.Kills.GetKillCount(credit) : null, cancellationToken, readOnly: true);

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
        if (patch.ToggleTimeFreeze)
        {
            if (patch != new WorldEnvironmentPatch { ToggleTimeFreeze = true })
                return Invalid("world.environment.combined_time_freeze");
            var power = CreativePowerManager.Instance.GetPower<CreativePowers.FreezeTime>();
            if (power is null) return Invalid("world.environment.time_freeze_unavailable");
            power.SetPowerInfo(!power.Enabled);
            clock?.Reset(worldId);
            if (global::Terraria.Main.netMode == 2)
            {
                var packet = NetCreativePowersModule.PreparePacket(power.PowerId, 1);
                packet.Writer.Write(power.Enabled);
                NetManager.Instance.Broadcast(packet);
            }
            return new(WorldEnvironmentMutationStatus.Applied, Capture());
        }
        if (patch.StartHardmode || patch.ToggleHardmode) return ApplyHardmode(patch);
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
        if (patch != new WorldEnvironmentPatch(StartHardmode: true) && patch != new WorldEnvironmentPatch(ToggleHardmode: true))
            return Invalid("world.environment.combined_hardmode");
        if (patch.ToggleHardmode && global::Terraria.Main.hardMode)
        {
            global::Terraria.Main.hardMode = false;
            if (global::Terraria.Main.netMode == 2) global::Terraria.NetMessage.SendData(MessageID.WorldData);
            return new(WorldEnvironmentMutationStatus.Applied, Capture());
        }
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
            IsTimeFrozen = CreativePowerManager.Instance.GetPower<CreativePowers.FreezeTime>()?.Enabled == true,
            FileCreationTime = global::Terraria.Main.ActiveWorldFileData?.CreationTime,
            NativeWorldId = global::Terraria.Main.ActiveWorldFileData?.WorldId,
            OreTiers = new WorldOreTiers(Ores.Copper, Ores.Iron, Ores.Silver, Ores.Gold, Ores.Cobalt, Ores.Mythril, Ores.Adamantite),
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

    private static bool InsideWorld(WorldTilePosition position) => position.X >= 40 && position.Y >= 40 &&
        position.X < global::Terraria.Main.maxTilesX - 40 && position.Y < global::Terraria.Main.maxTilesY - 40;

    private static WorldEnvironmentMutationResult Invalid(string code) =>
        new(WorldEnvironmentMutationStatus.Invalid, ErrorCode: code);

    private ValueTask<T> DispatchAsync<T>(
        string operation,
        Func<T> action,
        CancellationToken cancellationToken,
        T? unavailable = default,
        T? cancelled = default,
        bool readOnly = false)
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

        // There may be no more ticks after shutdown begins. Reads may stop waiting
        // immediately. A mutation must still report its actual outcome once started.
        return readOnly && cancellationToken.CanBeCanceled
            ? WaitForReadAsync(completion.Task, cancellationToken, cancelled!)
            : new ValueTask<T>(completion.Task);
    }

    private static async ValueTask<T> WaitForReadAsync<T>(Task<T> read, CancellationToken token, T cancelled)
    {
        try { return await read.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return cancelled; }
    }
}
