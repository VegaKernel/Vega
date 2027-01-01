using static Vega.Contracts.Localization.VegaText;
using Vega.Core.Operations;
using Vega.Core.Commands.Administration;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Operations;
using Vega.Contracts.Events;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Core.Commands.Players;
using Vega.Core.Commands.System;
using Vega.Core.Authorization;
using Vega.Core.Configuration;
using Vega.Core.Localization;
using Vega.Core.Events;
using Vega.Core.Extensions;
using Vega.Core.Modules;
using Vega.Core.Updates;
using Vega.Core.Worlds;
using Vega.Operations;
using Vega.Operations.Logging;
using Vega.Operations.Metrics;
using Vega.Sandboxes;
using Vega.Sandboxes.Transport;
using Vega.TerminalUI;
using Vega.Terraria;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Vega.Terraria.Operations;
using Vega.Terraria.Threading;
using Vega.Terraria.Worlds;
using static Vega.Runtime.RuntimeCompositionSupport;

namespace Vega.Runtime;

internal static partial class RuntimeHost
{
    internal static int Run(string[] args, long processStartedAt)
    {
        using var resources = new RuntimeResourceScope();
        string configPath = Path.Combine(AppContext.BaseDirectory, "config", "server.json");
        var localization = new LocalizationService(VegaServerConfigurationStore.ReadMessageCulture(configPath));
        RegisterBuiltInCatalogs(localization, resources);
        using var serverLanguage = Use(localization, localization.ServerCulture);

        if (File.Exists("TerrariaServer.exe"))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine(ServerText("A TerrariaServer.exe file was found in the current working directory."));
            Console.Error.WriteLine(ServerText("Vega must run from its own server directory, not from a Terraria client or legacy server installation."));
            Console.ResetColor();
            return 1;
        }
        if (args.FirstOrDefault() == "--vega-generate-wipe") return TerrariaSchematicTemplateHost.GenerateWipe(args);
        if (OfflineMigrationCommands.TryRun(args, AppContext.BaseDirectory) is { } migrationExitCode) return migrationExitCode;
        if (OfflineSchematicTemplateCommand.TryRun(args) is { } schematicExitCode) return schematicExitCode;
        if (ReadLaunch(args) is not { } launch) return 2;
        SandboxParentLifetime? parentLifetime = null;
        if (launch.BackendLaunch.IsBackend)
        {
            try
            {
                parentLifetime = resources.Own(SandboxParentLifetime.ConnectAsync(launch.BackendLaunch).GetAwaiter().GetResult());
                launch = launch with { BackendLaunch = parentLifetime.Launch };
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or UnauthorizedAccessException)
            { Console.Error.WriteLine(ex.Message); return 2; }
        }

        string[] serverArgs = launch.WorldImageOptions.ServerArguments.ToArray();
        TerrariaServerHost.PrepareSavePath(serverArgs);
        if (!PrepareNativeTileStorage()) return 2;
        if (!PrepareWorld(launch)) return 2;

