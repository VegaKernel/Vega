using Vega.Contracts.Scenes;
using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Sandboxes;
using Multiplicity.Packets.Views;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Items;
using Vega.Contracts.Messaging;
using Vega.Contracts.Networking;
using Vega.Contracts.Worlds;
using Vega.Core.Authorization;
using Vega.Core.Bans;
using Vega.Core.Commands;
using Vega.Core.Commands.Administration;
using Vega.Core.Commands.Players;
using Vega.Core.Messaging;
using Vega.Core.Modules;
using Vega.Core.Networking;
using Vega.Core.Players;
using Vega.Modules.Administration;
using Vega.Modules.Navigation;
using Vega.Modules.Restrictions;
using Vega.Persistence;
using Vega.Regions;
using Vega.Contracts.Regions;
using Vega.Sandboxes;
using Vega.Sandboxes.Transport;
using Vega.Terraria.Networking;
using Vega.Terraria.Players;
using Vega.Terraria.Worlds;

namespace Vega.Runtime;

internal static partial class RuntimeHost
{
    private static IVegaDatabase? CreateDatabase(Foundation foundation)
    {
        try
        {
            VegaDatabaseOptions databaseOptions = VegaDatabaseOptionsStore.Load(
                Path.Combine(AppContext.BaseDirectory, "config", "database.json"));
            return VegaDatabaseFactory.Create(databaseOptions, AppContext.BaseDirectory);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            foundation.Logger.Log(
                OperationsLogLevel.Critical,
                "persistence",
                ServerText("Vega database configuration is invalid."),
                ex);
            return null;
        }
    }

    private static Identity? CreateIdentity(RuntimeResourceScope resources, Launch launch, Foundation foundation, World world, IVegaDatabase database)
    {
        var playerBoundary = foundation.PlayerBoundary;
        var commandDispatcher = foundation.CommandDispatcher;
        var worldEnvironment = world.WorldEnvironment;
        world.RegionReset.Bind(new RegionWorldResetParticipant(database.Regions));
        resources.Own(database.StartAuthorizationRefresh());
        resources.Own(database.StartRegionRefresh(foundation.RuntimeWorldId));
        AuthenticationOptions authentication;
        try { authentication = AuthenticationOptions.Load(Path.Combine(AppContext.BaseDirectory, "config", "authentication.json")); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            foundation.Logger.Log(OperationsLogLevel.Critical, "authentication", ex.Message, ex);
            return null;
        }
        var banService = new GlobalBanService(database.GlobalBans);
        var accountSessions = resources.Own(new PlayerAccountSessionService(
            database.Accounts,
            database.Authorization,
            foundation.PlayerAuthorization,
            foundation.Localization,
            playerBoundary,
            banService,
            database.RoleLeases, launch.ServerConfiguration.Current.UuidLoginEnabled && !launch.BackendLaunch.IsBackend, authentication));
        accountSessions.BindingEstablished += binding =>
        {
            if (playerBoundary.TryGet(binding.PlayerId, out var player) && player?.SessionId == binding.SessionId &&
                accountSessions.TryGetAccount(binding.PlayerId, out var account) && account?.Id == binding.AccountId &&
                accountSessions.TryGetBinding(player, out var current) && current == binding)
                foundation.Logger.Log(OperationsLogLevel.Information, "login",
                    $"{player.Name} [{player.Id.Slot}] → {account.DisplayName} [{account.GroupName}]");
        };
        var playtime = resources.Own(new PlayerPlaytimeService(playerBoundary, playerBoundary, playerBoundary,
            accountSessions, database.Playtime, foundation.RuntimeWorldId, foundation.Logger));
        resources.Own(commandDispatcher.Register(new HomeCommand(HomeCommandAction.Set,
            playerBoundary, playerBoundary, worldEnvironment, accountSessions, database.Authorization, database.Homes)));
        resources.Own(commandDispatcher.Register(new HomeCommand(HomeCommandAction.Delete,
            playerBoundary, playerBoundary, worldEnvironment, accountSessions, database.Authorization, database.Homes)));
        resources.Own(commandDispatcher.Register(new HomeCommand(HomeCommandAction.Teleport,
            playerBoundary, playerBoundary, worldEnvironment, accountSessions, database.Authorization, database.Homes)));
        resources.Own(commandDispatcher.Register(new PlaytimeCommand(playerBoundary, playtime)));
        resources.Own(commandDispatcher.Register(new RocketCommand(playerBoundary,
            (player, token) => playerBoundary.RocketAsync(player, accountSessions, token))));
        resources.Own(commandDispatcher.Register(
            new RegisterAccountCommand(accountSessions, authentication.AllowRegisterAnyUsername)));
        resources.Own(commandDispatcher.Register(
            new LoginAccountCommand(accountSessions, authentication.AllowLoginAnyUsername)));
        resources.Own(commandDispatcher.Register(
            new LogoutAccountCommand(accountSessions)));
        resources.Own(commandDispatcher.Register(
            new PasswordAccountCommand(accountSessions)));
        resources.Own(commandDispatcher.Register(
            new LanguageCommand(foundation.Localization, accountSessions)));
        var geoDirectory = Path.Combine(AppContext.BaseDirectory, "config", "GeoIP");
        Vega.Core.GeoIP.MmdbIpMetadataProvider? geoIp = null;
        try
        {
            geoIp = resources.Own(new Vega.Core.GeoIP.MmdbIpMetadataProvider(
                Path.Combine(geoDirectory, "GeoLite2-Country.mmdb"), Path.Combine(geoDirectory, "GeoLite2-ASN.mmdb")));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or MaxMind.Db.InvalidDatabaseException)
        {
            foundation.Logger.Log(OperationsLogLevel.Warning, "geoip", ServerText("Could not open the configured GeoIP databases."), ex);
        }
        var userInfo = new UserInfoCommand(playerBoundary, accountSessions, database.RoleLeases, geoIp);
        resources.Own(commandDispatcher.Register(userInfo));
        var chat = new ChatPipeline(
            logger: foundation.Logger,
            moderation: [new MuteChatModerationRule(accountSessions, database.Mutes)],
            decorateAccepted: foundation.ModuleRouter,
            chatFormat: launch.ServerConfiguration.Current.ChatFormat,
            group: player => player.SessionId is { } session ? foundation.PlayerAuthorization.GetChatGroup(player.Id, session) : null)
            { Rooms = world.Visibility };
        resources.Own(new PlayerChatCommands(commandDispatcher, playerBoundary, playerBoundary, playerBoundary, chat, static team =>
        {
            var colors = global::Terraria.Main.teamColor;
            if ((uint)team >= colors.Length) return null;
            var color = colors[team];
            return new(color.R, color.G, color.B);
        }));

        return new(database, banService, accountSessions, playtime, chat, userInfo, geoIp);
    }

