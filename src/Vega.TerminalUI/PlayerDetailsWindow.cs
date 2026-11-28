using Terminal.Gui.Views;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;

namespace Vega.TerminalUI;

internal sealed class PlayerDetailsWindow : OperatorWindow
{
    private readonly PlayerSnapshot opened;
    private readonly Label identity = LabelAt(1);
    private readonly Label endpoint = LabelAt(3);
    private readonly Label session = LabelAt(4);
    private readonly Label vitals = LabelAt(6);
    private readonly Label position = LabelAt(7);
    private readonly CyclingDropDownList godMode = Choices(9, "Select…", "Enabled", "Disabled");
    private readonly Button apply;
    private readonly IPlayerGodModeOperations? powers;
    private PlayerSnapshot? current;

    internal PlayerDetailsWindow(PlayerSnapshot player, IPlayerGodModeOperations? powers, CancellationToken stopping)
        : base($"Player #{player.Id.Slot} · {player.Name}")
    {
        opened = player;
        this.powers = powers;
        Add(identity, endpoint, session, vitals, position, LabelAt(9, "God mode"), godMode);
        apply = ActionButton(19, 11, "_Apply", () =>
        {
            if (current is not { } target || powers is null || godMode.Text == "Select…") return;
            bool enabled = godMode.Text == "Enabled";
            Submit(async () =>
            {
                var (result, active) = await powers.SetGodModeAsync(target, enabled, stopping);
                return result.IsSuccess ? $"God mode {(active ? "enabled" : "disabled")}." : result.ErrorCode ?? result.Status.ToString();
            });
        });
    }

    internal static PlayerSnapshot? FindSession(PlayerSnapshot opened, IReadOnlyList<PlayerSnapshot> players) =>
        opened.SessionId is null ? null : players.FirstOrDefault(p =>
            p.SessionId == opened.SessionId && p.Id == opened.Id && p.WorldId == opened.WorldId);

    protected override void UpdateState(OperationsSnapshot snapshot)
    {
        current = FindSession(opened, snapshot.Players);
        var player = current ?? opened;
        identity.Text = $"World: {player.WorldId}   Slot: {player.Id.Slot}";
        endpoint.Text = $"IP: {player.RemoteEndpoint ?? "unknown"}   Platform: {player.Platform.Kind}";
        session.Text = current is null ? "Session ended or unavailable" : player.ConnectedAt is { } start
            ? $"Session: {(DateTimeOffset.UtcNow > start ? DateTimeOffset.UtcNow - start : TimeSpan.Zero):g}" : "Session: unknown";
        vitals.Text = $"HP: {player.Life}/{player.MaxLife}   MP: {player.Mana}/{player.MaxMana}   Team: {player.Team}";
        position.Text = $"Position: {player.Position.X:F1}, {player.Position.Y:F1}";
        godMode.Enabled = current is not null && powers is not null && !Busy;
        apply.Enabled = godMode.Enabled && godMode.Text != "Select…";
    }
}
