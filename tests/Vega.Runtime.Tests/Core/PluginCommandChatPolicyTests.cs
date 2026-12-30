using Vega.PluginSdk;
using NUnit.Framework;
using Vega.Contracts.Authorization;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Core.Authorization;
using Vega.Core.Messaging;
using Vega.Core.Modules;
using Vega.Modules.Administration;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class PluginCommandChatPolicyTests
{
    [Test]
    public void AcceptedChatUsesFinalColorAndOriginalAudienceEvenWhenDeliveriesAreFiltered()
    {
        var sender = Player();
        var other = sender with { Id = new(2), SessionId = PlayerSessionId.New() };
        var foreign = sender with { Id = new(3), WorldId = new("elsewhere") };
        var context = new ChatMessageContext(sender.WorldId, sender, "hi", [sender, other, foreign]);
        var chat = new ChatPipeline();
        chat.ResolveChatPresentation += _ => ChatPresentationDecision.Replace(new("[Mod]", "!", "FE8a12"));
        PublicChatAcceptedObservation observed = default;
        chat.Accepted += value => observed = value;
        var result = chat.Process(context);
        chat.ObserveAccepted(context, result with
        {
            Deliveries = [result.Deliveries[1] with { Content = "recipient-only text" }, result.Deliveries[2], new(new(99), "unknown")]
        });
        Assert.That(observed.Content, Is.EqualTo("hi"));
        Assert.That(observed.FormattedText, Is.EqualTo("[Mod]fixture!: hi"));
        Assert.That(observed.Color, Is.EqualTo(new ChatColor(254, 138, 18)));
        Assert.That(observed.Recipients, Is.EqualTo(new[] { new ChatRecipientSession(other.Id, other.SessionId!.Value) }));

        chat.ObserveAccepted(context, result with
        {
            Deliveries = [result.Deliveries[0], result.Deliveries[1] with { Color = new(0, 1, 2) }]
        });
        Assert.That(observed.Color, Is.Null);
        Assert.That(observed.Recipients.Select(x => x.PlayerId), Is.EqualTo(new[] { sender.Id, other.Id }));
    }

    [Test]
    public async Task TypedChatAndPreJoinNamePoliciesRetireWithoutChangingOtherWorlds()
    {
        var player = Player();
        var directory = new Players { Current = player };
        var chat = new ChatPipeline(moderation: [new RejectBlocked()]);
        var names = new CharacterNamePolicy();
        await using var scope = new HotModuleRegistrationScope(new(new CommandDispatcher([]), new Logger())
        {
            Players = new(Directory: directory), World = new(Id: player.WorldId, Chat: chat),
            Identity = new() { CharacterNames = names }
        }, new("Guard", Path.GetTempPath()));
        Assert.That(scope.Activity.CharacterNamePolicyAvailable && scope.Activity.ChatMessagePolicyAvailable, Is.True);
        scope.Activity.BeforeCharacterName(name => name == "123" ? CharacterNameDecision.Reject("Choose a readable name") : CharacterNameDecision.Allow);
        scope.Activity.BeforeChatMessage(value => value.Kind == ChatMessageKind.Whisper ? ChatTextPolicyDecision.Replace("clean") : ChatTextPolicyDecision.Allow);
        ChatPipelineResult Message() => chat.Process(new(player.WorldId, player, "raw", [player]) { IsCommandMessage = true, Kind = ChatMessageKind.Whisper });
        Assert.That(names.Evaluate("123").Reason, Is.EqualTo("Choose a readable name"));
        Assert.That(names.Evaluate("Alice").Rejected, Is.False);
        Assert.That(Message().PublicContent, Is.EqualTo("clean"));
        directory.Current = player with { SessionId = PlayerSessionId.New() };
        Assert.That(Message().PublicContent, Is.EqualTo("raw"));
        directory.Current = player;
        await scope.DisposeAsync();
        Assert.That(names.Evaluate("123").Rejected, Is.False);
        Assert.That(Message().PublicContent, Is.EqualTo("raw"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ChatFieldsHaveIndependentPrioritiesAcrossReloads(bool reverse)
    {
        var player = Player();
        var chat = new ChatPipeline();
        var host = new ServerPluginHostServices(new CommandDispatcher([]), new Logger())
        {
            Players = new(Directory: new Players { Current = player }),
            World = new(Id: player.WorldId, Chat: chat)
        };
        HotModuleRegistrationScope Add(string name, ChatPresentationDecision decision)
        {
            var scope = new HotModuleRegistrationScope(host, new(name, Path.GetTempPath()));
            scope.Activity.OnChatPresentation(_ => decision);
            return scope;
        }
        var providers = new (string Name, ChatPresentationDecision Offer)[]
        {
            ("Voter", new(10, "[vote]", "!", "123456")), ("Clan", new(15, "[clan]")),
            ("Other", new(15, "[other]")), ("Personal", new(30, "[me]", ""))
        };
        if (reverse) Array.Reverse(providers);
        var scopes = providers.ToDictionary(p => p.Name, p => Add(p.Name, p.Offer));
        ChatDelivery Send() => chat.Process(new(player.WorldId, player, "hi", [player])).Deliveries[0];
        try
        {
            Assert.That(Send().Content, Is.EqualTo("[me]fixture: hi"));
            Assert.That(Send().Color, Is.EqualTo(new ChatColor(18, 52, 86)));
            await scopes["Personal"].DisposeAsync();
            Assert.That(Send().Content, Is.EqualTo("[clan]fixture!: hi"));
            await scopes["Clan"].DisposeAsync();
            Assert.That(Send().Content, Is.EqualTo("[other]fixture!: hi"));
            await scopes["Other"].DisposeAsync();
            Assert.That(Send().Content, Is.EqualTo("[vote]fixture!: hi"));
        }
        finally { foreach (var scope in scopes.Values) await scope.DisposeAsync(); }
        Assert.That(Send().Content, Is.EqualTo("fixture: hi"));
    }

    [Test]
    public async Task PersonalChatStyleKeepsModerationAndEffectiveGroupAndRetiresWithPlugin()
    {
        var player = Player();
        var directory = new Players { Current = player };
        var group = new GroupSnapshot("default", null, new HashSet<string>())
        {
            Presentation = new("[base]", "", "FFFFFF")
        };
        var chat = new ChatPipeline(moderation: [new RejectBlocked()], group: _ => group,
            chatFormat: System.Text.CompositeFormat.Parse("{0} {1}{2}{3}: {4}"));
        await using var scope = new HotModuleRegistrationScope(new(new CommandDispatcher([]), new Logger())
        {
            Players = new(Directory: directory), World = new(Id: player.WorldId, Chat: chat)
        }, new("PersonalStyle", Path.GetTempPath()));
        Assert.That(scope.Activity.ChatPresentationAvailable, Is.True);
        int calls = 0;
        scope.Activity.OnChatPresentation(context =>
        {
            calls++;
            return context.GroupName == "default" ? ChatPresentationDecision.Replace(new("[VIP]", "!", "FF822E")) : ChatPresentationDecision.Keep;
        });
        scope.Activity.OnChatPresentation(_ => ChatPresentationDecision.Replace(new(new string('x',65))));
        ChatPipelineResult Process(string text, bool command = false) => chat.Process(new(player.WorldId, player, text, [player]) { IsCommandMessage = command });
        var result = Process("hello");
        Assert.That(result.PublicContent, Is.EqualTo("hello"));
        Assert.That(result.Deliveries.Single().Content, Is.EqualTo("default [VIP]fixture!: hello"));
        Assert.That(result.Deliveries.Single().Color, Is.EqualTo(new ChatColor(255,130,46)));
        Assert.That(result.RequiresCustomDelivery, Is.True);
        Assert.That(Process("blocked").Allowed, Is.False);
        Assert.That(calls, Is.EqualTo(1));
        group = group with { Name = "temporary", Presentation = new("[temp]") };
        Assert.That(Process("hello").Deliveries.Single().Content, Is.EqualTo("temporary [temp]fixture: hello"));
        group = group with { Name = "default", Presentation = new("[base]") };
        Assert.That(Process("hello", true).Deliveries.Single().SenderDisplayName, Is.EqualTo("[VIP]fixture!"));
        directory.Current = player with { SessionId = PlayerSessionId.New() };
        Assert.That(Process("hello").Deliveries.Single().Content, Is.EqualTo("default [base]fixture: hello"));
        directory.Current = player;
        await scope.DisposeAsync();
        Assert.That(Process("hello").Deliveries.Single().Content, Is.EqualTo("default [base]fixture: hello"));
        Assert.That(scope.Faults.Count, Is.GreaterThan(0));
    }

    [Test]
    public async Task CommandVetoOnlyRunsAfterAuthorizationAndForExactWorldSessionAndRetires()
    {
        PlayerSnapshot player = Player();
        var players = new Players { Current = player };
        var command = new ProbeCommand("probe");
        var commands = new CommandDispatcher([command]);
        var principal = new Principal(player);
        await using var scope = new HotModuleRegistrationScope(
            new(commands, new Logger())
            {
                Players = new(Directory: players),
                World = new(Id: player.WorldId)
            },
            new("Policy.Commands", Path.GetTempPath()));
        Assert.That(scope.Activity.PlayerCommandPolicyAvailable, Is.True);
        Assert.That(scope.Commands.CatalogAvailable, Is.True);
        scope.Commands.Register(new ProbeCommand("pluginprobe"));
        var catalog = scope.Commands.Snapshot();
        Assert.That(catalog.Select(descriptor => descriptor.Name), Is.EquivalentTo(new[] { "probe", "pluginprobe" }));
        var descriptor = catalog.Single(entry => entry.Name == "probe");
        Assert.Throws<NotSupportedException>(() => ((IList<string>)descriptor.Aliases)[0] = "changed");

        var observed = new List<PlayerCommandContext>();
        scope.Activity.BeforePlayerCommand(_ => throw new InvalidOperationException("fixture failure"));
        scope.Activity.BeforePlayerCommand(value =>
        {
            observed.Add(value);
            return CommandPolicyDecision.Reject("Not available.");
        });
        var invocation = new CommandInvocation("probe-alias", ["not visible to policy"], principal, Output.Instance) { WorldId = player.WorldId };
        Assert.That((await commands.DispatchAsync(invocation)).ErrorCode, Is.EqualTo("command.permission_denied"));
        Assert.That(observed, Is.Empty);
        principal.Authorized = true;
        Assert.That((await commands.DispatchAsync(invocation)).ErrorCode, Is.EqualTo("command.policy_rejected"));
        Assert.That(command.Executions, Is.Zero);
        Assert.That(observed.Single().Player.Snapshot, Is.EqualTo(player));
        Assert.That(observed.Single().CommandName, Is.EqualTo("probe"));
        Assert.That(observed.Single().InvokedName, Is.EqualTo("probe-alias"));
        Assert.That(scope.Faults.Count, Is.EqualTo(1));
        // Neither stale player tenures nor a foreign world reaches this plugin's policy.
        players.Current = player with { SessionId = PlayerSessionId.New() };
        Assert.That((await commands.DispatchAsync(invocation)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        players.Current = player;
        Assert.That((await commands.DispatchAsync(invocation with { WorldId = new WorldId("other") })).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await commands.DispatchAsync(invocation with { Principal = ServerPrincipal.Instance })).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(observed, Has.Count.EqualTo(1));
        await scope.DisposeAsync();
        Assert.That(commands.CanDispatch("pluginprobe"), Is.False);
        Assert.That((await commands.DispatchAsync(invocation)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(observed, Has.Count.EqualTo(1));

        // A pre-handler cannot make an earlier permission check survive revocation.
        await using var revokingScope = new HotModuleRegistrationScope(
            new(commands, new Logger())
            {
                Players = new(Directory: players),
                World = new(Id: player.WorldId)
            },
            new("Policy.Revocation", Path.GetTempPath()));
        revokingScope.Activity.BeforePlayerCommand(_ => { principal.Authorized = false; return CommandPolicyDecision.Allow; });
        int executions = command.Executions;
        Assert.That((await commands.DispatchAsync(invocation)).ErrorCode, Is.EqualTo("command.permission_denied"));
        Assert.That(command.Executions, Is.EqualTo(executions));
    }

    [Test]
    public async Task PublicChatReplacementAndVetoCannotOverrideHostModerationAndRetire()
    {
        PlayerSnapshot player = Player();
        var players = new Players { Current = player };
        var chat = new ChatPipeline(moderation: [new RejectBlocked()]);
        await using var scope = new HotModuleRegistrationScope(
            new(new CommandDispatcher([]), new Logger())
            {
                Players = new(Directory: players),
                World = new(Id: player.WorldId, Chat: chat)
            },
            new("Policy.Chat", Path.GetTempPath()));
        Assert.That(scope.Activity.PublicChatPolicyAvailable, Is.True);
        scope.Activity.BeforePublicChat(value => value.Content == "fault" ? throw new InvalidOperationException("fixture failure") : ChatTextPolicyDecision.Allow);
        scope.Activity.BeforePublicChat(value => value.Content switch
        {
            "hello" => ChatTextPolicyDecision.Replace("edited"),
            "bad" => ChatTextPolicyDecision.Replace("blocked"),
            "invalid" => ChatTextPolicyDecision.Replace("/invalid"),
            "stop" => ChatTextPolicyDecision.Reject("Please stop."),
            _ => ChatTextPolicyDecision.Allow
        });
        var observed = new List<PlayerChatContext>();
        scope.Activity.BeforePublicChat(value => { observed.Add(value); return ChatTextPolicyDecision.Allow; });

        ChatPipelineResult Process(string content, WorldId? world = null, PlayerSnapshot? sender = null) =>
            chat.Process(new ChatMessageContext(world ?? player.WorldId, sender ?? player, content, [player]));
        var edited = Process("hello");
        Assert.That(edited.RequiresCustomDelivery, Is.True);
        Assert.That(edited.PublicContent, Is.EqualTo("edited"));
        Assert.That(observed.Single().Content, Is.EqualTo("edited"));
        Assert.That(edited.Deliveries.Single().Content, Is.EqualTo($"{player.Name}: edited"));
        Assert.That(Process("bad").RejectionReason, Is.EqualTo("host-rejected"));
        Assert.That(Process("stop").RejectionReason, Is.EqualTo("Please stop."));
        Assert.That(Process("fault").PublicContent, Is.EqualTo("fault"));
        Assert.That(Process("invalid").PublicContent, Is.EqualTo("invalid"));
        Assert.That(scope.Faults.Count, Is.EqualTo(2));
        int callbacks = observed.Count;
        Assert.That(Process("/unknown").PublicContent, Is.EqualTo("/unknown"));
        Assert.That(Process("hello", new WorldId("other")).PublicContent, Is.EqualTo("hello"));
        Assert.That(Process("hello", sender: player with { SessionId = PlayerSessionId.New() }).PublicContent, Is.EqualTo("hello"));
        Assert.That(observed, Has.Count.EqualTo(callbacks));
        await scope.DisposeAsync();
        Assert.That(Process("hello").PublicContent, Is.EqualTo("hello"));
        Assert.That(observed, Has.Count.EqualTo(callbacks));
    }

    [Test]
    public async Task UserInfoAddsScopedLinesOnlyForResolvedAuthorizedTargetsAndDetaches()
    {
        var player = Player();
        var directory = new Players { Current = player };
        var userInfo = new UserInfoCommand(directory);
        userInfo.CollectLine += _ => throw new InvalidOperationException("raw subscriber");
        var dispatcher = new CommandDispatcher([userInfo]);
        var viewer = new Principal(player);
        await using var scope = new HotModuleRegistrationScope(
            new(dispatcher, new Logger())
            {
                Players = new(Directory: directory), World = new(Id: player.WorldId),
                Identity = new() { UserInfo = userInfo }
            }, new("ProfilePlugin", Path.GetTempPath()));
        var invocation = new CommandInvocation("ui", [player.Name], viewer, Output.Instance) { WorldId = player.WorldId };
        int calls = 0;
        Assert.That(scope.Activity.UserInfoAvailable, Is.True);
        scope.Activity.OnUserInfo(_ => throw new InvalidOperationException("bad contributor"));
        scope.Activity.OnUserInfo(q =>
        {
            calls++;
            Assert.That(q.TargetSession, Is.EqualTo(player.SessionId));
            Assert.That(q.Viewer, Is.SameAs(viewer));
            return MessageDescriptor.Info("rank", q.TargetName).WithDefaultText("Rank of {0}");
        });
        Assert.That((await dispatcher.DispatchAsync(invocation)).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
        viewer.Authorized = true;
        await dispatcher.DispatchAsync(invocation with { Arguments = ["missing"] });
        Assert.That(calls, Is.Zero);
        foreach (string alias in new[] { "ui", "userinfo" })
        {
            var result = await dispatcher.DispatchAsync(invocation with { Name = alias });
            Assert.That(result.Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(result.Messages!.Last().Key, Is.EqualTo("rank"));
            Assert.That(result.Messages!.Any(m => m.Key.StartsWith("command.userinfo.platform")), Is.True);
        }
        Assert.That(calls, Is.EqualTo(2));
        await scope.DisposeAsync();
        var retired = await dispatcher.DispatchAsync(invocation);
        Assert.That(retired.Messages!.Any(m => m.Key == "rank"), Is.False);
        Assert.That(calls, Is.EqualTo(2));
    }

    private static PlayerSnapshot Player() => new(new(1), "fixture", false, 100, 100, 20, 20, new(0, 0), false, 0)
        { WorldId = new WorldId("fixture"), SessionId = PlayerSessionId.New() };

    private sealed class Players : IPlayerDirectory
    {
        public PlayerSnapshot? Current { get; set; }
        public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => Current is { } value ? [value] : [];
        public bool TryGet(PlayerId id, out PlayerSnapshot? player) { player = Current?.Id == id ? Current : null; return player is not null; }
        public bool TryFindExact(string name, out PlayerSnapshot? player) { player = Current?.Name == name ? Current : null; return player is not null; }
    }

    private sealed class Principal(PlayerSnapshot player) : IPlayerCommandPrincipal
    {
        public string Name => player.Name;
        public string PlayerName => player.Name;
        public string? AccountName => null;
        public PlayerId PlayerId => player.Id;
        public PlayerSessionId? SessionId => player.SessionId;
        public string CultureSubjectId => "fixture";
        public bool IsServer => false;
        public bool Authorized { get; set; }
        public bool HasPermission(string permission) => Authorized;
    }

    private sealed class ServerPrincipal : ICommandPrincipal
    {
        public static ServerPrincipal Instance { get; } = new();
        public string Name => "Server";
        public bool IsServer => true;
        public bool HasPermission(string permission) => true;
    }

    private sealed class ProbeCommand(string name) : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = new(name, [$"{name}-alias"], ["fixture.permission"]);
        public int Executions { get; private set; }
        public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken)
        { Executions++; return ValueTask.FromResult(CommandExecutionResult.Success); }
    }

    private sealed class RejectBlocked : IChatModerationRule
    {
        public ChatModerationDecision Evaluate(ChatMessageContext context, string content) =>
            content == "blocked" ? ChatModerationDecision.Reject("host-rejected") : ChatModerationDecision.Allow;
    }

    private sealed class Logger : IOperationsLogger
    {
        public void Log(OperationsLogLevel level, string source, string text, Exception? exception = null, string? correlationId = null) { }
    }

    private sealed class Output : ICommandOutput
    {
        public static Output Instance { get; } = new();
        public ValueTask InfoAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SuccessAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask WarningAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ErrorAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
