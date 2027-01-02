using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using System.Security.Cryptography;
using ReLogic.OS;
using Terraria.ID;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Runtime;
using Vega.Terraria.Hooking;
using Vega.Terraria.Networking;
using Vega.Terraria.Worlds;

namespace Vega.Terraria;

/// <summary>
/// Owns the Terraria process bootstrap used by Vega.
/// </summary>
public static class TerrariaServerHost
{
    public static int Run(string[] args, TerrariaServerHostServices services)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(services);
        services.Validate();

        var world = services.World;
        var characters = services.Characters;
        var logger = services.Runtime.Logger;
        var lifecycle = services.Runtime.Lifecycle;
        var gameThreadDispatcher = services.Runtime.GameThread;
        var playerBoundary = services.Players.Boundary;

        void Report(RuntimeLifecycleTransition transition)
        {
            if (transition.Stage == RuntimeLifecycleStage.NetworkReady)
            {
                services.Runtime.Operations.ResetTickRateStatistics();
                services.Network.PublishPrimaryPort?.Invoke(global::Terraria.Netplay.ListenPort);
            }

            ReportLifecycleTransition(transition, logger);
        }
        void ReportUnhandled(object sender, UnhandledExceptionEventArgs eventArgs) =>
            logger.Log(
                OperationsLogLevel.Critical,
                "runtime",
                ServerText("Unhandled Vega Terraria runtime exception."),
                eventArgs.ExceptionObject as Exception);

        lifecycle.Transitioned += Report;
        lifecycle.Advance(RuntimeLifecycleStage.Bootstrap);

