using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;

namespace Vega.Core.Messaging;

/// <summary>Explicit recipient audiences for TShock-style private and team chat.</summary>
public sealed partial class PlayerChatCommands : IDisposable
{
    private readonly IPlayerDirectory players;
    private readonly IPlayerMessenger messenger;
    private readonly IPlayerSessionLifecycle sessions;
    private readonly IChatPipeline chat;
    private readonly Func<int, ChatColor?> teamColor;
    private readonly object sync = new();
    private readonly Dictionary<PlayerSessionId, PlayerSnapshot?> partners = [];
    private readonly Dictionary<WorldId, PlayerSnapshot> consolePartners = [];
    private readonly HashSet<PlayerSessionId> blocked = [];
    private readonly List<IDisposable> registrations = [];

    public PlayerChatCommands(ICommandRegistry registry, IPlayerDirectory players, IPlayerMessenger messenger,
        IPlayerSessionLifecycle sessions, IChatPipeline chat, Func<int, ChatColor?> teamColor)
    {
        this.players = players;
        this.messenger = messenger;
        this.sessions = sessions;
        this.chat = chat;
        this.teamColor = teamColor;
        try
        {
            Register("whisper", ["w", "tell", "pm", "dm"], ["vega.whisper", "vega.chat.whisper"], true, "whisper <player> <message>", "Sends a PM to a player.", WhisperAsync);
            Register("reply", ["r"], ["vega.whisper", "vega.chat.whisper"], true, "reply <message>", "Replies to a PM sent to you.", ReplyAsync);
            Register("wallow", ["wa"], ["vega.whisper", "vega.chat.whisper"], false, "wallow", "Toggles to either ignore or recieve whispers from other players.", ToggleAsync);
            Register("party", ["p"], ["vega.partychat", "vega.chat.party"], false, "party <message>", "Sends a message to everyone on your team.", PartyAsync);
            Register("me", [], ["vega.thirdperson", "vega.chat.me"], true, "me <action>", "Sends an action message to everyone.", ActionAsync);
            sessions.Closed += OnClosed;
        }
        catch { Dispose(); throw; }

        void Register(string name, string[] aliases, string[] permissions, bool allowServer, string syntax, string helpText,
            Func<CommandInvocation, CancellationToken, ValueTask<CommandExecutionResult>> execute) =>
            registrations.Add(registry.Register(new Handler(new(name, aliases, permissions, allowServer, syntax) { HelpText = helpText }, execute)));
    }

    private ValueTask<CommandExecutionResult> ToggleAsync(CommandInvocation invocation, CancellationToken token)
    {
        if (invocation.Arguments.Count != 0) return ValueTask.FromResult(Usage());
        if (Self(invocation) is not { SessionId: { } session }) return ValueTask.FromResult(Unavailable());
        bool enabled;
        lock (sync) { enabled = blocked.Remove(session); if (!enabled) blocked.Add(session); }
        return ValueTask.FromResult(CommandExecutionResult.WithMessages(enabled
            ? MessageDescriptor.Info("chat.whispers_on").WithDefaultText("You may now receive whispers from other players.")
            : MessageDescriptor.Info("chat.whispers_off").WithDefaultText("You will no longer receive whispers from other players."),
            MessageDescriptor.Info("chat.whispers_hint").WithDefaultText("You can use /wa to toggle this setting.")));
    }

    private ValueTask<CommandExecutionResult> PartyAsync(CommandInvocation invocation, CancellationToken token) => SendAudienceAsync(invocation, true, token);
    private ValueTask<CommandExecutionResult> ActionAsync(CommandInvocation invocation, CancellationToken token) => SendAudienceAsync(invocation, false, token);