    private static Characters? CreateCharacters(RuntimeResourceScope resources, Launch launch, Foundation foundation, Admission admission, World world, Identity identity)
    {
        var backendLaunch = launch.BackendLaunch;
        var runtimeWorldId = foundation.RuntimeWorldId;
        var playerBoundary = foundation.PlayerBoundary;
        var commandDispatcher = foundation.CommandDispatcher;
        var logger = foundation.Logger;
        GameplayEnforcementOptions gameplayOptions;
        try { gameplayOptions = GameplayEnforcementOptionsStore.Load(Path.Combine(AppContext.BaseDirectory, "config", "security.json"), logger); }
        catch (InvalidDataException ex)
        {
            logger.Log(OperationsLogLevel.Critical, "gameplay-enforcement", ex.Message, ex);
            return null;
        }
        try
        {
            foundation.ConnectionMetadata.ConfigureDimensions(gameplayOptions.DimensionsTrustedProxies);
            foundation.ConnectionMetadata.ConfigureSandboxAdmission(
                admission.SandboxAdmissions,
                runtimeWorldId,
                backendLaunch.IsBackend);
        }
        catch (InvalidDataException ex)
        {
            logger.Log(OperationsLogLevel.Critical, "connection-metadata", ServerText("Dimensions trust configuration is invalid."), ex);
            return null;
        }
        var primaryCharacterOptions = admission.PrimaryCharacterOptions;
        bool authoritativeCharacters = backendLaunch.IsBackend
            ? backendLaunch.SscMode != SandboxSscMode.Disabled : primaryCharacterOptions.Authoritative;
        if (!backendLaunch.IsBackend && primaryCharacterOptions.Enabled && File.Exists(Path.Combine(foundation.RuntimeDataRoot, "primary-characters.json")))
        {
            logger.Log(OperationsLogLevel.Critical, "character-persistence",
                ServerText("A pre-release primary-characters.json exists. The release uses only the shared SSC store. Preserve the old file and export it with the matching development version if its data is needed."));
            return null;
        }
        var sandboxSscSessions = resources.Own(new SandboxSscSessionCoordinator(
            playerBoundary,
            playerBoundary,
            identity.AccountSessions,
            playerBoundary,
            admission.SandboxSscStore,
            admission.SandboxCharacterAdapter,
            runtimeWorldId,
            backendLaunch.IsBackend ? backendLaunch.SscMode : primaryCharacterOptions.Enabled ? SandboxSscMode.Inherit : SandboxSscMode.Disabled,
            logger,
            primaryCharacterStore: !backendLaunch.IsBackend && primaryCharacterOptions.Enabled ? admission.SandboxSscStore : null,
            accountAccess: admission.SscAccess, admissions: admission.SandboxAdmissions));
        var inventoryService = new TerrariaPlayerInventoryService(foundation.GameThreadDispatcher, playerBoundary,
            identity.AccountSessions, authoritativeCharacters ? sandboxSscSessions.IsCharacterReady : null);
        resources.Own(commandDispatcher.Register(new InventoryCommand(playerBoundary, inventoryService)));
        var npcAccountStore = new FileNpcAccountStore(Path.Combine(foundation.RuntimeDataRoot, "npc-account-progress"));
        var npcEconomy = new PluginNpcEconomyRegistry(npcAccountStore);
        var worldNpcActors = resources.Own(new TerrariaNpcActorService(foundation.GameThreadDispatcher, runtimeWorldId, playerBoundary, world.WorldEvents, logger,
            identity.AccountSessions, npcAccountStore, npcEconomy, authoritativeCharacters ? sandboxSscSessions.IsCharacterReady : null,
            sandboxSscSessions.CheckpointActorTransactionAsync));
        var worldBots = resources.Own(new TerrariaBotService(foundation.GameThreadDispatcher, runtimeWorldId, playerBoundary, logger, admission.Restrictions.Contains, (x, y) =>
            {
                var protection = world.BuildProtection.Current;
                if (protection.GlobalDisabled || protection.SpawnProtected &&
                    Math.Abs(x - global::Terraria.Main.spawnTileX) <= protection.SpawnRadius &&
                    Math.Abs(y - global::Terraria.Main.spawnTileY) <= protection.SpawnRadius) return false;
                return identity.Database.Regions.TrySnapshotRegions(runtimeWorldId, out var regions) &&
                    RegionSnapshot.TopAt(regions, x, y) is null;
            }, admission.RestrictionPolicy));
        resources.Own(commandDispatcher.Register(new SaveSscCommand(sandboxSscSessions)));
        resources.Own(commandDispatcher.Register(new OverrideSscCommand(sandboxSscSessions, playerBoundary)));
        resources.Own(commandDispatcher.Register(new UploadSscCommand(sandboxSscSessions, playerBoundary)));
        resources.Own(commandDispatcher.Register(new LoadSscCommand(sandboxSscSessions, playerBoundary)));

        return new(gameplayOptions, primaryCharacterOptions, authoritativeCharacters, sandboxSscSessions, inventoryService, npcEconomy, worldNpcActors, worldBots);
    }

