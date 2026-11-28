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
    protected MessageDescriptor GetString(string text, params object?[] arguments) =>
        (context ?? throw new InvalidOperationException("Plugin localization is available from Configure onwards."))
            .Localization.GetString(text, arguments);

    [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]
    protected MessageDescriptor GetString(FormattableString text) => GetString(text.Format, text.GetArguments());

    public abstract VegaModuleDescriptor Descriptor { get; }

    protected abstract void Configure(IVegaPluginContext plugin);

    protected virtual ValueTask OnStartedAsync(CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

    protected virtual ValueTask OnStoppingAsync(CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;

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
