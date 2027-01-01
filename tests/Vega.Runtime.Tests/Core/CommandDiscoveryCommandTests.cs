using NUnit.Framework;
using Multiplicity.Packets;
using Vega.Contracts.Commands;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Terraria.Hooking;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class CommandDiscoveryCommandTests
{
    [TestCase(" /help")]
    [TestCase("   /help   2  ")]
    [TestCase(" .help")]
    public void InboundSayPreservesExactWhitespaceAndNeverBecomesACommand(string body)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write((ushort)NetworkModuleTypes.NetTextModule);
            writer.Write("Say");
            writer.Write(body);
        }
        var bytes = stream.ToArray();
        Assert.That(NativePlayerCommandHooks.TryDecodeInboundChat(bytes, 0, bytes.Length, out var decoded), Is.True);
        Assert.That(decoded, Is.EqualTo(body));
        Assert.That(NativePlayerCommandHooks.IsCommandInput(decoded), Is.False);
    }
    [TestCase("HELP")]
    [TestCase("aliases")]
    public async Task PublicDiscoveryCanSkipTheRefreshWaitButNotDispatcherPermissions(string name)
    {
        Assert.That(NativePlayerCommandHooks.IsPublicDiscoveryCommand(name), Is.True);
        var guest = new FakePrincipal("guest", false, []);
        var dispatcher = new CommandDispatcher([new FakeHandler(new("restricted", [], ["server.secure"]))]);
        using (dispatcher.Register(new HelpCommand(dispatcher)))
        using (dispatcher.Register(new AliasesCommand(dispatcher)))
        {
            var result = await dispatcher.DispatchAsync(Invocation(name, name == "aliases" ? ["help"] : [], guest));
            Assert.That(result.Status, Is.EqualTo(CommandExecutionStatus.Success));
        }
        using var replacement = dispatcher.Register(new FakeHandler(new(name, [], ["server.secure"])));
        Assert.That((await dispatcher.DispatchAsync(Invocation(name, [], guest))).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
    }

    [TestCase("login")]
    [TestCase("register")]
    [TestCase("region")]
    [TestCase("tp")]
    [TestCase("helpadmin")]
    public void ProtectedCommandsStillWaitForRefresh(string name) =>
        Assert.That(NativePlayerCommandHooks.IsPublicDiscoveryCommand(name), Is.False);

    [Test]
    public async Task StockHelpCommandIdListsFourLinesPerPageAndClampsToLastPage()
    {
        var dispatcher = new CommandDispatcher(Enumerable.Range(1, 64)
            .Select(i => new FakeHandler(new($"command{i:D3}", [], []))));
        var help = new HelpCommand(dispatcher);
        using var registration = dispatcher.Register(help);
        var guest = new FakePrincipal("guest", false, ["vega.commands.help"]);
        Assert.That(NativePlayerCommandHooks.DecodeChatInput("Help", "2"), Is.EqualTo("/help 2"));
        Assert.That(NativePlayerCommandHooks.DecodeChatInput("Playing", ""), Is.EqualTo("/playing"));
        Assert.That(NativePlayerCommandHooks.DecodeChatInput("Say", "/help 2"), Is.EqualTo("/help 2"));
        var first = await dispatcher.DispatchAsync(Invocation("help", [], guest));
        var last = await dispatcher.DispatchAsync(Invocation("help", ["999"], guest));
        Assert.That(first.Messages![0].Arguments, Is.EqualTo(new[] { 1, 3 }));
        Assert.That(first.Messages.Count(m => m.Key == "command.help.line"), Is.EqualTo(4));
        Assert.That(first.Messages[^1].Key, Is.EqualTo("command.help.more"));
        Assert.That(last.Messages![0].Arguments, Is.EqualTo(new[] { 3, 3 }));
        Assert.That(last.Messages[^1].Key, Is.EqualTo("command.help.line"));
        Assert.That((await dispatcher.DispatchAsync(Invocation("help", ["0"], guest))).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That((await dispatcher.DispatchAsync(Invocation("commands", [], guest))).ErrorCode, Is.EqualTo("command.not_found"));
    }
    [Test]
    public void PrefixedInputIsPrivateAndUnknownVanillaCommandArgumentsStayWithVanilla()
    {
        Assert.That(NativePlayerCommandHooks.IsCommandInput(" /typo private"), Is.False);
        Assert.That(NativePlayerCommandHooks.IsCommandInput("   /help"), Is.False);
        Assert.That(NativePlayerCommandHooks.IsCommandInput(" .help"), Is.False);
        Assert.That(NativePlayerCommandHooks.IsLiteralCommandText("   /help"), Is.True);
        Assert.That(NativePlayerCommandHooks.IsLiteralCommandText(" .help"), Is.True);
        Assert.That(NativePlayerCommandHooks.IsLiteralCommandText("/help"), Is.False);
        Assert.That(NativePlayerCommandHooks.IsCommandInput(".reg private"), Is.True);
        Assert.That(NativePlayerCommandHooks.IsCommandInput("/"), Is.True);
        Assert.That(NativePlayerCommandHooks.IsCommandInput("ordinary chat"), Is.False);
        Assert.That(NativePlayerCommandHooks.IsAllowedBeforeReadiness("reg"), Is.False);
        Assert.That(NativePlayerCommandHooks.DecodeChatInput("Roll", "12"), Is.Empty);
        Assert.That(NativePlayerCommandHooks.DecodeChatInput("unregistered", "/unknown private"), Is.EqualTo("/unknown private"));
    }

    [Test]
    public async Task HelpListsOnlyCommandsAvailableToCallerAndTracksDynamicRegistrations()
    {
        var dispatcher = new CommandDispatcher([
            new FakeHandler(new CommandDescriptor("public", ["pub"], [])),
            new FakeHandler(new CommandDescriptor("secure", ["sec"], ["server.secure"]))
        ]);
        var help = new HelpCommand(dispatcher);
        var principal = new FakePrincipal("player", false, []);

        CommandExecutionResult before = await help.ExecuteAsync(Invocation("help", [], principal), default);
        using IDisposable registration = dispatcher.Register(
            new FakeHandler(new CommandDescriptor("dynamic", ["dyn"], [])));
        CommandExecutionResult after = await help.ExecuteAsync(Invocation("help", [], principal), default);

        Assert.Multiple(() =>
        {
            Assert.That(before.Messages![1].Arguments[0]?.ToString(), Does.Contain("public"));
            Assert.That(before.Messages![1].Arguments[0]?.ToString(), Does.Not.Contain("secure"));
            Assert.That(before.Messages![1].Arguments[0]?.ToString(), Does.Not.Contain("dynamic"));
            Assert.That(after.Messages![1].Arguments[0]?.ToString(), Does.Contain("/dynamic"));
            Assert.That(after.Messages![1].Arguments[0]?.ToString(), Does.Not.Contain("/dyn,"));
        });
    }

    [Test]
    public async Task HelpResolvesAliasesAndShowsSyntaxForCommandsWithoutDescriptions()
    {
        var dispatcher = new CommandDispatcher([
            new FakeHandler(new CommandDescriptor(
                "secure",
                ["sec"],
                ["server.secure"],
                Syntax: "secure <target>"))
        ]);
        var help = new HelpCommand(dispatcher);

        CommandExecutionResult result = await help.ExecuteAsync(
            Invocation("help", ["sec"], new FakePrincipal("admin", false, ["server.secure"])),
            default);

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(result.Messages![0].Arguments, Is.EqualTo(new[] { "secure" }));
            Assert.That(result.Messages[1].Arguments, Is.EqualTo(new[] { "/secure <target>" }));
        });
    }

    [Test]
    public async Task HelpShowsDescriptionAndSyntaxForDescribedCommands()
    {
        var dispatcher = new CommandDispatcher([
            new FakeHandler(new CommandDescriptor("example", ["ex"], [], Syntax: "example <target>") { HelpText = "Example description." })
        ]);
        var result = await new HelpCommand(dispatcher).ExecuteAsync(
            Invocation("help", ["ex"], new FakePrincipal("player", false, [])), default);
        Assert.That(result.Messages!.Count, Is.EqualTo(3));
        Assert.That(result.Messages[1].DefaultText, Is.EqualTo("Example description."));
        Assert.That(result.Messages[2].Arguments.Single(), Is.EqualTo("/example <target>"));
    }

    [Test]
    public async Task AliasesResolvesOneExactCommandOrAlias()
    {
        var dispatcher = new CommandDispatcher([
            new FakeHandler(new("public", ["pub"], [])),
            new FakeHandler(new("secure", [], ["server.secure"]))
        ]);
        using var registration = dispatcher.Register(new AliasesCommand(dispatcher));
        var caller = new FakePrincipal("player", false, []);
        var result = await dispatcher.DispatchAsync(Invocation("aliases", ["/pub"], caller));
        Assert.That(result.Messages!.Single().Arguments, Is.EqualTo(new[] { "public", "pub" }));
        result = await dispatcher.DispatchAsync(Invocation("aliases", ["secure"], caller));
        Assert.That(result.Messages!.Single().Key, Is.EqualTo("command.aliases.none"));
        Assert.That((await dispatcher.DispatchAsync(Invocation("aliases", [], caller))).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That((await dispatcher.DispatchAsync(Invocation("aliases", ["missing"], caller))).Status, Is.EqualTo(CommandExecutionStatus.Failed));
    }

    private static CommandInvocation Invocation(
        string name,
        IReadOnlyList<string> arguments,
        ICommandPrincipal principal) =>
        new(name, arguments, principal, new NullOutput()) { WorldId = WorldId.Primary };

    private sealed class FakeHandler(CommandDescriptor descriptor) : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = descriptor;

        public ValueTask<CommandExecutionResult> ExecuteAsync(
            CommandInvocation invocation,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(CommandExecutionResult.Success);
    }

    private sealed class FakePrincipal(
        string name,
        bool isServer,
        IReadOnlyCollection<string> permissions) : ICommandPrincipal
    {
        public string Name { get; } = name;
        public bool IsServer { get; } = isServer;
        public bool HasPermission(string permission) => permissions.Contains(permission, StringComparer.Ordinal);
    }

    private sealed class NullOutput : ICommandOutput
    {
        public ValueTask InfoAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SuccessAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask WarningAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ErrorAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
