using static Vega.Contracts.Localization.VegaText;
using Vega.Core.Commands.Administration;
using Vega.Core.Commands.Players;
using System.Reflection;
using Vega.Backups;
using Vega.Cluster.Transport;
using Vega.Cluster.Dispatching;
using Vega.Cluster.Scenarios.Presence;
using Vega.Contracts.Cluster;
using Vega.Contracts.Commands;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.Contracts.Operations;
using Vega.Core.Commands.System;
using Vega.Core.Modules;
using Vega.Core.Operations;
using Vega.Operations;
using Vega.Operations.Actions;
using Vega.Operations.ReadModels;
using Vega.Persistence;
using Vega.PluginSdk;
using Vega.Regions;
using Vega.Sandboxes;
using Vega.Sandboxes.Transport;
using Vega.TerminalUI;
using Vega.Terraria;
using Vega.Terraria.Operations;
using Vega.Terraria.Worlds;
using Vega.Modules.Navigation;
using static Vega.Runtime.RuntimeCompositionSupport;

namespace Vega.Runtime;

internal static partial class RuntimeHost
{
    private static Operations? CreateOperations(RuntimeResourceScope resources, Launch launch, Foundation foundation, Admission admission, World world, Identity identity)
    {
        var commandDispatcher = foundation.CommandDispatcher;
        var logger = foundation.Logger;
        var serverControl = world.ServerControl;
        var database = identity.Database;
        var restAdministration = new RestAdministration(foundation.RuntimeWorldId, database.Accounts, database.Authorization,
            database.Regions, identity.BanService, database.Mutes, admission.SandboxDirectory, admission.SandboxControl, Path.Combine(admission.SandboxDataRoot, "rest-templates"));
        var pluginRest = new PluginRestRegistry();
        var rest = resources.Own(new LoopbackRestService(foundation.RuntimeWorldId, foundation.Lifecycle, foundation.OperationsState, foundation.PlayerBoundary, foundation.NetworkMetrics, serverControl,
            world.RuntimeMetrics, foundation.GameThreadDispatcher.ReadQueueMetrics, world.WorldEnvironment, logger, restAdministration, pluginRest));
        resources.Own(commandDispatcher.Register(rest));
        if (!launch.BackendLaunch.IsBackend && Environment.GetEnvironmentVariable("VEGA_REST_PORT") is { Length: > 0 } restPort)
        {
            try
            {
                if (!int.TryParse(restPort, out int port)) throw new InvalidDataException(GetText("Invalid REST port."));
                rest.Start(port, Environment.GetEnvironmentVariable("VEGA_REST_TOKEN_SHA256") ?? "",
                    Environment.GetEnvironmentVariable("VEGA_REST_MAINTENANCE_TOKEN_SHA256"),
                    Environment.GetEnvironmentVariable("VEGA_REST_ADMIN_TOKEN_SHA256"));
                logger.Log(OperationsLogLevel.Information, "rest", ServerText($"Scoped REST available on loopback port {port}."));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or System.Net.HttpListenerException or UnauthorizedAccessException or ArgumentException)
            {
                logger.Log(OperationsLogLevel.Critical, "rest", ServerText("Could not start configured loopback REST listener."), ex);
                return null;
            }
        }
        var worldImages = resources.Own(new TerrariaWorldImageService(logger, foundation.Lifecycle, launch.WorldImageOptions.Enabled));
        var backupBarrier = new TerrariaBackupConsistencyBarrier(serverControl, worldImages);
        BackupOptions backupOptions = BackupOptionsStore.Load(
            Path.Combine(AppContext.BaseDirectory, "config", "backups.json"));
        var backups = resources.Own(launch.BackendLaunch.IsBackend
            ? null
            : new DeploymentBackupService(
                AppContext.BaseDirectory,
                backupOptions,
                backupBarrier,
                database,
                () => backupBarrier.CurrentWorldPath,
                logger));
        resources.Own(backups is null
            ? null
            : commandDispatcher.Register(new BackupCommand(backups)));
        resources.Own(commandDispatcher.Register(
            new SaveCommand(serverControl)));
        resources.Own(commandDispatcher.Register(
            new ShutdownCommand(serverControl)));
        resources.Own(commandDispatcher.Register(new ShutdownCommand(serverControl, save: false)));
        resources.Own(commandDispatcher.Register(new ServerPasswordCommand(serverControl)));
        return new(pluginRest, worldImages, backups);
    }

