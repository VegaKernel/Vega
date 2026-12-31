using NUnit.Framework;
using Vega.Contracts.Accounts;
using Vega.Contracts.Cluster.Events;
using Vega.Contracts.Commands;
using Vega.Contracts.Players;
using Vega.Contracts.Networking;
using Vega.Contracts.Worlds;
using Vega.Core.Bans;
using Vega.Core.Commands.Administration;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class BanCommandTests
{
    [Test]
    public async Task SelectedSessionCannotBanAnotherOccupantOfTheSlot()
    {
        var replacement = Player(4, "Replacement") with { SessionId = PlayerSessionId.New() };
        var bans = new FakeBans();
        var operations = new FakeOperations();
        var command = new BanCommand(new FakeDirectory([replacement]), operations, new GlobalBanService(bans));
        var invocation = Invocation("ban", ["add", "tsi:4"]) with { ExpectedTargetSession = PlayerSessionId.New() };
        Assert.That((await command.ExecuteAsync(invocation, default)).ErrorCode, Is.EqualTo("command.player.session_ended"));
        Assert.That(bans.Created, Is.Empty);
        Assert.That(operations.KickedSnapshot, Is.Null);
    }

    [Test]
    public async Task BanToolsRangeCommandsUseTheGlobalBanStore()
    {
        var replica = new FakeBans();
        var command = new BanToolsCommand(new BanCommand(new FakeDirectory([]), new FakeOperations(), new GlobalBanService(replica)));
        var invocation = Invocation(["addrange", "192.0.2.0/24", "test", "1h"]) with { Name = "bt" };
        Assert.That((await command.ExecuteAsync(invocation, default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(replica.Created.Single().Subject.Kind, Is.EqualTo(GlobalBanSubjectKind.Network));
        var list = await command.ExecuteAsync(invocation with { Arguments = ["listrange", "1"] }, default);
        Assert.That(list.Messages!.Select(m => m.Key), Is.EqualTo(new[] { "command.bt.ranges", "command.bt.range" }));
        Assert.That(list.Messages![1].Arguments[0], Is.EqualTo("1"));
        Assert.That(list.Messages![1].Arguments[2], Does.Contain("UTC"));
        Assert.That(list.Messages![1].Arguments[3], Is.EqualTo("test"));
        Assert.That((await command.ExecuteAsync(invocation with { Arguments = ["delrange", "192.0.2.0/24"] }, default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
    }
    [TestCase("100.100.100.*", "100.100.100.0/24", "100.100.100.0", "100.100.100.255", "100.100.101.0")]
    [TestCase("100.100.*.*", "100.100.0.0/16", "100.100.0.0", "100.100.255.255", "100.101.0.0")]
    [TestCase("100.100.100.23/32", "100.100.100.23/32", "100.100.100.23", "100.100.100.23", "100.100.100.24")]
    [TestCase("2001:db8::5/64", "2001:db8::/64", "2001:db8::", "2001:db8::ffff:ffff:ffff:ffff", "2001:db8:0:1::")]
    public async Task RangeDefaultsToPermanentAndMatchesOnlyItsNetwork(string input, string canonical,
        string first, string last, string outside)
    {
        var replica = new FakeBans();
        var bans = new GlobalBanService(replica);
        var command = new BanToolsCommand(new BanCommand(new FakeDirectory([]), new FakeOperations(), bans));
        Assert.That((await command.ExecuteAsync(Invocation("bt", ["addrange", input]), default)).Status,
            Is.EqualTo(CommandExecutionStatus.Success));
        var created = replica.Created.Single();
        Assert.That(created.Subject, Is.EqualTo(new GlobalBanSubject(GlobalBanSubjectKind.Network, canonical)));
        Assert.That(created.ExpiresAt, Is.Null);
        Assert.That(created.Reason, Is.Not.Empty);
        foreach (string ip in new[] { first, last, outside })
        {
            var hit = await bans.FindActiveBanAsync(new(null, null, null, System.Net.IPAddress.Parse(ip)));
            Assert.That(hit is not null, Is.EqualTo(ip != outside), ip);
        }
        Assert.That((await command.ExecuteAsync(Invocation("bt", ["delrange", canonical]), default)).Status,
            Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(replica.Revoked.Single().BanId, Is.EqualTo(created.BanId));
    }

    [TestCase("100.*.*.*")]
    [TestCase("*.*.*.*")]
    [TestCase("100.100.*.1")]
    [TestCase("100.100.*")]
    [TestCase("100.100.1.2.*")]
    [TestCase("100.100.010.*")]
    [TestCase("100.100.256.*")]
    [TestCase("100.100.100.*/24")]
    [TestCase("100.100.100.100/15")]
    [TestCase("::ffff:100.100.100.100/8")]
    [TestCase("100.100.100.100/33")]
    [TestCase("100.100.100.100/0")]
    public async Task BadOrOverbroadIpv4RangeIsNeverWritten(string input)
    {
        var replica = new FakeBans();
        var command = new BanToolsCommand(new BanCommand(new FakeDirectory([]), new FakeOperations(), new GlobalBanService(replica)));
        var result = await command.ExecuteAsync(Invocation("bt", ["addrange", input]), default);
        Assert.That(result.Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That(replica.Created, Is.Empty);
    }

    [Test]
    public async Task RangeDurationIsOptionalButInvalidTimesCannotCreatePermanentBans()
    {
        var replica = new FakeBans();
        var bt = new BanToolsCommand(new BanCommand(new FakeDirectory([]), new FakeOperations(), new GlobalBanService(replica)));
        async Task Add(string network, params string[] args) =>
            Assert.That((await bt.ExecuteAsync(Invocation("bt", ["addrange", network, ..args]), default)).Status,
                Is.EqualTo(CommandExecutionStatus.Success));
        await Add("192.0.2.*", "30m");
        await Add("192.0.3.*", "reason with spaces");
        await Add("192.0.4.*", "reason with spaces", "2h");
        Assert.That(replica.Created[0].ExpiresAt - replica.Created[0].CreatedAt, Is.EqualTo(TimeSpan.FromMinutes(30)));
        Assert.That(replica.Created[1].ExpiresAt, Is.Null);
        Assert.That(replica.Created[1].Reason, Is.EqualTo("reason with spaces"));
        Assert.That(replica.Created[2].ExpiresAt - replica.Created[2].CreatedAt, Is.EqualTo(TimeSpan.FromHours(2)));
        foreach (string[] args in new[] { new[] { "5x" }, new[] { "reason", "invalid" } })
            Assert.That((await bt.ExecuteAsync(Invocation("bt", ["addrange", "192.0.5.*", ..args]), default)).Status,
                Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That(replica.Created, Has.Count.EqualTo(3));
    }

    [Test]
    public async Task RangeInfoUsesForwardedAddressIncludesOverlapsAndMasksSensitiveData()
    {
        var player = Player(4, "Target") with
        {
            Connection = new(new ConnectionId(4), "127.0.0.1:1234", "192.0.2.25", ConnectionForwardingProvenance.TrustedForwarder,
                ClientPlatformInfo.Unknown, null, ConnectionLoginPhase.FullyConnected)
        };
        var replica = new FakeBans();
        var command = new BanToolsCommand(new BanCommand(new FakeDirectory([player]), new FakeOperations(), new GlobalBanService(replica)));
        foreach (var network in new[] { "192.0.*.*", "192.0.2.99/24", "127.0.0.*" })
            await command.ExecuteAsync(Invocation("bt", ["addrange", network]), default);
        foreach (var subject in new[] { "Target", "192.0.2.25" })
        {
            var query = Invocation("bt", ["info", subject]) with { Principal = new FakePrincipal(["vega.admin.ban"], false) };
            var result = await command.ExecuteAsync(query, default);
            Assert.That(result.Messages!.Select(m => m.Arguments[0]), Is.EquivalentTo(new[] { "1", "2" }));
            Assert.That(result.Messages!.Select(m => m.Arguments[1]), Is.All.EqualTo("Network:<redacted>"));
        }
        await command.ExecuteAsync(Invocation("bt", ["delrange", "192.0.2.*"]), default);
        Assert.That(replica.Revoked.Single().BanId, Is.EqualTo(replica.Created[1].BanId));
    }

    [Test]
    public async Task ExistingBroadBanRequiresRangePermissionForEitherRemovalCommand()
    {
        var replica = new FakeBans();
        var bans = new GlobalBanService(replica);
        var ban = new BanCommand(new FakeDirectory([]), new FakeOperations(), bans);
        var bt = new BanToolsCommand(ban);
        await bans.CreateAsync(new(GlobalBanId.New(), new(GlobalBanSubjectKind.Network, "100.0.0.0/8"),
            "legacy", "owner", DateTimeOffset.UtcNow, null, 1));
        var principal = new FakePrincipal(["vega.admin.ban"], false);
        var remove = Invocation("bt", ["delrange", "100.0.0.0/8"]);
        Assert.That((await ban.ExecuteAsync(Invocation(["del", "1"]) with { Principal = principal }, default)).Status,
            Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That((await bt.ExecuteAsync(remove with { Principal = principal }, default)).Status,
            Is.EqualTo(CommandExecutionStatus.Forbidden));
        Assert.That(replica.Revoked, Is.Empty);
        Assert.That((await bt.ExecuteAsync(remove with { Principal = new FakePrincipal(["vega.admin.ban", "vega.admin.ban.iprange"], false) },
            default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
    }

    [Test]
    public async Task ListRangesHasTenEntriesPerPageAndHidesExpiredBans()
    {
        var replica = new FakeBans();
        var bt = new BanToolsCommand(new BanCommand(new FakeDirectory([]), new FakeOperations(), new GlobalBanService(replica)));
        for (int i = 0; i < 12; i++)
            await bt.ExecuteAsync(Invocation("bt", ["addrange", $"192.0.{i}.*"]), default);
        replica.Created[0] = replica.Created[0] with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) };
        var first = await bt.ExecuteAsync(Invocation("bt", ["listrange"]), default);
        var last = await bt.ExecuteAsync(Invocation("bt", ["listrange", "2"]), default);
        Assert.That(first.Messages![0].Arguments, Is.EqualTo(new[] { 1, 2 }));
        Assert.That(first.Messages!.Count(m => m.Key == "command.bt.range"), Is.EqualTo(10));
        Assert.That(first.Messages![^1].Key, Is.EqualTo("command.bt.next"));
        Assert.That(last.Messages!.Select(m => m.Key), Is.EqualTo(new[] { "command.bt.ranges", "command.bt.range" }));
        Assert.That((await bt.ExecuteAsync(Invocation("bt", ["info", "192.0.0.1"]), default)).ErrorCode,
            Is.EqualTo("command.ban.not-found"));
    }

    [Test]
    public async Task BanToolsGuestUsesTheSelectedWorldAndNeverBansTheCharacterNameImplicitly()
    {
        var world = new WorldId("arena");
        var target = Player(4, "Target") with
        {
            WorldId = world, SessionId = PlayerSessionId.New(), RemoteEndpoint = "192.0.2.25:7777"
        };
        var other = target with { WorldId = WorldId.Primary, SessionId = PlayerSessionId.New() };
        var replica = new FakeBans();
        var operations = new FakeOperations();
        var command = new BanToolsCommand(new BanCommand(new FakeDirectory([other, target]), operations, new GlobalBanService(replica)));
        var invocation = Invocation("bt", ["add", "Target", "test", "1h"]) with { WorldId = world };

        Assert.That((await command.ExecuteAsync(invocation, default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(replica.Created.Select(ban => ban.Subject.Kind), Is.EquivalentTo(new[]
        {
            GlobalBanSubjectKind.IpAddress
        }));
        Assert.That(operations.KickedSnapshot, Is.EqualTo(target));
        var info = await command.ExecuteAsync(invocation with { Arguments = ["info", "Target"] }, default);
        Assert.That(info.Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(info.Messages, Has.Count.EqualTo(1));

        Assert.That((await command.ExecuteAsync(invocation with { Arguments = ["add", "Target", "test", "invalid-duration"] }, default)).Status,
            Is.EqualTo(CommandExecutionStatus.InvalidUsage));
        Assert.That(replica.Created, Has.Count.EqualTo(1));
    }

    [TestCase("bt")]
    [TestCase("ban")]
    public async Task LoginIsBannedEvenAfterChangingCharacterIpAndUuid(string commandName)
    {
        var target = Player(4, "Apelsin") with
        {
            SessionId = PlayerSessionId.New(),
            Connection = new(new ConnectionId(4), "127.0.0.1:1234", "192.0.2.25", ConnectionForwardingProvenance.TrustedForwarder,
                ClientPlatformInfo.Unknown, "initial-uuid", ConnectionLoginPhase.FullyConnected)
        };
        var replica = new FakeBans();
        var operations = new FakeOperations();
        var bans = new GlobalBanService(replica);
        var command = new BanCommand(new FakeDirectory([target]), operations, bans, accountSessions: new Login(target));
        ICommandHandler handler = commandName == "ban" ? command : new BanToolsCommand(command);
        var invocation = Invocation(commandName, ["add", "Apelsin", "grief", "30m"]);
        var result = await handler.ExecuteAsync(invocation, default);
        Assert.That(result.Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(replica.Created.Select(b => b.Subject.Kind), Is.EquivalentTo(new[]
        {
            GlobalBanSubjectKind.Account, GlobalBanSubjectKind.IpAddress, GlobalBanSubjectKind.Uuid
        }));
        Assert.That(replica.Created.Select(b => b.ExpiresAt).Distinct().Count(), Is.EqualTo(1));
        var account = await bans.FindActiveBanAsync(new("NewCharacter", "iBelarus", "other-uuid", System.Net.IPAddress.Parse("192.0.2.26")));
        Assert.That(account?.Subject.Kind, Is.EqualTo(GlobalBanSubjectKind.Account));
        Assert.That(await bans.FindActiveBanAsync(new("Apelsin", "AnotherAccount", null, null)), Is.Null);
        Assert.That(operations.KickReason, Does.Contain($"#{account!.TicketNumber}").And.Contain("UTC").And.Contain("grief"));
        Assert.That(operations.KickReason, Does.Not.Contain("192.0.2.25").And.Not.Contain("initial-uuid").And.Not.Contain("iBelarus"));
        Assert.That(result.Messages, Has.Count.EqualTo(3));
        Assert.That(result.Messages!.All(m => m.Arguments.Contains("grief")), Is.True);
        var details = await new BanToolsCommand(command).ExecuteAsync(Invocation("bt", ["info", "Apelsin"]), default);
        Assert.That(details.Messages, Has.Count.EqualTo(3));
        Assert.That(details.Messages!.All(m => m.Arguments[2]!.ToString()!.Contains("UTC")), Is.True);
    }

    [Test]
    public async Task BanningAReusedSlotCannotApplyAnotherSessionsAccount()
    {
        var target = Player(4, "Apelsin") with { SessionId = PlayerSessionId.New(), RemoteEndpoint = "192.0.2.25:7777" };
        var replica = new FakeBans();
        var operations = new FakeOperations();
        var command = new BanToolsCommand(new BanCommand(new FakeDirectory([target]), operations, new GlobalBanService(replica),
            accountSessions: new Login(target with { SessionId = PlayerSessionId.New() })));
        var result = await command.ExecuteAsync(Invocation("bt", ["add", "Apelsin", "grief"]), default);
        Assert.That(result.Status, Is.EqualTo(CommandExecutionStatus.Failed));
        Assert.That(replica.Created, Is.Empty);
        Assert.That(operations.KickedSnapshot, Is.Null);
    }

    [Test]
    public async Task LegacyBanDetailsAndDelUseExistingRevisionedBanService()
    {
        var replica = new FakeBans();
        var command = new BanCommand(new FakeDirectory([]), new FakeOperations(), new GlobalBanService(replica));
        Assert.That((await command.ExecuteAsync(Invocation(["help"]), default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await command.ExecuteAsync(Invocation(["help", "identifiers"]), default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await command.ExecuteAsync(Invocation(["help", "examples"]), default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await command.ExecuteAsync(Invocation(["add", "name:Example", "-e"]), default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        string id = replica.Created.Single().LocalTicketNumber!.Value.ToString();
        Assert.That((await command.ExecuteAsync(Invocation(["details", id]), default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await command.ExecuteAsync(Invocation(["del", id]), default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await command.ExecuteAsync(Invocation(["details", id]), default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
    }

    [Test]
    public async Task PersistsNameAndIpAndDisconnectsPlayer()
    {
        PlayerSnapshot target = Player(4, "Trouble") with { RemoteEndpoint = "203.0.113.7:7777" };
        var bans = new FakeBans();
        var operations = new FakeOperations();
        var command = new BanCommand(
            new FakeDirectory([target]),
            operations,
            new GlobalBanService(bans));

        CommandExecutionResult result = await command.ExecuteAsync(
            Invocation(["add", "tsi:4", "griefing spawn", "-n", "-ip"]),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(bans.Created.Select(b => b.Subject), Is.EquivalentTo(new[] { new GlobalBanSubject(GlobalBanSubjectKind.PlayerName, "Trouble"), new GlobalBanSubject(GlobalBanSubjectKind.IpAddress, "203.0.113.7") }));
            Assert.That(operations.KickedPlayer, Is.EqualTo(target.Id));
            Assert.That(operations.KickReason, Does.Contain("Permanent ban #").And.Contain("griefing spawn"));
        });
    }

    [Test]
    public async Task RejectsAmbiguousPrefixWithoutPersistingAnything()
    {
        var bans = new FakeBans();
        var command = new BanCommand(
            new FakeDirectory([Player(1, "Alice"), Player(2, "Alina")]),
            new FakeOperations(),
            new GlobalBanService(bans));

        CommandExecutionResult result = await command.ExecuteAsync(
            Invocation(["add", "Ali"]),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(CommandExecutionStatus.Failed));
            Assert.That(result.ErrorCode, Is.EqualTo("command.ban.multiple-matches"));
            Assert.That(bans.Created, Is.Empty);
        });
    }

    [Test]
    public async Task OnlineBanUsesEffectiveAddressAndOriginalWorldSession()
    {
        var world = new WorldId("arena");
        var target = Player(4, "Target") with
        {
            WorldId = world, SessionId = PlayerSessionId.New(), RemoteEndpoint = "127.0.0.1:1234",
            Connection = new(new ConnectionId(4), "127.0.0.1:1234", "192.0.2.25", ConnectionForwardingProvenance.TrustedForwarder,
                ClientPlatformInfo.Unknown, null, ConnectionLoginPhase.FullyConnected)
        };
        var other = target with { WorldId = WorldId.Primary, SessionId = PlayerSessionId.New() };
        var replica = new FakeBans();
        var operations = new FakeOperations();
        var command = new BanCommand(new FakeDirectory([other, target]), operations, new GlobalBanService(replica));
        var result = await command.ExecuteAsync(Invocation(["add", "tsi:4"]) with { WorldId = world }, default);
        Assert.That(result.Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(replica.Created.Single().Subject, Is.EqualTo(new GlobalBanSubject(GlobalBanSubjectKind.IpAddress, "192.0.2.25")));
        Assert.That(operations.KickedSnapshot, Is.EqualTo(target));
        var store = new GlobalBanService(replica);
        var address = new Vega.Contracts.Bans.BanIdentity("Other", null, null, System.Net.IPAddress.Parse("192.0.2.25"));
        Assert.That(await store.FindActiveBanAsync(address), Is.Not.Null);
        var removal = Invocation("ban", ["del", replica.Created.Single().LocalTicketNumber!.Value.ToString()]);
        Assert.That((await command.ExecuteAsync(removal, default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That(await store.FindActiveBanAsync(address), Is.Null);
    }

    [Test]
    public async Task CreatesListsAndRevokesTypedExpiringBan()
    {
        var replica = new FakeBans();
        var command = new BanCommand(
            new FakeDirectory([]),
            new FakeOperations(),
            new GlobalBanService(replica));

        CommandExecutionResult created = await command.ExecuteAsync(
            Invocation(["add", "ip:203.0.113.77", "proxy range", "7d", "-e"]),
            CancellationToken.None);
        GlobalBanCreated stored = replica.Created.Single();
        CommandExecutionResult listed = await command.ExecuteAsync(
            Invocation(["list"]),
            CancellationToken.None);
        CommandExecutionResult revoked = await command.ExecuteAsync(
            Invocation("ban", ["del", stored.LocalTicketNumber!.Value.ToString()]),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(created.Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(stored.Subject, Is.EqualTo(
                new GlobalBanSubject(GlobalBanSubjectKind.IpAddress, "203.0.113.77")));
            Assert.That(stored.ExpiresAt, Is.Not.Null);
            Assert.That(stored.Reason, Is.EqualTo("proxy range"));
            Assert.That(listed.Messages, Has.Count.EqualTo(1));
            Assert.That(revoked.Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(replica.Revoked.Single().Revision, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task RedactsSensitiveBanSubjectsWithoutDedicatedPermission()
    {
        var replica = new FakeBans();
        var service = new GlobalBanService(replica);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await service.CreateAsync(new GlobalBanCreated(
            GlobalBanId.New(),
            new GlobalBanSubject(GlobalBanSubjectKind.IpAddress, "203.0.113.8"),
            "test",
            "system",
            now,
            null,
            1));
        var command = new BanCommand(new FakeDirectory([]), new FakeOperations(), service);

        CommandExecutionResult result = await command.ExecuteAsync(
            new CommandInvocation(
                "ban",
                ["list"],
                new FakePrincipal(["vega.admin.ban"]),
                new FakeOutput()),
            CancellationToken.None);

        Assert.That(result.Messages!.Single().Arguments[1], Is.EqualTo("IpAddress:<redacted>"));
    }

    private static CommandInvocation Invocation(IReadOnlyList<string> arguments) =>
        Invocation("ban", arguments);

    private static CommandInvocation Invocation(string name, IReadOnlyList<string> arguments) =>
        new(name, arguments, new FakePrincipal(), new FakeOutput());

    private static PlayerSnapshot Player(int slot, string name) =>
        new(
            new PlayerId(slot),
            name,
            false,
            100,
            100,
            20,
            20,
            new PlayerPosition(0, 0),
            false,
            0);

    private sealed class Login(PlayerSnapshot player) : IPlayerAccountSessionService
    {
        private readonly PlayerAccountBinding binding = new(player.Id, player.SessionId!.Value, new AccountId(-444), Guid.NewGuid());
        public bool TryGetAccount(PlayerId id, out AccountSnapshot? account)
        {
            account = id == binding.PlayerId ? new(binding.AccountId, "iBelarus", "default", null) : null;
            return account is not null;
        }
        public bool TryGetBinding(PlayerSnapshot current, out PlayerAccountBinding value)
        {
            value = binding;
            return current.Id == binding.PlayerId && current.SessionId == binding.SessionId;
        }
        public ValueTask<bool> SetCultureAsync(PlayerId playerId, string? culture, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class FakeBans : IGlobalBanReplica
    {
        public List<GlobalBanCreated> Created { get; } = [];
        public List<GlobalBanRevoked> Revoked { get; } = [];

        public ValueTask<bool> ApplyCreatedAsync(GlobalBanCreated created, CancellationToken cancellationToken = default)
        {
            Created.Add(created with { LocalTicketNumber = Created.Count + 1 });
            return ValueTask.FromResult(true);
        }

        public ValueTask<bool> ApplyRevokedAsync(GlobalBanRevoked revoked, CancellationToken cancellationToken = default)
        {
            Revoked.Add(revoked);
            return ValueTask.FromResult(true);
        }

        public GlobalBanCreated? FindTicket(long number)
        {
            var ban = Created.SingleOrDefault(b => b.LocalTicketNumber == number);
            var revoked = Revoked.LastOrDefault(r => r.BanId == ban?.BanId);
            return ban is not null && revoked is not null ? ban with { ExpiresAt = revoked.RevokedAt, Revision = revoked.Revision } : ban;
        }

        public IReadOnlyList<GlobalBanCreated> SnapshotActive(DateTimeOffset now) => Created
            .Where(created => created.ExpiresAt is null || created.ExpiresAt > now)
            .Where(created => Revoked.All(revoked => revoked.BanId != created.BanId))
            .ToArray();
    }

    private sealed class FakeDirectory(IReadOnlyList<PlayerSnapshot> players) : IPlayerDirectory
    {
        public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => players;

        public bool TryGet(PlayerId id, out PlayerSnapshot? player)
        {
            player = players.FirstOrDefault(candidate => candidate.Id == id);
            return player is not null;
        }

        public bool TryFindExact(string name, out PlayerSnapshot? player)
        {
            player = players.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
            return player is not null;
        }
    }

    private sealed class FakeOperations : IPlayerOperations
    {
        public PlayerId? KickedPlayer { get; private set; }
        public string? KickReason { get; private set; }
        public PlayerSnapshot? KickedSnapshot { get; private set; }

        public ValueTask<PlayerOperationResult> KickAsync(PlayerSnapshot player, string reason, CancellationToken cancellationToken = default)
        {
            KickedSnapshot = player;
            return KickAsync(player.Id, reason, cancellationToken);
        }

        public ValueTask<PlayerOperationResult> KickAsync(
            PlayerId id,
            string reason,
            CancellationToken cancellationToken = default)
        {
            KickedPlayer = id;
            KickReason = reason;
            return ValueTask.FromResult(PlayerOperationResult.Applied());
        }

        public ValueTask<PlayerOperationResult> TeleportAsync(
            PlayerId id,
            PlayerPosition destination,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(PlayerOperationResult.Applied());
    }

    private sealed class FakePrincipal(IReadOnlyCollection<string>? permissions = null, bool isServer = true) : ICommandPrincipal
    {
        public string Name => "Moderator";
        public bool IsServer => isServer;
        public bool HasPermission(string permission) =>
            permissions is null || permissions.Contains(permission, StringComparer.OrdinalIgnoreCase);
    }

    private sealed class FakeOutput : ICommandOutput
    {
        public ValueTask InfoAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SuccessAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask WarningAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ErrorAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
