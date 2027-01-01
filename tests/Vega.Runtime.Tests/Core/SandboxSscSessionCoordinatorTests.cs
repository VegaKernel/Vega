using NUnit.Framework;
using Microsoft.Data.Sqlite;
using Vega.Persistence.Relational;
using Vega.Contracts.Accounts;
using Vega.Contracts.Commands;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.Sandboxes;
using Vega.Terraria.Players;
using System.Text.Json;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class SandboxSscSessionCoordinatorTests
{
    [TestCase(42)]
    [TestCase(-444)]
    public async Task OfflineInventoryLocksCoverRestoreLogoutAndFinalCheckpointAcrossWorlds(int id)
    {
        var root = Directory.CreateTempSubdirectory("vega-ssc-account-access-");
        try
        {
            var primary = new SscAccountAccess(root.FullName);
            var sandbox = new SscAccountAccess(root.FullName);
            var owner = new AccountId(id);
            string key = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Throws<ArgumentOutOfRangeException>(() => primary.TryEnterOffline(default));
            var player = Player(new(7), PlayerSessionId.New(), null, WorldId.Primary);
            var accounts = new FakeAccounts();
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, owner, Guid.NewGuid()));
            var store = new SandboxSscStore(Path.Combine(root.FullName, "ssc.json"));
            var clock = DateTimeOffset.UtcNow;
            var state = store.Save(key, WorldId.Primary, SandboxSscMode.Inherit, "original", 0, clock).State!;
            var characters = new FakeCharacters { CapturePayload = "final" };
            var lifecycle = new FakeLifecycle();
            using var editing = primary.TryEnterOffline(owner);
            Assert.That(editing, Is.Not.Null);
            using var coordinator = new SandboxSscSessionCoordinator(new FakePlayers(player), lifecycle, accounts,
                new FakeOperations(), store, characters, WorldId.Primary, SandboxSscMode.Inherit, new RecordingLogger(),
                primaryCharacterStore: store, accountAccess: sandbox);
            accounts.SetBinding(new(player.Id, player.SessionId.Value, owner, Guid.NewGuid()));
            await Task.Delay(350);
            Assert.That(characters.AppliedPayload, Is.Null);
            Assert.That(store.SaveOffline(key, "updated", state.Revision, clock).IsSuccess, Is.True);
            editing!.Dispose();
            await EventuallyAsync(() => coordinator.IsCharacterReady(player));
            Assert.That(characters.AppliedPayload, Is.EqualTo("updated"));
            using var other = primary.TryEnterOffline(new(-id));
            Assert.That(other, Is.Not.Null);
            Assert.That(primary.TryEnterOffline(owner), Is.Null);
            characters.BeforeCapture = () => Assert.That(primary.TryEnterOffline(owner), Is.Null);
            accounts.Logout();
            await EventuallyAsync(() =>
            {
                using var released = primary.TryEnterOffline(owner);
                return released is not null;
            });
            Assert.That(store.Read(key, WorldId.Primary, SandboxSscMode.Inherit)!.Payload, Is.EqualTo("final"));
        }
        finally { root.Delete(true); }
    }

    [Test]
    public async Task DirectHandoffFreezesCheckpointWritesAndAbortRestoresReadiness()
    {
        var root = Directory.CreateTempSubdirectory("vega-ssc-direct-");
        var player = Player(new PlayerId(7), PlayerSessionId.New(), null, WorldId.Primary);
        var binding = new PlayerAccountBinding(player.Id, player.SessionId!.Value, new AccountId(42), Guid.NewGuid());
        try
        {
            var store = new SandboxSscStore(Path.Combine(root.FullName, "ssc.json"));
            var accounts = new FakeAccounts();
            accounts.SetBinding(binding);
            var characters = new FakeCharacters();
            var logger = new RecordingLogger();
            using var coordinator = new SandboxSscSessionCoordinator(new FakePlayers(player), new FakeLifecycle(), accounts,
                new FakeOperations(), store, characters, WorldId.Primary, SandboxSscMode.Inherit, logger, primaryCharacterStore: store);
            await EventuallyAsync(() => coordinator.IsCharacterReady(player));
            using (var handoff = coordinator.TryBeginDirectHandoff(player))
            {
                Assert.That(handoff, Is.Not.Null);
                Assert.That(coordinator.IsCharacterReady(player), Is.False);
                Assert.That(coordinator.TryBeginDirectHandoff(player), Is.Null);
                Assert.That(await coordinator.CheckpointActorTransactionAsync(player, binding), Is.False);
                var target = new WorldId("arena");
                var lease = store.PrepareTransfer("42", WorldId.Primary, target, SandboxSscMode.Inherit, SandboxSscMode.Inherit,
                    DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30)).Lease!;
                Assert.That(handoff!.StageCheckpoint(lease.LeaseId, "durable-before-release"), Is.True);
                // A failed or lost target commit cannot erase this source state.
                Assert.That(store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("durable-before-release"));
            }
            Assert.That(coordinator.IsCharacterReady(player), Is.True);
            characters.CapturePayload = "after-abort";
            Assert.That(await coordinator.CheckpointActorTransactionAsync(player, binding), Is.True);
            Assert.That(store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("after-abort"));
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task ActorTransactionCheckpointPersistsExactAuthenticatedInventoryAndRejectsOldTenure()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-actor-ssc-checkpoint", Guid.NewGuid().ToString("N"));
        var player = Player(new PlayerId(7), PlayerSessionId.New(), null, WorldId.Primary);
        var binding = new PlayerAccountBinding(player.Id, player.SessionId!.Value, new AccountId(42), Guid.NewGuid());
        try
        {
            var store = new SandboxSscStore(Path.Combine(root, "ssc.json"));
            var accounts = new FakeAccounts();
            accounts.SetBinding(binding);
            var characters = new FakeCharacters();
            var logger = new RecordingLogger();
            using var coordinator = new SandboxSscSessionCoordinator(new FakePlayers(player), new FakeLifecycle(), accounts,
                new FakeOperations(), store, characters, WorldId.Primary, SandboxSscMode.Inherit, logger, primaryCharacterStore: store);
            await EventuallyAsync(() => logger.PrimaryRestores == 1 && coordinator.IsCharacterReady(player));
            characters.CapturePayload = "actor-reward-checkpoint";
            Assert.That(await coordinator.CheckpointActorTransactionAsync(player, binding), Is.True);
            Assert.That(store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("actor-reward-checkpoint"));
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, new AccountId(43), Guid.NewGuid()));
            characters.CapturePayload = "replacement-auth-inventory";
            Assert.That(await coordinator.CheckpointActorTransactionAsync(player, binding), Is.False);
            Assert.That(store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("actor-reward-checkpoint"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task TrustedTransferOnlyPersistsCharacterCapturedBeforeReset(bool preReset, bool close)
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-sandbox-ssc-session", Guid.NewGuid().ToString("N"));
        string storePath = Path.Combine(root, "ssc.json");
        var worldId = new WorldId("arena");
        var playerId = new PlayerId(7);
        var sessionId = PlayerSessionId.New();
        try
        {
            var store = new SandboxSscStore(storePath);
            SandboxSscWriteResult seeded = store.Save(
                "42", worldId, SandboxSscMode.Isolated, "target-v1", 0, DateTimeOffset.UtcNow);
            Assert.That(seeded.IsSuccess, Is.True);

            var directory = new FakePlayers(Player(playerId, sessionId, "42", worldId));
            var lifecycle = new FakeLifecycle();
            var accounts = new FakeAccounts();
            var operations = new FakeOperations();
            var characters = new FakeCharacters();
            using var coordinator = new SandboxSscSessionCoordinator(
                directory,
                lifecycle,
                accounts,
                operations,
                store,
                characters,
                worldId,
                SandboxSscMode.Isolated,
                new RecordingLogger());

            await EventuallyAsync(() => characters.AppliedPayload == "target-v1" && accounts.RestoredAccountId == "42");
            Assert.That(operations.KickCount, Is.Zero);

            characters.CapturePayload = "target-v2";
            if (preReset) lifecycle.BeginClose(sessionId, playerId);
            directory.Players = [];
            characters.CapturePayload = "different-character";
            if (close) lifecycle.Close(sessionId, playerId);
            else coordinator.Dispose();
            if (preReset)
                await EventuallyAsync(() => store.Read("42", worldId, SandboxSscMode.Isolated)?.Payload == "target-v2");
            else
            {
                await Task.Delay(350);
                Assert.That(store.Read("42", worldId, SandboxSscMode.Isolated)?.Payload, Is.EqualTo("target-v1"));
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task MissingTargetStateFailsClosed()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-sandbox-ssc-session-missing", Guid.NewGuid().ToString("N"));
        var worldId = new WorldId("arena");
        var playerId = new PlayerId(3);
        var sessionId = PlayerSessionId.New();
        try
        {
            var directory = new FakePlayers(Player(playerId, sessionId, "42", worldId));
            var lifecycle = new FakeLifecycle();
            var operations = new FakeOperations();
            using var coordinator = new SandboxSscSessionCoordinator(
                directory,
                lifecycle,
                new FakeAccounts(),
                operations,
                new SandboxSscStore(Path.Combine(root, "ssc.json")),
                new FakeCharacters(),
                worldId,
                SandboxSscMode.Isolated,
                new RecordingLogger());

            await EventuallyAsync(() => operations.KickCount == 1);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [TestCase(42, true)]
    [TestCase(43, false)]
    public async Task NumericTrustedTransferStopsCheckpointingAfterAuthenticationTenureChanges(int nextAccount, bool explicitLogout)
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-transferred-logout", Guid.NewGuid().ToString("N"));
        var worldId = new WorldId("arena");
        var playerId = new PlayerId(7);
        var sessionId = PlayerSessionId.New();
        try
        {
            var store = new SandboxSscStore(Path.Combine(root, "ssc.json"));
            Assert.That(store.Save("42", worldId, SandboxSscMode.Isolated, "transferred", 0, DateTimeOffset.UtcNow).IsSuccess, Is.True);
            var directory = new FakePlayers(Player(playerId, sessionId, "42", worldId));
            var lifecycle = new FakeLifecycle();
            var accounts = new FakeAccounts();
            var characters = new FakeCharacters();
            var logger = new RecordingLogger();
            var time = new OffsetTimeProvider();
            var operations = new FakeOperations();
            using var coordinator = new SandboxSscSessionCoordinator(directory, lifecycle, accounts, operations, store,
                characters, worldId, SandboxSscMode.Isolated, logger, time);
            await EventuallyAsync(() => logger.TransferRestores == 1);
            characters.CapturePayload = "before-logout";
            if (explicitLogout) accounts.Logout();
            accounts.SetBinding(new(playerId, sessionId, new AccountId(nextAccount), Guid.NewGuid()));
            characters.CapturePayload = "new-auth-character";
            time.Advance(TimeSpan.FromSeconds(6));
            if (explicitLogout)
                await EventuallyAsync(() => store.Read("42", worldId, SandboxSscMode.Isolated)?.Payload == "before-logout");
            await Task.Delay(550);
            Assert.That(accounts.TransferEstablishCount, Is.EqualTo(1));
            Assert.That(logger.TransferRestores, Is.EqualTo(1));
            Assert.That(operations.KickCount, Is.Zero);
            lifecycle.BeginClose(sessionId, playerId);
            lifecycle.Close(sessionId, playerId);
            coordinator.Dispose();
            Assert.That(store.Read("42", worldId, SandboxSscMode.Isolated)?.Payload, Is.EqualTo(explicitLogout ? "before-logout" : "transferred"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Test]
    public async Task LegacyGuestTransferStillUsesNativeSessionCapture()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-guest-transfer", Guid.NewGuid().ToString("N"));
        var worldId = new WorldId("arena");
        var playerId = new PlayerId(7);
        var sessionId = PlayerSessionId.New();
        try
        {
            var store = new SandboxSscStore(Path.Combine(root, "ssc.json"));
            const string guest = "guest:alice";
            Assert.That(store.Save(guest, worldId, SandboxSscMode.Isolated, "guest-state", 0, DateTimeOffset.UtcNow).IsSuccess, Is.True);
            var directory = new FakePlayers(Player(playerId, sessionId, guest, worldId));
            var lifecycle = new FakeLifecycle();
            var accounts = new FakeAccounts();
            var characters = new FakeCharacters();
            var logger = new RecordingLogger();
            using var coordinator = new SandboxSscSessionCoordinator(directory, lifecycle, accounts, new FakeOperations(), store,
                characters, worldId, SandboxSscMode.Isolated, logger);
            await EventuallyAsync(() => logger.TransferRestores == 1);
            Assert.That(characters.AppliedPayload, Is.EqualTo("guest-state"));
            Assert.That(accounts.TransferEstablishCount, Is.Zero);
            var connected = directory.Players[0] with
            {
                Connection = directory.Players[0].Connection! with { LoginPhase = ConnectionLoginPhase.FullyConnected }
            };
            directory.Players = [connected];
            Assert.That(coordinator.IsCharacterReady(connected), Is.True);
            Assert.That(coordinator.IsGameplayAllowed(connected, false), Is.False);
            Assert.That(coordinator.IsCharacterReady(connected with { SessionId = PlayerSessionId.New() }), Is.False);
            directory.Players = [connected with { Connection = connected.Connection! with { TrustedTransferAccountId = "other-guest" } }];
            Assert.That(coordinator.IsCharacterReady(directory.Players[0]), Is.False);
            directory.Players = [connected];
            characters.CapturePayload = "guest-final";
            lifecycle.BeginClose(sessionId, playerId);
            lifecycle.Close(sessionId, playerId);
            coordinator.Dispose();
            Assert.That(store.Read(guest, worldId, SandboxSscMode.Isolated)?.Payload, Is.EqualTo("guest-final"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static RelationalSandboxSscStore OpenStore(DirectoryInfo root, Action beforeOpen)
    {
        SqliteConnection Open()
        {
            var db = new SqliteConnection($"Data Source={Path.Combine(root.FullName, "ssc.db")};Pooling=False");
            db.Open();
            return db;
        }

        using var db = Open();
        using var schema = db.CreateCommand();
        schema.CommandText = string.Join("\n", RelationalSandboxSscStore.Schema(false));
        schema.ExecuteNonQuery();
        return new(() => { beforeOpen(); return Open(); }, () => { }, sqlite: true);
    }

    [Test]
    public async Task AStalledRestoreDoesNotDelayALaterConnection()
    {
        var root = Directory.CreateTempSubdirectory("vega-ssc-stalled-");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            var world = new WorldId("arena");
            PlayerSnapshot Guest(int slot)
            {
                var guest = Player(new(slot), PlayerSessionId.New(), $"guest:{slot}", world);
                return guest with { Connection = guest.Connection! with { LoginPhase = ConnectionLoginPhase.FullyConnected } };
            }
            var first = Guest(7);
            var next = Guest(8);
            var directory = new FakePlayers(first);
            int block = 0;
            var store = OpenStore(root, () =>
            {
                if (Interlocked.Exchange(ref block, 0) == 0) return;
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException();
            });
            foreach (var slot in new[] { 7, 8 })
                store.Save($"guest:{slot}", world, SandboxSscMode.Isolated, "saved", 0, DateTimeOffset.UtcNow);
            block = 1;
            using var coordinator = new SandboxSscSessionCoordinator(directory, new FakeLifecycle(), new FakeAccounts(),
                new FakeOperations(), store, new FakeCharacters(), world, SandboxSscMode.Isolated, new RecordingLogger());
            try
            {
                await EventuallyAsync(() => entered.IsSet);
                directory.Players = [first, next];
                await EventuallyAsync(() => coordinator.IsCharacterReady(next));
                Assert.That(coordinator.GetCharacterReadiness(first), Is.EqualTo(SscCharacterReadiness.Restoring));
            }
            finally { release.Set(); }
            await EventuallyAsync(() => coordinator.IsCharacterReady(first));
        }
        finally { root.Delete(true); }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task PendingReadCannotApplyAfterCloseOrDisposal(bool shutdown)
    {
        var root = Directory.CreateTempSubdirectory("vega-ssc-closing-");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            var world = new WorldId("arena");
            var pending = Player(new(7), PlayerSessionId.New(), "guest:a", world);
            var first = pending with { Connection = pending.Connection! with { LoginPhase = ConnectionLoginPhase.FullyConnected } };
            var directory = new FakePlayers(first);
            var lifecycle = new FakeLifecycle();
            var characters = new FakeCharacters();
            bool block = false;
            var store = OpenStore(root, () =>
            {
                if (!block) return;
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException();
            });
            store.Save("guest:a", world, SandboxSscMode.Isolated, "saved", 0, DateTimeOffset.UtcNow);
            block = true;
            using var coordinator = new SandboxSscSessionCoordinator(directory, lifecycle, new FakeAccounts(),
                new FakeOperations(), store, characters, world, SandboxSscMode.Isolated, new RecordingLogger());
            Task? disposal = null;
            try
            {
                await EventuallyAsync(() => entered.IsSet);
                if (shutdown)
                {
                    disposal = Task.Run(coordinator.Dispose);
                    await EventuallyAsync(() => coordinator.GetCharacterReadiness(first) == SscCharacterReadiness.Unavailable);
                    Assert.That(disposal.IsCompleted, Is.False);
                }
                else
                {
                    directory.Players = [];
                    lifecycle.BeginClose(first.SessionId!.Value, first.Id);
                    lifecycle.Close(first.SessionId.Value, first.Id);
                }
            }
            finally { release.Set(); }
            if (disposal is null) coordinator.Dispose();
            else await disposal.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.That(characters.AppliedPayload, Is.Null);
        }
        finally { root.Delete(true); }
    }

    [Test]
    public async Task ReadAndCheckpointFailuresBackOffAndRestoreOnlyOnce()
    {
        var root = Directory.CreateTempSubdirectory("vega-ssc-backoff-");
        try
        {
            var time = new OffsetTimeProvider();
            var player = Player(new(7), PlayerSessionId.New(), null, WorldId.Primary);
            var accounts = new FakeAccounts();
            var characters = new FakeCharacters { CapturePayload = "updated" };
            var logger = new RecordingLogger();
            int unavailable = 0, errors = 0;
            var store = OpenStore(root, () =>
            {
                if (Volatile.Read(ref unavailable) == 0) return;
                Interlocked.Increment(ref errors);
                throw new Npgsql.NpgsqlException("database unavailable");
            });
            store.Save("42", WorldId.Primary, SandboxSscMode.Inherit, "saved", 0, time.GetUtcNow());
            unavailable = 1;
            using var coordinator = new SandboxSscSessionCoordinator(new FakePlayers(player), new FakeLifecycle(), accounts,
                new FakeOperations(), store, characters, WorldId.Primary, SandboxSscMode.Inherit, logger, time, primaryCharacterStore: store);
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, new AccountId(42), Guid.NewGuid()));
            await EventuallyAsync(() => Volatile.Read(ref errors) == 1);
            await Task.Delay(600);
            Assert.That(coordinator.GetCharacterReadiness(player), Is.EqualTo(SscCharacterReadiness.Restoring));
            Assert.That(errors, Is.EqualTo(1));
            Volatile.Write(ref unavailable, 0);
            time.Advance(TimeSpan.FromSeconds(3));
            await EventuallyAsync(() => coordinator.IsCharacterReady(player));
            Assert.That(characters.AppliedPayload, Is.EqualTo("saved"));
            Assert.That(characters.InitialCount, Is.Zero);
            Volatile.Write(ref unavailable, 1);
            time.Advance(TimeSpan.FromSeconds(6));
            await EventuallyAsync(() => Volatile.Read(ref errors) == 2);
            await Task.Delay(650);
            Assert.That(errors, Is.EqualTo(2));
            Volatile.Write(ref unavailable, 0);
            time.Advance(TimeSpan.FromSeconds(3));
            await EventuallyAsync(() => store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload == "updated");
            Assert.That(logger.PrimaryRestores, Is.EqualTo(1));
        }
        finally { root.Delete(true); }
    }

    [Test]
    public void ParallelUnchangedSqlCheckpointsShareReadsAndRejectStaleRevisions()
    {
        var root = Directory.CreateTempSubdirectory("vega-ssc-batch-");
        try
        {
            int reads = 0;
            bool simulateLatency = false;
            var store = OpenStore(root, () =>
            {
                if (!simulateLatency) return;
                Interlocked.Increment(ref reads);
                Thread.Sleep(10);
            });
            var now = DateTimeOffset.UtcNow;
            var entries = Enumerable.Range(1, 24).Select(i =>
                store.Save(i.ToString(), WorldId.Primary, SandboxSscMode.Inherit, $"item-{i}", 0, now).State!).ToArray();
            simulateLatency = true;
            var results = entries.AsParallel().WithDegreeOfParallelism(8).Select(s =>
                store.SaveCheckpoint(s.AccountId, WorldId.Primary, SandboxSscMode.Inherit, s.Payload, s.Revision, now.AddSeconds(5))).ToArray();
            Assert.That(results.Select(r => r.State), Is.EquivalentTo(entries));
            Assert.That(reads, Is.LessThan(entries.Length));
            simulateLatency = false;
            var first = entries[0];
            var newer = store.Save(first.AccountId, WorldId.Primary, SandboxSscMode.Inherit, "changed", first.Revision, now).State!;
            var stale = store.SaveCheckpoint(first.AccountId, WorldId.Primary, SandboxSscMode.Inherit, first.Payload, first.Revision, now);
            Assert.That(stale.Status, Is.EqualTo(SandboxSscWriteStatus.Conflict));
            Assert.That(stale.State, Is.EqualTo(newer));
        }
        finally { root.Delete(true); }
    }

    // Periodic polling runs normally. Hold the one-shot retry until the test releases it.
    private sealed class RetryClock : TimeProvider
    {
        private ITimer? retry;
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public TimeSpan Delay { get; private set; }
        public bool Waiting => Volatile.Read(ref retry) is not null;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan) return base.CreateTimer(callback, state, dueTime, period);
            var timer = base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
            Delay = dueTime;
            Volatile.Write(ref retry, timer);
            return timer;
        }
        public void Resume()
        {
            Interlocked.Add(ref ticks, Delay.Ticks);
            Interlocked.Exchange(ref retry, null)!.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    [TestCase("recovery")]
    [TestCase("conflict")]
    [TestCase("shutdown")]
    [TestCase("expired")]
    public async Task DisconnectRetryKeepsAccountOrderAndOriginalRevision(string scenario)
    {
        var root = Directory.CreateTempSubdirectory("vega-ssc-final-retry-");
        try
        {
            var world = new WorldId("arena");
            PlayerSnapshot Guest(int slot, string account)
            {
                var guest = Player(new(slot), PlayerSessionId.New(), account, world);
                return guest with { Connection = guest.Connection! with { LoginPhase = ConnectionLoginPhase.FullyConnected } };
            }
            var first = Guest(7, "guest:a");
            var reconnect = Guest(8, "guest:a");
            var other = Guest(9, "guest:b");
            var directory = new FakePlayers(first);
            var lifecycle = new FakeLifecycle();
            var clock = new RetryClock();
            var characters = new FakeCharacters { CapturePayload = "final" };
            int failNext = 0;
            var store = OpenStore(root, () =>
            {
                if (Interlocked.Exchange(ref failNext, 0) != 0)
                    throw new Npgsql.NpgsqlException("database unavailable");
            });
            var old = store.Save("guest:a", world, SandboxSscMode.Isolated, "old", 0, DateTimeOffset.UtcNow).State!;
            store.Save("guest:b", world, SandboxSscMode.Isolated, "other", 0, DateTimeOffset.UtcNow);
            using var coordinator = new SandboxSscSessionCoordinator(directory, lifecycle, new FakeAccounts(), new FakeOperations(),
                store, characters, world, SandboxSscMode.Isolated, new RecordingLogger(), clock);
            await EventuallyAsync(() => coordinator.IsCharacterReady(first));
            Volatile.Write(ref failNext, 1);
            lifecycle.BeginClose(first.SessionId!.Value, first.Id);
            directory.Players = [];
            lifecycle.Close(first.SessionId.Value, first.Id);
            await EventuallyAsync(() => clock.Waiting);
            Assert.That(clock.Delay, Is.EqualTo(TimeSpan.FromSeconds(2)));
            directory.Players = [reconnect, other];
            await EventuallyAsync(() => coordinator.IsCharacterReady(other));
            Assert.That(coordinator.IsCharacterReady(reconnect), Is.False);
            if (scenario == "shutdown")
            {
                await Task.Run(coordinator.Dispose).WaitAsync(TimeSpan.FromSeconds(2));
            }
            else
            {
                if (scenario == "conflict")
                    store.Save("guest:a", world, SandboxSscMode.Isolated, "newer", old.Revision, DateTimeOffset.UtcNow);
                if (scenario == "expired")
                {
                    foreach (int seconds in new[] { 4, 8, 16, 30, 30, 30, 30, 30, 30, 30, 30, 30 })
                    {
                        Volatile.Write(ref failNext, 1);
                        clock.Resume();
                        await EventuallyAsync(() => clock.Waiting);
                        Assert.That(clock.Delay, Is.EqualTo(TimeSpan.FromSeconds(seconds)));
                    }
                }
                clock.Resume();
                await EventuallyAsync(() => coordinator.IsCharacterReady(reconnect));
                Assert.That(characters.AppliedPayload, Is.EqualTo(scenario switch
                {
                    "conflict" => "newer", "expired" => "old", _ => "final"
                }));
            }
            Assert.That(store.Read("guest:a", world, SandboxSscMode.Isolated)?.Payload,
                Is.EqualTo(scenario switch { "conflict" => "newer", "expired" => "old", _ => "final" }));
        }
        finally { root.Delete(true); }
    }

    [Test]
    public async Task ReconnectWaitsForRetiringCaptureWhileAnotherAccountEnters()
    {
        var root = Directory.CreateTempSubdirectory("vega-ssc-reconnect-");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            var world = new WorldId("arena");
            PlayerSnapshot Guest(int slot, string account)
            {
                var player = Player(new PlayerId(slot), PlayerSessionId.New(), account, world);
                return player with { Connection = player.Connection! with { LoginPhase = ConnectionLoginPhase.FullyConnected } };
            }
            var first = Guest(7, "guest:a");
            var reconnect = Guest(8, "guest:A");
            var other = Guest(9, "guest:b");
            var directory = new FakePlayers(first);
            var lifecycle = new FakeLifecycle();
            var store = new SandboxSscStore(Path.Combine(root.FullName, "state.json"));
            store.Save("guest:a", world, SandboxSscMode.Isolated, "old", 0, DateTimeOffset.UtcNow);
            store.Save("guest:b", world, SandboxSscMode.Isolated, "other", 0, DateTimeOffset.UtcNow);
            var characters = new FakeCharacters { CapturePayload = "final" };
            using var coordinator = new SandboxSscSessionCoordinator(directory, lifecycle, new FakeAccounts(),
                new FakeOperations(), store, characters, world, SandboxSscMode.Isolated, new RecordingLogger());
            await EventuallyAsync(() => coordinator.IsCharacterReady(first));
            characters.BeforeCapture = () =>
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            };
            var close = Task.Run(() => lifecycle.BeginClose(first.SessionId!.Value, first.Id));
            try
            {
                Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
                directory.Players = [reconnect, other];
                await EventuallyAsync(() => coordinator.IsCharacterReady(other));
                Assert.That(coordinator.IsCharacterReady(reconnect), Is.False);
                Assert.That(characters.AppliedPayload, Is.EqualTo("other"));
            }
            finally { release.Set(); }
            await close;
            await EventuallyAsync(() => coordinator.IsCharacterReady(reconnect));
            Assert.That(characters.AppliedPayload, Is.EqualTo("final"));
        }
        finally { root.Delete(true); }
    }

    [Test]
    public void StarterCharacterIsServerOwnedAndDeterministic()
    {
        string payload = TerrariaSandboxSscCharacterAdapter.CreateStarterPayload(false);
        var state = JsonSerializer.Deserialize<TerrariaSandboxSscCharacterAdapter.CharacterState>(payload,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.That(payload, Is.EqualTo(TerrariaSandboxSscCharacterAdapter.CreateStarterPayload(false)));
        Assert.That(state.Life, Is.EqualTo(100));
        Assert.That(state.MaxMana, Is.EqualTo(20));
        Assert.That(state.Inventory.Length, Is.EqualTo(3));
        Assert.That(state.Armor, Is.Empty);
        Assert.That(state.Piggy, Is.Empty);
        Assert.That(state.Loadouts, Is.Empty);
        Assert.That(state.SpawnX, Is.EqualTo(-1));
    }

    [Test]
    public async Task PrimaryPersistenceUsesStarterCheckpointAndNewAuthTenureWithoutImportingLegacyState()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-primary-characters", Guid.NewGuid().ToString("N"));
        var playerId = new PlayerId(7);
        var sessionId = PlayerSessionId.New();
        PlayerSnapshot player = Player(playerId, sessionId, null, WorldId.Primary);
        try
        {
            var legacy = new SandboxSscStore(Path.Combine(root, "legacy.json"));
            var store = new SandboxSscStore(Path.Combine(root, "primary.json"));
            Assert.That(legacy.Save("42", WorldId.Primary, SandboxSscMode.Inherit, "legacy-client", 0, DateTimeOffset.UtcNow).IsSuccess, Is.True);
            var directory = new FakePlayers(player);
            var lifecycle = new FakeLifecycle();
            var accounts = new FakeAccounts();
            accounts.SetBinding(new(playerId, sessionId, new AccountId(42), Guid.NewGuid()));
            var characters = new FakeCharacters { CapturePayload = "different-client-character" };
            var logger = new RecordingLogger();
            var time = new OffsetTimeProvider();
            using var coordinator = new SandboxSscSessionCoordinator(directory, lifecycle, accounts, new FakeOperations(), legacy,
                characters, WorldId.Primary, SandboxSscMode.Inherit, logger, time, primaryCharacterStore: store);
            await EventuallyAsync(() => logger.PrimaryRestores == 1);
            Assert.That(characters.AppliedPayload, Is.EqualTo("server-starter"));
            Assert.That(characters.InitialCount, Is.EqualTo(1));
            Assert.That(store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("server-starter"));
            characters.CapturePayload = "account42-checkpoint";
            time.Advance(TimeSpan.FromSeconds(6));
            await EventuallyAsync(() => store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload == "account42-checkpoint");

            // No logout polling gap is required: a new account epoch on the same
            // native socket must initialize independently and cannot inherit old state.
            accounts.SetBinding(new(playerId, sessionId, new AccountId(43), Guid.NewGuid()));
            characters.CapturePayload = "retired-account-character";
            await EventuallyAsync(() => logger.PrimaryRestores == 2);
            Assert.That(characters.AppliedPayload, Is.EqualTo("server-starter"));
            Assert.That(store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("account42-checkpoint"));
            characters.CapturePayload = "account43-final";
            lifecycle.BeginClose(sessionId, playerId);
            directory.Players = [];
            accounts.SetBinding(null);
            lifecycle.Close(sessionId, playerId);
            await EventuallyAsync(() => store.Read("43", WorldId.Primary, SandboxSscMode.Inherit)?.Payload == "account43-final");

            var replacement = Player(playerId, PlayerSessionId.New(), null, WorldId.Primary);
            directory.Players = [replacement];
            accounts.SetBinding(new(playerId, replacement.SessionId!.Value, new AccountId(43), Guid.NewGuid()));
            await EventuallyAsync(() => logger.PrimaryRestores == 3);
            Assert.That(characters.AppliedPayload, Is.EqualTo("account43-final"));
            Assert.That(characters.InitialCount, Is.EqualTo(2));
            Assert.That(legacy.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("legacy-client"));
            // External revision wins even when the old character is captured before reset.
            var existing = store.Read("43", WorldId.Primary, SandboxSscMode.Inherit)!;
            Assert.That(store.Save("43", WorldId.Primary, SandboxSscMode.Inherit, "external-newer", existing.Revision, DateTimeOffset.UtcNow).IsSuccess, Is.True);
            characters.CapturePayload = "older";
            lifecycle.BeginClose(replacement.SessionId!.Value, playerId);
            coordinator.Dispose();
            Assert.That(store.Read("43", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("external-newer"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Test]
    public async Task PrimaryPersistenceIsDisabledByDefaultAndCannotEnrollGuests()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-primary-disabled", Guid.NewGuid().ToString("N"));
        try
        {
            var player = Player(new(7), PlayerSessionId.New(), null, WorldId.Primary);
            var directory = new FakePlayers(player);
            var lifecycle = new FakeLifecycle();
            var accounts = new FakeAccounts();
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, new AccountId(42), Guid.NewGuid()));
            var characters = new FakeCharacters();
            var store = new SandboxSscStore(Path.Combine(root, "ssc.json"));
            Assert.That(PrimaryCharacterPersistenceOptions.Load(Path.Combine(root, "not-present.json")).Enabled, Is.False);
            using (var coordinator = new SandboxSscSessionCoordinator(directory, lifecycle, accounts, new FakeOperations(), store,
                characters, WorldId.Primary, SandboxSscMode.Inherit, new RecordingLogger()))
                await Task.Delay(450);
            Assert.That(characters.InitialCount, Is.Zero);
            accounts.SetBinding(null);
            using (var coordinator = new SandboxSscSessionCoordinator(directory, lifecycle, accounts, new FakeOperations(), store,
                characters, WorldId.Primary, SandboxSscMode.Inherit, new RecordingLogger(), primaryCharacterStore: store))
                await Task.Delay(450);
            Assert.That(characters.InitialCount, Is.Zero);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Test]
    public async Task ManualCheckpointOnDefaultPrimaryWorldPersistsTheLiveInventoryWithoutRestoringAStarter()
    {
        var dir = Directory.CreateTempSubdirectory("vega-manual-ssc-");
        try
        {
            var player = Player(new(1), PlayerSessionId.New(), null, WorldId.Primary);
            var players = new FakePlayers(player);
            var accounts = new FakeAccounts();
            var store = new SandboxSscStore(Path.Combine(dir.FullName, "ssc.json"));
            var native = new FakeCharacters { CapturePayload = "actual-inventory", EarlyJoinPayload = "initial-client-inventory" };
            var lifecycle = new FakeLifecycle();
            using var sessions = new SandboxSscSessionCoordinator(players, lifecycle, accounts, new FakeOperations(),
                store, native, WorldId.Primary, SandboxSscMode.Inherit, new RecordingLogger());
            lifecycle.Enter(player);
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, new AccountId(9), Guid.NewGuid()));
            var principal = new CommandPlayer(player, ["vega.ssc.override", "vega.ssc.save", "vega.ssc.upload"]);
            var save = await new OverrideSscCommand(sessions, players).ExecuteAsync(new("overridessc", [player.Name], principal, new Output()), default);
            Assert.That(save.Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(store.Read("9", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("actual-inventory"));
            native.CapturePayload = "new-inventory";
            await new SaveSscCommand(sessions).ExecuteAsync(new("savessc", [], principal, new Output()), default);
            Assert.That(store.Read("9", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("new-inventory"));
            var uploaded = await new UploadSscCommand(sessions, players).ExecuteAsync(new("uploadssc", [], principal, new Output()), default);
            Assert.That(uploaded.Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(store.Read("9", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("initial-client-inventory"));
            Assert.That(native.AppliedPayload, Is.EqualTo("initial-client-inventory"));
            Assert.That(native.InitialCount, Is.Zero);
        }
        finally { dir.Delete(true); }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task LogoutCapturesOnlySynchronouslyBeforeBindingIsRevoked(bool synchronous)
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-primary-logout", Guid.NewGuid().ToString("N"));
        try
        {
            var player = Player(new(7), PlayerSessionId.New(), null, WorldId.Primary);
            var directory = new FakePlayers(player);
            var lifecycle = new FakeLifecycle();
            var accounts = new FakeAccounts();
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, new AccountId(42), Guid.NewGuid()));
            var characters = new FakeCharacters();
            var store = new SandboxSscStore(Path.Combine(root, "ssc.json"));
            var logger = new RecordingLogger();
            using var coordinator = new SandboxSscSessionCoordinator(directory, lifecycle, accounts, new FakeOperations(), store,
                characters, WorldId.Primary, SandboxSscMode.Inherit, logger, primaryCharacterStore: store);
            await EventuallyAsync(() => logger.PrimaryRestores == 1);
            characters.CapturePayload = "logout-final";
            characters.DeferCapture = !synchronous;
            accounts.Logout();
            characters.CapturePayload = "unbound-character";
            if (synchronous)
                await EventuallyAsync(() => store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload == "logout-final");
            else
            {
                await EventuallyAsync(() => characters.DeferredCancelled);
                Assert.That(store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("server-starter"));
            }
            characters.DeferCapture = false;
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, new AccountId(42), Guid.NewGuid()));
            await EventuallyAsync(() => logger.PrimaryRestores == 2);
            Assert.That(characters.AppliedPayload, Is.EqualTo(synchronous ? "logout-final" : "server-starter"));
            Assert.That(characters.InitialCount, Is.EqualTo(1));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ExplicitSscCommandsRequireCurrentAuthorityAndUseOnlyInitialJoinSnapshot(bool bulkSave)
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-ssc-commands", Guid.NewGuid().ToString("N"));
        try
        {
            var player = Player(new(7), PlayerSessionId.New(), null, WorldId.Primary);
            var guest = Player(new(8), PlayerSessionId.New(), null, WorldId.Primary) with { Name = "guest" };
            var directory = new FakePlayers(player, guest);
            var lifecycle = new FakeLifecycle();
            var accounts = new FakeAccounts();
            var characters = new FakeCharacters { CapturePayload = "client-at-entry", EarlyJoinPayload = "client-before-world-data" };
            var store = new SandboxSscStore(Path.Combine(root, "ssc.json"));
            var logger = new RecordingLogger();
            var time = new OffsetTimeProvider();
            using var coordinator = new SandboxSscSessionCoordinator(directory, lifecycle, accounts, new FakeOperations(), store,
                characters, WorldId.Primary, SandboxSscMode.Inherit, logger, time, primaryCharacterStore: store);
            lifecycle.Enter(player);
            characters.CapturePayload = "client-after-entry";
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, new AccountId(42), Guid.NewGuid()));
            await EventuallyAsync(() => logger.PrimaryRestores == 1);
            Assert.That(store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("server-starter"));

            var principal = new CommandPlayer(player, ["vega.ssc.upload", "vega.admin.savessi"]);
            CommandInvocation Invoke(string name, params string[] args) => new(name, args, principal, new Output());
            var upload = new UploadSscCommand(coordinator, directory);
            var save = new SaveSscCommand(coordinator);
            var current = new OverrideSscCommand(coordinator, directory);
            Assert.That((await upload.ExecuteAsync(Invoke("uploadssc", "too", "many"), default)).Status, Is.EqualTo(CommandExecutionStatus.InvalidUsage));
            Assert.That((await upload.ExecuteAsync(Invoke("uploadssc", "guest"), default)).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
            Assert.That((await current.ExecuteAsync(Invoke("overridessc", "guest"), default)).ErrorCode, Is.EqualTo("ssc.authenticated_session_not_ready"));
            Assert.That((await current.ExecuteAsync(Invoke("overridessc", " "), default)).ErrorCode, Is.EqualTo("ssc.player_not_unique"));
            Assert.That((await upload.ExecuteAsync(Invoke("uploadssc"), default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(characters.AppliedPayload, Is.EqualTo("client-before-world-data"));
            Assert.That(store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("client-before-world-data"));

            characters.CapturePayload = "current-state";
            Assert.That((await current.ExecuteAsync(Invoke("ossc", "7"), default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("current-state"));
            characters.CapturePayload = "saved-all";
            Assert.That((await save.ExecuteAsync(Invoke("savessc"), default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("saved-all"));

            var load = new LoadSscCommand(coordinator, directory);
            characters.CapturePayload = "changed-after-save";
            Assert.That((await load.ExecuteAsync(Invoke("loadssc", "7"), default)).Status, Is.EqualTo(CommandExecutionStatus.Success));
            Assert.That(characters.AppliedPayload, Is.EqualTo("saved-all"));
            characters.SupportsLiveRestore = false;
            Assert.That((await upload.ExecuteAsync(Invoke("uploadssc"), default)).ErrorCode, Is.EqualTo("ssc.native_authority_required"));
            Assert.That((await load.ExecuteAsync(Invoke("loadssc", "7"), default)).ErrorCode, Is.EqualTo("ssc.native_authority_required"));
            Assert.That(store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("saved-all"));
            characters.SupportsLiveRestore = true;

            var stale = new CommandPlayer(player with { SessionId = PlayerSessionId.New() }, ["vega.ssc.override"]);
            Assert.That((await current.ExecuteAsync(new("ossc", ["7"], stale, new Output()), default)).Status, Is.EqualTo(CommandExecutionStatus.Forbidden));
            characters.DeferCapture = true;
            characters.CapturePayload = "must-not-save";
            var pending = bulkSave ? save.ExecuteAsync(Invoke("savessc"), default).AsTask()
                : current.ExecuteAsync(Invoke("ossc", "7"), default).AsTask();
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, new AccountId(43), Guid.NewGuid()));
            Assert.That((await pending).Status, Is.EqualTo(CommandExecutionStatus.Failed));
            Assert.That(store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("saved-all"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task JoinImportPreservesConcurrentRevisionAndDoesNotCheckpointFailedLiveApply(bool conflict)
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-ssc-import", Guid.NewGuid().ToString("N"));
        try
        {
            var player = Player(new(7), PlayerSessionId.New(), null, WorldId.Primary);
            var directory = new FakePlayers(player);
            var lifecycle = new FakeLifecycle();
            var accounts = new FakeAccounts();
            var characters = new FakeCharacters { CapturePayload = "join-data" };
            var store = new SandboxSscStore(Path.Combine(root, "ssc.json"));
            var logger = new RecordingLogger();
            var time = new OffsetTimeProvider();
            using var coordinator = new SandboxSscSessionCoordinator(directory, lifecycle, accounts, new FakeOperations(), store,
                characters, WorldId.Primary, SandboxSscMode.Inherit, logger, time, primaryCharacterStore: store);
            lifecycle.Enter(player);
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, new AccountId(42), Guid.NewGuid()));
            await EventuallyAsync(() => logger.PrimaryRestores == 1);
            if (conflict)
            {
                var original = store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)!;
                Assert.That(store.Save("42", WorldId.Primary, SandboxSscMode.Inherit, "newer-external", original.Revision, time.GetUtcNow()).IsSuccess, Is.True);
            }
            else characters.FailAuthenticatedApply = true;
            var command = new UploadSscCommand(coordinator, directory);
            var principal = new CommandPlayer(player, ["vega.ssc.upload"]);
            var result = await command.ExecuteAsync(new("uploadssc", [], principal, new Output()), default);
            Assert.That(result.ErrorCode, Is.EqualTo(conflict ? "sandbox.ssc.revision_conflict" : "ssc.import_saved_apply_failed"));
            Assert.That(characters.AppliedPayload, Is.EqualTo("server-starter"));
            characters.CapturePayload = "old-live-state";
            time.Advance(TimeSpan.FromSeconds(6));
            await Task.Delay(450);
            lifecycle.BeginClose(player.SessionId!.Value, player.Id);
            coordinator.Dispose();
            Assert.That(store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo(conflict ? "newer-external" : "join-data"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Test]
    public async Task UploadDoesNotSubstituteCurrentStateWhenNativeJoinSnapshotIsMissing()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-ssc-missing-join", Guid.NewGuid().ToString("N"));
        try
        {
            var player = Player(new(7), PlayerSessionId.New(), null, WorldId.Primary);
            var directory = new FakePlayers(player);
            var accounts = new FakeAccounts();
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, new AccountId(42), Guid.NewGuid()));
            var characters = new FakeCharacters { CapturePayload = "not-join-data" };
            var store = new SandboxSscStore(Path.Combine(root, "ssc.json"));
            var logger = new RecordingLogger();
            using var coordinator = new SandboxSscSessionCoordinator(directory, new FakeLifecycle(), accounts, new FakeOperations(), store,
                characters, WorldId.Primary, SandboxSscMode.Inherit, logger, primaryCharacterStore: store);
            await EventuallyAsync(() => logger.PrimaryRestores == 1);
            var command = new UploadSscCommand(coordinator, directory);
            var result = await command.ExecuteAsync(new("uploadssc", [], new CommandPlayer(player, ["vega.ssc.upload"]), new Output()), default);
            Assert.That(result.ErrorCode, Is.EqualTo("ssc.join_snapshot_unavailable"));
            Assert.That(store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("server-starter"));
            coordinator.Dispose();
            var save = new OverrideSscCommand(coordinator, directory);
            Assert.That((await save.ExecuteAsync(new("overridessc", ["alice"], new CommandPlayer(player, ["vega.ssc.override"]), new Output()), default)).ErrorCode,
                Is.EqualTo("ssc.authenticated_session_not_ready"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Test]
    public async Task ReadinessRequiresExactAuthTenureAndOptionallyCompletedRestore()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-primary-ready", Guid.NewGuid().ToString("N"));
        try
        {
            var player = Player(new(7), PlayerSessionId.New(), null, WorldId.Primary);
            var directory = new FakePlayers(player);
            var accounts = new FakeAccounts();
            var characters = new FakeCharacters { ApplyRelease = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            var store = new SandboxSscStore(Path.Combine(root, "ssc.json"));
            var logger = new RecordingLogger();
            using var coordinator = new SandboxSscSessionCoordinator(directory, new FakeLifecycle(), accounts, new FakeOperations(), store,
                characters, WorldId.Primary, SandboxSscMode.Inherit, logger, primaryCharacterStore: store);
            Assert.That(coordinator.IsGameplayAllowed(player, false), Is.False);
            Assert.That(coordinator.IsGameplayAllowed(player, true), Is.False);
            Assert.That(coordinator.GetCharacterReadiness(player), Is.EqualTo(SscCharacterReadiness.Unauthenticated));
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, new AccountId(42), Guid.NewGuid()));
            Assert.That(coordinator.IsGameplayAllowed(player, false), Is.True);
            await EventuallyAsync(() => characters.ApplyStarted);
            Assert.That(coordinator.IsGameplayAllowed(player, true), Is.False);
            Assert.That(coordinator.GetCharacterReadiness(player), Is.EqualTo(SscCharacterReadiness.Restoring));
            characters.ApplyRelease!.SetResult();
            await EventuallyAsync(() => logger.PrimaryRestores == 1);
            Assert.That(coordinator.IsGameplayAllowed(player, true), Is.True);
            Assert.That(coordinator.IsCharacterReady(player), Is.True);
            Assert.That(coordinator.IsGameplayAllowed(player with { SessionId = PlayerSessionId.New() }, false), Is.False);
            Assert.That(coordinator.IsGameplayAllowed(player with { WorldId = new("elsewhere") }, true), Is.False);
            Assert.That(coordinator.IsGameplayAllowed(player with { Connection = player.Connection! with { LoginPhase = ConnectionLoginPhase.SendingWorld } }, false), Is.False);

            characters.ApplyRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, new AccountId(42), Guid.NewGuid()));
            Assert.That(coordinator.IsGameplayAllowed(player, false), Is.True);
            Assert.That(coordinator.IsGameplayAllowed(player, true), Is.False);
            accounts.Logout();
            Assert.That(coordinator.IsGameplayAllowed(player, false), Is.False);
            characters.ApplyRelease!.TrySetResult();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Test]
    public async Task AuthenticationNotificationRestoresWithoutPollingAndLogoutCancelsOldRestore()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-ssc-auth-notification", Guid.NewGuid().ToString("N"));
        try
        {
            var player = Player(new(7), PlayerSessionId.New(), null, WorldId.Primary);
            var accounts = new FakeAccounts();
            var previousApply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var characters = new FakeCharacters { ApplyRelease = previousApply };
            var store = new SandboxSscStore(Path.Combine(root, "ssc.json"));
            var logger = new RecordingLogger();
            using var coordinator = new SandboxSscSessionCoordinator(new FakePlayers(player), new FakeLifecycle(), accounts,
                new FakeOperations(), store, characters, WorldId.Primary, SandboxSscMode.Inherit, logger,
                timeProvider: new NoPollTimeProvider(), primaryCharacterStore: store);
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, new AccountId(42), Guid.NewGuid()));
            await EventuallyAsync(() => characters.ApplyStarted);
            Assert.That(coordinator.GetCharacterReadiness(player), Is.EqualTo(SscCharacterReadiness.Restoring));
            accounts.Logout();
            Assert.That(coordinator.GetCharacterReadiness(player), Is.EqualTo(SscCharacterReadiness.Unauthenticated));
            characters.ApplyRelease = null;
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, new AccountId(42), Guid.NewGuid()));
            await EventuallyAsync(() => logger.PrimaryRestores == 1);
            Assert.That(coordinator.IsCharacterReady(player), Is.True);
            Assert.That(previousApply.Task.IsCompleted, Is.False);
            Assert.That(characters.AppliedPayload, Is.EqualTo("server-starter"));
            Assert.That(characters.InitialCount, Is.EqualTo(1));
            Assert.That(logger.PrimaryRestores, Is.EqualTo(1));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Test]
    public async Task FailedRestoreRemainsBlockedAndNewBindingCanRetryServerState()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-ssc-restore-retry", Guid.NewGuid().ToString("N"));
        try
        {
            var player = Player(new(7), PlayerSessionId.New(), null, WorldId.Primary);
            var accounts = new FakeAccounts();
            var characters = new FakeCharacters { FailAuthenticatedApply = true };
            var store = new SandboxSscStore(Path.Combine(root, "ssc.json"));
            using var coordinator = new SandboxSscSessionCoordinator(new FakePlayers(player), new FakeLifecycle(), accounts,
                new FakeOperations(), store, characters, WorldId.Primary, SandboxSscMode.Inherit, new RecordingLogger(),
                timeProvider: new NoPollTimeProvider(), primaryCharacterStore: store);
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, new AccountId(42), Guid.NewGuid()));
            await EventuallyAsync(() => coordinator.GetCharacterReadiness(player) == SscCharacterReadiness.Failed);
            Assert.That(coordinator.IsGameplayAllowed(player, true), Is.False);
            Assert.That(store.Read("42", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("server-starter"));
            accounts.Logout();
            characters.FailAuthenticatedApply = false;
            accounts.SetBinding(new(player.Id, player.SessionId!.Value, new AccountId(42), Guid.NewGuid()));
            await EventuallyAsync(() => coordinator.IsCharacterReady(player));
            Assert.That(characters.AppliedPayload, Is.EqualTo("server-starter"));
            Assert.That(characters.InitialCount, Is.EqualTo(1));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Test]
    public void ReadinessOptionsAreOptInAndReadyRequiresEnabledPersistence()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-primary-options", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string path = Path.Combine(root, "options.json");
            Assert.That(PrimaryCharacterPersistenceOptions.Load(path).GameplayGateEnabled, Is.False);
            File.WriteAllText(path, "{\"requireLogin\":true}");
            var login = PrimaryCharacterPersistenceOptions.Load(path);
            Assert.That(login.Enabled, Is.False);
            Assert.That(login.GameplayGateEnabled, Is.True);
            File.WriteAllText(path, "{\"requireCharacterReady\":true}");
            Assert.Throws<InvalidDataException>(() => PrimaryCharacterPersistenceOptions.Load(path));
            File.WriteAllText(path, "{\"enabled\":true,\"requireCharacterReady\":true}");
            Assert.That(PrimaryCharacterPersistenceOptions.Load(path).GameplayGateEnabled, Is.True);
            File.WriteAllText(path, "{\"enabled\":true,\"authoritative\":false}");
            Assert.That(PrimaryCharacterPersistenceOptions.Load(path).Authoritative, Is.True);
            File.WriteAllText(path, "{\"authoritative\":true}");
            Assert.Throws<InvalidDataException>(() => PrimaryCharacterPersistenceOptions.Load(path));
            File.WriteAllText(path, "{\"enabled\":true,\"authoritative\":true}");
            var authoritative = PrimaryCharacterPersistenceOptions.Load(path);
            Assert.That(authoritative.GameplayGateEnabled, Is.True);
            Assert.That(authoritative.EffectiveRequireCharacterReady, Is.True);
        }
        finally { Directory.Delete(root, true); }
    }

    private static PlayerSnapshot Player(PlayerId id, PlayerSessionId sessionId, string? accountId, WorldId worldId) =>
        new(id, "alice", false, 100, 100, 20, 20, new PlayerPosition(0, 0), false, 0)
        {
            SessionId = sessionId,
            WorldId = worldId,
            Connection = new ConnectionMetadataSnapshot(
                new ConnectionId(id.Slot),
                "127.0.0.1:5000",
                "203.0.113.10:5000",
                ConnectionForwardingProvenance.TrustedForwarder,
                ClientPlatformInfo.Unknown,
                "00000000-0000-0000-0000-000000000001",
                accountId is null ? ConnectionLoginPhase.FullyConnected : ConnectionLoginPhase.WorldRequested)
            {
                TrustedTransferAccountId = accountId
            }
        };

    private static async Task EventuallyAsync(Func<bool> predicate)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (!predicate())
        {
            if (DateTimeOffset.UtcNow >= deadline) Assert.Fail("Condition was not reached before timeout.");
            await Task.Delay(25);
        }
    }

    private sealed class FakePlayers(params PlayerSnapshot[] players) : IPlayerDirectory
    {
        public IReadOnlyList<PlayerSnapshot> Players { get; set; } = players;
        public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => Players;
        public bool TryGet(PlayerId id, out PlayerSnapshot? player)
        {
            player = Players.FirstOrDefault(candidate => candidate.Id == id);
            return player is not null;
        }
        public bool TryFindExact(string name, out PlayerSnapshot? player)
        {
            player = Players.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
            return player is not null;
        }
    }

    private sealed class FakeLifecycle : IPlayerSessionLifecycle, IPlayerSessionClosing, IPlayerSessionEnteredWorld
    {
        public event Action<PlayerSessionOpened>? Opened;
        public event Action<PlayerSessionClosed>? Closed;
        public event Action<PlayerSessionClosed>? Closing;
        public event Action<PlayerSnapshot>? EnteredWorld;
        public void Enter(PlayerSnapshot player) => EnteredWorld?.Invoke(player);
        public void BeginClose(PlayerSessionId sessionId, PlayerId playerId) =>
            Closing?.Invoke(new PlayerSessionClosed(sessionId, playerId, "alice", DateTimeOffset.UtcNow));
        public void Close(PlayerSessionId sessionId, PlayerId playerId) =>
            Closed?.Invoke(new PlayerSessionClosed(sessionId, playerId, "alice", DateTimeOffset.UtcNow));
        public void Open(PlayerSessionId sessionId, PlayerId playerId) =>
            Opened?.Invoke(new PlayerSessionOpened(sessionId, playerId, "alice", DateTimeOffset.UtcNow));
    }

    private sealed class FakeAccounts : IPlayerAccountSessionService
    {
        private readonly object sync = new();
        private PlayerAccountBinding? binding;
        public event Action<PlayerAccountBinding>? BindingClosing;
        public event Action<PlayerAccountBinding>? BindingEstablished;
        public void SetBinding(PlayerAccountBinding? value)
        {
            lock (sync) binding = value;
            if (value is { } established) BindingEstablished?.Invoke(established);
        }
        public void Logout()
        {
            lock (sync)
            {
                if (binding is { } current) BindingClosing?.Invoke(current);
                binding = null;
            }
        }
        public bool TryGetBinding(PlayerSnapshot player, out PlayerAccountBinding value)
        {
            lock (sync)
            {
                value = binding.GetValueOrDefault();
                return binding.HasValue && player.Id == value.PlayerId && player.SessionId == value.SessionId;
            }
        }
        public bool TryRunWithBinding<T>(PlayerAccountBinding expected, Func<T> operation, out T result)
        {
            lock (sync)
            {
                result = default!;
                if (expected != binding) return false;
                result = operation();
                return true;
            }
        }
        public string? RestoredAccountId { get; private set; }
        public int TransferEstablishCount { get; private set; }
        public bool TryGetAccount(PlayerId playerId, out AccountSnapshot? account) { account = null; return false; }
        public ValueTask<bool> SetCultureAsync(PlayerId playerId, string? culture, CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
        public ValueTask<bool> EstablishTrustedTransferAsync(PlayerId playerId, string accountId, CancellationToken cancellationToken = default)
        {
            RestoredAccountId = accountId;
            return ValueTask.FromResult(true);
        }
        public ValueTask<PlayerAccountBinding?> EstablishTrustedTransferBindingAsync(PlayerSnapshot player, string accountId, CancellationToken cancellationToken = default)
        {
            lock (sync)
            {
                TransferEstablishCount++;
                RestoredAccountId = accountId;
                if (player.SessionId is not { } sessionId || !int.TryParse(accountId, out int numericId))
                    return ValueTask.FromResult<PlayerAccountBinding?>(null);
                binding = new PlayerAccountBinding(player.Id, sessionId, new AccountId(numericId), Guid.NewGuid());
                return ValueTask.FromResult(binding);
            }
        }
    }

    private sealed class FakeOperations : IPlayerOperations
    {
        public int KickCount { get; private set; }
        public ValueTask<PlayerOperationResult> KickAsync(PlayerId id, string reason, CancellationToken cancellationToken = default)
        {
            KickCount++;
            return ValueTask.FromResult(PlayerOperationResult.Applied());
        }
        public ValueTask<PlayerOperationResult> TeleportAsync(PlayerId id, PlayerPosition destination, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(PlayerOperationResult.Applied());
    }

    private sealed class FakeCharacters : ISandboxSscCharacterAdapter
    {
        public bool SupportsLiveRestore { get; set; } = true;
        public bool FailAuthenticatedApply { get; set; }
        public TaskCompletionSource? ApplyRelease { get; set; }
        private int applyStarted;
        public bool ApplyStarted => Volatile.Read(ref applyStarted) != 0;
        public bool DeferCapture { get; set; }
        private int deferredCancelled;
        public bool DeferredCancelled => Volatile.Read(ref deferredCancelled) != 0;
        public int InitialCount { get; private set; }
        public string CapturePayload { get; set; } = "captured";
        public Action? BeforeCapture { get; set; }
        public string? EarlyJoinPayload { get; set; }
        public string? AppliedPayload { get; private set; }
        public ValueTask<SandboxSscCharacterCaptureResult> CaptureAsync(PlayerId playerId, CancellationToken cancellationToken = default)
        {
            BeforeCapture?.Invoke();
            return ValueTask.FromResult(new SandboxSscCharacterCaptureResult(true, CapturePayload));
        }
        public ValueTask<SandboxSscCharacterCaptureResult> CaptureJoinAsync(PlayerSnapshot player, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new SandboxSscCharacterCaptureResult(true, EarlyJoinPayload ?? CapturePayload));
        public ValueTask<SandboxSscCharacterApplyResult> ApplyAsync(PlayerId playerId, string payload, CancellationToken cancellationToken = default)
        {
            AppliedPayload = payload;
            return ValueTask.FromResult(new SandboxSscCharacterApplyResult(true));
        }
        public ValueTask<SandboxSscCharacterCaptureResult> CreateInitialAsync(PlayerSnapshot player, IPlayerAccountSessionService accounts,
            PlayerAccountBinding binding, CancellationToken cancellationToken = default) => ValueTask.FromResult(
            accounts.TryRunWithBinding(binding, () => { InitialCount++; return new SandboxSscCharacterCaptureResult(true, "server-starter"); }, out var result)
                ? result : new SandboxSscCharacterCaptureResult(false));
        public ValueTask<SandboxSscCharacterCaptureResult> CaptureAuthenticatedAsync(PlayerSnapshot player, IPlayerAccountSessionService accounts,
            PlayerAccountBinding binding, CancellationToken cancellationToken = default) => DeferCapture ? CaptureDeferredAsync(cancellationToken) : ValueTask.FromResult(
                accounts.TryRunWithBinding(binding, () => { BeforeCapture?.Invoke(); return new SandboxSscCharacterCaptureResult(true, CapturePayload); }, out var result)
                    ? result : new SandboxSscCharacterCaptureResult(false));
        private async ValueTask<SandboxSscCharacterCaptureResult> CaptureDeferredAsync(CancellationToken cancellationToken)
        {
            try { await Task.Delay(100, cancellationToken); }
            catch (OperationCanceledException) { Interlocked.Exchange(ref deferredCancelled, 1); throw; }
            return new SandboxSscCharacterCaptureResult(true, CapturePayload);
        }
        public async ValueTask<SandboxSscCharacterApplyResult> ApplyAuthenticatedAsync(PlayerSnapshot player, IPlayerAccountSessionService accounts,
            PlayerAccountBinding binding, string payload, CancellationToken cancellationToken = default)
        {
            if (ApplyRelease is { } release)
            {
                Interlocked.Exchange(ref applyStarted, 1);
                await release.Task.WaitAsync(cancellationToken);
            }
            return accounts.TryRunWithBinding(binding, () => { if (FailAuthenticatedApply) return new SandboxSscCharacterApplyResult(false); AppliedPayload = payload; return new SandboxSscCharacterApplyResult(true); }, out var result)
                ? result : new SandboxSscCharacterApplyResult(false);
        }
    }

    private sealed class CommandPlayer(PlayerSnapshot player, string[] permissions) : IPlayerCommandPrincipal
    {
        public string Name => player.Name;
        public bool IsServer => false;
        public string CultureSubjectId => player.Name;
        public PlayerId PlayerId => player.Id;
        public PlayerSessionId? SessionId => player.SessionId;
        public string PlayerName => player.Name;
        public string? AccountName => player.Name;
        public bool HasPermission(string permission) => permissions.Contains(permission, StringComparer.Ordinal);
    }

    private sealed class Output : ICommandOutput
    {
        public ValueTask InfoAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SuccessAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask WarningAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ErrorAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    private sealed class RecordingLogger : IOperationsLogger
    {
        private int restores;
        private int transferRestores;
        public int PrimaryRestores => Volatile.Read(ref restores);
        public int TransferRestores => Volatile.Read(ref transferRestores);
        public void Log(OperationsLogLevel level, string source, string text, Exception? exception = null, string? correlationId = null)
        {
            if (text == "Authenticated primary character restored.") Interlocked.Increment(ref restores);
            if (text.StartsWith("Accepted transferred player slot", StringComparison.Ordinal)) Interlocked.Increment(ref transferRestores);
        }
    }

    private sealed class OffsetTimeProvider : TimeProvider
    {
        private long ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddTicks(Interlocked.Read(ref ticks));
        public void Advance(TimeSpan duration) => Interlocked.Add(ref ticks, duration.Ticks);
    }

    private sealed class NoPollTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new NoPollTimer();
        private sealed class NoPollTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