        // Every successfully created resource is released in the original reverse construction order.
        var foundation = CreateFoundation(resources, launch, processStartedAt, localization);
        if (CreateDatabase(foundation) is not { } database) return 1;
        if (CreateAdmission(resources, launch, foundation, database) is not { } admission) return 2;
        if (CreateWorld(resources, launch, foundation, admission) is not { } world) return 2;
        parentLifetime?.Bind(world.ServerControl);
        if (StartModules(resources, launch, foundation, world) is not { } softRestart) return 1;
        if (CreateIdentity(resources, launch, foundation, world, database) is not { } identity) return 1;
        if (CreateCharacters(resources, launch, foundation, admission, world, identity) is not { } characters) return 2;
        var packetPolicies = CreatePacketPolicies(resources, foundation, admission, world, identity, characters);
        var networkOptions = ServerNetworkOptions.Load(Path.Combine(AppContext.BaseDirectory, "config", "network.json"), foundation.Logger);
        var worldAdmission = new WorldBanAdmission(admission.Whitelist, identity.BanService, identity.AccountSessions, admission.CharacterNames);
        LocalPlayerSessionTransfers? localTransfers = (launch.BackendLaunch.IsBackend || !characters.PrimaryCharacterOptions.Enabled || characters.AuthoritativeCharacters) &&
            (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            ? resources.Own(new LocalPlayerSessionTransfers(AppContext.BaseDirectory, launch.BackendLaunch, admission.SandboxDirectory,
                foundation.GameThreadDispatcher, new NativeLocalSessionHandoff(foundation.GameThreadDispatcher, foundation.PlayerBoundary,
                    foundation.ConnectionMetadata, identity.AccountSessions, admission.SandboxCharacterAdapter),
                admission.SandboxAdmissions, characters.SandboxSscSessions, characters.AuthoritativeCharacters,
                !launch.BackendLaunch.IsBackend && characters.PrimaryCharacterOptions.RequireLogin, foundation.Lifecycle,
                worldAdmission.EvaluateAsync, foundation.Logger)) : null;
        var nativeNetwork = new TerrariaServerHostServices.NetworkServices(
            foundation.ConnectionMetadata, packetPolicies.PlayerPacketPolicies, foundation.NetworkMetrics,
            foundation.SecuritySignals, world.PacketRates, networkOptions, worldAdmission.EvaluateAsync,
            admission.SandboxControl is { } supervisor ? supervisor.PublishPrimaryPort : null,
            identity.AccountSessions.CanUseReservedSlotAsync) { LocalHandoff = localTransfers?.Native };
        identity = identity with { UserCommands = RegisterAdministration(resources, foundation, admission, world, identity) };
        if (CreateOperations(resources, launch, foundation, admission, world, identity) is not { } operations) return 2;
        if (StartPlugins(resources, launch, foundation, world, identity, characters, operations, admission, softRestart, localTransfers) is not { } plugins) return 2;
        StartDashboard(resources, launch, foundation, admission, world, identity, operations, plugins, characters.WorldBots);
        if (!launch.BackendLaunch.IsBackend && !Console.IsOutputRedirected)
            resources.Own(new ServerConsoleTitle(foundation.OperationsState, foundation.PlayerBoundary));
        return RunNative(launch, foundation, admission, world, identity, characters, packetPolicies, operations, serverArgs, nativeNetwork);
    }

    private static Launch? ReadLaunch(string[] args)
    {
        SandboxBackendLaunchOptions backendLaunch;
        try
        {
            backendLaunch = SandboxBackendLaunchOptions.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return null;
        }

        VegaServerConfigurationState serverConfiguration;
        WorldGameplayRules rules;
        try
        {
            serverConfiguration = new VegaServerConfigurationState(
                Path.Combine(AppContext.BaseDirectory, "config", "server.json"),
                backendLaunch.ServerArguments);
            rules = WorldGameplayRules.Load(Path.Combine(AppContext.BaseDirectory, "config", "world-rules.json"),
                backendLaunch.IsBackend ? backendLaunch.WorldId : WorldId.Primary);
        }
        catch (Exception ex) when (
            ex is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Console.Error.WriteLine(ex.Message);
            return null;
        }

        OperationsUiOptions uiOptions;
        try
        {
            uiOptions = OperationsUiModeParser.Parse(serverConfiguration.Current.Arguments);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return null;
        }

        WorldImageOptions worldImageOptions;
        try
        {
            worldImageOptions = WorldImageOptionsParser.Parse(uiOptions.ServerArguments);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return null;
        }
        return new(backendLaunch, serverConfiguration, uiOptions, worldImageOptions, rules);
    }

    private static bool PrepareNativeTileStorage()
    {
        try
        {
            // The native runtime owns the one canonical TileMap.
            var canonical = global::Terraria.Main.tile;
            Console.WriteLine(ServerText($"Vega native SoA tile storage: {canonical.Width}x{canonical.Height}."));
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or TypeInitializationException)
        {
            Console.Error.WriteLine(ServerText($"Native SoA tile storage initialization failed: {ex.Message}"));
            return false;
        }
    }

    private static bool PrepareWorld(Launch launch)
    {
        string configuredWorldPath = launch.ServerConfiguration.Current.Values["world"].DisplayValue;
        if (!configuredWorldPath.StartsWith('<'))
        {
            try
            {
                string? resetBackup = FileWorldResetBackend.ApplyPending(configuredWorldPath);
                if (resetBackup is not null)
                {
                    Console.WriteLine(ServerText($"Applied pending world reset; previous world: {resetBackup}"));
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ServerText($"Pending world reset could not be applied: {ex.Message}"));
                return false;
            }
        }
        return true;
    }

