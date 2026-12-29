using System.Buffers.Binary;
using Multiplicity.Packets;
using Terraria.Net.Sockets;
using TerrariaRuntime;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Terraria.Hooking;
using Vega.Terraria.Players;
using Native = global::Terraria;

namespace Vega.Terraria.Worlds;

/// <summary>Only the addressed client's outgoing world and clock packets are changed.
/// A live slot alone is never sufficient: the projection also owns the original session and socket.</summary>
public sealed class TerrariaWorldScenePresentation : IWorldScenePresentation
{
    private sealed record View(PlayerSnapshot Player, ISocket Socket, WorldSceneAppearance Appearance);
    private readonly View?[] viewers = new View?[256];
    private readonly IGameThreadDispatcher dispatcher;
    private readonly WorldId world;
    private readonly TerrariaPlayerBoundary players;
    private readonly object gate = new();
    private bool attached;
    private volatile bool disposed;

    public TerrariaWorldScenePresentation(IGameThreadDispatcher dispatcher, WorldId world, TerrariaPlayerBoundary players)
    {
        this.dispatcher = dispatcher;
        this.world = world;
        this.players = players;
    }

    public bool Set(PlayerSnapshot player, WorldSceneAppearance? appearance, bool force = false)
    {
        int slot = player.Id.Slot;
        if (!dispatcher.IsGameThread || player.WorldId != world || (uint)slot >= viewers.Length ||
            !NativeGameplayReadinessHooks.IsFullyConnected(slot) ||
            appearance?.IsValid() == false || !players.TryGetSessionPlayer(player, out _) ||
            Native.Netplay.Clients[slot]?.Socket is not { } socket) return false;
        lock (gate)
        {
            if (disposed) return false;
            var previous = viewers[slot];
            if (!force && (previous is null && appearance is null ||
                previous?.Player.SessionId == player.SessionId && ReferenceEquals(previous?.Socket, socket) &&
                previous?.Appearance == appearance)) return true;
            if (!attached && appearance is not null)
            {
                Hooks.NetMessage.SendBytesReadOnly += Project;
                players.Closed += OnClosed;
                attached = true;
            }
            Volatile.Write(ref viewers[slot], appearance is null ? null : new View(player, socket, appearance));
        }
        Refresh(player);
        return true;
    }

    private void OnClosed(PlayerSessionClosed closed)
    {
        int slot = closed.PlayerId.Slot;
        if ((uint)slot >= viewers.Length) return;
        var previous = Volatile.Read(ref viewers[slot]);
        if (previous?.Player.SessionId == closed.SessionId)
            Interlocked.CompareExchange(ref viewers[slot], null, previous);
    }

    private void Refresh(PlayerSnapshot player)
    {
        if (!NativeGameplayReadinessHooks.IsFullyConnected(player.Id.Slot) ||
            !players.TryGetSessionPlayer(player, out _)) return;
        Native.NetMessage.TrySendData((int)PacketTypes.WorldInfo, player.Id.Slot);
        Native.NetMessage.TrySendData((int)PacketTypes.TimeSet, player.Id.Slot, -1, null,
            Native.Main.dayTime ? 1 : 0, (float)Native.Main.time, Native.Main.sunModY, Native.Main.moonModY);
    }

    private void Project(ref Hooks.NetMessage.ReadOnlySendBytesContext frame)
    {
        if (frame.Cancelled || frame.Size < 3 || (PacketTypes)frame.Data[2] is not (PacketTypes.WorldInfo or PacketTypes.TimeSet) ||
            (uint)frame.RemoteClient >= viewers.Length || disposed ||
            Volatile.Read(ref viewers[frame.RemoteClient]) is not { } view || !ReferenceEquals(view.Socket, frame.Socket) ||
            !NativeGameplayReadinessHooks.IsFullyConnected(frame.RemoteClient)) return;
        var payload = Rewrite(frame.Data, view.Appearance);
        if (payload is null || disposed || !ReferenceEquals(view, Volatile.Read(ref viewers[frame.RemoteClient]))) return;
        frame.Cancel();
        frame.Socket.AsyncSend(payload, 0, payload.Length, frame.Callback, frame.State);
    }

    internal static byte[]? Rewrite(ReadOnlySpan<byte> data, WorldSceneAppearance appearance)
    {
        if (data.Length < 3 || BinaryPrimitives.ReadUInt16LittleEndian(data) != data.Length ||
            (PacketTypes)data[2] is not (PacketTypes.WorldInfo or PacketTypes.TimeSet)) return null;
        try
        {
            using var reader = new BinaryReader(new MemoryStream(data.ToArray(), writable: false));
            using var output = new MemoryStream(data.Length + 64);
            if ((PacketTypes)data[2] == PacketTypes.TimeSet)
            {
                var clock = new TimeSet(reader);
                if (reader.BaseStream.Position != data.Length) return null;
                clock.DayTime = appearance.DayTime ?? clock.DayTime;
                clock.TimeValue = appearance.Time ?? clock.TimeValue;
                clock.SunModY = appearance.SunModY ?? clock.SunModY;
                clock.MoonModY = appearance.MoonModY ?? clock.MoonModY;
                clock.ToStream(output);
            }
            else
            {
                var info = new WorldInfo(reader);
                if (reader.BaseStream.Position != data.Length) return null;
                Apply(info, appearance);
                info.ToStream(output);
            }
            return output.ToArray();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or FormatException or OverflowException)
        {
            // An unrecognized future packet shape must reach the client unchanged.
            return null;
        }
    }

