using static Vega.Contracts.Localization.VegaText;
using Vega.Core.Operations;
using Vega.Contracts.Commands;
using Vega.Contracts.Operations;
using Vega.Contracts.Modules;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Contracts.Sandboxes;
using Vega.Core.Bans;
using Vega.Core.Authorization;
using Vega.Core.Commands;
using Vega.Core.Commands.Administration;
using Vega.Core.Configuration;
using Vega.Core.Events;
using Vega.Core.Modules;
using Vega.Core.Scenes;
using Vega.Core.Worlds;
using Vega.Modules.Administration;
using Vega.Modules.AutoWorldCleaner;
using Vega.Modules.Chests;
using Vega.Modules.Mentions;
using Vega.Modules.Navigation;
using Vega.Modules.Restrictions;
using Vega.Modules.Pvp;
using Vega.Modules.Scenes;
using Vega.Modules.Wipe;
using Vega.Operations.Metrics;
using Vega.Regions;
using Vega.Sandboxes;
using Vega.Persistence;
using Vega.Terraria;
using Vega.Terraria.Networking;
using Vega.Terraria.Operations;
using Vega.Terraria.Players;
using Vega.Terraria.Scenes;
using Vega.Terraria.Worlds;

namespace Vega.Runtime;

internal static partial class RuntimeHost
{
    private static Admission? CreateAdmission(RuntimeResourceScope resources, Launch launch, Foundation foundation, IVegaDatabase database)
    {
        var backendLaunch = launch.BackendLaunch;
        var playerBoundary = foundation.PlayerBoundary;
        var logger = foundation.Logger;
        ConnectionWhitelist whitelist;
        try { whitelist = new ConnectionWhitelist(Path.Combine(AppContext.BaseDirectory, "data", "whitelist.json")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            logger.Log(OperationsLogLevel.Critical, "admission", ServerText("Invalid whitelist configuration; refusing to start."), ex);
            return null;
        }
        resources.Own(foundation.CommandDispatcher.Register(new WhitelistCommand(whitelist)));
        RestrictionStore restrictions;
        try { restrictions = new RestrictionStore(Path.Combine(foundation.RuntimeDataRoot, "restrictions.json"),
            TerrariaPacketSecurityLimits.ItemTypeCount, TerrariaPacketSecurityLimits.ProjectileTypeCount, TerrariaPacketSecurityLimits.TileTypeCount); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            logger.Log(OperationsLogLevel.Critical, "restrictions", ServerText("Invalid content restriction configuration; refusing to start."), ex);
            return null;
        }
        var restrictionPolicy = new ContentRestrictionPolicy(restrictions, foundation.PlayerAuthorization, playerBoundary, playerBoundary);
        playerBoundary.ConfigureContentRestrictions(restrictionPolicy);
        SandboxOptions sandboxOptions = SandboxOptionsStore.Load(
            Path.Combine(AppContext.BaseDirectory, "config", "sandboxes.json"));
        string sandboxDataRoot = Path.Combine(AppContext.BaseDirectory, "data", "sandboxes");
        string sandboxSscPath = backendLaunch.IsBackend && !string.IsNullOrWhiteSpace(backendLaunch.SscStorePath)
            ? backendLaunch.SscStorePath
            : Path.Combine(sandboxDataRoot, "ssc.json");
        ISandboxSscStore sandboxSscStore;
        try { sandboxSscStore = RuntimeSscStorage.Open(sandboxOptions, database, sandboxSscPath); }
        catch (InvalidDataException ex)
        {
            logger.Log(OperationsLogLevel.Critical, "character-persistence", ex.Message, ex);
            return null;
        }
        PrimaryCharacterPersistenceOptions primaryCharacterOptions;
        TerrariaSandboxSscCharacterAdapter sandboxCharacterAdapter;
        try
        {
            primaryCharacterOptions = PrimaryCharacterPersistenceOptions.Load(Path.Combine(AppContext.BaseDirectory, "config", "primary-character-persistence.json"));
            sandboxCharacterAdapter = new(foundation.GameThreadDispatcher, playerBoundary, primaryCharacterOptions.Starter,
                primaryCharacterOptions.KeepPlayerAppearance, allowTeams: launch.GameplayRules.PvpMode != WorldPvpMode.PvpWithNoTeam,
                isItemBanned: id => restrictions.Contains(Vega.Contracts.Items.RestrictedContentKind.Item, id));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            logger.Log(OperationsLogLevel.Critical, "character-persistence", ServerText("Primary character persistence settings are invalid."), ex);
            return null;
        }
        int primaryPort = backendLaunch.IsBackend ? backendLaunch.PrimaryPort :
            int.TryParse(launch.ServerConfiguration.Current.Values["port"].DisplayValue, out int port) ? port : 7777;
        var sandboxControl = resources.Own(backendLaunch.IsBackend
            ? null
            : new SandboxControlService(
                AppContext.BaseDirectory, sandboxOptions, logger, sscStore: sandboxSscStore, primaryPort: primaryPort));
        ISandboxDirectory sandboxDirectory = sandboxControl is null
            ? new SandboxSharedDirectory(AppContext.BaseDirectory)
            : sandboxControl;
        var transferTickets = new SandboxTransferTicketService(Path.Combine(sandboxDataRoot, "control.key"));
        var sandboxAdmissions = new SandboxTransferAdmissionService(
            Path.Combine(sandboxDataRoot, "admissions.json"),
            transferTickets,
            sandboxSscStore,
            backendLaunch.IsBackend ? backendLaunch.InstanceId : Guid.Empty,
            sandboxDirectory);
        var sandboxRouting = new SandboxRoutingService(
            sandboxDirectory,
            transferTickets,
            () => new SandboxEndpoint("127.0.0.1", SandboxControlService.ReadPrimaryPort(sandboxDataRoot, primaryPort)),
            sandboxSscStore, primaryCharacterOptions.Enabled ? SandboxSscMode.Inherit : SandboxSscMode.Disabled,
            primaryCharacterOptions.RequireLogin);
        return new(whitelist, restrictions, restrictionPolicy, sandboxDataRoot, sandboxSscStore, sandboxCharacterAdapter, primaryCharacterOptions, sandboxControl, sandboxDirectory, sandboxAdmissions, sandboxRouting)
        {
            // Backends must protect active accounts even if the operator edits modules.json
            // between launching the primary process and starting this sandbox.
            SscAccess = backendLaunch.IsBackend || primaryCharacterOptions.Enabled && foundation.PluginOptions.OfflineInventoryPlugins.Length > 0
                ? new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(sandboxSscPath))!, "ssc-active")) : null
        };
    }

    private static World? CreateWorld(RuntimeResourceScope resources, Launch launch, Foundation foundation, Admission admission)
    {
        var gameThreadDispatcher = foundation.GameThreadDispatcher;
        var runtimeWorldId = foundation.RuntimeWorldId;
        var runtimeDataRoot = foundation.RuntimeDataRoot;
        var playerBoundary = foundation.PlayerBoundary;
        var commandDispatcher = foundation.CommandDispatcher;
        var logger = foundation.Logger;
        var sceneRenderer = resources.Own(new TerrariaSceneRenderSink(
            gameThreadDispatcher,
            playerBoundary,
            logger,
            runtimeWorldId));
        var scenes = new SceneRuntime(sceneRenderer);
        var visibility = new SceneVisibilityRuntime();
        void OnSceneSessionOpened(PlayerSessionOpened opened)
        {
            scenes.OpenSession(runtimeWorldId, opened);
            visibility.OpenSession(runtimeWorldId, opened);
        }
        void OnSceneSessionClosed(PlayerSessionClosed closed)
        {
            scenes.CloseSession(runtimeWorldId, closed);
            visibility.CloseSession(runtimeWorldId, closed);
        }
        playerBoundary.Opened += OnSceneSessionOpened;
        playerBoundary.Closing += OnSceneSessionClosed;
        playerBoundary.Closed += OnSceneSessionClosed;
        sceneRenderer.Attach(scenes, playerBoundary);
        WorldMaintenanceOptions worldMaintenanceOptions = WorldMaintenanceOptionsStore.Load(
            Path.Combine(AppContext.BaseDirectory, "config", "world-maintenance.json"),
            logger);
        var worldMaintenance = resources.Own(new TerrariaWorldMaintenanceService(
            worldMaintenanceOptions,
            logger,
            gameThreadDispatcher));
        var serverControl = new TerrariaServerControl(
            worldMaintenance,
            gameThreadDispatcher,
            logger);
        var hostMetrics = new ProcessHostMetricsReader();
        var runtimeMetrics = new SampledRuntimeMetricsReader(hostMetrics);
        WorldClockOptions worldClockOptions = WorldClockOptionsStore.Load(
            Path.Combine(AppContext.BaseDirectory, "config", "world-clock.json"), logger);
        var worldClock = new MonotonicWorldClock(worldClockOptions);
        var worldEnvironment = new TerrariaWorldEnvironmentService(gameThreadDispatcher, runtimeWorldId, worldClock);
        var regionReset = new BindableWorldResetParticipant("regions");
        var worldReset = resources.Own(new WorldResetOrchestrator(
            new FileWorldResetBackend(),
            [regionReset],
            logger));
        AutoWorldCleanerOptions cleanerOptions = AutoWorldCleanerOptionsStore.Load(
            Path.Combine(AppContext.BaseDirectory, "config", "auto-world-cleaner.json"),
            logger);
        var worldEntities = new TerrariaWorldEntityMaintenance(gameThreadDispatcher, runtimeWorldId, playerBoundary);
        var worldTiles = resources.Own(new TerrariaWorldTileService(gameThreadDispatcher, runtimeWorldId, foundation.Lifecycle));
        var worldNpcs = new TerrariaWorldNpcService(gameThreadDispatcher, runtimeWorldId, playerBoundary);
        var worldEvents = new WorldGameplayEventHub();
        var packetRates = new TerrariaInboundPacketRates(worldEvents, foundation.NetworkMetrics, gameThreadDispatcher);
        var worldSchematics = new SchematicSnapshotService(runtimeWorldId, new TerrariaSchematicCapture(gameThreadDispatcher), gameThreadDispatcher,
            new TerrariaSchematicPlacement(gameThreadDispatcher, runtimeWorldId, foundation.Lifecycle).Place, WorldEditClipboardReader.Read,
            TerrariaSchematicCapture.CreateSection, worldTiles.CanEditSection);
        WorldBuildProtection buildProtection;
        try
        {
            string rulesPath = Path.Combine(AppContext.BaseDirectory, "config", "world-rules.json");
            buildProtection = admission.SandboxDirectory is SandboxSharedDirectory backend
                ? new(() => backend.ReadBuildProtection(runtimeWorldId), state => backend.WriteBuildProtection(runtimeWorldId, state),
                    runtimeWorldId, foundation.PlayerAuthorization, worldEnvironment.GetSpawnPosition)
                : new(() => File.Exists(rulesPath) ? WorldGameplayRules.Load(rulesPath, runtimeWorldId).BuildProtection ?? new() : null,
                    state => WorldGameplayRules.SavePrimaryBuildProtection(rulesPath, state),
                    runtimeWorldId, foundation.PlayerAuthorization, worldEnvironment.GetSpawnPosition);
            string legacy = Path.Combine(runtimeDataRoot, "build-protection.json");
            if (File.Exists(legacy))
            {
                if (new FileInfo(legacy).Length > 4096) throw new InvalidDataException(GetText("Build protection file is too large."));
                var previous = System.Text.Json.JsonSerializer.Deserialize<BuildProtectionState>(File.ReadAllText(legacy),
                    new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
                    ?? throw new InvalidDataException(GetText("Build protection settings are empty."));
                buildProtection.ChangeAsync(_ => previous.Validate()).AsTask().GetAwaiter().GetResult();
                File.Move(legacy, legacy + ".imported", overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        {
            logger.Log(OperationsLogLevel.Critical, "build-protection", ServerText("Build protection settings are invalid."), ex);
            return null;
        }
        resources.Own(commandDispatcher.Register(new WorldBuildProtectionCommand(buildProtection, spawn: false)));
        resources.Own(commandDispatcher.Register(new WorldBuildProtectionCommand(buildProtection, spawn: true)));
        List<(string Name, Func<CancellationToken, ValueTask<bool>> Reload)> reloaders =
            [("shared admission.Whitelist", admission.Whitelist.ReloadAsync), ("admission.Restrictions", admission.Restrictions.ReloadAsync), ("build-protection", buildProtection.ReloadAsync)];
        if (launch.GameplayRules.TownNpcs is { } settings)
        {
            var control = resources.Own(new TownNpcControl(gameThreadDispatcher, settings));
            control.Attach();
            var town = new TownNpcCommand(control, worldNpcs, runtimeWorldId,
                Path.Combine(AppContext.BaseDirectory, "config", "world-rules.json"));
            resources.Own(commandDispatcher.Register(town));
            reloaders.Add(("town-npcs", town.ReloadAsync));
        }
        var reloadConfiguration = new ReloadConfigurationCommand(launch.ServerConfiguration, runtimeWorldId,
            reloaders, worldEnvironment);
        resources.Own(commandDispatcher.Register(reloadConfiguration));
        resources.Own(commandDispatcher.Register(new ConfigurationCommand(launch.ServerConfiguration, reloadConfiguration)));
        var warpStore = new WarpStore(Path.Combine(runtimeDataRoot, "warps"));
        var navigationModule = resources.Own(new NavigationModule(commandDispatcher, playerBoundary, playerBoundary, playerBoundary,
            worldEnvironment, warpStore, worldNpcs, playerBoundary));
        navigationModule.Start();
        resources.Own(RuntimeCommandRegistration.RegisterWorld(commandDispatcher, playerBoundary, worldEnvironment,
            worldNpcs, worldEntities, gameThreadDispatcher, runtimeWorldId, runtimeDataRoot));
        var chestBackend = new TerrariaChestBackend(gameThreadDispatcher, runtimeWorldId);
        var chestService = new ChestService(
            chestBackend,
            new AsyncEventPipeline<ChestChanging>([]),
            new AsyncEventPipeline<ChestChanged>([]));
        return new(sceneRenderer, scenes, visibility, worldMaintenanceOptions, worldMaintenance, serverControl, runtimeMetrics, worldClock, worldEnvironment, regionReset, worldReset, cleanerOptions, worldEntities, worldTiles, worldNpcs, worldEvents, packetRates, worldSchematics, buildProtection, warpStore, chestService);
    }

    private static SoftRestartCoordinator? StartModules(RuntimeResourceScope resources, Launch launch, Foundation foundation, World world)
    {
        var backendLaunch = launch.BackendLaunch;
        var gameThreadDispatcher = foundation.GameThreadDispatcher;
        var playerBoundary = foundation.PlayerBoundary;
        var moduleRouter = foundation.ModuleRouter;
        var logger = foundation.Logger;
        SoftRestartOptions softRestartOptions = SoftRestartOptionsStore.Load(
            Path.Combine(AppContext.BaseDirectory, "config", "soft-restart.json"));
        RestartableModuleGraph CreateRestartableGraph(IReadOnlySet<string>? requested)
        {
            var pvp = new PvpModule(foundation.ExtensionState, playerBoundary, playerBoundary, playerBoundary);
            var cleaner = new AutoWorldCleanerModule(
                world.CleanerOptions,
                world.WorldEntities,
                foundation.Lifecycle,
                gameThreadDispatcher,
                playerBoundary,
                logger,
                worldId: foundation.RuntimeWorldId);
            var mentions = new MentionRenderer(
                (sender, permission) => sender.SessionId is { } session && foundation.PlayerAuthorization.HasPermission(sender.Id, session, permission),
                recipient => recipient.SessionId is { } session ? foundation.PlayerAuthorization.GetEffectiveGroupName(recipient.Id, session) : null,
                player => _ = playerBoundary.MentionEffectAsync(player));
            var chests = new ChestPolicyModule(
                world.ChestService,
                logger,
                Path.Combine(foundation.RuntimeDataRoot, "chest-templates.json"));
            var wipe = new WipeModule(
                world.WorldReset,
                world.ServerControl,
                world.WorldEnvironment.CaptureForResetAsync, foundation.RuntimeWorldId, playerBoundary);
            var sceneConsumers = new SceneConsumersModule(world.Scenes, world.Visibility, playerBoundary, foundation.RuntimeWorldId);
            bool wipeEnabled = !backendLaunch.IsBackend || backendLaunch.EnabledModules.Contains("Vega.Modules.Wipe") || backendLaunch.EnabledModules.Contains("Wipe");
            IVegaModule[] candidates = wipeEnabled ? [pvp, cleaner, mentions, chests, wipe, sceneConsumers] : [pvp, cleaner, mentions, chests, sceneConsumers];
            if (!wipeEnabled) wipe.Dispose();
            IVegaModule[] configured = candidates;
            if (backendLaunch.IsBackend && backendLaunch.EnabledModules.Count > 0)
            {
                var remaining = new HashSet<string>(backendLaunch.EnabledModules, StringComparer.OrdinalIgnoreCase);
                configured = candidates.Where(module =>
                {
                    string name = module.Descriptor.Name;
                    string shortName = name[(name.LastIndexOf('.') + 1)..];
                    bool selected = remaining.Remove(name);
                    return remaining.Remove(shortName) || selected;
                }).ToArray();
                if (remaining.Count != 0)
                {
                    foreach (var candidate in candidates) candidate.Dispose();
                    throw new InvalidOperationException($"Unknown built-in sandbox modules: {string.Join(", ", remaining)}");
                }
            }
            foreach (IVegaModule excluded in candidates.Except(configured)) excluded.Dispose();
            bool Enabled(IVegaModule module) => configured.Contains(module);
            var moduleCommands = new List<ICommandHandler>();
            if (Enabled(cleaner)) moduleCommands.Add(new AutoWorldCleanerCommand(cleaner));
            if (Enabled(chests)) moduleCommands.Add(new ChestPolicyCommand(chests));
            if (Enabled(wipe)) moduleCommands.Add(new WipeCommand(wipe));
            if (Enabled(sceneConsumers))
            {
                moduleCommands.Add(new SceneCommand(sceneConsumers, world.Scenes, playerBoundary));
                moduleCommands.Add(new SchematicCommand(world.WorldSchematics));
                moduleCommands.Add(new FakeProviderCommand(sceneConsumers.FakeProviders, playerBoundary, gameThreadDispatcher, personal: false));
                moduleCommands.Add(new FakeProviderCommand(sceneConsumers.FakeProviders, playerBoundary, gameThreadDispatcher, personal: true));
            }
            IReadOnlyDictionary<string, ICommandHandler> commands = moduleCommands.ToDictionary(
                static command => command.Descriptor.Name,
                StringComparer.OrdinalIgnoreCase);
            var host = new VegaModuleHost(configured);
            return new RestartableModuleGraph(
                host,
                configured.Select(static module => module.Descriptor.Name).ToArray(),
                () => moduleRouter.Activate(new RuntimeModuleGeneration(
                    Enabled(pvp) ? pvp.PacketProcessor : null,
                    Enabled(mentions) && launch.ServerConfiguration.Current.MentionsEnabled ? mentions : null,
                    Enabled(chests) ? chests : null,
                    Enabled(cleaner) ? cleaner : null,
                    commands)));
        }

        SoftRestartCoordinator? startedModules;
        try
        {
            startedModules = new SoftRestartCoordinator(softRestartOptions, CreateRestartableGraph, logger);
        }
        catch (Exception ex)
        {
            logger.Log(OperationsLogLevel.Critical, "modules", ServerText("Vega module startup failed."), ex);
            return null;
        }

        var softRestart = resources.Own(startedModules);
        moduleRouter.Attach(softRestart);
        resources.Own(moduleRouter.RegisterCommands(foundation.CommandDispatcher));
        return softRestart;
    }

    private sealed record Admission(
        ConnectionWhitelist Whitelist,
        RestrictionStore Restrictions,
        ContentRestrictionPolicy RestrictionPolicy,
        string SandboxDataRoot,
        ISandboxSscStore SandboxSscStore,
        TerrariaSandboxSscCharacterAdapter SandboxCharacterAdapter,
        PrimaryCharacterPersistenceOptions PrimaryCharacterOptions,
        SandboxControlService? SandboxControl,
        ISandboxDirectory SandboxDirectory,
        SandboxTransferAdmissionService SandboxAdmissions,
        SandboxRoutingService SandboxRouting)
    {
        public CharacterNamePolicy CharacterNames { get; } = new();
        public SscAccountAccess? SscAccess { get; init; }
    }
    private sealed record World(
        TerrariaSceneRenderSink SceneRenderer,
        SceneRuntime Scenes,
        SceneVisibilityRuntime Visibility,
        WorldMaintenanceOptions WorldMaintenanceOptions,
        TerrariaWorldMaintenanceService WorldMaintenance,
        TerrariaServerControl ServerControl,
        SampledRuntimeMetricsReader RuntimeMetrics,
        MonotonicWorldClock WorldClock,
        TerrariaWorldEnvironmentService WorldEnvironment,
        BindableWorldResetParticipant RegionReset,
        WorldResetOrchestrator WorldReset,
        AutoWorldCleanerOptions CleanerOptions,
        TerrariaWorldEntityMaintenance WorldEntities,
        TerrariaWorldTileService WorldTiles,
        TerrariaWorldNpcService WorldNpcs,
        WorldGameplayEventHub WorldEvents,
        TerrariaInboundPacketRates PacketRates,
        SchematicSnapshotService WorldSchematics,
        WorldBuildProtection BuildProtection,
        WarpStore WarpStore,
        ChestService ChestService);
}
