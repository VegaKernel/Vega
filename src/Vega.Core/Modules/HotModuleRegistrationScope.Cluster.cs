using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Cluster;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope
{
    public IPluginCluster Cluster { get; private set; } = null!;
    private void InitializePluginCluster(string pluginName, PluginClusterRegistry? registry, IClusterNotificationSender? sender) =>
        Cluster = new PluginCluster(this, pluginName, registry, sender);

    private sealed class PluginCluster(HotModuleRegistrationScope owner, string pluginName, PluginClusterRegistry? registry,
        IClusterNotificationSender? sender) : IPluginCluster
    {
        public bool IsAvailable => owner.executionGuard.AcceptsCallbacks && registry is not null && sender?.IsAvailable == true;
        public ServerId? LocalServerId => owner.executionGuard.AcceptsCallbacks ? sender?.LocalServerId : null;
        public IReadOnlyList<ServerId> Peers => owner.executionGuard.AcceptsCallbacks ? sender?.Peers ?? [] : [];
        public IReadOnlyList<ClusterServerStatus> SnapshotServers() => owner.executionGuard.AcceptsCallbacks && sender is IClusterServerDirectory directory
            ? directory.SnapshotServers() : [];
        public ClusterServerStatus? SelectRoute(ClusterServerRole role) => owner.executionGuard.AcceptsCallbacks && sender is IClusterServerDirectory directory
            ? directory.SelectRoute(role) : null;

        public PluginClusterTopic<T> Topic<T>(string topic, int version = 1)
        {
            PluginClusterRegistry.Key(pluginName, topic, version);
            if (!owner.executionGuard.AcceptsCallbacks) throw new ObjectDisposedException(nameof(PluginCluster));
            return new(this, topic, version);
        }

        public void Subscribe<T>(string topic, int version,
            Func<PluginClusterMessage<T>, CancellationToken, ValueTask> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            if (registry is null) throw new NotSupportedException(GetText("Cluster transport is unavailable in this host."));
            owner.RegisterOwned(() => registry.Register(pluginName, topic, version, () => owner.executionGuard.AcceptsCallbacks, Invoke));

            async ValueTask<bool> Invoke(ClusterEnvelope<PluginClusterNotification> envelope, CancellationToken callerToken)
            {
                try
                {
                    return await owner.work.RunScopedAsync(async token =>
                    {
                        T? payload;
                        try { payload = owner.json.DeserializeBytes<T>(envelope.Message.Payload); }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException) { return false; }
                        if (payload is null) return false;
                        var message = new PluginClusterMessage<T>(envelope.Metadata.SenderServerId, envelope.Metadata.MessageId, envelope.Metadata.Timestamp, payload);
                        var result = await owner.executionGuard.InvokeServiceAsync($"cluster:{topic}:v{version}", async ct =>
                        {
                            await handler(message, ct).ConfigureAwait(false);
                            return true;
                        }, token).ConfigureAwait(false);
                        return result.Accepted;
                    }, callerToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is ObjectDisposedException or PluginScopeBusyException) { return false; }
                catch (OperationCanceledException) when (!callerToken.IsCancellationRequested) { return false; }
            }
        }

        public ValueTask<ClusterDeliveryResult> SendAsync<T>(ServerId peer, string topic, int version, T payload,
            CancellationToken cancellationToken = default)
        {
            PluginClusterRegistry.Key(pluginName, topic, version);
            return owner.work.RunScopedAsync(token => sender?.IsAvailable == true
                ? sender.SendAsync(peer, Serialize(topic, version, payload), token)
                : ValueTask.FromResult(ClusterDeliveryResult.Unavailable(GetText("Cluster transport is unavailable."))), cancellationToken);
        }

        public ValueTask<IReadOnlyList<ClusterPeerDelivery>> BroadcastAsync<T>(string topic, int version, T payload,
            CancellationToken cancellationToken = default)
        {
            PluginClusterRegistry.Key(pluginName, topic, version);
            return owner.work.RunScopedAsync(token => sender?.IsAvailable == true
                ? sender.BroadcastAsync(Serialize(topic, version, payload), token)
                : ValueTask.FromResult<IReadOnlyList<ClusterPeerDelivery>>(Array.AsReadOnly(Peers.Select(peer => new ClusterPeerDelivery(peer,
                    ClusterDeliveryResult.Unavailable(GetText("Cluster transport is unavailable.")))).ToArray())), cancellationToken);
        }

        private PluginClusterNotification Serialize<T>(string topic, int version, T payload)
        {
            ArgumentNullException.ThrowIfNull(payload);
            // Reject oversized output before admission to the peer transport. Serialization belongs to the owning plugin.
            byte[] json = owner.json.SerializeBytes(payload);
            if (json.Length > PluginClusterNotification.MaximumPayloadBytes) throw new ArgumentException(GetText("Cluster notification exceeds 16 KiB."), nameof(payload));
            return new(pluginName, topic, version, json);
        }
    }
}