    private async ValueTask<CommandExecutionResult> SendAudienceAsync(CommandInvocation invocation, bool party, CancellationToken token)
    {
        string content = string.Join(' ', invocation.Arguments);
        if (!Valid(content)) return Usage();
        if (invocation.Principal.IsServer && !party)
        {
            foreach (var player in players.SnapshotOnlinePlayers().Where(p => p.WorldId == invocation.WorldId && p.SessionId.HasValue))
                await messenger.SendChatMessageAsync(player, $"*Server {content}", EmoteColor, token).ConfigureAwait(false);
            return CommandExecutionResult.Success;
        }
        if (Self(invocation) is not { } sender) return Unavailable();
        if (party && sender.Team == 0) return Failure("chat.no_team", "You are not in a party!");
        var audience = players.SnapshotOnlinePlayers().Where(p => p.SessionId.HasValue && p.WorldId == sender.WorldId &&
            (!party || p.Team == sender.Team)).ToArray();
        var result = chat.Process(new(sender.WorldId, sender, content, audience)
            { IsCommandMessage = true, Kind = party ? ChatMessageKind.Party : ChatMessageKind.Emote });
        if (!result.Allowed) return Failure("chat.rejected", result.RejectionReason ?? "Chat rejected.");
        for (int i = 0; i < result.Deliveries.Count; i++)
        {
            var delivery = result.Deliveries[i];
            if (!IsCurrent(sender) || party && (!players.TryGet(sender.Id, out var currentSender) || currentSender?.Team != sender.Team))
                return Unavailable();
            if (delivery.ResolveRecipient(audience, i) is not { } recipient || !IsCurrent(recipient) ||
                party && (!players.TryGet(recipient.Id, out var current) || current?.Team != sender.Team)) continue;
            string displayName = delivery.SenderDisplayName ?? sender.Name;
            string prefix = $"{displayName}: ";
            string body = delivery.Content.StartsWith(prefix, StringComparison.Ordinal) ? delivery.Content[prefix.Length..] : delivery.Content;
            string message = party ? $"<{sender.Name}> {body}" : $"*{sender.Name} {body}";
            await messenger.SendChatMessageAsync(recipient, message, party ? teamColor(sender.Team) : EmoteColor, token).ConfigureAwait(false);
        }
        return new(CommandExecutionStatus.Success);
    }

    private static readonly ChatColor EmoteColor = new(205, 133, 63);

    private PlayerSnapshot? Self(CommandInvocation invocation) => invocation.Principal is IPlayerCommandPrincipal { SessionId: { } session } principal &&
        players.TryGet(principal.PlayerId, out var player) && player?.SessionId == session && player.WorldId == invocation.WorldId ? player : null;

    private bool IsCurrent(PlayerSnapshot expected) => players.TryGet(expected.Id, out var actual) && actual is not null &&
        actual.SessionId == expected.SessionId && actual.WorldId == expected.WorldId;
    private static bool Valid(string content) => !string.IsNullOrWhiteSpace(content) && content.Length <= 512;
    private static CommandExecutionResult Usage() => new(CommandExecutionStatus.InvalidUsage, "chat.usage");
    private static CommandExecutionResult Unavailable() => Failure("chat.player_unavailable", "Player is no longer available.");
    private static CommandExecutionResult Failure(string code, string text) => CommandExecutionResult.Failed(code, MessageDescriptor.Error(code).WithDefaultText(text));

    private void OnClosed(PlayerSessionClosed closed)
    {
        lock (sync)
        {
            blocked.Remove(closed.SessionId);
            partners.Remove(closed.SessionId);
        }
    }

    public void Dispose()
    {
        sessions.Closed -= OnClosed;
        foreach (var registration in registrations) registration.Dispose();
        registrations.Clear();
        lock (sync) { blocked.Clear(); partners.Clear(); consolePartners.Clear(); }
    }

    private sealed class Handler(CommandDescriptor descriptor, Func<CommandInvocation, CancellationToken, ValueTask<CommandExecutionResult>> execute) : ICommandHandler
    {
        public CommandDescriptor Descriptor => descriptor;
        public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken) => execute(invocation, cancellationToken);
    }
}
