using System.Net;
using NUnit.Framework;
using Vega.Cluster.Scenarios.Bans;
using Vega.Contracts.Bans;
using Vega.Contracts.Cluster.Events;
using Vega.Core.Bans;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class GlobalBanServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 22, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task NormalizesIpv4MappedAddressAndMatchesExactIp()
    {
        var replica = new InMemoryGlobalBanReplica();
        var service = CreateService(replica);
        GlobalBanCreated created = Ban(GlobalBanSubjectKind.IpAddress, "::ffff:192.0.2.42");

        Assert.That(await service.CreateAsync(created), Is.True);
        BanSnapshot? match = await service.FindActiveBanAsync(
            new BanIdentity(null, null, null, IPAddress.Parse("192.0.2.42")));

        Assert.Multiple(() =>
        {
            Assert.That(match?.Id, Is.EqualTo(created.BanId));
            Assert.That(match?.Subject.Value, Is.EqualTo("192.0.2.42"));
        });
    }

    [Test]
    public async Task AuthenticatedAccountTicketWinsOverSimultaneousUuidBanRegardlessOfReadOrder()
    {
        var service = CreateService(new InMemoryGlobalBanReplica());
        var account = Ban(GlobalBanSubjectKind.Account, "alice");
        var uuid = Ban(GlobalBanSubjectKind.Uuid, "client-uuid");
        await service.CreateAsync(account);
        await service.CreateAsync(uuid);
        var records = service.SnapshotActive(Now);
        Assert.That(records, Has.Count.EqualTo(2));
        var identity = new BanIdentity("OtherName", "Alice", "client-uuid", null);
        Assert.That(GlobalBanService.MatchActive(records, identity, Now)?.Id, Is.EqualTo(account.BanId));
        Assert.That(GlobalBanService.MatchActive(records.Reverse(), identity, Now)?.Id, Is.EqualTo(account.BanId));
        Assert.That(GlobalBanService.MatchActive(records, new("OtherName", null, "client-uuid", null), Now)?.Id, Is.EqualTo(uuid.BanId));
    }

    [Test]
    public async Task ChoosesMostSpecificOverlappingIpv6Network()
    {
        var replica = new InMemoryGlobalBanReplica();
        var service = CreateService(replica);
        GlobalBanCreated broad = Ban(GlobalBanSubjectKind.Network, "2001:db8::1234/48");
        GlobalBanCreated narrow = Ban(GlobalBanSubjectKind.Network, "2001:db8:0:1::99/64");
        await service.CreateAsync(broad);
        await service.CreateAsync(narrow);

        BanSnapshot? match = await service.FindActiveBanAsync(
            new BanIdentity(null, null, null, IPAddress.Parse("2001:db8:0:1::7")));

        Assert.Multiple(() =>
        {
            Assert.That(match?.Id, Is.EqualTo(narrow.BanId));
            Assert.That(service.SnapshotActive(Now).Single(ban => ban.Id == broad.BanId).Subject.Value,
                Is.EqualTo("2001:db8::/48"));
        });
    }

    [TestCase(GlobalBanSubjectKind.Account, "Alice", "alice")]
    [TestCase(GlobalBanSubjectKind.PlayerName, "Alice", "ALICE")]
    [TestCase(GlobalBanSubjectKind.Uuid, "755A3C87-6F2B-4EC9-AED4-B8EEAF855C81", "755a3c87-6f2b-4ec9-aed4-b8eeaf855c81")]
    [TestCase(GlobalBanSubjectKind.Uuid, "persisted-client-token", "persisted-client-token")]
    public async Task MatchesTypedTextIdentity(GlobalBanSubjectKind kind, string subject, string identity)
    {
        var replica = new InMemoryGlobalBanReplica();
        var service = CreateService(replica);
        GlobalBanCreated created = Ban(kind, subject);
        await service.CreateAsync(created);
        var candidate = new BanIdentity(
            kind == GlobalBanSubjectKind.PlayerName ? identity : null,
            kind == GlobalBanSubjectKind.Account ? identity : null,
            kind == GlobalBanSubjectKind.Uuid ? identity : null,
            null);

        Assert.That((await service.FindActiveBanAsync(candidate))?.Id, Is.EqualTo(created.BanId));
    }

    [Test]
    public async Task ExcludesExpiredBan()
    {
        var replica = new InMemoryGlobalBanReplica();
        var service = CreateService(replica);
        await service.CreateAsync(Ban(GlobalBanSubjectKind.PlayerName, "Alice") with
        {
            ExpiresAt = Now - TimeSpan.FromSeconds(1)
        });

        Assert.That(
            await service.FindActiveBanAsync(new BanIdentity("Alice", null, null, null)),
            Is.Null);
    }

    [TestCase(GlobalBanSubjectKind.IpAddress, "999.1.1.1")]
    [TestCase(GlobalBanSubjectKind.Network, "192.0.2.1/99")]
    [TestCase(GlobalBanSubjectKind.Uuid, "   ")]
    public void RejectsMalformedTypedSubjects(GlobalBanSubjectKind kind, string value)
    {
        var service = CreateService(new InMemoryGlobalBanReplica());

        Assert.That(
            service.TryNormalizeSubject(new GlobalBanSubject(kind, value), out _, out string? error),
            Is.False);
        Assert.That(error, Is.Not.Empty);
    }

    [Test]
    public async Task OpaqueUuidBanPreservesCaseAndWhitespaceAndBounds()
    {
        var service = CreateService(new InMemoryGlobalBanReplica());
        var created = Ban(GlobalBanSubjectKind.Uuid, " Client-token ");
        await service.CreateAsync(created);
        Assert.That((await service.FindActiveBanAsync(new BanIdentity(null, null, " Client-token ", null)))?.Id, Is.EqualTo(created.BanId));
        Assert.That(await service.FindActiveBanAsync(new BanIdentity(null, null, " client-token ", null)), Is.Null);
        Assert.That(await service.FindActiveBanAsync(new BanIdentity(null, null, "Client-token", null)), Is.Null);
        Assert.That(service.TryNormalizeSubject(new(GlobalBanSubjectKind.Uuid, new string('x', 129)), out _, out _), Is.False);
    }

    private static readonly BanIdentity Alice = new("alice", null, null, null);

    [Test]
    public async Task ConcurrentChecksShareOnlyOutstandingReadsAndOneDisconnectDoesNotCancelTheOthers()
    {
        var repo = new DelayedReplica();
        var service = CreateService(repo);
        using var disconnected = new CancellationTokenSource();
        Task first = service.SnapshotActiveAsync(Now, disconnected.Token).AsTask();
        var token = await repo.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var checks = Enumerable.Range(0, 255).Select(_ => service.FindActiveBanAsync(Alice).AsTask()).ToArray();
        disconnected.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await first);
        Assert.That(token.IsCancellationRequested, Is.False);
        repo.Release.SetResult();
        Assert.That(await Task.WhenAll(checks), Is.All.Null);
        Assert.That(repo.Reads, Is.EqualTo(1));

        // A different world can commit directly without an invalidation hint.
        var ban = Ban(GlobalBanSubjectKind.PlayerName, "alice");
        await repo.ApplyCreatedAsync(ban);
        Assert.That((await service.FindActiveBanAsync(Alice))?.Id, Is.EqualTo(ban.BanId));
        Assert.That(repo.Reads, Is.EqualTo(2));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ChangesDuringAReadDiscardItsStaleDecision(bool revoke)
    {
        var repo = new DelayedReplica();
        var service = CreateService(repo);
        var ban = Ban(GlobalBanSubjectKind.PlayerName, "alice");
        if (revoke) await service.CreateAsync(ban);
        var result = service.FindActiveBanAsync(Alice).AsTask();
        await repo.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (revoke) await service.RevokeAsync(new(ban.BanId, "console", Now, 2));
        else
        {
            await repo.ApplyCreatedAsync(ban);
            service.RequestRefresh();
        }
        repo.Release.SetResult();
        Assert.That((await result)?.Id, Is.EqualTo(revoke ? (GlobalBanId?)null : ban.BanId));
        Assert.That(repo.Reads, Is.EqualTo(2));
    }

    [Test]
    public async Task LastWaiterCancelsSqlAndAnUnresponsiveDriverCannotCreateMoreReads()
    {
        var repo = new DelayedReplica();
        var service = CreateService(repo);
        using var disconnected = new CancellationTokenSource();
        var check = service.FindActiveBanAsync(Alice, disconnected.Token).AsTask();
        var token = await repo.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            disconnected.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await check);
            Assert.That(token.IsCancellationRequested, Is.True);
            await Assert.CatchAsync<OperationCanceledException>(async () =>
                await service.FindActiveBanAsync(Alice).AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.That(repo.Reads, Is.EqualTo(1));
        }
        finally { repo.Release.SetResult(); }
    }

    [Test]
    public async Task LookupTimesOutEvenWhenSqlIgnoresCancellation()
    {
        var repo = new DelayedReplica();
        var service = CreateService(repo);
        var check = service.FindActiveBanAsync(Alice).AsTask();
        var token = await repo.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            Assert.That(await Task.WhenAny(check, Task.Delay(TimeSpan.FromSeconds(8))), Is.SameAs(check));
            await Assert.ThatAsync(async () => await check,
                Throws.InstanceOf<TimeoutException>().Or.InstanceOf<OperationCanceledException>());
            Assert.That(token.IsCancellationRequested, Is.True);
        }
        finally { repo.Release.SetResult(); }
    }

    [Test]
    public async Task FailedReadNeverAllowsAndTheNextAttemptCanRecover()
    {
        var repo = new DelayedReplica();
        var service = CreateService(repo);
        repo.Release.SetException(new IOException("offline"));
        await Assert.ThrowsAsync<IOException>(async () => await service.FindActiveBanAsync(Alice));
        Assert.That(await service.FindActiveBanAsync(Alice), Is.Null);
        Assert.That(repo.Reads, Is.EqualTo(2));
    }

    private sealed class DelayedReplica : IGlobalBanReplica
    {
        private readonly InMemoryGlobalBanReplica inner = new();
        public readonly TaskCompletionSource<CancellationToken> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads;

        public async ValueTask<IReadOnlyList<GlobalBanCreated>> SnapshotActiveAsync(DateTimeOffset now, CancellationToken token)
        {
            var snapshot = inner.SnapshotActive(now);
            if (Interlocked.Increment(ref Reads) == 1)
            {
                Started.SetResult(token);
                await Release.Task; // Simulate a provider that ignores cancellation.
            }
            return snapshot;
        }

        public IReadOnlyList<GlobalBanCreated> SnapshotActive(DateTimeOffset now) => throw new InvalidOperationException("Synchronous ban read");
        public GlobalBanCreated? FindTicket(long number) => inner.FindTicket(number);
        public ValueTask<bool> ApplyCreatedAsync(GlobalBanCreated created, CancellationToken token = default) => inner.ApplyCreatedAsync(created, token);
        public ValueTask<bool> ApplyRevokedAsync(GlobalBanRevoked revoked, CancellationToken token = default) => inner.ApplyRevokedAsync(revoked, token);
    }

    private static GlobalBanService CreateService(IGlobalBanReplica replica) =>
        new(replica, new FrozenTimeProvider(Now));

    private static GlobalBanCreated Ban(GlobalBanSubjectKind kind, string value) =>
        new(
            GlobalBanId.New(),
            new GlobalBanSubject(kind, value),
            "abuse",
            "console",
            Now - TimeSpan.FromMinutes(1),
            null,
            1);

    private sealed class FrozenTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