    private static PacketPolicies CreatePacketPolicies(RuntimeResourceScope resources, Foundation foundation, Admission admission, World world, Identity identity, Characters characters)
    {
        var runtimeWorldId = foundation.RuntimeWorldId;
        var playerBoundary = foundation.PlayerBoundary;
        var packetRateLimits = resources.Own(new PacketRateLimitPolicy(playerBoundary, characters.GameplayOptions.ActionLimits));
        var inventoryPolicy = new PlayerInventorySanityPolicy(
            static () => TerrariaPacketSecurityLimits.CharacterSlotCount,
            static () => TerrariaPacketSecurityLimits.LoadoutCount,
            TerrariaPacketSecurityLimits.ItemTypeCount,
            TerrariaPacketSecurityLimits.PrefixCount,
            TerrariaPacketSecurityLimits.MaximumItemStack);
        var regionCommand = new RegionCommand(identity.Database.Regions, playerBoundary, playerBoundary, identity.Database.Accounts,
            identity.Database.Authorization, world.WorldEnvironment, identity.AccountSessions, world.SceneRenderer.ShowRegionBoundaryAsync, foundation.CommandDispatcher, world.WorldEvents);
        resources.Own(foundation.CommandDispatcher.Register(regionCommand));
        var intents = new PlayerGameplayIntentPolicy(playerBoundary, playerBoundary, world.WorldEvents, foundation.GameThreadDispatcher, runtimeWorldId,
            player => playerBoundary.TryGetSessionPlayer(player, out var native)
                ? new CurrentPlayerIntentState(new PlayerPosition(native.position.X, native.position.Y), native.hostile, native.team,
                    native.maxMinions, native.maxTurrets) : null,
            foundation.Logger, projectileDefaults: TerrariaWorldEntityMaintenance.ProjectileDefaults);
        var mutations = new WorldMutationSanityPolicy(
            static () => TerrariaPacketSecurityLimits.WorldWidth,
            static () => TerrariaPacketSecurityLimits.WorldHeight,
            static () => TerrariaPacketSecurityLimits.ChestCount,
            static () => TerrariaPacketSecurityLimits.QuickStackSlotCount,
            TerrariaPacketSecurityLimits.TileTypeCount,
            TerrariaPacketSecurityLimits.WallTypeCount,
            TerrariaPacketSecurityLimits.ItemTypeCount,
            TerrariaPacketSecurityLimits.PrefixCount,
            TerrariaPacketSecurityLimits.PaintColorCount,
            playerBoundary.CanInsertAnchorItem);
        var regionPolicy = new RegionBuildAuthorizationPolicy(identity.Database.Regions, playerBoundary, foundation.PlayerAuthorization,
            identity.AccountSessions, playerBoundary, world.BuildProtection, regionCommand, (player, first, last, message) =>
            {
                playerBoundary.CorrectBuildInteraction(player, first, last);
                if (message is not null)
                    _ = playerBoundary.SendChatMessageAsync(player, foundation.Localization.Format(message, foundation.Localization.Resolve($"player:{player.Id.Slot}")), ChatColor.ForSeverity(message.Severity));
            }, intents);
        var gameplayEnforcement = resources.Own(new GameplayEnforcementPolicy(
            characters.GameplayOptions,
            foundation.PlayerAuthorization,
            playerBoundary,
            playerBoundary, TerrariaPacketSecurityLimits.IsDead,
            context => regionPolicy.ObserveDistantClick(context, mutations)));
        world.WorldTiles.ConfigureSectionEditing((editor, bounds) =>
            playerBoundary.TryGetSessionPlayer(editor, out _) && world.Visibility.CanAccessArea(runtimeWorldId, editor.Id, bounds) &&
            regionPolicy.CanEditSection(editor, bounds), world.WorldEvents);
        bool CanUseNearbyChest(PlayerSnapshot player, WorldTilePosition origin, string action) =>
            world.Visibility.CanAccessArea(runtimeWorldId, player.Id, new(origin.X, origin.Y, 1, 1)) &&
            !world.Scenes.IsManagedChestSlot(runtimeWorldId, player.Id) &&
            !world.Scenes.TryResolveTile(runtimeWorldId, player.Id, origin.X, origin.Y, out _, out _) &&
            regionPolicy.CanUseChest(player, origin) && intents.AllowsNearbyChest(player, origin, action);

        var playerPacketPolicies = new PacketProcessorPipeline<PacketView>(
        [
            packetRateLimits,
            inventoryPolicy,
            new PlayerCharacterSyncPolicy(static () => TerrariaPacketSecurityLimits.BuffSlotCount, TerrariaPacketSecurityLimits.BuffTypeCount),
            gameplayEnforcement,
            new NpcSummonPolicy(foundation.PlayerAuthorization),
            new SceneManagedChestGuiPolicy(world.Scenes, runtimeWorldId, playerBoundary),
            new ChestInteractionAuthorityPolicy(playerBoundary, world.Visibility, runtimeWorldId),
            new TileEntityInteractionAuthorityPolicy(playerBoundary),
            new SceneInteractionAuthorityPolicy(world.Scenes, runtimeWorldId, playerBoundary, world.Visibility),
            new SceneEntityInteractionAuthorityPolicy(world.Visibility, runtimeWorldId, playerBoundary),
            mutations,
            regionPolicy,
            new NpcCoinPickupAuthorityPolicy(),
            new WorldItemSyncSanityPolicy(
                TerrariaPacketSecurityLimits.ItemTypeCount,
                TerrariaPacketSecurityLimits.PrefixCount),
            new ProjectileSpawnSanityPolicy(
                TerrariaPacketSecurityLimits.ProjectileCount,
                TerrariaPacketSecurityLimits.ProjectileTypeCount),
            new PlayerDeathDamageAuthorityPolicy(),
            new PlayerStateSanityPolicy(
                static () => TerrariaPacketSecurityLimits.WorldWidth,
                static () => TerrariaPacketSecurityLimits.WorldHeight,
                static () => TerrariaPacketSecurityLimits.InventorySlotCount),
            new PlayerPacketOwnershipPolicy(),
            admission.RestrictionPolicy,
            foundation.ModuleRouter,
            intents
        ]);
        bool CanChangeTerrain(PlayerSnapshot? owner, SceneBounds area)
        {
            if (owner is not null)
            {
                if (!playerBoundary.TryGetSessionPlayer(owner, out _) ||
                    !world.Visibility.CanAccessArea(runtimeWorldId, owner.Id, area)) return false;
            }
            else if (world.Visibility.HasArenas)
            {
                for (int y = area.Y; y < area.Bottom; y++)
                for (int x = area.X; x < area.Right; x++)
                    if (world.Visibility.GetArenaAt(runtimeWorldId, x, y) != default) return false;
            }
            return regionPolicy.CanEditTerrain(runtimeWorldId, owner, area);
        }
        return new(inventoryPolicy, playerPacketPolicies, CanUseNearbyChest, CanChangeTerrain);
    }