    private static Foundation CreateFoundation(RuntimeResourceScope resources, Launch launch, long processStartedAt, LocalizationService localization)
    {
        var backendLaunch = launch.BackendLaunch;

        // Explicit composition root: no assembly scanning or reflection-based handler discovery.
        IEventPipeline<WorldHardmodeStarting> hardmodeStarting = new EventPipeline<WorldHardmodeStarting>(
            Array.Empty<IEventHandler<WorldHardmodeStarting>>(),
            Array.Empty<IEventMonitor<WorldHardmodeStarting>>());

        var gameThreadDispatcher = resources.Own(new TerrariaRuntimeGameThreadDispatcher());
        WorldId runtimeWorldId = backendLaunch.IsBackend ? backendLaunch.WorldId : WorldId.Primary;
        string runtimeDataRoot = backendLaunch.IsBackend
            ? Path.Combine(AppContext.BaseDirectory, "data", "sandboxes", "instances", runtimeWorldId.Value, "runtime", "data")
            : Path.Combine(AppContext.BaseDirectory, "data");
        var connectionMetadata = new TerrariaConnectionMetadataRegistry();
        var playerBoundary = resources.Own(new TerrariaPlayerBoundary(gameThreadDispatcher, connectionMetadata, runtimeWorldId));
        var playerAuthorization = resources.Own(new PlayerSessionAuthorizationService(playerBoundary));
        var updateChecker = resources.Own(new GitHubReleaseUpdateChecker());
        var extensionState = resources.Own(new ExtensionStateStore());
        var operationsState = resources.Own(new TerrariaOperationsState());
        operationsState.LowTickRate += tps =>
        {
            foreach (var player in playerBoundary.SnapshotOnlinePlayers())
                if (playerAuthorization.HasPermission(player.Id, "tickrate.admin"))
                    _ = playerBoundary.SendChatMessageAsync(player, ForPlayer(player.Id, $"[WARNING] Low TPS detected: {tps:F2}"), ChatColor.ForSeverity(MessageSeverity.Warning));
        };
        var moduleRouter = new RuntimeModuleGenerationRouter();
        ICommandHandler[] commandHandlers =
        [
            new ServerInfoCommand(new ProcessHostMetricsReader()),
            new TickRateCommand(operationsState, operationsState.RequestTickRateReset, operationsState.ToggleTickRateAlerts),
            new CheckUpdatesCommand(updateChecker),
            new KickCommand(playerBoundary, playerBoundary, playerAuthorization)
        ];
        var lifecycle = new RuntimeLifecycleTracker(processStartedAt);
        var networkMetrics = new NetworkMetricsCounter();
        var securitySignals = new BoundedSecuritySignalStore();
        var logStore = new BoundedOperationsLogStore();
        var liveLogs = new LiveLogFeed(playerBoundary, playerBoundary, playerAuthorization, gameThreadDispatcher);
        playerBoundary.EnteredWorld += liveLogs.OnJoined;
        FileOperationsLogSink? fileSink = TryCreateFileSink(backendLaunch);
        var sinks = new List<IOperationsLogSink> { logStore, liveLogs };
        if (launch.UiOptions.EffectiveMode == OperationsUiMode.Plain)
        {
            sinks.Add(new ConsoleOperationsLogSink());
        }

        if (fileSink is not null)
        {
            sinks.Add(fileSink);
            // Keep client addresses out of the general feed, REST and plugin log snapshots.
            playerBoundary.EnteredWorld += player =>
            {
                BanCommand.TryGetIpAddress(player.Connection?.EffectiveEndpoint ?? player.RemoteEndpoint, out var ip);
                var group = playerAuthorization.GetEffectiveGroupName(player.Id, player.SessionId) ?? "guest";
                fileSink.Emit(new(0, DateTimeOffset.UtcNow, OperationsLogLevel.Information, "join",
                    $"{player.Name} [{player.Id.Slot}] ({ip ?? "?"}) [{group}] ({playerBoundary.SnapshotOnlinePlayers().Count}/{(global::Terraria.Main.maxNetPlayers)})"));
            };
            playerBoundary.Closed += player => fileSink.Emit(new(0, player.Timestamp, OperationsLogLevel.Information,
                "leave", $"{player.PlayerName} [{player.PlayerId.Slot}]"));
        }

        resources.Own(fileSink);
        var logger = new StructuredOperationsLogger(sinks);
        var commandDispatcher = new CommandDispatcher(commandHandlers, logger);
        resources.Own(commandDispatcher.RegisterBatch([new SuperUserCommand(playerAuthorization), new SuperUserDoCommand(commandDispatcher)]));
        resources.Own(RuntimeCommandRegistration.RegisterPlayer(commandDispatcher, playerBoundary, runtimeDataRoot));
        resources.Own(commandDispatcher.Register(new DisplayLogsCommand(logStore, liveLogs)));
        var startupProgress = resources.Own(new TerrariaStartupProgress(logger));
        startupProgress.ObserveConsole(useTerminalEncoding: launch.UiOptions.EffectiveMode == OperationsUiMode.Terminal);
        return new(localization, hardmodeStarting, gameThreadDispatcher, runtimeWorldId, runtimeDataRoot, connectionMetadata, playerBoundary, playerAuthorization, extensionState, operationsState, moduleRouter, commandDispatcher, lifecycle, networkMetrics, securitySignals, logStore, startupProgress, logger)
        {
            PluginOptions = ServerPluginHotReloadOptionsStore.Load(Path.Combine(AppContext.BaseDirectory, "config", "modules.json"), logger)
        };
    }

