using Vega.Contracts.Modules;
using Vega.Contracts.Messaging;

namespace Vega.PluginSdk;

/// <summary>
/// Minimal entry point for an ordinary hot-reloadable Vega plugin.
/// Registration lifetime and unload cleanup are owned by the host.
/// </summary>
public abstract class VegaPlugin : IHotReloadableVegaModule
{
    private IVegaPluginContext? context;

    /// <summary>Capabilities scoped to the current activation.</summary>
    protected IVegaPluginContext Context => context ?? throw new InvalidOperationException("Plugin context is available from Configure onwards.");
    /// <summary>Registers commands and reads the command catalog.</summary>
    protected IPluginCommands Commands => Context.Commands;
    /// <summary>Finds players and observes their sessions.</summary>
    protected IPluginPlayers Players => Context.Players;
    /// <summary>Resolves packet names, reads connection counters and registers inbound filters.</summary>
    protected IPluginPackets Packets => Context.Packets;
    /// <summary>Looks up IP metadata using the server's local GeoIP databases.</summary>
    protected IPluginGeoIp GeoIp => Context.GeoIp;
    /// <summary>Reads and edits the hosted world.</summary>
    protected IPluginWorld World => Context.World;
    /// <summary>Registers chat policies, presentation and notifications.</summary>
    protected IPluginChat Chat => Context.Chat;
    /// <summary>Registers authentication and admission callbacks.</summary>
    protected IPluginAuthentication Authentication => Context.Authentication;
    /// <summary>Manages configuration files.</summary>
    protected IPluginConfiguration Configuration => Context.Configuration;
    /// <summary>Schedules lifecycle-bound work.</summary>
    protected IPluginTasks Tasks => Context.Tasks;
    /// <summary>Accesses plugin-owned durable database documents.</summary>
    protected IPluginData Data => Context.Data;
    /// <summary>Queries accounts and permissions.</summary>
    protected IPluginIdentity Identity => Context.Identity;
    /// <summary>Writes to the server log.</summary>
    protected IPluginLog Log => Context.Log;
    /// <summary>Manages plugin-owned data files.</summary>
    protected IPluginStorage Storage => Context.Storage;
    /// <summary>Publishes and consumes versioned plugin services.</summary>
    protected IPluginServices Services => Context.Services;
    /// <summary>Registers and consumes explicitly addressed virtual economy providers.</summary>
    protected IPluginEconomy Economy => Context.Economy;

    /// <summary>Defines native custom item recipes and manages persistent virtual items.</summary>
    protected IPluginCustomItems CustomItems => Context.CustomItems;
    /// <summary>Discovers and controls sandbox worlds.</summary>
    protected IPluginSandboxes Sandboxes => Context.Sandboxes;
    /// <summary>Exchanges typed notifications with configured peers.</summary>
    protected IPluginCluster Cluster => Context.Cluster;
    /// <summary>Registers authenticated operator REST operations.</summary>
    protected IPluginRest Rest => Context.Rest;
    /// <summary>Registers terminal operator pages.</summary>
    protected IPluginWindows Windows => Context.Windows;

    /// <summary>Translate this plugin's source text in the recipient's language at delivery.</summary>
    /// <param name="text">English source template, with numbered placeholders for arguments.</param>
    /// <param name="arguments">Values to substitute when formatting the translation.</param>
    /// <returns>A message descriptor suitable for a command reply or session-bound notification.</returns>
    protected MessageDescriptor GetString(string text, params object?[] arguments) =>
        (context ?? throw new InvalidOperationException("Plugin localization is available from Configure onwards."))
            .Localization.GetString(text, arguments);

    /// <summary>Creates a translatable plugin message while preserving the interpolated arguments for delivery.</summary>
    [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]
    protected MessageDescriptor GetString(FormattableString text) => GetString(text.Format, text.GetArguments());

    /// <summary>Gets this plugin's module name, version and declared dependencies.</summary>
    public abstract VegaModuleDescriptor Descriptor { get; }

    /// <summary>Registers commands, hooks and other plugin resources before the asynchronous startup hook runs.</summary>
    protected abstract void Configure();

    /// <summary>Runs after configuration to complete asynchronous startup.</summary>
    protected virtual ValueTask OnStartedAsync(CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    /// <summary>Runs as the host stops this activation.</summary>
    protected virtual ValueTask OnStoppingAsync(CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    /// <summary>Releases resources owned by the plugin during asynchronous disposal.</summary>
    protected virtual ValueTask DisposePluginAsync() => ValueTask.CompletedTask;

    async ValueTask IHotReloadableVegaModule.StartAsync(
        IHotModuleContext context,
        CancellationToken cancellationToken)
    {
        if (context is not IVegaPluginContext plugin)
        {
            throw new InvalidOperationException(
                "This Vega host does not provide the public plugin SDK context.");
        }

        this.context = plugin;
        Configure();
        await OnStartedAsync(cancellationToken).ConfigureAwait(false);
    }

    ValueTask IHotReloadableVegaModule.StopAsync(CancellationToken cancellationToken) =>
        OnStoppingAsync(cancellationToken);

    ValueTask IAsyncDisposable.DisposeAsync() => DisposePluginAsync();
}
