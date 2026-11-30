using Multiplicity.Packets;
using Multiplicity.Packets.Views;
using Vega.Contracts.Networking;
using Vega.Contracts.Players;

namespace Vega.Core.Networking;

public sealed class PacketRateLimitPolicy : IPacketProcessor<PacketView>, IDisposable
{
    // Byte-sized lookup keeps unconfigured packets on a single indexed read.
    private readonly RateLimit?[] limits = new RateLimit?[256];
    private readonly RateLimit? tileBreak;
    private readonly RateLimit? tilePlace;

    private readonly object sync = new();
    private readonly Dictionary<ConnectionId, Window[]> windows = [];
    private readonly int ruleCount;
    private readonly IPlayerSessionLifecycle sessions;
    private bool disposed;

    public PacketRateLimitPolicy(IPlayerSessionLifecycle sessions, GameplayActionLimits? options = null)
    {
        this.sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        options ??= new();
        int nextIndex = 0;
        RateLimit? Rule(string name, int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            return count == 0 ? null : new(nextIndex++, count, new(PacketDecisionKind.Reject, $"packet.rate_limit.{name}") { Disconnect = options.DisconnectOnLimit });
        }
        limits[(byte)PacketTypes.ChestGetContents] = Rule(nameof(PacketTypes.ChestGetContents), options.ChestGetContents);
        limits[(byte)PacketTypes.PlaceChest] = Rule(nameof(PacketTypes.PlaceChest), options.PlaceChest);
        limits[(byte)PacketTypes.SpectatePlayer] = Rule(nameof(PacketTypes.SpectatePlayer), options.SpectatePlayer);
        limits[(byte)PacketTypes.PlayerDeathV2] = Rule(nameof(PacketTypes.PlayerDeathV2), options.PlayerDeathV2);
        limits[(byte)PacketTypes.LiquidSet] = Rule(nameof(PacketTypes.LiquidSet), options.LiquidSet);
        limits[(byte)PacketTypes.MassWireOperation] = Rule(nameof(PacketTypes.MassWireOperation), options.MassWireOperation);
        limits[(byte)PacketTypes.PaintTile] = limits[(byte)PacketTypes.PaintWall] = Rule("TilePaint", options.TilePaint);
        limits[(byte)PacketTypes.ProjectileNew] = Rule("ProjectileUpdates", options.ProjectileUpdates);
        limits[(byte)PacketTypes.PlayerHealOther] = Rule("HealOther", options.HealOther);
        limits[(byte)PacketTypes.TileSendSquare] = Rule("TileSquareCells", options.TileSquareCells);
        tilePlace = limits[(byte)PacketTypes.PlaceObject] = Rule("TilePlace", options.TilePlace);
        tileBreak = Rule("TileBreak", options.TileBreak);
        ruleCount = nextIndex;
        sessions.Closed += OnSessionClosed;
    }

    public PacketProcessingDecision Process(scoped in PacketProcessingContext<PacketView> context)
    {
        var type = context.Packet.PacketType;
        var limit = limits[(byte)type];
        if (type == PacketTypes.Tile && (tileBreak is not null || tilePlace is not null))
        {
            limit = context.Packet.AsTileView().Action switch
            {
                TileAction.KillTile or TileAction.KillTileNoItem or TileAction.KillTileKeepTileType or TileAction.KillWall => tileBreak,
                TileAction.PlaceTile or TileAction.ReplaceTile or TileAction.PlaceWall or TileAction.ReplaceWall => tilePlace,
                _ => null
            };
        }
        if (limit is null)
        {
            return PacketProcessingDecision.Allow;
        }

        int cost = 1;
        if (type == PacketTypes.TileSendSquare)
        {
            // Only the fixed rectangle header is needed to charge the budget.
            var reader = context.Packet.CreatePayloadReader();
            reader.ReadInt16();
            reader.ReadInt16();
            cost = Math.Max(1, reader.ReadByte() * reader.ReadByte());
        }

        lock (sync)
        {
            if (!windows.TryGetValue(context.ConnectionId, out var connectionWindows))
            {
                connectionWindows = new Window[ruleCount];
                windows.Add(context.ConnectionId, connectionWindows);
            }
            ref var window = ref connectionWindows[limit.Index];
            long now = context.Timestamp.UtcTicks;
            if (now >= window.EndTicks || now < window.EndTicks - TimeSpan.TicksPerSecond)
            {
                window.EndTicks = now + TimeSpan.TicksPerSecond;
                window.Count = 0;
            }
            if (cost > limit.Count - window.Count) return limit.Rejection;
            window.Count += cost;
            return PacketProcessingDecision.Allow;
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        sessions.Closed -= OnSessionClosed;
        lock (sync)
        {
            windows.Clear();
        }

        disposed = true;
    }

    private void OnSessionClosed(PlayerSessionClosed closed)
    {
        lock (sync)
        {
            windows.Remove(new ConnectionId(closed.PlayerId.Slot));
        }
    }

    private sealed record RateLimit(int Index, int Count, PacketProcessingDecision Rejection);

    private struct Window
    {
        public long EndTicks;
        public int Count;
    }
}
