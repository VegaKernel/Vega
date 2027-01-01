using NUnit.Framework;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Core.Messaging;
using Vega.Core.Scenes;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class PlayerChatCommandsTests
{
    [Test]
    public async Task ArenasScopePlainChatMentionsActionsAndTeamsButKeepWhispersPrivate()
    {
        var f = new Fixture();
        var world = f.Alice.WorldId;
        var rooms = new SceneVisibilityRuntime();
        var owner = Guid.NewGuid();
        var players = new[] { f.Alice, f.Bob, f.OtherTeam };
        foreach (var p in players)
            rooms.OpenSession(world, new(p.SessionId!.Value, p.Id, p.Name, DateTimeOffset.UtcNow));
        var mentions = new List<PlayerSnapshot>();
        var pipeline = new ChatPipeline(moderation: [f.Moderation],
            decorateAccepted: new Vega.Modules.Mentions.MentionRenderer((_, _) => true, _ => null, mentions.Add))
            { Rooms = rooms };
        var message = new ChatMessageContext(world, f.Alice, "plain", players);
        Assert.That(pipeline.Process(message).RequiresCustomDelivery, Is.False);
        using var game = rooms.CreateSandbox(world, "game", "test", owner, new(1,1,30,30), 3, default);
        using var lobby = rooms.CreateSandbox(world, "lobby", "test", owner, new(31,1,30,30), 3, default);
        Assert.That(game.TryEnter(SceneSessionObserver.From(f.Alice)), Is.True);
        Assert.That(game.TryEnter(SceneSessionObserver.From(f.OtherTeam)), Is.True);
        Assert.That(lobby.TryEnter(SceneSessionObserver.From(f.Bob)), Is.True);
        Assert.That(pipeline.Process(message).RequiresCustomDelivery, Is.False, "Shared chat is the compatibility default.");
        game.SharedChat = false;
        var global = pipeline.Process(message with { Sender = f.Bob });
        Assert.That(global.RoomLocal, Is.False);
        Assert.That(global.RequiresCustomDelivery, Is.True);
        Assert.That(global.Deliveries.Select(d => d.RecipientId), Is.EqualTo(new[] { f.Bob.Id }));
        lobby.SharedChat = false;
        var result = pipeline.Process(message);
        Assert.That(result.RequiresCustomDelivery, Is.True, "Native fallback would broadcast across rooms.");
        Assert.That(result.Deliveries.Select(d => d.RecipientId), Is.EqualTo(new[] { f.Alice.Id, f.OtherTeam.Id }));
        PublicChatAcceptedObservation accepted = default;
        pipeline.Accepted += e => accepted = e;
        pipeline.ObserveAccepted(message, result);
        Assert.That(accepted.RoomLocal, Is.True);
        Assert.That(accepted.Recipients.Select(r => r.SessionId), Is.EqualTo(new[] { f.Alice.SessionId, f.OtherTeam.SessionId }));
        pipeline.Process(message with { Content = "@Bob @Other" });
        Assert.That(mentions, Is.EqualTo(new[] { f.OtherTeam }));

        using var commands = f.Start(pipeline);
        await f.Run(f.Alice, "party", "red");
        Assert.That(f.Deliveries.Select(d => d.Player), Is.EqualTo(new[] { f.Alice }));
        f.Deliveries.Clear();
        await f.Run(f.Alice, "me", "waves");
        Assert.That(f.Deliveries.Select(d => d.Player), Is.EqualTo(new[] { f.Alice, f.OtherTeam }));
        f.Deliveries.Clear();
        await f.Run(f.Alice, "w", "Bob", "hello");
        Assert.That(f.Deliveries.Select(d => d.Player), Is.EqualTo(new[] { f.Bob, f.Alice }));

        Assert.That(lobby.TryEnter(SceneSessionObserver.From(f.Alice)), Is.True);
        Assert.That(pipeline.Process(message).Deliveries.Select(d => d.RecipientId), Is.EqualTo(new[] { f.Alice.Id, f.Bob.Id }));
        game.SharedChat = lobby.SharedChat = true;
        Assert.That(pipeline.Process(message).Deliveries, Has.Count.EqualTo(3));
        lobby.SharedChat = false;
        f.Moderation.Muted = true;
        Assert.That(pipeline.Process(message).Allowed, Is.False);
        f.Moderation.Muted = false;
        rooms.OpenSession(world, new(PlayerSessionId.New(), f.Alice.Id, "new", DateTimeOffset.UtcNow));
        Assert.That(pipeline.Process(message).Allowed, Is.False);
    }

    [Test]
    public async Task TypedMessagePolicyFiltersChatBodiesAndBothWhisperDeliveries()
    {
        var f = new Fixture();
        var pipeline = new ChatPipeline(moderation: [f.Moderation]);
        var kinds = new List<ChatMessageKind>();
        pipeline.BeforeChatMessage += value =>
        {
            kinds.Add(value.Kind);
            Assert.That(value.Content, Does.Not.Contain("Bob "));
            return value.Content == "stop" ? ChatTextPolicyDecision.Reject() : ChatTextPolicyDecision.Replace("clean");
        };
        using var commands = f.Start(pipeline);
        Assert.That((await f.Run(f.Alice, "w", "Bob", "raw")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(f.Deliveries.Select(d => d.Message), Is.EqualTo(new[] { "<From Alice> clean", "<To Bob> clean" }));
        Assert.That((await f.Run(f.Bob, "r", "raw")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await f.Run(f.Alice, "party", "raw")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await f.Run(f.Alice, "me", "stop")).ErrorCode, Is.EqualTo("chat.rejected"));
        Assert.That(kinds, Is.EqualTo(new[] { ChatMessageKind.Whisper, ChatMessageKind.Reply, ChatMessageKind.Party, ChatMessageKind.Emote }));
        f.Moderation.Muted = true;
        Assert.That((await f.Run(f.Alice, "w", "Bob", "raw")).ErrorCode, Is.EqualTo("chat.rejected"));
    }

    [Test]
    public async Task WhisperAndReplyStayInTheOriginalSessionAndRespectOptOut()
    {
        var fixture = new Fixture();
        using var chat = fixture.Start();
        Assert.That((await fixture.Run(fixture.Alice, "w", "Bob", "hello")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Deliveries.Select(d => d.Player), Is.EqualTo(new[] { fixture.Bob, fixture.Alice }));
        fixture.Deliveries.Clear();
        Assert.That((await fixture.Run(fixture.Bob, "r", "hello back")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Deliveries.Select(d => d.Player), Is.EqualTo(new[] { fixture.Alice, fixture.Bob }));
        await fixture.Run(fixture.Bob, "wa");
        fixture.Deliveries.Clear();
        Assert.That((await fixture.Run(fixture.Alice, "w", "Bob", "hello")).ErrorCode, Is.EqualTo("chat.whisper_blocked"));
        Assert.That(fixture.Deliveries, Is.Empty);
        PlayerSnapshot replacement = fixture.Bob with { SessionId = PlayerSessionId.New() };
        fixture.Replace(fixture.Bob, replacement);
        Assert.That((await fixture.Run(fixture.Alice, "r", "hello")).ErrorCode, Is.EqualTo("chat.whisper_offline"));
        Assert.That((await fixture.Run(fixture.Alice, "w", "Bob", "hello")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Deliveries.First().Player, Is.EqualTo(replacement));
    }

    [Test]
    public async Task PartyAndActionRespectWorldTeamAndModeration()
    {
        var fixture = new Fixture();
        using var chat = fixture.Start();
        Assert.That((await fixture.Run(fixture.Alice, "party", "team only")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Deliveries.Select(d => d.Player), Is.EquivalentTo(new[] { fixture.Alice, fixture.Bob }));
        fixture.Deliveries.Clear();
        Assert.That((await fixture.Run(fixture.Alice, "me", "waves")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(fixture.Deliveries.Select(d => d.Player), Is.EquivalentTo(new[] { fixture.Alice, fixture.Bob, fixture.OtherTeam }));
        Assert.That(fixture.Deliveries.Select(d => d.Message), Is.All.EqualTo("*Alice waves"));
        fixture.Deliveries.Clear();
        fixture.Moderation.Muted = true;
        Assert.That((await fixture.Run(fixture.Alice, "w", "Bob", "muted")).ErrorCode, Is.EqualTo("chat.rejected"));
        Assert.That((await fixture.Run(fixture.Alice, "party", "muted")).ErrorCode, Is.EqualTo("chat.rejected"));
        Assert.That(fixture.Deliveries, Is.Empty);
        Assert.That((await fixture.Run(fixture.Alice, "w", "Remote", "message")).ErrorCode, Is.EqualTo("chat.target_not_unique"));
    }

    [Test]
    public async Task ConsoleWhispersAndEmotesUseWorldAndSessionBoundDelivery()
    {
        var f = new Fixture();
        using var commands = f.Start();
        const string world = "arena";
        Assert.That((await f.Console(world, "reply")).ErrorCode, Is.EqualTo("chat.no_reply"));
        Assert.That((await f.Console(world, "wallow")).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await f.Console(world, "pm", "tsi:2", "console message")).Messages!.Single().Arguments,
            Is.EqualTo(new[] { "Bob", "console message" }));
        Assert.That(f.Deliveries.Single(), Is.EqualTo((f.Bob, "<From Server> console message")));
        Assert.That((await f.Run(f.Bob, "r", "to server")).ErrorCode, Is.EqualTo("chat.whisper_offline"));
        Assert.That((await f.Console("other", "reply", "private")).ErrorCode, Is.EqualTo("chat.no_reply"));
        await f.Run(f.Bob, "wa");
        Assert.That((await f.Console(world, "r", "blocked")).ErrorCode, Is.EqualTo("chat.whisper_blocked"));
        await f.Run(f.Bob, "wa");
        await f.Console(world, "r", "again");
        Assert.That(f.Deliveries.Last(), Is.EqualTo((f.Bob, "<From Server> again")));
        f.Replace(f.Bob, f.Bob with { SessionId = PlayerSessionId.New() });
        Assert.That((await f.Console(world, "r", "wrong session")).ErrorCode, Is.EqualTo("chat.whisper_offline"));
        f.Deliveries.Clear();
        await f.Console(world, "me", "waves");
        Assert.That(f.Deliveries.Count, Is.EqualTo(3));
        Assert.That(f.Deliveries.Select(d => d.Message), Is.All.EqualTo("*Server waves"));
        Assert.That(f.Deliveries.All(d => d.Player.WorldId.Value == world), Is.True);
    }

    [Test]
    public async Task PublicChatPoliciesCannotObserveWhispersPartyOrEmotesAndImportedPermissionsWork()
    {
        var f = new Fixture();
        var pipeline = new ChatPipeline();
        var exposed = new List<string>();
        pipeline.BeforePublicChat += value => { exposed.Add(value.Content); return ChatTextPolicyDecision.Reject(); };
        using var commands = f.Start(pipeline);
        Assert.That((await f.RunWith(f.Alice, "unrelated", "w", "Bob", "secret")).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await f.RunWith(f.Alice, "vega.whisper", "w", "Bob", "secret")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(f.Deliveries.Select(d => d.Message), Is.EqualTo(new[] { "<From Alice> secret", "<To Bob> secret" }));
        Assert.That((await f.RunWith(f.Alice, "vega.partychat", "party", "team")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await f.RunWith(f.Alice, "vega.thirdperson", "me", "waves")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(exposed, Is.Empty);
        pipeline.Process(new(f.Alice.WorldId, f.Alice, "public", [f.Bob]));
        Assert.That(exposed, Is.EqualTo(new[] { "public" }));
        pipeline.Process(new(f.Alice.WorldId, f.Alice, "  /help", [f.Bob]));
        Assert.That(exposed, Is.EqualTo(new[] { "public", "  /help" }));
    }

    private sealed class Fixture : IPlayerDirectory, IPlayerMessenger, IPlayerSessionLifecycle
    {
        public PlayerSnapshot Alice { get; } = Player(1, "Alice", 1, "arena");
        public PlayerSnapshot Bob { get; } = Player(2, "Bob", 1, "arena");
        public PlayerSnapshot OtherTeam { get; } = Player(3, "Other", 2, "arena");
        private List<PlayerSnapshot> players = [];
        private readonly CommandDispatcher dispatcher = new([]);
        public ModerationRule Moderation { get; } = new();
        public List<(PlayerSnapshot Player, string Message)> Deliveries { get; } = [];
        public event Action<PlayerSessionOpened>? Opened { add { } remove { } }
        public event Action<PlayerSessionClosed>? Closed;

        public Fixture() => players = [Alice, Bob, OtherTeam, Player(4, "Remote", 1, "other")];
        public PlayerChatCommands Start(ChatPipeline? pipeline = null) => new(dispatcher, this, this, this,
            pipeline ?? new ChatPipeline(moderation: [Moderation]), static _ => new ChatColor(255, 0, 0));
        public ValueTask<CommandExecutionResult> Console(string world, string command, params string[] args) =>
            dispatcher.DispatchAsync(new(command, args, new ConsolePrincipal(), new Output()) { WorldId = new(world) });
        public ValueTask<CommandExecutionResult> RunWith(PlayerSnapshot actor, string permission, string command, params string[] args) =>
            dispatcher.DispatchAsync(new(command, args, new Principal(actor, permission), new Output()) { WorldId = actor.WorldId });
        public ValueTask<CommandExecutionResult> Run(PlayerSnapshot actor, string command, params string[] args) =>
            dispatcher.DispatchAsync(new(command, args, new Principal(actor), new Output()) { WorldId = actor.WorldId });
        public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => players;
        public bool TryGet(PlayerId id, out PlayerSnapshot? player) => (player = players.Find(p => p.Id == id)) is not null;
        public bool TryFindExact(string name, out PlayerSnapshot? player) => (player = players.Find(p => p.Name == name)) is not null;
        public void Replace(PlayerSnapshot old, PlayerSnapshot replacement)
        {
            players[players.IndexOf(old)] = replacement;
            Closed?.Invoke(new(old.SessionId!.Value, old.Id, old.Name, DateTimeOffset.UtcNow));
        }
        public ValueTask<PlayerOperationResult> SendMessageAsync(PlayerId id, string message, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Chat must use session-bound delivery.");
        public ValueTask<PlayerOperationResult> SendMessageAsync(PlayerSnapshot player, string message, CancellationToken cancellationToken = default)
        {
            Deliveries.Add((player, message));
            return ValueTask.FromResult(PlayerOperationResult.Applied());
        }
        private static PlayerSnapshot Player(int id, string name, int team, string world) =>
            new(new(id), name, false, 100, 100, 20, 20, new(0, 0), false, team)
            { WorldId = new(world), SessionId = PlayerSessionId.New() };
    }

    private sealed class ModerationRule : IChatModerationRule
    {
        public bool Muted { get; set; }
        public ChatModerationDecision Evaluate(ChatMessageContext context, string content) => Muted ? ChatModerationDecision.Reject("Muted") : ChatModerationDecision.Allow;
    }

    private sealed class ConsolePrincipal : ICommandPrincipal
    {
        public string Name => "Server";
        public bool IsServer => true;
        public bool HasPermission(string permission) => true;
    }

    private sealed class Principal(PlayerSnapshot player, string? grant = null) : IPlayerCommandPrincipal
    {
        public string Name => player.Name;
        public bool IsServer => false;
        public string CultureSubjectId => player.Name;
        public PlayerId PlayerId => player.Id;
        public PlayerSessionId? SessionId => player.SessionId;
        public string PlayerName => player.Name;
        public string? AccountName => null;
        public bool HasPermission(string permission) => grant is null || grant == permission;
    }

    private sealed class Output : ICommandOutput
    {
        public ValueTask InfoAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SuccessAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask WarningAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ErrorAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