    private static int RunNative(Launch launch, Foundation foundation, Admission admission, World world, Identity identity, Characters characters, PacketPolicies packetPolicies, Operations operations, string[] serverArgs, TerrariaServerHostServices.NetworkServices nativeNetwork)
    {
        var primaryCharacterOptions = characters.PrimaryCharacterOptions;
        var authoritativeCharacters = characters.AuthoritativeCharacters;
        var services = new TerrariaServerHostServices(
            Runtime: new(foundation.Lifecycle, foundation.GameThreadDispatcher, foundation.OperationsState,
                [identity.Database, identity.AccountSessions], foundation.Logger),
            World: new(foundation.RuntimeWorldId, foundation.HardmodeStarting, operations.WorldImages,
                world.WorldMaintenance, world.WorldClock, foundation.ModuleRouter, packetPolicies.CanUseNearbyChest, world.WorldEvents, launch.ServerConfiguration.Current.SpawnDefaults,
                launch.ServerConfiguration.Current.DisableHardmode, launch.GameplayRules, path => FileWorldResetBackend.ApplyPending(path))
            { CanChangeTerrain = packetPolicies.CanChangeTerrain, Generation = launch.BackendLaunch.Generation, GeneratedWorldName = launch.BackendLaunch.GeneratedWorldName },
            Network: nativeNetwork,
            Players: new(foundation.PlayerBoundary, foundation.PlayerAuthorization, identity.AccountSessions),
            Commands: new(foundation.CommandDispatcher, identity.Chat, foundation.Localization, foundation.Localization),
            Scenes: new(world.Scenes, world.Visibility, world.SceneRenderer),
            Characters: new(
                Authoritative: authoritativeCharacters,
                GameplayReadiness: authoritativeCharacters ? characters.SandboxSscSessions.IsCharacterReady
                    : !launch.BackendLaunch.IsBackend && primaryCharacterOptions.GameplayGateEnabled
                        ? player => characters.SandboxSscSessions.IsGameplayAllowed(player, primaryCharacterOptions.EffectiveRequireCharacterReady)
                        : null,
                EarlyJoin: authoritativeCharacters || !launch.BackendLaunch.IsBackend
                    ? admission.SandboxCharacterAdapter : null,
                JoinInventoryPolicy: packetPolicies.InventoryPolicy,
                HoldGuestsAtSpawn: !launch.BackendLaunch.IsBackend && primaryCharacterOptions.HoldGuestsAtSpawn,
                GuestAccounts: identity.Database.Accounts));
        return TerrariaServerHost.Run(serverArgs, services);
    }

    private sealed record Launch(
        SandboxBackendLaunchOptions BackendLaunch,
        VegaServerConfigurationState ServerConfiguration,
        OperationsUiOptions UiOptions,
        WorldImageOptions WorldImageOptions,
        WorldGameplayRules GameplayRules);
    private sealed record Foundation(
        LocalizationService Localization,
        IEventPipeline<WorldHardmodeStarting> HardmodeStarting,
        TerrariaRuntimeGameThreadDispatcher GameThreadDispatcher,
        WorldId RuntimeWorldId,
        string RuntimeDataRoot,
        TerrariaConnectionMetadataRegistry ConnectionMetadata,
        TerrariaPlayerBoundary PlayerBoundary,
        PlayerSessionAuthorizationService PlayerAuthorization,
        ExtensionStateStore ExtensionState,
        TerrariaOperationsState OperationsState,
        RuntimeModuleGenerationRouter ModuleRouter,
        CommandDispatcher CommandDispatcher,
        RuntimeLifecycleTracker Lifecycle,
        NetworkMetricsCounter NetworkMetrics,
        BoundedSecuritySignalStore SecuritySignals,
        BoundedOperationsLogStore LogStore,
        TerrariaStartupProgress StartupProgress,
        StructuredOperationsLogger Logger)
    {
        public required ServerPluginHotReloadOptions PluginOptions { get; init; }
    }
}
