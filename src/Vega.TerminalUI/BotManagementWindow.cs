using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using XenoAtom.Terminal.UI.Controls;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;

namespace Vega.TerminalUI;

internal sealed class BotManagementWindow : OperatorWindow
{
    private readonly IWorldBotService service;
    private readonly CancellationToken stopping;
    private readonly Select<string> bots = new([GetText("No bots")], 0);
    private readonly Select<string> opponents = new([GetText("No bots")], 0);
    private readonly Select<string> targets = new([GetText("No players")], 0);
    private readonly TextBox name = new("Bot");
    private readonly TextBox position = new();
    private readonly Select<string> weapons = new([GetText("Automatic"), GetText("Melee"), GetText("Bow"), GetText("Gun"), GetText("Magic"), GetText("Summon")], 0);
    private readonly TextBox miningArea = new();
    private readonly TextBox loadout = new();
    private readonly TextBlock details = new();
    private IReadOnlyList<WorldBotSnapshot> snapshots = [];
    private IReadOnlyList<PlayerSnapshot> players = [];
    private IReadOnlyList<WorldBotSnapshot>? pending;
    private Guid? selectAfterRefresh;
    private bool initialized;
    private bool refreshing;
    private long refreshEpoch, nextRefresh;

    internal BotManagementWindow(IWorldBotService service, CancellationToken stopping) : base(GetText("Manage bots"), 76)
    {
        this.service = service;
        this.stopping = stopping;
        Body.Children.Add(new TextBlock(GetText($"World: {service.World}")));
        Field(GetText("Bot"), bots);
        Body.Children.Add(details);
        Field(GetText("Name"), name);
        Field(GetText("Tile position (X Y)"), position);
        Body.Children.Add(new TextBlock(GetText("Leave the position empty to create at world spawn.")).Wrap(true));
        Field(GetText("Follow player"), targets);
        Body.Children.Add(new HStack(
            Button(GetText("Create"), Create), Button(GetText("Move"), Move), Button(GetText("Follow"), Follow)));
        Body.Children.Add(new HStack(
            Button(GetText("Stop"), () => WithBot(bot => bot.StopAsync(stopping))),
            Button(GetText("Remove"), () => WithBot(bot => { bot.Dispose(); return ValueTask.FromResult(true); })),
            Button(GetText("Refresh"), Refresh)));
        Field(GetText("Weapon policy"), weapons);
        Field(GetText("Mining area (X Y W H)"), miningArea);
        Field(GetText("Equipment (slot item stack)"), loadout);
        Body.Children.Add(new HStack(
            Button(GetText("Guard"), Guard),
            Button(GetText("Collect"), () => WithBot(bot => bot.ConfigureAsync(WorldBotMode.Collect, cancellationToken: stopping))),
            Button(GetText("Return"), Return),
            Button(GetText("Mine"), Mine),
            Button(GetText("Equip"), Equip)));
        Field(GetText("Duel opponent"), opponents);
        Body.Children.Add(new HStack(Button(GetText("God mode"), ToggleGodMode), Button(GetText("Duel"), Duel), Button(GetText("Duel player"), DuelPlayer)));
        bots.SelectionChanged((_, _) => UpdateDetails());
    }

    private Button Button(string label, Action action) => new Button(label).Click(() => { if (!Busy) action(); });

    internal override void Update(OperationsSnapshot snapshot)
    {
        var next = snapshot.Players.Where(player => player.WorldId == service.World && player.SessionId is not null).ToArray();
        bool changed = !players.Select(p => (p.Id, p.SessionId, p.Name)).SequenceEqual(next.Select(p => (p.Id, p.SessionId, p.Name)));
        if (changed)
        {
            var selected = (uint)targets.SelectedIndex < (uint)players.Count ? players[targets.SelectedIndex].SessionId : null;
            targets.Items.Clear();
            targets.Items.AddRange(next.Length == 0 ? [GetText("No players")] : next.Select(p => p.Name));
            int index = Array.FindIndex(next, p => p.SessionId == selected);
            targets.SelectedIndex = index >= 0 ? index : 0;
        }
        players = next;
        if (!initialized && IsOpen) { initialized = true; Refresh(); }
        else if (IsOpen && !Busy && !refreshing && Environment.TickCount64 >= nextRefresh) RefreshLive();
    }

