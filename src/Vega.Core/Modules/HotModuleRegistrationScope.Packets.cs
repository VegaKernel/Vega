using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Networking;
using Vega.Contracts.Worlds;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope
{
    private sealed class PluginPackets(HotModuleRegistrationScope owner, IInboundPacketRateReader? rates,
        IWorldGameplayEvents? events) : IPluginPackets
    {
        public long TimestampFrequency => owner.executionGuard.AcceptsCallbacks ? rates?.TimestampFrequency ?? 0 : 0;
        public InboundPacketRate? Read(ConnectionId connection, byte packetId) =>
            owner.executionGuard.AcceptsCallbacks ? rates?.Read(connection, packetId) : null;

        public void AllowInbound(Func<InboundPacketRate, bool> allow)
        {
            ArgumentNullException.ThrowIfNull(allow);
            if (rates is null || events is null) throw new NotSupportedException(GetText("Inbound packet accounting is unavailable in this host."));
            owner.RegisterOwned(() => events.SubscribePolicy<InboundPacketRate>(packet =>
                owner.stopping.IsCancellationRequested || owner.executionGuard.Allows("network.packet.inbound", allow, packet)));
        }

        public void AllowInbound(byte packetId, Func<InboundPacketFrame, bool> allow)
        {
            ArgumentNullException.ThrowIfNull(allow);
            if (rates is null || events is null) throw new NotSupportedException(GetText("Inbound packet accounting is unavailable in this host."));
            owner.RegisterOwned(() => events.SubscribeInboundPolicy(packetId, frame =>
                owner.stopping.IsCancellationRequested || owner.executionGuard.Allows("network.packet.inbound", allow, frame)));
        }
    }
}
