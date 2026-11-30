using NUnit.Framework;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Terraria.Players;

namespace Vega.Runtime.Tests;

[TestFixture]
public sealed class TerrariaPlayerBoundaryTests
{
    [Test]
    [NonParallelizable]
    public void RefreshProjectsActivityAfterSessionObserversHaveRun()
    {
        var originalPlayers = global::Terraria.Main.player;
        var originalClient = global::Terraria.Netplay.Clients[1];
        global::Terraria.Net.Sockets.ISocket socket = new global::Terraria.Net.Sockets.TcpSocket();
        try
        {
            var players = global::Terraria.Main.player =
            [
                new global::Terraria.Player { active = false, whoAmI = 0 },
                new global::Terraria.Player { active = true, whoAmI = 1 }
            ];
            var client = global::Terraria.Netplay.Clients[1] = new global::Terraria.RemoteClient { Id = 1 };
            client.Activate(socket);
            var directory = new TerrariaPlayerDirectory(new(), WorldId.Primary);
            directory.Opened += _ => players[0].active = true;
            directory.Refresh();
            Assert.That(directory.SnapshotOnlinePlayers().Select(p => p.Id.Slot), Is.EqualTo(new[] { 0, 1 }));
        }
        finally
        {
            global::Terraria.Main.player = originalPlayers;
            global::Terraria.Netplay.Clients[1] = originalClient;
            socket.Close();
        }
    }

