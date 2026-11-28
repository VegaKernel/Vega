using static Vega.Contracts.Localization.VegaText;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;

namespace Vega.TerminalUI;

internal sealed class PlayerDetailsWindow : OperatorWindow
{
    private readonly PlayerSnapshot opened;
    private readonly TextBlock identity = new();
    private readonly TextBlock endpoint = new();
    private readonly TextBlock session = new();
    private readonly TextBlock vitals = new();
    private readonly TextBlock position = new();
    private readonly CyclingSelect<string> godMode = new([GetText("Select…"), GetText("Enabled"), GetText("Disabled")], 0);
    private readonly Button apply;
    private readonly IPlayerGodModeOperations? powers;
    private PlayerSnapshot? current;

    internal PlayerDetailsWindow(PlayerSnapshot player, IPlayerGodModeOperations? powers, CancellationToken stopping)
        : base(GetText($"Player #{player.Id.Slot} · {player.Name}"))
    {
        opened = player;
        this.powers = powers;
        Body.Children.AddRange(identity, endpoint, session, vitals, position);
        Field(GetText("God mode"), godMode);
        apply = ActionButton(GetText("Apply"), () =>
        {
            if (current is not { } target || powers is null || godMode.SelectedIndex == 0) return;
            bool enabled = godMode.SelectedIndex == 1;
            Submit(async () =>
            {
                var (result, active) = await powers.SetGodModeAsync(target, enabled, stopping);
                return result.IsSuccess ? GetText($"God mode {(active ? "enabled" : "disabled")}.") : result.ErrorCode ?? result.Status.ToString();
            });
        });
    }

    internal static PlayerSnapshot? FindSession(PlayerSnapshot opened, IReadOnlyList<PlayerSnapshot> players) =>
        opened.SessionId is null ? null : players.FirstOrDefault(p =>
            p.SessionId == opened.SessionId && p.Id == opened.Id && p.WorldId == opened.WorldId);

    internal override void Update(OperationsSnapshot snapshot)
    {
        current = FindSession(opened, snapshot.Players);
        var player = current ?? opened;
        identity.Text = GetText($"World: {player.WorldId}   Slot: {player.Id.Slot}");
        endpoint.Text = GetText($"IP: {player.RemoteEndpoint ?? "unknown"}   Platform: {player.Platform.Kind}");
        session.Text = current is null ? GetText("Session ended or unavailable") : player.ConnectedAt is { } start
            ? GetText($"Session: {(DateTimeOffset.UtcNow > start ? DateTimeOffset.UtcNow - start : TimeSpan.Zero):g}") : GetText("Session: unknown");
        vitals.Text = GetText($"HP: {player.Life}/{player.MaxLife}   MP: {player.Mana}/{player.MaxMana}   Team: {player.Team}");
        position.Text = GetText($"Position: {player.Position.X:F1}, {player.Position.Y:F1}");
        godMode.IsEnabled = current is not null && powers is not null && !Busy;
        apply.IsEnabled = godMode.IsEnabled;
    }
}