        AppDomain.CurrentDomain.UnhandledException += ReportUnhandled;
        using var nativeLifecycleHooks = new NativeLifecycleHooks(lifecycle, world.SpawnDefaults ?? new(), logger, world.BeforeLocalWorldLoad);
        using var packetRates = services.Network.PacketRates;
        using var gameplayEvents = world.Events is null ? null : new NativeGameplayEventHooks(
            world.Id, world.Events, gameThreadDispatcher, logger, playerBoundary, world.GameplayRules?.PersonalNpcLoot, world.CanChangeTerrain);
        using var networkMetricsHooks = new NativeNetworkMetricsHooks(services.Network.Metrics);
        ServerNetworkOptions networkLimits = ServerNetworkOptions.Normalize(services.Network.Options ?? new());
        using var networkBudgetHooks = new NativeNetworkBudgetHooks(networkLimits);
        int distantMovementRate = networkLimits.DistantMovementUpdatesPerSecond;
        using var movementInterest = distantMovementRate > 0
            ? new NativeMovementInterestHooks(distantMovementRate, () => gameThreadDispatcher.IsGameThread) : null;
        using var faults = new TcpFaultLog(logger);
        using var orderedTransport = new NativeTcpTransportHost(networkLimits.ToTransportOptions(),
                onSendRejected: (generation, reason) => logger.Log(OperationsLogLevel.Warning, "network",
                    ServerText($"Ordered TCP connection {generation} closed: outbound queue rejected a send ({reason}).")),
                onFault: faults.Report);
        using var localHandoff = services.Network.LocalHandoff;
        using var queueDiagnostics = networkLimits.OrderedQueueDiagnostics
            ? new Timer(_ =>
            {
                var (slot, send, completion) = orderedTransport.ReadQueueAges();
                var (entries, bytes) = orderedTransport.Retained;
                logger.Log(OperationsLogLevel.Information, "ordered-tcp", FormattableString.Invariant(
                    $"queue entries={entries} bytes={bytes} oldest_send_ms={send.TotalMilliseconds:F2} send_slot={slot} oldest_completion_ms={completion.TotalMilliseconds:F2}"));
            }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)) : null;
        using var connectionLifecycleHooks = new NativeConnectionLifecycleHooks(services.Network.Connections);
        using var worldDecisionHooks = new NativeWorldDecisionHooks(world.HardmodeStarting, world.DisableHardmode);
        var rules = world.GameplayRules ?? new();
        using var wiringBudget = rules.WiringWorkBudgetMillisecondsPerSecond > 0
            ? new NativeWiringWorkBudget(gameThreadDispatcher, logger, rules.WiringWorkBudgetMillisecondsPerSecond) : null;
        using var reservedSlots = rules.ReservedSlots > 0 || services.Network.Admission is not null
            ? new NativeReservedSlots(rules.ReservedSlots, services.Network.Connections,
                services.Network.VerifyReservedSlot, services.Network.Admission, logger) : null;
        using var npcCombatAuthority = new NativeNpcCombatAuthorityHooks(services.Network.Metrics);
        Func<PlayerSnapshot, bool>? validatedReadiness = characters.GameplayReadiness is null ? null : player =>
            gameThreadDispatcher.IsGameThread && NativeGameplayReadinessHooks.IsFullyConnected(player.Id.Slot) &&
            playerBoundary.TryGetSessionPlayer(player, out _) && characters.GameplayReadiness(player);
        using var gameplayRules = new NativeWorldGameplayRules(rules, playerBoundary, services.Players.Authorization,
            services.Commands.Dispatcher, validatedReadiness, world.Events);
        using var gameplayReadinessHooks = new NativeGameplayReadinessHooks(
            playerBoundary, validatedReadiness, logger, characters.Authoritative, services.Scenes.Visibility, world.Id);
        using var playerPacketSecurityHooks = new NativePlayerPacketSecurityHooks(
            services.Network.PacketPolicies,
            services.Network.Connections,
            logger,
            services.Network.Metrics,
            services.Network.SecuritySignals,
            characters.JoinInventoryPolicy, playerBoundary.Previews);
        using var consoleCommandHooks = new NativeConsoleCommandHooks(
            services.Commands.Dispatcher,
            services.Commands.Localization,
            services.Commands.Cultures,
            world.Id);
        using var playerCommandHooks = new NativePlayerCommandHooks(
            services.Commands.Dispatcher,
            services.Players.Authorization,
            playerBoundary,
            playerBoundary,
            logger,
            services.Commands.Localization,
            services.Commands.Cultures,
            playerBoundary,
            services.Players.Accounts,
            services.Commands.Chat,
            gameThreadDispatcher,
            validatedReadiness, rules);
        using var chestPolicyHooks = new NativeChestPolicyHooks(
            playerBoundary,
            world.ChestPolicy,
            world.CanUseNearbyChest,
            validatedReadiness,
            gameThreadDispatcher,
            logger,
            world.Id, rules.SealDressers, world.Events, characters.Authoritative);
        using var sceneNetworkHooks = new NativeSceneNetworkHooks(
            services.Scenes.Runtime,
            services.Scenes.Renderer,
            playerBoundary,
            world.Id,
            gameThreadDispatcher,
            logger);
        using var arenaMovement = new NativeArenaMovement(services.Scenes.Visibility, playerBoundary, world.Id);
        using var sceneVisibilityHooks = new NativeSceneVisibilityHooks(
            services.Scenes.Visibility,
            playerBoundary,
            world.Id);
        using var worldClockSynchronizer = new TerrariaWorldClockSynchronizer(world.Clock, logger, world.Id);

        using var guestHold = characters.HoldGuestsAtSpawn && validatedReadiness is not null
            ? new GuestSpawnHold(playerBoundary, services.Players.Accounts, validatedReadiness, gameThreadDispatcher, characters.GuestAccounts) : null;
        using var sscLifecycleHooks = characters.EarlyJoin is null ? null : new NativeSscLifecycleHooks(
            characters.EarlyJoin, playerBoundary, services.Players.Accounts, gameThreadDispatcher, logger, characters.Authoritative);

        try
        {
            // The first start of a generated sandbox is a normal dedicated-server launch in
            // its own process, using Terraria's native autogeneration and save path.
            string? generatedSeed = null;
            if (world.Generation is { } generation)
            {
                generatedSeed = string.IsNullOrWhiteSpace(generation.Seed)
                    ? RandomNumberGenerator.GetInt32(int.MaxValue).ToString(CultureInfo.InvariantCulture) : generation.Seed;
                string config = Path.GetFullPath("generation.cfg");
                File.WriteAllLines(config, [$"difficulty={generation.Difficulty}", $"seed={generatedSeed}",
                    $"worldname={world.GeneratedWorldName}"]);
                args = [.. args, "-autocreate", generation.Size.ToString(CultureInfo.InvariantCulture), "-config", config];
            }
            PrepareSavePath(args);
            InitialiseTerrariaInternals();
            if (world.Generation is { } initialGeneration)
            {
                global::Terraria.Main.AutogenSeedName = generatedSeed!;
                global::Terraria.WorldGen.WorldGenParam_Evil = initialGeneration.Evil;
            }
            global::Terraria.Main.ServerSideCharacter = characters.Authoritative;
            if (characters.Authoritative) logger.Log(OperationsLogLevel.Information, "ssc", ServerText("Native server-side character mode enabled."));

            packetRates.Attach(playerBoundary.Previews, sscLifecycleHooks?.Delivery);
            nativeLifecycleHooks.Attach();
            gameThreadDispatcher.Attach();
            gameplayEvents?.Attach();
            playerBoundary.Attach();
            services.Runtime.Operations.Attach();
            networkBudgetHooks.Attach();
            connectionLifecycleHooks.Attach();
            sscLifecycleHooks?.Attach();
            guestHold?.Attach();
            orderedTransport.Attach();
            logger.Log(OperationsLogLevel.Information, "network", ServerText("Ordered TCP transport with transferable connections enabled."));
            if (networkLimits.OrderedBatchRequests > 1)
                logger.Log(OperationsLogLevel.Information, "network", ServerText("Ordered producer-owned packet batching enabled with deferred wake."));
            world.Images.Attach();
            world.Maintenance.Attach();
            worldClockSynchronizer.Attach();
            worldDecisionHooks.Attach();
            wiringBudget?.Attach();
            npcCombatAuthority.Attach();
            gameplayReadinessHooks.Attach();
            localHandoff?.Attach(orderedTransport);
            playerPacketSecurityHooks.Attach();
            arenaMovement.Attach();
            reservedSlots?.Attach();
            gameplayRules.Attach();
            consoleCommandHooks.Attach();
            playerCommandHooks.Attach();
            chestPolicyHooks.Attach();
            sceneNetworkHooks.Attach();
            sceneVisibilityHooks.Attach();
            movementInterest?.Attach();
            networkMetricsHooks.Attach();

            lifecycle.Advance(RuntimeLifecycleStage.RuntimeReady);

            // The explicit composition root has already started and validated every Vega module.
            lifecycle.Advance(RuntimeLifecycleStage.ModulesRegistered);

            InitializeRuntimeParticipants(services.Runtime.StartupParticipants, logger);

            if (args.Any(static arg => string.Equals(arg, "-skipassemblyload", StringComparison.OrdinalIgnoreCase)))
            {
                global::Terraria.Main.SkipAssemblyLoad = true;
            }

            using var incidentTrace = SurvivalIncidentTrace.Start(orderedTransport, logger);
            LaunchNativeServer(args);
            return 0;
        }
        catch (Exception ex)
        {
            logger.Log(OperationsLogLevel.Critical, "runtime", ServerText("Vega Terraria runtime failed."), ex);
            return 1;
        }
        finally
        {
            guestHold?.Dispose();
            sscLifecycleHooks?.Dispose();
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { orderedTransport.StopAsync(timeout.Token).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { logger.Log(OperationsLogLevel.Warning, "network", ServerText("Ordered TCP transport shutdown exceeded its deadline.")); }
                catch (Exception ex) { logger.Log(OperationsLogLevel.Warning, "network", ServerText("Ordered TCP transport shutdown reported an error."), ex); }
            }
            lifecycle.Transitioned -= Report;
            AppDomain.CurrentDomain.UnhandledException -= ReportUnhandled;
        }
    }

    private static void InitializeRuntimeParticipants(
        IReadOnlyList<IRuntimeStartupParticipant> participants,
        IOperationsLogger logger)
    {
        foreach (IRuntimeStartupParticipant participant in participants)
        {
            ArgumentNullException.ThrowIfNull(participant);
            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            participant.InitializeAsync().AsTask().GetAwaiter().GetResult();
            TimeSpan elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt);
            logger.Log(
                OperationsLogLevel.Information,
                "startup",
                ServerText($"{participant.Name} ready in {elapsed.TotalMilliseconds:F1} ms."));
        }
    }

    private static void ReportLifecycleTransition(
        RuntimeLifecycleTransition transition,
        IOperationsLogger logger)
    {
        if (transition.Stage is RuntimeLifecycleStage.WorldLoading or RuntimeLifecycleStage.WorldReady)
        {
            return;
        }

        logger.Log(
            OperationsLogLevel.Information,
            "lifecycle",
            ServerText($"Vega {transition.Stage,-18} {transition.Elapsed.TotalMilliseconds,8:F1} ms ") +
            ServerText($"(+{transition.StageDuration.TotalMilliseconds:F1} ms)"));

        if (transition.Stage == RuntimeLifecycleStage.RuntimeReady &&
            transition.StageDuration > TimeSpan.FromMilliseconds(100))
        {
            logger.Log(
                OperationsLogLevel.Warning,
                "lifecycle",
                ServerText($"Vega startup budget warning: bootstrap took {transition.StageDuration.TotalMilliseconds:F1} ms (> 100 ms)."));
        }
    }

    public static string ChangeListenerPort(int port, Action<int> publish)
    {
        if (global::Terraria.Netplay.TcpListener is not NativeTcpListener listener)
            throw new InvalidOperationException(GetText("The dedicated TCP listener is not available."));
        int previous = global::Terraria.Netplay.ListenPort;
        listener.ChangePort(port, next =>
        {
            publish(next);
            global::Terraria.Netplay.ListenPort = next;
        });
        if (previous != port && global::Terraria.Netplay.broadcastThread is { IsAlive: true })
            global::Terraria.Netplay.StartBroadCasting();
        return GetText($"TCP listener active on port {port}.");
    }

    internal static void LaunchNativeServer(string[] args)
    {
        if (!global::Terraria.Program.LaunchParameters.ContainsKey("-savedirectory"))
            global::Terraria.Main.WorldPath = Path.Combine(AppContext.BaseDirectory, "Worlds");

        HookEvents.Terraria.WorldGen.nextCount += NativeCaveTileCount.Visit;
        try
        {
            global::Terraria.Program.LaunchGame(args);
        }
        finally { HookEvents.Terraria.WorldGen.nextCount -= NativeCaveTileCount.Visit; }
    }

    // Must run before composition creates services that read Terraria.Main static fields.
    public static void PrepareSavePath(string[] args)
    {
        global::Terraria.Program.LaunchParameters = global::Terraria.Utils.ParseArguements(args);
        global::Terraria.Program.SavePath = global::Terraria.Program.LaunchParameters.ContainsKey("-savedirectory")
            ? global::Terraria.Program.LaunchParameters["-savedirectory"]
            : Platform.Get<IPathService>().GetStoragePath("Terraria");
    }

    internal static void InitialiseTerrariaInternals()
    {
        ItemID.Sets.Explosives = ItemID.Sets.Factory.CreateBoolSet(
        [
            ItemID.Bomb,
            ItemID.StickyBomb,
            ItemID.BouncyBomb,
            ItemID.BombFish,
            ItemID.DirtBomb,
            ItemID.DirtStickyBomb,
            ItemID.ScarabBomb,
            ItemID.SuperBomb,
            ItemID.SuperStickyBomb,
            ItemID.FreezeBomb,
            ItemID.GrenadeLauncher,
            ItemID.RocketLauncher,
            ItemID.SnowmanCannon,
            ItemID.Celeb2,
            ItemID.RocketII,
            ItemID.RocketIV,
            ItemID.ClusterRocketII,
            ItemID.MiniNukeII,
            ItemID.DryRocket,
            ItemID.WetRocket,
            ItemID.LavaRocket,
            ItemID.HoneyRocket,
            ItemID.Dynamite,
            ItemID.Explosives,
            ItemID.StickyDynamite
        ]);

        TileID.Sets.Corrupt[TileID.CorruptGrass] = true;
        TileID.Sets.Corrupt[TileID.CorruptPlants] = true;
        TileID.Sets.Corrupt[TileID.CorruptThorns] = true;
        TileID.Sets.Corrupt[TileID.CorruptIce] = true;
        TileID.Sets.Corrupt[TileID.CorruptHardenedSand] = true;
        TileID.Sets.Corrupt[TileID.CorruptSandstone] = true;
        TileID.Sets.Corrupt[TileID.Ebonstone] = true;
        TileID.Sets.Corrupt[TileID.Ebonsand] = true;

        TileID.Sets.Crimson[TileID.FleshBlock] = true;
        TileID.Sets.Crimson[TileID.CrimsonGrass] = true;
        TileID.Sets.Crimson[TileID.FleshIce] = true;
        TileID.Sets.Crimson[TileID.CrimsonPlants] = true;
        TileID.Sets.Crimson[TileID.Crimstone] = true;
        TileID.Sets.Crimson[TileID.Crimsand] = true;
        TileID.Sets.Crimson[TileID.CrimsonVines] = true;
        TileID.Sets.Crimson[TileID.CrimsonThorns] = true;
        TileID.Sets.Crimson[TileID.CrimsonHardenedSand] = true;
        TileID.Sets.Crimson[TileID.CrimsonSandstone] = true;

        TileID.Sets.Hallow[TileID.HallowedGrass] = true;
        TileID.Sets.Hallow[TileID.HallowedPlants] = true;
        TileID.Sets.Hallow[TileID.HallowedPlants2] = true;
        TileID.Sets.Hallow[TileID.HallowedVines] = true;
        TileID.Sets.Hallow[TileID.HallowedIce] = true;
        TileID.Sets.Hallow[TileID.HallowHardenedSand] = true;
        TileID.Sets.Hallow[TileID.HallowSandstone] = true;
        TileID.Sets.Hallow[TileID.Pearlsand] = true;
        TileID.Sets.Hallow[TileID.Pearlstone] = true;
    }

}
