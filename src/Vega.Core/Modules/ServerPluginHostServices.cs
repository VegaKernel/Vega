using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;
using Vega.Contracts.Cluster;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Modules;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;

namespace Vega.Core.Modules;

/// <summary>Capabilities supplied by one server process to successive plugin activations.</summary>
public sealed record ServerPluginHostServices(ICommandRegistry Commands, IOperationsLogger Logger)
{
    internal PluginTaskBudget TaskBudget { get; } = new();
    public PlayerServices Players { get; init; } = new();
    public WorldServices World { get; init; } = new();
    public IdentityServices Identity { get; init; } = new();
    public ExtensionServices Extensions { get; init; } = new();
    internal Vega.PluginSdk.VegaPluginRuntimeServices? NativeWorld { get; init; }
    public Vega.Contracts.Sandboxes.ISandboxControlService? SandboxControl { get; init; }
    public Vega.Contracts.Sandboxes.ISandboxDirectory? SandboxDirectory { get; init; }
    public Func<PlayerSnapshot, WorldId, CancellationToken, ValueTask<CommandExecutionResult>>? SandboxPlayerTransfer { get; init; }
    public IInboundPacketRateReader? PacketRates { get; init; }
    public IIpMetadataProvider? GeoIp { get; init; }
    public Vega.Contracts.Localization.ILocalizationService? Localization { get; init; }
    public Vega.Contracts.Runtime.IRuntimeLifecycle? Lifecycle { get; init; }

    public sealed record PlayerServices(IPlayerDirectory? Directory = null, IPlayerMessenger? Messenger = null,
        IPlayerOperations? Operations = null, IPlayerSessionLifecycle? Lifecycle = null, IGameThreadDispatcher? GameThread = null);

    public sealed record WorldServices(WorldId? Id = null, IWorldGameplayEvents? Events = null,
        IPublicChatObservations? Chat = null, IWorldPublicWarpReader? Warps = null, IPlayerPlaytimeSessionReader? Playtime = null);

    public sealed record IdentityServices(IPlayerAccountSessionService? Sessions = null, IAccountService? Accounts = null,
        IAuthorizationService? Groups = null, IPlayerAuthorizationService? Permissions = null, IRoleLeaseService? RoleLeases = null)
    {
        public IUserCommandEvents? UserCommands { get; init; }
        public IUserInfoContributions? UserInfo { get; init; }
        public ICharacterNamePolicyEvents? CharacterNames { get; init; }
        internal Vega.Contracts.Bans.IBanService? RecoveryBans { get; init; }
        public IOfflineInventoryService? OfflineInventory { get; init; }
    }

    public sealed record ExtensionServices(IPluginDocumentStore? Documents = null, PluginNpcEconomyRegistry? NpcEconomy = null,
        PluginRestRegistry? Rest = null, PluginClusterRegistry? Cluster = null, IClusterNotificationSender? ClusterSender = null,
        PluginWindowRegistry? Windows = null, PluginClusterRegistry? SandboxMessages = null,
        IClusterNotificationSender? SandboxMessageSender = null);

    internal VegaDebugRegistry? DebugRegistry { get; init; }

    internal void RegisterDebugRoots()
    {
        if (DebugRegistry?.Options.Enabled != true) return;
        DebugRegistry.Register("commands", Commands);
        if (Players.Directory is { } directory) DebugRegistry.Register("players", directory);
        if (Players.Messenger is { } messenger) DebugRegistry.Register("player-messenger", messenger);
        if (Players.Operations is { } operations) DebugRegistry.Register("player-operations", operations);
        if (Players.Lifecycle is { } lifecycle) DebugRegistry.Register("player-lifecycle", lifecycle);
        if (Players.GameThread is { } gameThread) DebugRegistry.Register("game-thread", gameThread);
    }
}
