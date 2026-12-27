using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Modules;
using Vega.Contracts.Worlds;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope
{
    public IPluginServices Services { get; private set; } = null!;
    public IPluginData Data { get; private set; } = null!;
    private void InitializePluginServices(string pluginName, PluginServiceRegistry? registry, IPluginDocumentStore? store, WorldId? world)
    {
        Services = new PluginServices(this, pluginName, registry ?? new PluginServiceRegistry(), world);
        Data = new PluginData(this, pluginName, store);
    }

    private sealed class PluginData(HotModuleRegistrationScope owner, string pluginName, IPluginDocumentStore? store) : IPluginData
    {
        public PluginCollection<T> Collection<T>(string name)
        {
            CheckCollection(name);
            return new(this, name, owner.json);
        }

        private IPluginDocumentStore Store => store ?? throw new NotSupportedException(GetText("Plugin database storage is unavailable in this host."));
        public ValueTask<PluginDocument?> ReadAsync(string collection, string key, CancellationToken cancellationToken)
        {
            CheckCollection(collection);
            return owner.work.RunScopedAsync(token => Store.ReadAsync(pluginName, collection, key, token), cancellationToken);
        }
        public ValueTask<IReadOnlyList<PluginDocument>> ListAsync(string collection, string? afterKey, int limit, CancellationToken cancellationToken)
        {
            CheckCollection(collection);
            return owner.work.RunScopedAsync(token => Store.ListAsync(pluginName, collection, afterKey, limit, token), cancellationToken);
        }
        public ValueTask<bool> CommitAsync(IReadOnlyList<PluginDocumentMutation> mutations, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(mutations);
            if (mutations.Count is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(mutations));
            PluginDocumentMutation[] detached = mutations.ToArray();
            foreach (var mutation in detached)
            {
                ArgumentNullException.ThrowIfNull(mutation);
                CheckCollection(mutation.Collection);
            }
            return owner.work.RunScopedAsync(token => Store.CommitAsync(pluginName, detached, token), cancellationToken);
        }

        private static void CheckCollection(string collection)
        {
            if (string.Equals(collection, ItemInstanceCollection, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException(GetText("This collection is reserved for typed custom item ownership."), nameof(collection));
        }
    }

    private sealed class PluginServices(HotModuleRegistrationScope owner, string pluginName, PluginServiceRegistry registry, WorldId? world) : IPluginServices
    {
        private const int MaximumPayload = 64 * 1024;

        public PluginService<TRequest, TResponse> Bind<TRequest, TResponse>(PluginServiceAddress address) =>
            new(this, address);

        public IReadOnlyList<PluginServiceAddress> Snapshot() => owner.executionGuard.AcceptsCallbacks ? registry.Snapshot() : [];

        public void Register<TRequest, TResponse>(string name, int version, Func<TRequest, CancellationToken, ValueTask<TResponse>> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            RegisterCore<TRequest, TResponse>(name, version, null, (_, request, token) => handler(request, token));
        }

        public void RegisterAuthorized<TRequest, TResponse>(string name, int version, IReadOnlyCollection<string> allowedPlugins,
            Func<PluginServiceCaller, TRequest, CancellationToken, ValueTask<TResponse>> handler)
        {
            ArgumentNullException.ThrowIfNull(allowedPlugins);
            RegisterCore(name, version, allowedPlugins, handler);
        }

        private void RegisterCore<TRequest, TResponse>(string name, int version, IReadOnlyCollection<string>? allowedPlugins,
            Func<PluginServiceCaller, TRequest, CancellationToken, ValueTask<TResponse>> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            var address = new PluginServiceAddress(pluginName, name, version);
            if (pluginName.Equals(AccountCommandService.Address.Provider, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The host service namespace is reserved.");
            owner.RegisterOwned(() => registry.Register(address, () => owner.executionGuard.AcceptsCallbacks, Invoke, allowedPlugins));

            async ValueTask<PluginServiceRegistry.Response> Invoke(PluginServiceCaller caller, byte[] payload, CancellationToken callerToken)
            {
                try
                {
                    return await owner.work.RunScopedAsync(async token =>
                    {
                        // Invalid requests are not provider faults and never execute user code.
                        TRequest? request;
                        try { request = owner.json.DeserializeBytes<TRequest>(payload); }
                        catch (Exception exception) when (exception is InvalidDataException or NotSupportedException or InvalidOperationException)
                        { return new PluginServiceRegistry.Response(PluginServiceStatus.Failed); }
                        var result = await owner.executionGuard.InvokeServiceAsync($"service:{name}:v{version}", async ct =>
                        {
                            TResponse response = await handler(caller, request!, ct).ConfigureAwait(false);
                            byte[] bytes = owner.json.SerializeBytes(response);
                            if (bytes.Length > MaximumPayload) throw new InvalidOperationException(GetText("Plugin service response exceeds 64 KiB."));
                            return bytes;
                        }, token).ConfigureAwait(false);
                        return result.Accepted ? new(PluginServiceStatus.Success, result.Value) : new(PluginServiceStatus.Failed);
                    }, callerToken).ConfigureAwait(false);
                }
                catch (ObjectDisposedException) { return new(PluginServiceStatus.Unavailable); }
                catch (PluginScopeBusyException) { return new(PluginServiceStatus.Unavailable); }
                catch (OperationCanceledException) when (!callerToken.IsCancellationRequested) { return new(PluginServiceStatus.Unavailable); }
            }
        }

        public ValueTask<PluginServiceResult<TResponse>> CallAsync<TRequest, TResponse>(PluginServiceAddress address, TRequest request,
            CancellationToken cancellationToken)
        {
            return owner.work.RunScopedAsync(async token =>
            {
                byte[] payload = owner.json.SerializeBytes(request);
                if (payload.Length > MaximumPayload) throw new ArgumentException(GetText("Plugin service request exceeds 64 KiB."), nameof(request));
                PluginServiceRegistry.Response response = await registry.InvokeAsync(address, new PluginServiceCaller(pluginName, owner.ActivationId, world?.Value), payload, token).ConfigureAwait(false);
                if (response.Status != PluginServiceStatus.Success || response.Payload is null) return new PluginServiceResult<TResponse>(response.Status, default);
                try { return new(PluginServiceStatus.Success, owner.json.DeserializeBytes<TResponse>(response.Payload)); }
                catch (Exception exception) when (exception is InvalidDataException or NotSupportedException or InvalidOperationException)
                { return new(PluginServiceStatus.Failed, default); }
            }, cancellationToken);
        }
    }
}
