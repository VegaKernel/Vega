using static Vega.Contracts.Localization.VegaText;
using Multiplicity.Packets;
using Vega.Contracts.Networking;
using Vega.Contracts.Worlds;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope
{
    private sealed class PluginPackets(HotModuleRegistrationScope owner, IInboundPacketRateReader? rates,
        IWorldGameplayEvents? events) : IPluginPackets
    {
        public bool TryGetId(string? name, out byte packetId)
        {
            packetId = 0;
            if (!owner.executionGuard.AcceptsCallbacks || name is null) return false;
            var key = name.AsSpan().Trim();
            // Enum.TryParse also accepts numbers and comma-separated combinations.
            if (!Enum.TryParse(key, ignoreCase: true, out PacketTypes type) ||
                !key.Equals(Enum.GetName(type), StringComparison.OrdinalIgnoreCase)) return false;
            packetId = (byte)type;
            return true;
        }

        public string? GetName(byte packetId) =>
            owner.executionGuard.AcceptsCallbacks ? Enum.GetName((PacketTypes)packetId) : null;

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

        public void AllowBroadcast(Func<WorldBroadcast, bool> allow)
        {
            ArgumentNullException.ThrowIfNull(allow);
            if (events is null) throw new NotSupportedException(GetText("World broadcast filtering is unavailable in this host."));
            owner.RegisterOwned(() => events.SubscribePolicy<WorldBroadcast>(message =>
                owner.stopping.IsCancellationRequested || owner.executionGuard.Allows("network.packet.broadcast", allow, message)));
        }
    }
}