    private WorldBotSnapshot? Selected => (uint)bots.SelectedIndex < (uint)snapshots.Count ? snapshots[bots.SelectedIndex] : null;

    private void Refresh()
    {
        refreshEpoch++;
        Submit(async () =>
        {
            pending = await service.SnapshotAsync(stopping);
            return GetText("Bot list refreshed.");
        });
    }

    private void RefreshLive()
    {
        if (Dialog.App is not { } app) return;
        refreshing = true;
        nextRefresh = Environment.TickCount64 + 1000;
        long epoch = refreshEpoch;
        _ = Task.Run(async () =>
        {
            IReadOnlyList<WorldBotSnapshot>? next = null;
            try { next = await service.SnapshotAsync(stopping); }
            catch (Exception) { } // The explicit Refresh action surfaces errors.
            app.Post(() =>
            {
                refreshing = false;
                if (IsOpen && !Busy && epoch == refreshEpoch && next is not null) ApplySnapshots(next, Selected?.Id);
            });
        });
    }

    private void Create()
    {
        string requested = name.Text?.Trim() ?? "";
        if (requested.Length is < 1 or > 20) { Feedback.Text = GetText("Enter a bot name from 1 to 20 characters."); return; }
        if (!TryPosition(allowEmpty: true, out var spawn)) return;
        refreshEpoch++;
        Submit(async () =>
        {
            var bot = await service.CreateAsync(requested, spawn, stopping);
            selectAfterRefresh = bot?.Id;
            pending = await service.SnapshotAsync(stopping);
            return bot is not null ? GetText("Bot created.") : GetText("Bot could not be created.");
        });
    }

    private void Move()
    {
        if (!TryPosition(allowEmpty: false, out var goal)) return;
        WithBot(bot => bot.MoveAsync(goal!.Value, stopping));
    }

    private PlayerSnapshot? Target => (uint)targets.SelectedIndex < (uint)players.Count ? players[targets.SelectedIndex] : null;

    private void Duel()
    {
        if (Selected is not { } selected || (uint)opponents.SelectedIndex >= (uint)snapshots.Count ||
            snapshots[opponents.SelectedIndex].Id == selected.Id)
        { Feedback.Text = GetText("Select two different bots."); return; }
        Guid opponent = snapshots[opponents.SelectedIndex].Id;
        var weapon = (BotWeaponPolicy)weapons.SelectedIndex;
        WithBot(bot => bot.DuelAsync(opponent, weapon, stopping));
    }

    private void DuelPlayer()
    {
        if (Target is not { } player) { Feedback.Text = GetText("Select a connected player."); return; }
        var weapon = (BotWeaponPolicy)weapons.SelectedIndex;
        WithBot(bot => bot.DuelPlayerAsync(player, weapon, stopping));
    }

    private void ToggleGodMode()
    {
        if (Selected is not { } bot) { Feedback.Text = GetText("Select a bot."); return; }
        WithBot(actor => actor.SetGodModeAsync(!bot.GodMode, stopping));
    }

    private void Guard()
    {
        var target = Target;
        var weapon = (BotWeaponPolicy)weapons.SelectedIndex;
        WithBot(bot => bot.ConfigureAsync(WorldBotMode.Guard, target, weapon: weapon, cancellationToken: stopping));
    }

    private void Return()
    {
        if (Target is not { } player) { Feedback.Text = GetText("Select a connected player."); return; }
        WithBot(bot => bot.ConfigureAsync(WorldBotMode.Return, player, cancellationToken: stopping));
    }

    private void Mine()
    {
        if (!TryNumbers(miningArea.Text, 4, out var values)) { Feedback.Text = GetText("Enter four non-negative integers."); return; }
        WithBot(bot => bot.ConfigureAsync(WorldBotMode.Mine, area: new(values[0], values[1], values[2], values[3]), cancellationToken: stopping));
    }