    private static Plugins? StartPlugins(RuntimeResourceScope resources, Launch launch, Foundation foundation, World world, Identity identity, Characters characters, Operations operations, Admission admission, SoftRestartCoordinator softRestart, LocalPlayerSessionTransfers? localTransfers)
    {
        var runtimeWorldId = foundation.RuntimeWorldId;
        var playerBoundary = foundation.PlayerBoundary;
        var commandDispatcher = foundation.CommandDispatcher;
        var logger = foundation.Logger;
        var worldEvents = world.WorldEvents;
        var database = identity.Database;
        var staticModules = new StaticModuleOperationsCatalog(CreateModuleSnapshots(softRestart));
        var hotReloadOptions = foundation.PluginOptions;
        var pluginCluster = new PluginClusterRegistry();
        AuthenticatedClusterTransport? configuredCluster = null;
        try
        {
            // Sandboxes remain isolated process worlds, and never inherit the primary cluster listener or peer identity.
            var clusterOptions = launch.BackendLaunch.IsBackend ? null : ClusterTransportOptions.Load(
                Path.Combine(AppContext.BaseDirectory, "config", "cluster.json"));
            if (clusterOptions is not null)
            {
                var clusterDispatcher = new ClusterMessageDispatcher(new ClusterMessageDeduplicator(retention: TimeSpan.FromMinutes(3)));
                clusterDispatcher.RegisterEvent(pluginCluster);
                configuredCluster = new AuthenticatedClusterTransport(clusterOptions, clusterDispatcher,
                    ClusterSecrets.Load(Path.Combine(AppContext.BaseDirectory, "config", "cluster.dpapi")));
            }
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or IOException or ArgumentException or InvalidDataException or System.Text.Json.JsonException or System.Net.HttpListenerException or UnauthorizedAccessException)
        {
            logger.Log(OperationsLogLevel.Critical, "cluster", ServerText("Configured cluster transport could not start. Check cluster.json, local listener and peer token environment variables."));
            return null;
        }
        var clusterTransport = resources.Own(configuredCluster);
        // Never forward a peer's roster. Only this server and its own children go into its heartbeat.
        string[] LocalNames(IReadOnlyList<PlayerSnapshot> primary, WorldId? except = null) =>
            primary.Select(p => p.Name).Concat(admission.SandboxControl?.SnapshotPlayerNames(except) ?? [])
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        ServerRoster[] ReadRosters(WorldId caller) =>
        [
            new(clusterTransport?.DisplayName ?? string.Empty,
                LocalNames(caller == WorldId.Primary ? [] : playerBoundary.SnapshotOnlinePlayers(), caller)),
            .. clusterTransport?.SnapshotRosters() ?? []
        ];

        var sandboxMessages = new PluginClusterRegistry();
        var inspectionPages = TerrariaInspectionPages.Create(foundation.GameThreadDispatcher, playerBoundary);
        var backendReporter = resources.Own(launch.BackendLaunch.IsBackend
            ? new SandboxBackendReporter(launch.BackendLaunch, foundation.Lifecycle, foundation.OperationsState, playerBoundary,
                foundation.LogStore, inspectionPages)
            : null);
        SandboxPlayerTransferCommand? playerTransfer = null;
        var sandboxTransport = resources.Own(new SandboxPipeTransport(AppContext.BaseDirectory, launch.BackendLaunch,
            admission.SandboxDirectory, sandboxMessages, logger,
            backendReporter is null ? null : backendReporter.Snapshot, world.ServerControl,
            (source, target, token) => playerTransfer is { } transfer
                ? MoveLocalPlayerAsync(playerBoundary, transfer, source, target, token)
                : ValueTask.FromResult(new SandboxPlayerTransferResult(false, "sandbox.transfer.not_ready")),
            backendReporter is null ? null : backendReporter.Inspect,
            change => PersistenceChangeRelay.Receive(database, identity.BanService, change), ReadRosters, admission.SandboxAdmissions));
        playerTransfer = RegisterSandboxCommands(resources, foundation, admission, identity, localTransfers, sandboxTransport);
        resources.Own(commandDispatcher.Register(new PlayingCommand(playerBoundary, sandboxTransport.ReadRostersAsync)));
        resources.Own(new PersistenceChangeRelay(database, identity.BanService, sandboxTransport));
        resources.Own(clusterTransport is null ? null : new ClusterPresenceHeartbeat(clusterTransport, () =>
        {
            var state = foundation.OperationsState.Read();
            var primary = playerBoundary.SnapshotOnlinePlayers();
            return new ClusterPresenceSample(foundation.Lifecycle.CurrentStage, primary.Count,
                state.MaximumPlayers, state.IsWorldReady) { PlayerNames = LocalNames(primary) };
        }, logger));
        resources.Own(new Vega.Regions.RegionObservations(database.Regions, playerBoundary, worldEvents,
            runtimeWorldId, foundation.GameThreadDispatcher, logger));
        var nativeWorld = new VegaPluginRuntimeServices(
            runtimeWorldId,
            world.WorldEnvironment,
            world.WorldTiles,
            world.ChestService,
            world.WorldNpcs,
            world.Scenes,
            characters.InventoryService,
            world.Visibility, world.WorldSchematics, characters.WorldNpcActors, Regions: database.Regions,
            BossDamage: new TerrariaBossDamageHistory(foundation.GameThreadDispatcher, runtimeWorldId),
            Map: new TerrariaWorldMapColors(foundation.GameThreadDispatcher, runtimeWorldId, foundation.Lifecycle), Bots: characters.WorldBots,
            CopyProjectiles: world.WorldEntities.CopyProjectiles, EntityActions: world.WorldEntities,
            CreateRegionEnvironment: () => new TerrariaRegionEnvironment(foundation.GameThreadDispatcher, runtimeWorldId, worldEvents),
            CreatePresentation: () => new TerrariaWorldScenePresentation(foundation.GameThreadDispatcher, runtimeWorldId, playerBoundary));
        var windows = new PluginWindowRegistry(inspectionPages);
        var pluginServices = new ServerPluginHostServices(commandDispatcher, logger)
        {
            NativeWorld = nativeWorld,
            DebugRegistry = VegaDebugRegistry.Open(logger),
            SandboxControl = admission.SandboxControl,
            SandboxDirectory = admission.SandboxDirectory,
            SandboxPlayerTransfer = playerTransfer.TransferAsync,
            PacketRates = world.PacketRates,
            GeoIp = identity.GeoIp,
            Localization = foundation.Localization,
            Lifecycle = foundation.Lifecycle,
            Players = new(playerBoundary, playerBoundary, playerBoundary, playerBoundary, foundation.GameThreadDispatcher),
            World = new(runtimeWorldId, worldEvents, identity.Chat,
                new WorldPublicWarpReader(world.WorldEnvironment, world.WarpStore), identity.Playtime),
            Identity = new(identity.AccountSessions, database.Accounts, database.Authorization,
                foundation.PlayerAuthorization, database.RoleLeases)
            {
                UserInfo = identity.UserInfo, UserCommands = identity.UserCommands, CharacterNames = admission.CharacterNames,
                RecoveryBans = runtimeWorldId == WorldId.Primary && !launch.BackendLaunch.IsBackend ? identity.BanService : null,
                OfflineInventory = runtimeWorldId == WorldId.Primary && !launch.BackendLaunch.IsBackend &&
                    admission.PrimaryCharacterOptions.Enabled && admission.SscAccess is { } access &&
                    admission.SandboxSscStore is ISandboxSscAdmissionStore store && hotReloadOptions.OfflineInventoryPlugins.Length > 0
                        ? new OfflineInventoryService(database.Accounts, playerBoundary, identity.AccountSessions,
                            store, access, admission.SandboxCharacterAdapter, logger) : null
            },
            Extensions = new(database.PluginData, characters.NpcEconomy, operations.PluginRest,
                Cluster: clusterTransport is null ? null : pluginCluster, ClusterSender: clusterTransport, Windows: windows,
                SandboxMessages: sandboxMessages, SandboxMessageSender: sandboxTransport)
        };
        var serverPlugins = resources.Own(new ServerPluginHotReloadHost(
            Path.Combine(AppContext.BaseDirectory, "ServerPlugins"), hotReloadOptions, pluginServices,
            pluginDataRoot: Path.Combine(foundation.RuntimeDataRoot, "plugins"),
            pluginConfigurationRoot: launch.BackendLaunch.IsBackend ? Path.Combine(foundation.RuntimeDataRoot, "plugin-config") : null,
            selectedPlugins: launch.BackendLaunch.ServerPlugins));
        serverPlugins.Start();
        softRestart.SetProcessRestartGuard(() => serverPlugins.Read().IsRestartRequired
            ? GetText("ServerPlugins contains a change or cleanup failure that requires a process restart.")
            : null);
        resources.Own(commandDispatcher.Register(
            new SoftRestartCommand(softRestart, logger)));
        resources.Own(commandDispatcher.Register(
            new ServerPluginCommand(serverPlugins)));
        var modules = new CompositeModuleOperationsCatalog(
            staticModules,
            new HotReloadableModuleOperationsCatalog(serverPlugins));
        return new(clusterTransport, serverPlugins, modules, windows, sandboxTransport, playerTransfer);
    }