    [Test]
    [NonParallelizable]
    public void DirectoryReusesUnchangedProjectionsAndPreservesPublishedTicks()
    {
        var original = global::Terraria.Main.player;
        var registry = new Vega.Terraria.Networking.TerrariaConnectionMetadataRegistry();
        var directory = new TerrariaPlayerDirectory(registry, WorldId.Primary);
        try
        {
            var players = global::Terraria.Main.player = Enumerable.Range(0, 3).Select(slot =>
                new global::Terraria.Player { whoAmI = slot, name = $"Player{slot}", active = true }).ToArray();
            foreach (var player in players)
                registry.ObserveInbound((byte)Multiplicity.Packets.PacketTypes.ClientUUID, new byte[] { 1, 65 },
                    player.whoAmI, Vega.Terraria.Networking.TerrariaConnectionState.ProtocolAccepted);
            directory.Refresh();
            var initial = directory.SnapshotOnlinePlayers();
            directory.Refresh();
            Assert.That(directory.SnapshotOnlinePlayers(), Is.SameAs(initial));

            players[1].numberOfDeathsPVP++;
            directory.Refresh();
            var changed = directory.SnapshotOnlinePlayers();
            Assert.That(changed[0], Is.SameAs(initial[0]));
            Assert.That(changed[2], Is.SameAs(initial[2]));
            Assert.That(changed[1].DeathsPvp, Is.EqualTo(initial[1].DeathsPvp + 1));
            players[0].active = false;
            directory.Refresh();
            Assert.That(directory.SnapshotOnlinePlayers().Select(p => p.Id.Slot), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(initial.Count, Is.EqualTo(3));

            registry.Remove(2);
            directory.Refresh();
            Assert.That(directory.SnapshotOnlinePlayers()[1].Connection!.ClientUuid, Is.Null);
            Assert.That(initial[2].Connection!.ClientUuid, Is.EqualTo("A"));
        }
        finally { global::Terraria.Main.player = original; }
    }

	[Test]
	[NonParallelizable]
	public void EmptyRefreshStillDetectsFirstSessionAndClosesTheLastOne()
	{
		var previousPlayers = global::Terraria.Main.player;
		var previousClient = global::Terraria.Netplay.Clients[0];
		global::Terraria.Net.Sockets.ISocket socket = new global::Terraria.Net.Sockets.TcpSocket();
		try
		{
			var player = new global::Terraria.Player { whoAmI = 0, name = "idle-probe", active = false };
			global::Terraria.Main.player = [player];
			var client = new global::Terraria.RemoteClient { Id = 0 };
			global::Terraria.Netplay.Clients[0] = client;
			client.Activate(socket);
			var directory = new TerrariaPlayerDirectory(new(), WorldId.Primary);
			var opened = 0;
			var closed = 0;
			directory.Opened += _ => opened++;
			directory.Closed += _ => closed++;
			directory.RefreshIdle();
			Assert.That(directory.SnapshotOnlinePlayers(), Is.Empty);
			player.active = true;
			directory.RefreshIdle();
			Assert.That(directory.SnapshotOnlinePlayers().Single().SessionId, Is.Not.Null);
			player.active = false;
			directory.RefreshIdle();
			directory.RefreshIdle();
			Assert.That((opened, closed), Is.EqualTo((1, 1)));
			Assert.That(directory.SnapshotOnlinePlayers(), Is.Empty);
			Assert.That(directory.TryGetCombatSnapshot(new PlayerId(0), out _), Is.False);
		}
		finally
		{
			global::Terraria.Main.player = previousPlayers;
			global::Terraria.Netplay.Clients[0] = previousClient;
			socket.Close();
		}
	}

	[Test]
	[NonParallelizable]
	public void NativeChestCapacityReadsExactRegisteredStorageOnOwningThread()
	{
		var oldChests = global::Terraria.Main.chest;
		var oldCoordinates = global::Terraria.Chest._chestsByCoords;
		var dispatcher = new FakeGameThreadDispatcher(isGameThreadKnown: true);
		using var boundary = new TerrariaPlayerBoundary(dispatcher);
		try
		{
			global::Terraria.Main.chest = new global::Terraria.Chest[oldChests.Length];
			global::Terraria.Chest._chestsByCoords = [];
			var chest = global::Terraria.Chest.CreateWorldChest(0, 10, 10);
			Assert.That(boundary.TryGetChestCapacity(0, out _), Is.False);
			dispatcher.TryPost("test native chest capacity", () =>
			{
				foreach (int size in new[] { 40, 80, 200 })
				{
					chest.Resize(size);
					Assert.That(boundary.TryGetChestCapacity(0, out var capacity), Is.True);
					Assert.That(capacity, Is.EqualTo(size));
				}
				Assert.That(boundary.TryGetChestCapacity(1, out _), Is.False);
				global::Terraria.Chest.RemoveChest(0);
				Assert.That(boundary.TryGetChestCapacity(0, out _), Is.False);
			});
			dispatcher.RunPending();
		}
		finally
		{
			global::Terraria.Main.chest = oldChests;
			global::Terraria.Chest._chestsByCoords = oldCoordinates;
		}
	}

	[Test]
	[NonParallelizable]
	public void Closing_session_and_stopping_world_retire_scheduled_sounds()
	{
		var originalPlayers = global::Terraria.Main.player;
		var originalClient = global::Terraria.Netplay.Clients[0];
		global::Terraria.Net.Sockets.ISocket socket = new global::Terraria.Net.Sockets.TcpSocket();
		try
		{
			global::Terraria.Main.player = [new global::Terraria.Player { whoAmI = 0, active = true, name = "fixture" }];
			var client = new global::Terraria.RemoteClient { Id = 0 };
			global::Terraria.Netplay.Clients[0] = client;
			client.Activate(socket);
			var dispatcher = new FakeGameThreadDispatcher(true);
			var directory = new TerrariaPlayerDirectory(new(), WorldId.Primary);
			directory.Refresh();
			var player = directory.SnapshotOnlinePlayers().Single();
			var sounds = new TerrariaPlayerSoundEffects(dispatcher, directory);
			Assert.That(sounds.Start(player, 30).Status, Is.EqualTo(PlayerOperationStatus.Applied));
			Assert.That(sounds.Start(player, 30).Status, Is.EqualTo(PlayerOperationStatus.Failed));
			var old = dispatcher.Scheduled!;
			sounds.Stop(player.SessionId!.Value);
			Assert.That(sounds.Start(player, 30).Status, Is.EqualTo(PlayerOperationStatus.Applied));
			var next = dispatcher.Scheduled!;
			Assert.That(old(), Is.True);
			Assert.That(sounds.Start(player, 30).Status, Is.EqualTo(PlayerOperationStatus.Failed));
			sounds.StopAll();
			Assert.That(next(), Is.True);
		}
		finally
		{
			global::Terraria.Main.player = originalPlayers;
			global::Terraria.Netplay.Clients[0] = originalClient;
			socket.Close();
		}
	}

	[Test]
	public void Combat_read_model_reuses_unchanged_slots_and_does_not_mutate_published_tick()
	{
		PlayerCombatSnapshot?[] previous = [new(new PlayerId(0), 10, 1, false), null, new(new PlayerId(2), 20, 0, true)];
		PlayerCombatSnapshot?[]? next = null;
		TerrariaPlayerDirectory.UpdateCombatSnapshot(previous, ref next, 0, 10, 1, false);
		TerrariaPlayerDirectory.UpdateCombatSnapshot(previous, ref next, 1, null);
		TerrariaPlayerDirectory.UpdateCombatSnapshot(previous, ref next, 2, 20, 0, true);
		Assert.That(next, Is.Null);

		TerrariaPlayerDirectory.UpdateCombatSnapshot(previous, ref next, 0, 10, 2, true);
		TerrariaPlayerDirectory.UpdateCombatSnapshot(previous, ref next, 1, 15);
		TerrariaPlayerDirectory.UpdateCombatSnapshot(previous, ref next, 2, null);
		Assert.That(next, Is.Not.SameAs(previous));
		Assert.That(next![0], Is.EqualTo(new PlayerCombatSnapshot(new PlayerId(0), 10, 2, true)));
		Assert.That(next[1], Is.EqualTo(new PlayerCombatSnapshot(new PlayerId(1), 15, 0, false)));
		Assert.That(next[2], Is.Null);
		Assert.That(previous[0]!.HeldItemPrefix, Is.EqualTo(1));
		Assert.That(previous[1], Is.Null);
		Assert.That(previous[2]!.HeldItemType, Is.EqualTo(20));

		PlayerCombatSnapshot?[]? initialized = new PlayerCombatSnapshot?[2];
		TerrariaPlayerDirectory.UpdateCombatSnapshot([], ref initialized, 1, 0);
		Assert.That(initialized![1]!.HeldItemType, Is.Zero);
	}

	[Test]
	public void Stable_combat_read_model_does_not_allocate_per_tick()
	{
		const int players = 200;
		const int ticks = 1000;
		PlayerCombatSnapshot?[] previous = new PlayerCombatSnapshot?[256];
		for (int i = 0; i < players; i++) previous[i] = new(new PlayerId(i), 10, 0, true);
		void Refresh()
		{
			PlayerCombatSnapshot?[]? next = null;
			for (int i = 0; i < previous.Length; i++)
				TerrariaPlayerDirectory.UpdateCombatSnapshot(previous, ref next, i, i < players ? (short)10 : null, 0, true);
			if (next is not null) throw new InvalidOperationException("Stable state changed.");
		}
		for (int i = 0; i < 100; i++) Refresh();
		long before = GC.GetAllocatedBytesForCurrentThread();
		for (int i = 0; i < ticks; i++) Refresh();
		long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		// Previous implementation rebuilt the dictionary and all combat records every tick.
		before = GC.GetAllocatedBytesForCurrentThread();
		for (int tick = 0; tick < ticks; tick++)
		{
			var baseline = new Dictionary<PlayerId, PlayerCombatSnapshot>(players);
			for (int i = 0; i < players; i++) baseline[new PlayerId(i)] = new(new PlayerId(i), 10, 0, true);
			GC.KeepAlive(baseline);
		}
		long baselineAllocated = GC.GetAllocatedBytesForCurrentThread() - before;
		TestContext.Out.WriteLine($"{players} stable combat slots over {ticks} ticks: {baselineAllocated} -> {allocated} bytes.");
		Assert.That(allocated, Is.Zero);
	}

	[Test]
	public async Task Queued_operation_completes_with_execution_result()
	{
		var dispatcher = new FakeGameThreadDispatcher(isGameThreadKnown: true);
		using var boundary = new TerrariaPlayerBoundary(dispatcher);

		var pending = boundary.KickAsync(new PlayerId(-1), "test");

		Assert.That(pending.IsCompleted, Is.False);
		dispatcher.RunPending();

		var result = await pending;
		Assert.That(result.Status, Is.EqualTo(PlayerOperationStatus.PlayerNotFound));
	}

	[Test]
	public async Task Cancellation_before_game_thread_execution_prevents_operation()
	{
		var dispatcher = new FakeGameThreadDispatcher(isGameThreadKnown: true);
		using var boundary = new TerrariaPlayerBoundary(dispatcher);
		using var cancellation = new CancellationTokenSource();

		var pending = boundary.KickAsync(new PlayerId(-1), "test", cancellation.Token);
		cancellation.Cancel();
		dispatcher.RunPending();

		var result = await pending;
		Assert.That(result.Status, Is.EqualTo(PlayerOperationStatus.Cancelled));
	}

	[Test]
	public async Task Unknown_game_thread_returns_dispatcher_unavailable()
	{
		var dispatcher = new FakeGameThreadDispatcher(isGameThreadKnown: false);
		using var boundary = new TerrariaPlayerBoundary(dispatcher);

		var result = await boundary.SendMessageAsync(new PlayerId(-1), "test");

		Assert.That(result.Status, Is.EqualTo(PlayerOperationStatus.DispatcherUnavailable));
	}

	[Test]
	public async Task Full_dispatch_queue_returns_dispatcher_unavailable()
	{
		var dispatcher = new FakeGameThreadDispatcher(isGameThreadKnown: true, acceptPosts: false);
		using var boundary = new TerrariaPlayerBoundary(dispatcher);

		var result = await boundary.KickAsync(new PlayerId(-1), "test");

		Assert.That(result.Status, Is.EqualTo(PlayerOperationStatus.DispatcherUnavailable));
	}

	[Test]
	public async Task Snapshot_kick_does_not_fall_back_to_an_unbound_slot()
	{
		var dispatcher = new FakeGameThreadDispatcher(isGameThreadKnown: true);
		using var boundary = new TerrariaPlayerBoundary(dispatcher);
		var stale = new PlayerSnapshot(new PlayerId(0), "Old connection", false, 100, 100, 20, 20, new(0, 0), false, 0)
			{ WorldId = new WorldId("other-world"), SessionId = PlayerSessionId.New() };
		var pending = boundary.KickAsync(stale, "test");
		dispatcher.RunPending();
		Assert.That((await pending).Status, Is.EqualTo(PlayerOperationStatus.PlayerNotFound));
	}

	private sealed class FakeGameThreadDispatcher(bool isGameThreadKnown, bool acceptPosts = true)
		: IGameThreadDispatcher
	{
		private readonly Queue<Action> pending = new();

		public bool IsGameThreadKnown { get; } = isGameThreadKnown;

		public bool IsGameThread { get; private set; }

		public void AssertGameThread()
		{
			if (!IsGameThread)
			{
				throw new InvalidOperationException("Not on the fake game thread.");
			}
		}

		public bool TryPost(string name, Action action)
		{
			if (!acceptPosts)
			{
				return false;
			}

			pending.Enqueue(action);
			return true;
		}

		public Func<bool>? Scheduled { get; private set; }

		public bool TrySchedule(string name, Func<bool> step)
		{
			Scheduled = step;
			return true;
		}

		public void RunPending()
		{
			IsGameThread = true;
			try
			{
				while (pending.TryDequeue(out var action))
				{
					action();
				}
			}
			finally
			{
				IsGameThread = false;
			}
		}
	}
}
