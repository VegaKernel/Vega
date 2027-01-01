using Microsoft.Xna.Framework;
using Multiplicity.Packets;
using Terraria.GameContent.Creative;
using TerrariaRuntime;
using Vega.Contracts.Accounts;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Terraria.Players;
using Native = global::Terraria;
using static Vega.Contracts.Localization.VegaText;

namespace Vega.Terraria.Hooking;

// Owns only the temporary flags for the current connection. No DB access on a tick.
internal sealed class GuestSpawnHold(TerrariaPlayerBoundary players, IPlayerAccountSessionService accounts,
    Func<PlayerSnapshot, bool> ready, IGameThreadDispatcher dispatcher, IAccountService? directory = null) : IDisposable
{
    private sealed class Hold(PlayerSnapshot session, Native.Player player, bool godMode)
    {
        internal readonly PlayerSnapshot Session = session;
        internal readonly Native.Player Player = player;
        internal readonly bool WasGhost = player.ghost, WasImmune = player.immune, HadGodMode = godMode;
        internal readonly int PreviousImmunity = player.immuneTime;
        internal long NextPrompt = Environment.TickCount64 + 1000, NextCorrection;
        internal bool Moved = true;
        internal bool? Registered;
    }

    private readonly Hold?[] held = new Hold[Native.Main.maxPlayers];
    private int count;
    private bool attached;
    private static CreativePowers.GodmodePower Power => CreativePowerManager.Instance.GetPower<CreativePowers.GodmodePower>();

    internal void Attach()
    {
        if (attached) return;
        attached = true;
        players.EnteredWorld += Enter;
        players.Closing += Close;
        accounts.BindingEnded += Logout;
        Hooks.Main.DedicatedTickCompleted += Tick;
        Hooks.MessageBuffer.GetData += Receive;
    }

    private void Logout(PlayerAccountBinding binding)
    {
        void Check()
        {
            if (attached && players.TryGet(binding.PlayerId, out var player) && player?.SessionId == binding.SessionId &&
                !accounts.TryGetBinding(player, out _)) Enter(player);
        }
        if (dispatcher.IsGameThread) Check();
        else dispatcher.TryPost("ssc.logout.hold", Check);
    }

    private void Enter(PlayerSnapshot session)
    {
        int slot = session.Id.Slot;
        if (session.SessionId is null || !players.TryGetSessionPlayer(session, out var player) || ready(session)) return;
        if (held[slot] is { } previous)
        {
            if (previous.Session.SessionId == session.SessionId) return;
            Release(slot);
        }
        var state = held[slot] = new(session, player, Power?.IsEnabledForPlayer(slot) == true);
        count++;
        if (!state.HadGodMode) Power?.SetEnabledState(slot, true);
        Pin(state, Environment.TickCount64);
        if (directory != null) _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                bool known = await directory.FindByNameAsync(session.Name, timeout.Token).ConfigureAwait(false) != null;
                // This hold belongs to one session, even if the slot has already been reused.
                dispatcher.TryPost("guest.account-hint", () => state.Registered = known);
            }
            catch (Exception) { /* On lookup failure the combined prompt remains available. */ }
        });
    }

    private void Close(PlayerSessionClosed closing)
    {
        if (held[closing.PlayerId.Slot]?.Session.SessionId == closing.SessionId) Release(closing.PlayerId.Slot);
    }

    private void Release(int slot)
    {
        if (held[slot] is not { } state) return;
        held[slot] = null;
        count--;
        if (!ReferenceEquals(Native.Main.player[slot], state.Player)) return;
        state.Player.ghost = state.WasGhost;
        state.Player.immune = state.WasImmune;
        state.Player.immuneTime = state.PreviousImmunity;
        if (!state.HadGodMode) Power?.SetEnabledState(slot, false);
    }

    internal static bool Block(PacketTypes type, byte flags) => type switch
    {
        PacketTypes.Teleport => (flags & 3) != (int)TeleportOperation.Acknowledge,
        PacketTypes.PlayerUpdate or PacketTypes.PlayerSpawn or PacketTypes.PlayerDeathV2 or
            PacketTypes.PlayerHurtV2 or PacketTypes.PlayerTeleportPortal or PacketTypes.TeleportationPotion => true,
        _ => false
    };

    private void Receive(object? sender, Hooks.MessageBuffer.GetDataEventArgs args)
    {
        int slot = args.Instance.whoAmI;
        if (count == 0 || (uint)slot >= held.Length || held[slot] is not { } state || !dispatcher.IsGameThread) return;
        var type = (PacketTypes)args.PacketId;
        if (!Block(type, args.GetPayloadLength() > 0 ? args.Instance.readBuffer[args.ReadOffset] : (byte)0)) return;
        if (ready(state.Session)) { Release(slot); return; }
        if (type == PacketTypes.PlayerUpdate) state.Moved = true;
        args.Result = HookResult.Cancel;
    }

    private static void Pin(Hold state, long now)
    {
        var player = state.Player;
        // Terraria excludes ghosts from NPC target selection. Never persist this flag to SSC.
        player.ghost = player.immune = true;
        player.immuneTime = 60;
        player.controlUseItem = player.controlUseTile = false;
        player.velocity = Vector2.Zero;
        player.position = player.oldPosition = new Vector2(Native.Main.spawnTileX * 16 - player.width / 2,
            Native.Main.spawnTileY * 16 - player.height);
        if (!state.Moved || now < state.NextCorrection || player.unacknowledgedTeleports != 0) return;
        int slot = state.Session.Id.Slot;
        state.NextCorrection = now + 500;
        state.Moved = false;
        Native.NetMessage.TrySendData((int)PacketTypes.Teleport, slot, -1, null, 0, slot, player.position.X, player.position.Y, 1);
    }

    internal void Tick(TimeSpan elapsed)
    {
        if (count == 0) return;
        long now = Environment.TickCount64;
        for (int slot = 0; slot < held.Length; slot++)
        {
            if (held[slot] is not { } state) continue;
            var session = state.Session;
            if (!players.TryGetSessionPlayer(session, out var live) || !ReferenceEquals(live, state.Player) || ready(session))
            { Release(slot); continue; }
            Pin(state, now);
            if (now < state.NextPrompt) continue;
            state.NextPrompt = now + 15_000;
            var message = ForPlayer(session.Id, Prompt(accounts.TryGetBinding(session, out _),
                accounts.AwaitingTelegramConfirmation(session), state.Registered));
            _ = players.SendMessageAsync(session, message);
        }
    }

    internal static string Prompt(bool loading, bool confirming, bool? registered) =>
        (loading, confirming, registered) switch
        {
            (true, _, _) => "Please wait while your character loads.",
            (_, true, _) => "Please confirm your login in Telegram.",
            (_, _, true) => "Use /login <password> to sign in.",
            (_, _, false) => "Use /register <password> to create an account.",
            _ => "Use /register <password> to create an account or /login <password> to sign in."
        };

    public void Dispose()
    {
        if (!attached) return;
        attached = false;
        players.EnteredWorld -= Enter;
        players.Closing -= Close;
        accounts.BindingEnded -= Logout;
        Hooks.Main.DedicatedTickCompleted -= Tick;
        Hooks.MessageBuffer.GetData -= Receive;
        for (int slot = 0; slot < held.Length; slot++) Release(slot);
    }
}
