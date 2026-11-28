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
    public PlayerServices Players { get; init; } = new();
    public WorldServices World { get; init; } = new();
    public IdentityServices Identity { get; init; } = new();
    public ExtensionServices Extensions { get; init; } = new();
    public IInboundPacketRateReader? PacketRates { get; init; }
    public Vega.Contracts.Localization.ILocalizationService? Localization { get; init; }

    public sealed record PlayerServices(IPlayerDirectory? Directory = null, IPlayerMessenger? Messenger = null,
        IPlayerOperations? Operations = null, IPlayerSessionLifecycle? Lifecycle = null, IGameThreadDispatcher? GameThread = null);

    public sealed record WorldServices(WorldId? Id = null, IWorldGameplayEvents? Events = null,
        IPublicChatObservations? Chat = null, IWorldPublicWarpReader? Warps = null, IPlayerPlaytimeSessionReader? Playtime = null);

    public sealed record IdentityServices(IPlayerAccountSessionService? Sessions = null, IAccountService? Accounts = null,
        IAuthorizationService? Groups = null, IPlayerAuthorizationService? Permissions = null, IRoleLeaseService? RoleLeases = null);

    public sealed record ExtensionServices(IPluginDocumentStore? Documents = null, PluginNpcEconomyRegistry? NpcEconomy = null,
        PluginRestRegistry? Rest = null, PluginClusterRegistry? Cluster = null, IClusterNotificationSender? ClusterSender = null,
        PluginWindowRegistry? Windows = null);

    internal void RegisterDebugRoots()
    {
        VegaDebugProcess.EnsureConfigured(Logger);
        VegaDebugProcess.RegisterRoot("commands", Commands);
        if (Players.Directory is { } directory) VegaDebugProcess.RegisterRoot("players", directory);
        if (Players.Messenger is { } messenger) VegaDebugProcess.RegisterRoot("player-messenger", messenger);
        if (Players.Operations is { } operations) VegaDebugProcess.RegisterRoot("player-operations", operations);
        if (Players.Lifecycle is { } lifecycle) VegaDebugProcess.RegisterRoot("player-lifecycle", lifecycle);
        if (Players.GameThread is { } gameThread) VegaDebugProcess.RegisterRoot("game-thread", gameThread);
    }
}
