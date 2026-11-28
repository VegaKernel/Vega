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
    /// <param name="plugin">Host capabilities scoped to this activation. Use its registries to bind handlers to the plugin lifetime.</param>
    protected abstract void Configure(IVegaPluginContext plugin);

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
        Configure(plugin);
        await OnStartedAsync(cancellationToken).ConfigureAwait(false);
    }

    ValueTask IHotReloadableVegaModule.StopAsync(CancellationToken cancellationToken) =>
        OnStoppingAsync(cancellationToken);

    ValueTask IAsyncDisposable.DisposeAsync() => DisposePluginAsync();
}