    private static void StartDashboard(RuntimeResourceScope resources, Launch launch, Foundation foundation, Admission admission, World world, Identity identity, Operations operations, Plugins plugins, IWorldBotService bots)
    {
        var playerBoundary = foundation.PlayerBoundary;
        var operationsState = foundation.OperationsState;
        var lifecycle = foundation.Lifecycle;
        var logger = foundation.Logger;
        var cleanerOptions = world.CleanerOptions;
        var database = identity.Database;
        var clusterTransport = plugins.ClusterTransport;
        TerminalUiHost? terminalUi = null;
        var snapshots = new OperationsSnapshotProvider(
            "Vega",
            Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown",
            DateTimeOffset.UtcNow,
            lifecycle,
            playerBoundary,
            operationsState,
            plugins.Modules,
            foundation.LogStore,
            world.RuntimeMetrics,
            foundation.NetworkMetrics,
            operations.WorldImages,
            plugins.ServerPlugins,
            world.WorldClock,
            foundation.ModuleRouter,
            worldContexts: admission.SandboxControl is null
                ? null
                : new SandboxWorldContextCatalog(admission.SandboxControl, operationsState, playerBoundary),
            securitySignals: foundation.SecuritySignals,
            regions: database.Regions,
            bans: identity.BanService,
            mutes: database.Mutes,
            scenes: world.Scenes,
            visibility: world.Visibility,
            backups: operations.Backups,
            localWorldId: foundation.RuntimeWorldId)
        {
            IncludeModeration = () => terminalUi?.IsModerationVisible == true
        };
        var operationsCommands = new OperationsCommandService(
            foundation.CommandDispatcher,
            foundation.Localization,
            foundation.Localization,
            foundation.RuntimeWorldId);
        if (OperatingSystem.IsWindows() && !launch.BackendLaunch.IsBackend)
            resources.Own(WatchdogSignals.Connect(operationsCommands, logger, token =>
                database.IsReady ? VegaDatabaseFactory.CanRestartAsync(
                    VegaDatabaseOptionsStore.Load(Path.Combine(AppContext.BaseDirectory, "config", "database.json")),
                    AppContext.BaseDirectory, token) : ValueTask.FromResult(false)));
        var startupProgress = foundation.StartupProgress;
        var rooms = resources.Own(new OperatorRooms(foundation.RuntimeWorldId, world.Visibility, world.WorldSchematics,
            foundation.GameThreadDispatcher, playerBoundary, foundation.Lifecycle));
        terminalUi = resources.Own(new TerminalUiHost(
            snapshots,
            operationsCommands,
            logger,
            startupProgress,
            startupProgress,
            commandCatalog: foundation.CommandDispatcher,
            initialLogLevel: launch.ServerConfiguration.Current.ConsoleLogLevel,
            pages: plugins.Windows,
            operators: new(playerBoundary, admission.SandboxControl, (source, target, token) =>
                source.WorldId == foundation.RuntimeWorldId
                    ? MoveLocalPlayerAsync(playerBoundary, plugins.PlayerTransfer, source, target, token)
                    : plugins.SandboxTransport.MovePlayerAsync(source, target, token), operationsCommands.ModerateAsync,
                launch.BackendLaunch.IsBackend ? null : launch.ServerConfiguration.SaveListenerDefaults,
                admission.SandboxControl is { } supervisor ? port => supervisor.ChangePrimaryPort(port, TerrariaServerHost.ChangeListenerPort) : null,
                static () => global::Terraria.Main.WorldPath)
            {
                InspectSandbox = plugins.SandboxTransport.ReadInspectionAsync,
                Rooms = new(rooms.CreateAsync, rooms.CloseAsync, rooms.MoveAsync),
                Bots = bots
            }));
        startupProgress.Attach(() => terminalUi.IsRunning);
        terminalUi.Started += startupProgress.AcquireConsoleOwnership;
        terminalUi.Started += _ => logger.Log(OperationsLogLevel.Information, "terminal-ui",
            $"TUI ready, consoleLogLevel={launch.ServerConfiguration.Current.ConsoleLogLevel}");
        terminalUi.Stopped += startupProgress.ResumeConsole;
        var uiGate = resources.Own(new TerminalUiReadinessGate(
            lifecycle,
            launch.UiOptions.EffectiveMode,
            launch.WorldImageOptions.ServerArguments.Contains("-world", StringComparer.OrdinalIgnoreCase),
            terminalUi.TryStart));
        startupProgress.DedicatedInputStarting += uiGate.OnDedicatedInputStarting;
        logger.Log(
            OperationsLogLevel.Information,
            "operations",
            ServerText($"Operations mode: {launch.UiOptions.EffectiveMode}; bounded log capacity: {foundation.LogStore.Capacity}."));
        logger.Log(
            OperationsLogLevel.Information,
            "cluster",
            clusterTransport is null ? ServerText("Cluster transport disabled; standalone operation remains enabled.")
                : ServerText($"Cluster notifications and presence available as {clusterTransport.LocalServerId}, {clusterTransport.Peers.Count} configured peers."));
        logger.Log(
            OperationsLogLevel.Information,
            "persistence",
            ServerText($"Database provider: {database.Provider}; initialization is required before world loading."));
        logger.Log(
            OperationsLogLevel.Information,
            "world-image",
            ServerText($"World image mode: {(launch.WorldImageOptions.Enabled ? "on" : "off")}; ") +
            $"direct_image={launch.WorldImageOptions.DirectImageRequested.ToString().ToLowerInvariant()}.");
        logger.Log(
            OperationsLogLevel.Information,
            "world-maintenance",
            ServerText($"Autosave: {(world.WorldMaintenanceOptions.AutoSave.Enabled ? "on" : "off")} ") +
            ServerText($"every {world.WorldMaintenanceOptions.AutoSave.IntervalMinutes} min."));
        logger.Log(
            OperationsLogLevel.Information,
            "auto-world-cleaner",
            ServerText($"AutoWorldCleaner: {(cleanerOptions.Enabled ? "on" : "off")} ") +
            ServerText($"every {cleanerOptions.IntervalMinutes} min; ") +
            $"items={cleanerOptions.Items.Enabled.ToString().ToLowerInvariant()}, " +
            $"projectiles={cleanerOptions.Projectiles.Enabled.ToString().ToLowerInvariant()}.");
    }

    private sealed record Operations(
        PluginRestRegistry PluginRest,
        TerrariaWorldImageService WorldImages,
        DeploymentBackupService? Backups);
    private static async ValueTask<SandboxPlayerTransferResult> MoveLocalPlayerAsync(IPlayerDirectory players,
        SandboxPlayerTransferCommand transfer, SandboxPlayerPresence source, WorldId target, CancellationToken token)
    {
        if (!players.TryGet(source.Id, out var player) || player is null || !source.Matches(player))
            return new(false, "sandbox.transfer.player_not_found");
        var result = await transfer.TransferAsync(player, target, token).ConfigureAwait(false);
        return new(result.Status == CommandExecutionStatus.Success, result.ErrorCode);
    }

    private sealed record Plugins(
        AuthenticatedClusterTransport? ClusterTransport,
        ServerPluginHotReloadHost ServerPlugins,
        CompositeModuleOperationsCatalog Modules,
        PluginWindowRegistry Windows,
        SandboxPipeTransport SandboxTransport,
        SandboxPlayerTransferCommand PlayerTransfer);
}
