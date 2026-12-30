using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using NUnit.Framework;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.Sandboxes;
using Vega.Sandboxes.Transport;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class LocalSessionHandoffTests
{
    [Test]
    public async Task LocalTransportPreparesRollsBackAndRelinquishesBeforeActivation()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) Assert.Ignore("Windows/Linux handoff only.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("vega-handoff-test-");
        try
        {
            var a = new WorldId("one");
            var b = new WorldId("two");
            var ia = Guid.NewGuid();
            var ib = Guid.NewGuid();
            byte[] key = RandomNumberGenerator.GetBytes(32);
            SandboxBackendLaunchOptions Launch(WorldId id, Guid instance) => new(true, id, instance,
                "", key, new HashSet<string>(), SandboxSscMode.Inherit, "", []);
            var directory = new TestDirectory([Status(a, ia), Status(b, ib)]);
            var logger = new Logger();
            var prepared = new TaskCompletionSource<Socket>(TaskCreationOptions.RunContinuationsAsynchronously);
            var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Socket? adopted = null;
            bool sourceRetired = false;
            bool allowCommit = false;
            using var origin = new LocalSessionHandoffTransport(root.FullName, Launch(a, ia), directory,
                (_, _, _) => ValueTask.FromResult<ILocalSessionReservation?>(null), logger);
            using var target = new LocalSessionHandoffTransport(root.FullName, Launch(b, ib), directory,
                (_, socket, _) =>
                {
                    prepared.TrySetResult(socket);
                    return ValueTask.FromResult<ILocalSessionReservation?>(new Reservation(socket, () =>
                    {
                        if (!allowCommit || !sourceRetired) return false;
                        adopted = socket;
                        return true;
                    }, () => aborted.TrySetResult()));
                }, logger);

            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await client.ConnectAsync(listener.LocalEndPoint!, token);
            using var source = await listener.AcceptAsync(token);
            source.Blocking = false;

            LocalSessionOffer Offer() => new(new(Guid.NewGuid(), "42", a, b, DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddSeconds(30), "fixture", "fixture", Guid.NewGuid(), ib), "Fixture",
                0, "fixture-uuid", ClientPlatformInfo.Unknown, source.RemoteEndPoint!.ToString()!, 4200, 1200);
            Assert.That(await origin.TransferAsync(Offer(), source, _ => ValueTask.FromResult(false), token), Is.False);
            await aborted.Task.WaitAsync(token);
            Assert.That(prepared.Task.IsCompletedSuccessfully, Is.True);
            Assert.That(source.Send(new byte[] { 1 }), Is.EqualTo(1));
            byte[] data = new byte[1];
            Assert.That(await client.ReceiveAsync(data, SocketFlags.None, token), Is.EqualTo(1));
            Assert.That(data[0], Is.EqualTo(1));

            allowCommit = true;
            var second = Offer();
            Assert.That(await origin.TransferAsync(second, source, _ =>
            {
                source.Dispose();
                sourceRetired = true;
                return ValueTask.FromResult(true);
            }, token), Is.True);
            using var owner = adopted!;
            Assert.That(owner.Send(new byte[] { 2 }), Is.EqualTo(1));
            Assert.That(await client.ReceiveAsync(data, SocketFlags.None, token), Is.EqualTo(1));
            Assert.That(data[0], Is.EqualTo(2));
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public void DirectTicketIsSingleUseWithoutPublishingAnEndpointAdmission()
    {
        var root = Directory.CreateTempSubdirectory("vega-direct-ticket-");
        try
        {
            var origin = WorldId.Primary;
            var target = new WorldId("target");
            var now = DateTimeOffset.UtcNow;
            var store = new SandboxSscStore(Path.Combine(root.FullName, "ssc.json"));
            var tickets = new SandboxTransferTicketService(Path.Combine(root.FullName, "control.key"));
            var first = new SandboxTransferAdmissionService(Path.Combine(root.FullName, "admissions.json"), tickets, store);
            var lease = store.PrepareTransfer("42", origin, target, SandboxSscMode.Inherit, SandboxSscMode.Inherit, now, TimeSpan.FromSeconds(30));
            var ticket = tickets.Issue("42", origin, target, lease.Lease!.LeaseId);
            Assert.That(first.ValidateDirect(ticket, target, now), Is.True);
            Assert.That(first.Consume(target, "127.0.0.1", "uuid", now).Accepted, Is.False);
            Assert.That(store.StageTransferState(ticket.SscLeaseId!.Value, ticket.AccountId, "staged-character", now).Accepted, Is.True);
            // The origin is checkpointed before the descriptor is relinquished.
            // An already-saved origin with the same payload is accepted by the
            // shared-scope transfer plan without changing inventory twice.
            Assert.That(store.Save("42", origin, SandboxSscMode.Inherit, "staged-character", 0, now).IsSuccess, Is.True);
            Assert.That(first.ConsumeDirect(ticket, target, now).Accepted, Is.True);
            var restarted = new SandboxTransferAdmissionService(Path.Combine(root.FullName, "admissions.json"),
                new SandboxTransferTicketService(Path.Combine(root.FullName, "control.key")), store);
            Assert.That(restarted.ValidateDirect(ticket, target, now), Is.False);
            Assert.That(restarted.ConsumeDirect(ticket, target, now).Accepted, Is.False);
            Assert.That(store.Read("42", target, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("staged-character"));
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public void GuestDirectTicketRequiresNoCharacterLeaseAndIsSingleUse()
    {
        var root = Directory.CreateTempSubdirectory("vega-direct-guest-ticket-");
        try
        {
            var origin = WorldId.Primary;
            var target = new WorldId("target");
            var now = DateTimeOffset.UtcNow;
            var key = Path.Combine(root.FullName, "control.key");
            var path = Path.Combine(root.FullName, "admissions.json");
            var tickets = new SandboxTransferTicketService(key);
            var first = new SandboxTransferAdmissionService(path, tickets);
            var ticket = tickets.Issue("guest:Alice", origin, target);
            Assert.That(first.ValidateDirect(ticket, target, now), Is.True);
            Assert.That(first.ConsumeDirect(ticket, target, now).Ticket?.AccountId, Is.EqualTo("guest:Alice"));
            var restarted = new SandboxTransferAdmissionService(path, new SandboxTransferTicketService(key));
            Assert.That(restarted.ValidateDirect(ticket, target, now), Is.False);
            Assert.That(restarted.ConsumeDirect(ticket, target, now).Accepted, Is.False);
        }
        finally { root.Delete(recursive: true); }
    }

    private static SandboxStatus Status(WorldId world, Guid instance) => new(new(world, world.Value, "", "",
        SandboxPersistenceMode.Temporary, 4, new(SandboxAccessMode.Public), null, SandboxSscMode.Inherit, new HashSet<string>(),
        4000, 1, DateTimeOffset.UtcNow, "fixture"), SandboxLifecycleState.Ready, new("127.0.0.1", 4000),
        Environment.ProcessId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0, 60, new(0, 0, 0), 0, null, true)
        { InstanceId = instance };

    private sealed class TestDirectory(IReadOnlyList<SandboxStatus> statuses) : ISandboxDirectory
    { public IReadOnlyList<SandboxStatus> Snapshot() => statuses; }
    private sealed class Reservation(Socket socket, Func<bool> activate, Action abort) : ILocalSessionReservation
    {
        private bool committed;
        public ValueTask<bool> CommitAsync(CancellationToken token) => ValueTask.FromResult(committed = activate());
        public ValueTask DisposeAsync()
        {
            if (!committed) { socket.Dispose(); abort(); }
            return ValueTask.CompletedTask;
        }
    }
    private sealed class Logger : IOperationsLogger
    {
        public void Log(OperationsLogLevel level, string source, string text, Exception? exception = null, string? correlationId = null) { }
    }
}