    private static byte Flag(byte current, int index, bool? enabled) => enabled switch
    {
        true => (byte)(current | (1 << index)),
        false => (byte)(current & ~(1 << index)),
        null => current
    };

    private static void Apply(WorldInfo info, WorldSceneAppearance a)
    {
        info.Time = a.Time ?? info.Time;
        info.WorldName = a.WorldName ?? info.WorldName;
        info.WorldSurface = a.WorldSurface ?? info.WorldSurface;
        info.RockLayer = a.RockLayer ?? info.RockLayer;
        info.DayandMoonInfo = Flag(info.DayandMoonInfo, 0, a.DayTime);
        info.DayandMoonInfo = Flag(info.DayandMoonInfo, 1, a.BloodMoon);
        info.DayandMoonInfo = Flag(info.DayandMoonInfo, 2, a.Eclipse);
        info.MoonPhase = a.MoonPhase ?? info.MoonPhase;
        info.MoonType = a.MoonType ?? info.MoonType;
        info.TreeBackground = a.TreeBG1 ?? info.TreeBackground;
        info.TreeBackground2 = a.TreeBG2 ?? info.TreeBackground2;
        info.TreeBackground3 = a.TreeBG3 ?? info.TreeBackground3;
        info.TreeBackground4 = a.TreeBG4 ?? info.TreeBackground4;
        info.CorruptionBackground = a.CorruptBG ?? info.CorruptionBackground;
        info.JungleBackground = a.JungleBG ?? info.JungleBackground;
        info.SnowBackground = a.SnowBG ?? info.SnowBackground;
        info.HallowBackground = a.HallowBG ?? info.HallowBackground;
        info.CrimsonBackground = a.CrimsonBG ?? info.CrimsonBackground;
        info.DesertBackground = a.DesertBG ?? info.DesertBackground;
        info.OceanBackground = a.OceanBG ?? info.OceanBackground;
        info.MushroomBackground = a.MushroomBG ?? info.MushroomBackground;
        info.UnderworldBackground = a.UnderworldBG ?? info.UnderworldBackground;
        info.IceBackStyle = a.IceBackStyle ?? info.IceBackStyle;
        info.JungleBackStyle = a.JungleBackStyle ?? info.JungleBackStyle;
        info.HellBackStyle = a.HellBackStyle ?? info.HellBackStyle;
        info.WindSpeedSet = a.WindSpeedTarget ?? info.WindSpeedSet;
        info.CloudNumber = a.NumClouds ?? info.CloudNumber;
        info.Rain = a.MaxRaining ?? info.Rain;
        info.EventInfo2 = Flag(info.EventInfo2, 4, a.CloudBackGroundActive is null ? null : a.CloudBackGroundActive >= 1f);
        info.EventInfo2 = Flag(info.EventInfo2, 6, a.PumpkinMoon);
        info.EventInfo2 = Flag(info.EventInfo2, 7, a.SnowMoon);
        info.EventInfo3 = Flag(info.EventInfo3, 2, a.SlimeRain);
        info.EventInfo4 = Flag(info.EventInfo4, 7, a.PartyIsUp);
        info.EventInfo5 = Flag(info.EventInfo5, 3, a.SandstormHappening);
        info.SandstormSeverity = a.SandstormIntendedSeverity ?? info.SandstormSeverity;
        info.EventInfo6 = Flag(info.EventInfo6, 1, a.LanternsUp);
        info.Tree1 = a.TreeX0 ?? info.Tree1;
        info.Tree2 = a.TreeX1 ?? info.Tree2;
        info.Tree3 = a.TreeX2 ?? info.Tree3;
        info.CaveBack1 = a.CaveBackX0 ?? info.CaveBack1;
        info.CaveBack2 = a.CaveBackX1 ?? info.CaveBack2;
        info.CaveBack3 = a.CaveBackX2 ?? info.CaveBack3;
        info.TreeStyle1 = a.TreeStyle0 ?? info.TreeStyle1;
        info.TreeStyle2 = a.TreeStyle1 ?? info.TreeStyle2;
        info.TreeStyle3 = a.TreeStyle2 ?? info.TreeStyle3;
        info.TreeStyle4 = a.TreeStyle3 ?? info.TreeStyle4;
        info.CaveBackStyle1 = a.CaveBackStyle0 ?? info.CaveBackStyle1;
        info.CaveBackStyle2 = a.CaveBackStyle1 ?? info.CaveBackStyle2;
        info.CaveBackStyle3 = a.CaveBackStyle2 ?? info.CaveBackStyle3;
        info.CaveBackStyle4 = a.CaveBackStyle3 ?? info.CaveBackStyle4;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (!attached) return;
            Hooks.NetMessage.SendBytesReadOnly -= Project;
            players.Closed -= OnClosed;
        }
        void Restore()
        {
            for (int i = 0; i < viewers.Length; i++)
                if (Interlocked.Exchange(ref viewers[i], null) is { } view) Refresh(view.Player);
        }
        if (dispatcher.IsGameThread) Restore();
        else dispatcher.TryPost("scenes.restore", Restore);
    }
}