    private static SandboxPlayerTransferCommand RegisterSandboxCommands(RuntimeResourceScope resources, Foundation foundation, Admission admission, Identity identity,
        LocalPlayerSessionTransfers? localTransfers, SandboxPipeTransport transport)
    {
        resources.Own(admission.SandboxControl is null
            ? null
            : foundation.CommandDispatcher.Register(new SandboxCommand(admission.SandboxControl, admission.SandboxRouting, foundation.Logger)));
        var transfer = new SandboxPlayerTransferCommand(
            admission.SandboxDirectory,
            admission.SandboxRouting,
            new TerrariaSandboxPlayerTransfer(
                foundation.GameThreadDispatcher,
                foundation.ConnectionMetadata,
                admission.SandboxAdmissions,
                admission.SandboxSscStore,
                admission.SandboxCharacterAdapter,
                foundation.PlayerBoundary,
                identity.AccountSessions,
                transport.WaitForArrivalAsync,
                localTransfers is null ? null : localTransfers.CanTransferAsync,
                localTransfers is null ? null : localTransfers.TransferAsync),
            foundation.PlayerBoundary,
            foundation.PlayerAuthorization,
            identity.AccountSessions);
        resources.Own(foundation.CommandDispatcher.Register(transfer));
        return transfer;
    }

