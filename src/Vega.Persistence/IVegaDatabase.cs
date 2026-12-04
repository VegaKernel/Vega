using Vega.Contracts.Cluster.Events;
using Vega.Contracts.Runtime;
using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;
using Vega.Contracts.Regions;
using Vega.Contracts.Moderation;
using Vega.Contracts.Backups;
using Vega.Contracts.Players;
using Vega.Contracts.Modules;
using Vega.Contracts.Sandboxes;

namespace Vega.Persistence;

public interface IVegaDatabase : IRuntimeStartupParticipant, IDatabaseBackupSource
{
    IDisposable StartAuthorizationRefresh();
    IDisposable StartRegionRefresh(Vega.Contracts.Worlds.WorldId world);
    void RequestAuthorizationRefresh();
    void RequestRegionRefresh();

    bool IsReady { get; }

    IGlobalBanReplica GlobalBans { get; }

    IAccountService Accounts { get; }

    IAuthorizationService Authorization { get; }

    IRoleLeaseService RoleLeases { get; }

    IMuteService Mutes { get; }

    IRegionService Regions { get; }
    IPlayerPlaytimeStore Playtime { get; }
    ISandboxSscStore SandboxCharacters { get; }
    IPlayerHomeStore Homes { get; }
    IPluginDocumentStore PluginData { get; }
}
