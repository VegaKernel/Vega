using System.Data.Common;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using NUnit.Framework;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.Persistence;
using Vega.Sandboxes;

namespace Vega.Runtime.Tests.Persistence;

[TestFixture]
public sealed class SscTransferRecoveryTests
{
    [TestCase("json")]
    [TestCase("sqlite")]
    [TestCase("mysql")]
    [TestCase("postgresql")]
    public async Task LocalHandoffCheckpointSurvivesReceiverLossAndCommitsExactlyOnce(string provider)
    {
        string environment = $"VEGA_TEST_{provider.ToUpperInvariant()}";
        if (provider is "mysql" or "postgresql" && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(environment)))
            Assert.Ignore($"Set {environment} to a disposable database for this test.");
        var root = Directory.CreateTempSubdirectory("vega-ssc-direct-recovery-");
        try
        {
            async Task<ISandboxSscAdmissionStore> Open()
            {
                if (provider == "json") return new SandboxSscStore(Path.Combine(root.FullName, "ssc.json"));
                var db = VegaDatabaseFactory.Create(VegaDatabaseOptions.Default with
                {
                    Provider = provider, ConnectionStringEnvironmentVariable = environment
                }, root.FullName);
                await db.InitializeAsync();
                return (ISandboxSscAdmissionStore)db.SandboxCharacters;
            }

            string account = root.Name;
            var world = new WorldId("handoff-arena");
            var now = DateTimeOffset.UtcNow;
            var source = await Open();
            Assert.That(source.SaveOffline(account, "no new profiles", 0, now).Status, Is.EqualTo(SandboxSscWriteStatus.Rejected));
            var original = source.Save(account, WorldId.Primary, SandboxSscMode.Inherit, "original", 0, now).State!;
            var lost = source.PrepareTransfer(account, WorldId.Primary, world, SandboxSscMode.Inherit,
                SandboxSscMode.CopyOnEnter, now, TimeSpan.FromSeconds(1)).Lease!;
            Assert.That(source.SaveOffline(account, "racing handoff", original.Revision, now).Status, Is.EqualTo(SandboxSscWriteStatus.Rejected));
            Assert.That(source.StageTransferState(lost.LeaseId, account, "checkpoint", now).Accepted, Is.True);
            var saved = source.SaveCheckpoint(account, WorldId.Primary, SandboxSscMode.Inherit, "checkpoint", original.Revision, now).State!;
            // The receiver disappears before it can commit; the origin state is
            // durable even once the abandoned transfer lease has expired.
            var reopened = await Open();
            Assert.That(reopened.CommitTransfer(lost.LeaseId, account, world, now.AddSeconds(2), Guid.NewGuid()).Accepted, Is.False);
            Assert.That(reopened.Read(account, WorldId.Primary, SandboxSscMode.Inherit), Is.EqualTo(saved));
            Assert.That(reopened.Read(account, world, SandboxSscMode.CopyOnEnter), Is.Null);

            var ready = reopened.PrepareTransfer(account, WorldId.Primary, world, SandboxSscMode.Inherit,
                SandboxSscMode.CopyOnEnter, now, TimeSpan.FromMinutes(1)).Lease!;
            Assert.That(reopened.StageTransferState(ready.LeaseId, account, "next", now).Accepted, Is.True);
            Assert.That(reopened.SaveCheckpoint(account, WorldId.Primary, SandboxSscMode.Inherit, "next", saved.Revision, now).IsSuccess, Is.True);
            var tickets = new SandboxTransferTicketService(Path.Combine(root.FullName, "key"));
            var grant = tickets.Issue(account, WorldId.Primary, world, ready.LeaseId);
            string path = Path.Combine(root.FullName, "admissions.json");
            var receiver = new SandboxTransferAdmissionService(path, tickets, await Open());
            Assert.That(receiver.ConsumeDirect(grant, world, DateTimeOffset.UtcNow).Accepted, Is.True);
            var restarted = new SandboxTransferAdmissionService(path,
                new SandboxTransferTicketService(Path.Combine(root.FullName, "key")), await Open());
            Assert.That(restarted.ConsumeDirect(grant, world, DateTimeOffset.UtcNow).Accepted, Is.False);
            Assert.That(reopened.Read(account, world, SandboxSscMode.CopyOnEnter)?.Payload, Is.EqualTo("next"));
            var current = reopened.Read(account, WorldId.Primary, SandboxSscMode.Inherit)!;
            Assert.That(reopened.SaveOffline(account, "in transit", current.Revision, now).Status, Is.EqualTo(SandboxSscWriteStatus.Rejected));
            var later = now.AddMinutes(2);
            var changed = reopened.SaveOffline(account, "offline", current.Revision, later);
            Assert.That(changed.IsSuccess, Is.True);
            Assert.That(changed.State!.Revision, Is.GreaterThan(current.Revision));
            Assert.That(source.SaveOffline(account, "stale", current.Revision, later).Status, Is.EqualTo(SandboxSscWriteStatus.Conflict));
            Assert.That(source.Read(account, WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("offline"));
            Assert.That(source.Read(account, world, SandboxSscMode.CopyOnEnter)?.Payload, Is.EqualTo("next"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(true);
        }
    }

    [Test]
    public void OriginalTicketAndStoreContractsStillDeliverThroughTheirSingleUseMethods()
    {
        var root = Directory.CreateTempSubdirectory("vega-old-ssc-");
        try
        {
            var oldTickets = new OriginalTickets(new SandboxTransferTicketService(Path.Combine(root.FullName, "key")));
            var oldStore = new OriginalStore(new SandboxSscStore(Path.Combine(root.FullName, "ssc.json")));
            var service = new SandboxTransferAdmissionService(Path.Combine(root.FullName, "admissions.json"), oldTickets, oldStore);
            var world = new WorldId("arena");
            var now = DateTimeOffset.UtcNow;
            var lease = oldStore.PrepareTransfer("user", WorldId.Primary, world, SandboxSscMode.Disabled, SandboxSscMode.Isolated,
                now, TimeSpan.FromMinutes(1)).Lease!;
            var ticket = oldTickets.Issue("user", WorldId.Primary, world, lease.LeaseId);
            Assert.That(service.Register(ticket, "127.0.0.1", "legacy-client", now).Accepted, Is.True);
            Assert.That(oldTickets.Consumes, Is.Zero);
            Assert.That(service.Consume(world, "127.0.0.1", "legacy-client", now).Ticket, Is.EqualTo(ticket));
            Assert.That(service.Consume(world, "127.0.0.1", "legacy-client", now).Accepted, Is.False);
            Assert.That(oldTickets.Consumes, Is.EqualTo(1));
            Assert.That(oldStore.Commits, Is.EqualTo(1));
        }
        finally { root.Delete(true); }
    }

    private sealed class OriginalTickets(ISandboxTransferTicketService inner) : ISandboxTransferTicketService
    {
        public int Consumes { get; private set; }
        public SandboxTransferTicket Issue(string accountId, WorldId originWorldId, WorldId targetWorldId, Guid? sscLeaseId = null,
            Guid targetInstanceId = default) =>
            inner.Issue(accountId, originWorldId, targetWorldId, sscLeaseId, targetInstanceId);
        public SandboxTransferValidationStatus ValidateAndConsume(SandboxTransferTicket ticket, WorldId world, DateTimeOffset now)
        {
            Consumes++;
            return inner.ValidateAndConsume(ticket, world, now);
        }
    }

    private sealed class OriginalStore(ISandboxSscStore inner) : ISandboxSscStore
    {
        public int Commits { get; private set; }
        public bool Supports(SandboxSscMode mode) => inner.Supports(mode);
        public SandboxSscStateSnapshot? Read(string account, WorldId world, SandboxSscMode mode) => inner.Read(account, world, mode);
        public SandboxSscWriteResult Save(string account, WorldId world, SandboxSscMode mode, string payload, long revision, DateTimeOffset now) =>
            inner.Save(account, world, mode, payload, revision, now);
        public SandboxSscTransferPreparation PrepareTransfer(string account, WorldId origin, WorldId target, SandboxSscMode originMode,
            SandboxSscMode targetMode, DateTimeOffset now, TimeSpan lifetime) =>
            inner.PrepareTransfer(account, origin, target, originMode, targetMode, now, lifetime);
        public SandboxSscTransferPreparation StageTransferState(Guid lease, string account, string payload, DateTimeOffset now) =>
            inner.StageTransferState(lease, account, payload, now);
        public SandboxSscTransferPreparation CommitTransfer(Guid lease, string account, WorldId world, DateTimeOffset now)
        {
            Commits++;
            return inner.CommitTransfer(lease, account, world, now);
        }
        public int DeleteWorldState(WorldId world) => inner.DeleteWorldState(world);
    }

    [TestCase("json")]
    [TestCase("sqlite")]
    [TestCase("mysql")]
    [TestCase("postgresql")]
    public async Task RestartedReceiverRecoversBeforeAndAfterCommitAndDeliversOneGrant(string provider)
    {
        string environment = $"VEGA_TEST_{provider.ToUpperInvariant()}";
        if (provider is "mysql" or "postgresql" && string.IsNullOrEmpty(Environment.GetEnvironmentVariable(environment)))
            Assert.Ignore($"Set {environment} to a disposable database for this test.");
        var root = Directory.CreateTempSubdirectory("vega-ssc-recovery-");
        try
        {
            async Task<ISandboxSscAdmissionStore> Open()
            {
                if (provider == "json") return new SandboxSscStore(Path.Combine(root.FullName, "ssc.json"));
                var db = VegaDatabaseFactory.Create(VegaDatabaseOptions.Default with
                {
                    Provider = provider, ConnectionStringEnvironmentVariable = environment
                }, root.FullName);
                await db.InitializeAsync();
                return (ISandboxSscAdmissionStore)db.SandboxCharacters;
            }
            var origin = await Open();
            var receiver = await Open();
            string key = Path.Combine(root.FullName, "key"), path = Path.Combine(root.FullName, "admissions.json");
            SandboxTransferAdmissionService Restart(ISandboxSscStore store) => new(path, new SandboxTransferTicketService(key), store);
            var tickets = new SandboxTransferTicketService(key);
            const string endpoint = "127.0.0.1", uuid = "test-transfer-recovery";
            string account = root.Name;
            var world = new WorldId("arena");
            var now = DateTimeOffset.UtcNow;
            var primary = origin.Save(account, WorldId.Primary, SandboxSscMode.Inherit, "before", 0, now).State!;
            var lease = origin.PrepareTransfer(account, WorldId.Primary, world, SandboxSscMode.Inherit,
                SandboxSscMode.CopyOnEnter, now, TimeSpan.FromMinutes(1)).Lease!;
            var ticket = tickets.Issue(account, WorldId.Primary, world, lease.LeaseId);
            Assert.That(Restart(origin).Register(ticket, endpoint, uuid, now).Accepted, Is.True);
            var beforeStage = Restart(receiver).Consume(world, endpoint, uuid, now);
            Assert.That(beforeStage.ErrorCode, Is.EqualTo("sandbox.ssc.source_state_missing"));
            Assert.That(receiver.Read(account, WorldId.Primary, SandboxSscMode.Inherit), Is.EqualTo(primary));
            Assert.That(receiver.Read(account, world, SandboxSscMode.CopyOnEnter), Is.Null);

            Assert.That(origin.StageTransferState(lease.LeaseId, account, "arrived", now).Accepted, Is.True);
            if (provider != "json")
            {
                VerifyRolledBackCommit(provider, root.FullName, environment, lease.LeaseId, () =>
                    Restart(receiver).Consume(world, endpoint, uuid, now));
                Assert.That(receiver.Read(account, WorldId.Primary, SandboxSscMode.Inherit), Is.EqualTo(primary));
                Assert.That(receiver.Read(account, world, SandboxSscMode.CopyOnEnter), Is.Null);
            }
            // The destination transaction reached durable storage, but its process exited
            // before it could acknowledge the rendezvous. Reopen both stores at this boundary.
            Assert.That(receiver.CommitTransfer(lease.LeaseId, account, world, now, ticket.TicketId).Accepted, Is.True);
            var reopened = await Open();
            var source = reopened.Read(account, WorldId.Primary, SandboxSscMode.Inherit);
            var target = reopened.Read(account, world, SandboxSscMode.CopyOnEnter);
            Assert.That(source?.Payload, Is.EqualTo("arrived"));
            Assert.That(target?.Payload, Is.EqualTo("arrived"));
            Assert.That(reopened.StageTransferState(lease.LeaseId, account, "late", now).Accepted, Is.False);
            Assert.That(reopened.CommitTransfer(lease.LeaseId, account, world, now, Guid.NewGuid()).Accepted, Is.False);
            Assert.That(reopened.CommitTransfer(lease.LeaseId, account, WorldId.Primary, now, ticket.TicketId).Accepted, Is.False);
            var rivals = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
                Restart(reopened).Consume(world, endpoint, uuid, now))));
            Assert.That(rivals.Count(result => result.Accepted && result.Ticket == ticket), Is.EqualTo(1));
            Assert.That(rivals.Count(result => !result.Accepted), Is.EqualTo(1));
            Restart(reopened).Withdraw(ticket.TicketId);
            Assert.That(Restart(reopened).Register(ticket, endpoint, uuid, now).Accepted, Is.False);
            Assert.That(Restart(reopened).Consume(world, endpoint, uuid, now).Accepted, Is.False);
            Assert.That(origin.Read(account, WorldId.Primary, SandboxSscMode.Inherit), Is.EqualTo(source));
            Assert.That(origin.Read(account, world, SandboxSscMode.CopyOnEnter), Is.EqualTo(target));
            Assert.That(reopened.CommitTransfer(lease.LeaseId, account, world, lease.ExpiresAt, ticket.TicketId).Accepted, Is.False);
        }
        finally
        {
            if (provider == "sqlite") SqliteConnection.ClearAllPools();
            root.Delete(true);
        }
    }

    // Fail the receipt update inside the real transaction, after both character writes.
    // Each trigger is scoped to the one disposable fixture lease and removed before retry.
    private static void VerifyRolledBackCommit(string provider, string root, string environment, Guid leaseId,
        Action consume)
    {
        string? connectionString = Environment.GetEnvironmentVariable(environment);
        using DbConnection connection = provider switch
        {
            "mysql" => new MySqlConnection(connectionString),
            "postgresql" => new NpgsqlConnection(connectionString),
            _ => new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "data", "vega.db") }.ToString())
        };
        connection.Open();
        string trigger = $"ssc_fault_{leaseId:N}";
        void Execute(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        string condition = $"OLD.lease_id = '{leaseId:D}'";
        string create = provider switch
        {
            "mysql" => $"CREATE TRIGGER {trigger} BEFORE UPDATE ON vega_ssc_leases FOR EACH ROW BEGIN IF {condition} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'fixture rollback'; END IF; END",
            "postgresql" => $"""
                CREATE FUNCTION {trigger}() RETURNS trigger LANGUAGE plpgsql AS $$BEGIN RAISE EXCEPTION 'fixture rollback'; END$$;
                CREATE TRIGGER {trigger} BEFORE UPDATE ON vega_ssc_leases FOR EACH ROW WHEN ({condition}) EXECUTE FUNCTION {trigger}();
                """,
            _ => $"CREATE TRIGGER {trigger} BEFORE UPDATE ON vega_ssc_leases WHEN {condition} BEGIN SELECT RAISE(ABORT, 'fixture rollback'); END"
        };
        Execute(create);
        try { Assert.Throws<IOException>(consume); }
        finally
        {
            Execute(provider == "postgresql" ? $"DROP FUNCTION {trigger}() CASCADE" : $"DROP TRIGGER {trigger}");
        }
    }
}