    private static UserCommand RegisterAdministration(RuntimeResourceScope resources, Foundation foundation, Admission admission, World world, Identity identity)
    {
        var playerBoundary = foundation.PlayerBoundary;
        var commandDispatcher = foundation.CommandDispatcher;
        var restrictions = admission.Restrictions;
        var database = identity.Database;
        var accountSessions = identity.AccountSessions;
        var banCommand = new BanCommand(playerBoundary, playerBoundary, identity.BanService, accountSessions: accountSessions, accounts: database.Accounts);
        resources.Own(commandDispatcher.RegisterBatch([banCommand, new BanToolsCommand(banCommand)]));
        resources.Own(commandDispatcher.Register(
            new MuteCommand(playerBoundary, accountSessions, database.Mutes, accounts: database.Accounts, groups: database.Authorization,
                playerAuthorization: foundation.PlayerAuthorization, roleLeases: database.RoleLeases)));
        string groupOptionsPath = Path.Combine(AppContext.BaseDirectory, "data", "ControlGroupOption.json");
        var groupOptions = File.Exists(groupOptionsPath)
            ? System.Text.Json.JsonSerializer.Deserialize<GroupAssignmentOptions>(File.ReadAllText(groupOptionsPath))
                ?? throw new InvalidDataException(GetText("ControlGroupOption.json is empty."))
            : null;
        if (groupOptions is not null && (groupOptions.Groups is null || groupOptions.Groups.Any(entry => entry.Value is null)))
            throw new InvalidDataException(GetText("ControlGroupOption.json must contain a valid Groups object."));
        var accountCommand = new AccountCommand(database.Accounts, database.Authorization, database.RoleLeases, groupAssignments: groupOptions?.Groups, playerAuthorization: foundation.PlayerAuthorization);
        resources.Own(commandDispatcher.Register(new SetupCommand(database.Accounts)));
        resources.Own(commandDispatcher.Register(accountCommand));
        var userCommand = new UserCommand(accountCommand);
        resources.Own(commandDispatcher.Register(userCommand));
        resources.Own(commandDispatcher.RegisterBatch([new AccountInfoCommand(accountCommand), new AccountInfoCommand(accountCommand, byId: true)]));
        resources.Own(commandDispatcher.RegisterBatch([
            new RelatedAccountsCommand(database.Accounts, playerBoundary, "mb"),
            new RelatedAccountsCommand(database.Accounts, playerBoundary, "mb-ip"),
            new RelatedAccountsCommand(database.Accounts, playerBoundary, "mb-uuid")]));
        resources.Own(commandDispatcher.RegisterBatch([new TempGroupCommand(accountCommand), new TempGroupCommand(accountCommand, extended: true)]));
        resources.Own(commandDispatcher.Register(new TempStatusCommand(accountCommand)));
        resources.Own(commandDispatcher.Register(new GroupCommand(database.Authorization)));
        resources.Own(commandDispatcher.RegisterBatch(PermissionInspector.Commands(
            database.Authorization, database.Accounts, commandDispatcher)));
        resources.Own(commandDispatcher.Register(new RestrictionCommand(restrictions, RestrictedContentKind.Item,
            name => TerrariaReferenceDataExporter.ResolveContentName(RestrictedContentKind.Item, name), database.Authorization)));
        resources.Own(commandDispatcher.Register(new RestrictionCommand(restrictions, RestrictedContentKind.Projectile,
            name => TerrariaReferenceDataExporter.ResolveContentName(RestrictedContentKind.Projectile, name), database.Authorization)));
        resources.Own(commandDispatcher.Register(new RestrictionCommand(restrictions, RestrictedContentKind.Tile,
            name => TerrariaReferenceDataExporter.ResolveContentName(RestrictedContentKind.Tile, name), database.Authorization)));
        resources.Own(new PersistentBanEnforcer(
            identity.BanService,
            playerBoundary,
            playerBoundary,
            playerBoundary,
            foundation.Logger,
            accounts: accountSessions,
            dispatcher: foundation.GameThreadDispatcher));
        return userCommand;
    }

    private sealed record Identity(
        IVegaDatabase Database,
        GlobalBanService BanService,
        PlayerAccountSessionService AccountSessions,
        PlayerPlaytimeService Playtime,
        ChatPipeline Chat,
        UserInfoCommand UserInfo,
        IIpMetadataProvider? GeoIp)
    {
        public UserCommand? UserCommands { get; init; }
    }
    private sealed record Characters(
        GameplayEnforcementOptions GameplayOptions,
        PrimaryCharacterPersistenceOptions PrimaryCharacterOptions,
        bool AuthoritativeCharacters,
        SandboxSscSessionCoordinator SandboxSscSessions,
        TerrariaPlayerInventoryService InventoryService,
        PluginNpcEconomyRegistry NpcEconomy,
        TerrariaNpcActorService WorldNpcActors,
        TerrariaBotService WorldBots);
    private sealed record PacketPolicies(
        PlayerInventorySanityPolicy InventoryPolicy,
        PacketProcessorPipeline<PacketView> PlayerPacketPolicies,
        Func<PlayerSnapshot, WorldTilePosition, string, bool> CanUseNearbyChest,
        Func<PlayerSnapshot?, SceneBounds, bool> CanChangeTerrain);
}