    private void Equip()
    {
        if (!TryNumbers(loadout.Text, 3, out var values)) { Feedback.Text = GetText("Enter three non-negative integers."); return; }
        WithBot(bot => bot.EquipAsync(new(values[0], values[1], values[2]), stopping));
    }

    private static bool TryNumbers(string? input, int count, out int[] numbers)
    {
        var parts = (input ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        numbers = new int[count];
        if (parts.Length != count) return false;
        for (int i = 0; i < count; i++)
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return false;
        return true;
    }

    private void Follow()
    {
        if ((uint)targets.SelectedIndex >= (uint)players.Count) { Feedback.Text = GetText("Select a connected player."); return; }
        PlayerSnapshot player = players[targets.SelectedIndex];
        WithBot(bot => bot.FollowAsync(player, stopping));
    }

    private void WithBot(Func<IWorldBot, ValueTask<bool>> action)
    {
        if (Selected is not { } selected) { Feedback.Text = GetText("Select a bot."); return; }
        refreshEpoch++;
        Submit(async () =>
        {
            var bot = await service.FindAsync(selected.Id, stopping);
            bool applied = bot is not null && await action(bot);
            pending = await service.SnapshotAsync(stopping);
            return applied ? GetText("Bot action applied.") : GetText("Bot is unavailable or the action was rejected.");
        });
    }

    private bool TryPosition(bool allowEmpty, out PlayerPosition? result)
    {
        result = null;
        string[] coordinates = (position.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (allowEmpty && coordinates.Length == 0) return true;
        if (coordinates.Length == 2 && int.TryParse(coordinates[0], NumberStyles.None, CultureInfo.InvariantCulture, out int x) &&
            int.TryParse(coordinates[1], NumberStyles.None, CultureInfo.InvariantCulture, out int y))
        {
            result = new(x * 16f + 8, y * 16f + 8);
            return true;
        }
        Feedback.Text = GetText("Enter two non-negative tile coordinates (X Y).");
        return false;
    }

    protected override void ShowResult(string text)
    {
        if (pending is { } next)
        {
            Guid? selected = selectAfterRefresh ?? Selected?.Id;
            pending = null;
            selectAfterRefresh = null;
            ApplySnapshots(next, selected);
        }
        base.ShowResult(text);
    }

    private void ApplySnapshots(IReadOnlyList<WorldBotSnapshot> next, Guid? selected)
    {
        bool changed = !snapshots.Select(bot => (bot.Id, bot.Name, bot.Slot)).SequenceEqual(next.Select(bot => (bot.Id, bot.Name, bot.Slot)));
        Guid? opponent = (uint)opponents.SelectedIndex < (uint)snapshots.Count ? snapshots[opponents.SelectedIndex].Id : null;
        snapshots = next;
        if (changed)
        {
            bots.Items.Clear();
            bots.Items.AddRange(next.Count == 0 ? [GetText("No bots")] : next.Select(bot => $"{bot.Name} [{bot.Slot}]"));
            opponents.Items.Clear();
            opponents.Items.AddRange(next.Count == 0 ? [GetText("No bots")] : next.Select(bot => $"{bot.Name} [{bot.Slot}]"));
        }
        int index = -1;
        for (int i = 0; i < next.Count; i++) if (next[i].Id == selected) { index = i; break; }
        bots.SelectedIndex = index >= 0 ? index : 0;
        int opponentIndex = -1;
        for (int i = 0; i < next.Count; i++) if (next[i].Id == opponent) { opponentIndex = i; break; }
        opponents.SelectedIndex = opponentIndex >= 0 ? opponentIndex : 0;
        UpdateDetails();
    }

    private void UpdateDetails()
    {
        details.Text = Selected is not { } bot ? "" : GetText($"State: {GetText(bot.Dead ? "Dead" : bot.Behavior.ToString())} — tile {bot.Position.X / 16:F1}, {bot.Position.Y / 16:F1}");
    }
}
