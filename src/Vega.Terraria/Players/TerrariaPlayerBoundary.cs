using static Vega.Contracts.Localization.VegaText;
using Microsoft.Xna.Framework;
using Terraria.Chat;
using Terraria.DataStructures;
using Terraria.GameContent.Tile_Entities;
using static Vega.Terraria.Players.TerrariaPlayerDirectory;
using Terraria.ID;
using Terraria.Localization;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Items;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.Terraria.Networking;
using Vega.Terraria.Worlds;
using TerrariaRuntime;

namespace Vega.Terraria.Players;

/// <summary>
/// Projects Terraria-owned player state into Vega snapshots and applies targeted player actions on the game thread.
/// </summary>
public sealed partial class TerrariaPlayerBoundary :
	IPlayerDirectory,
	IPlayerCombatDirectory,
	IPlayerOperations,
	IPlayerTileRefresh,
	IPlayerNavigation,
	IPlayerItemDelivery,
	IPlayerItemSelection,
	IPlayerVitalOperations,
	IPlayerMessenger,
	IPlayerStatusText,
	IPlayerSessionLifecycle,
	IPlayerSessionClosing,
	IPlayerSessionEnteredWorld,
	IWorldInteractionState,
	IDisposable
{
	private readonly IGameThreadDispatcher dispatcher;
	private readonly TerrariaPlayerSoundEffects soundEffects;
	private readonly TerrariaGhostAppearance ghosts;
	private readonly WorldId worldId;
	private readonly TerrariaPlayerDirectory directory;
	private readonly TerrariaConnectionMetadataRegistry connectionMetadata;
	internal TerrariaPlayerGodMode GodMode { get; }
	internal InventoryPreviews Previews { get; } = new();
	private bool attached;

	public TerrariaPlayerBoundary(IGameThreadDispatcher dispatcher)
		: this(dispatcher, new TerrariaConnectionMetadataRegistry(), WorldId.Primary)
	{
	}

	public TerrariaPlayerBoundary(
		IGameThreadDispatcher dispatcher,
		TerrariaConnectionMetadataRegistry connectionMetadata,
		WorldId? worldId = null)
	{
		ArgumentNullException.ThrowIfNull(dispatcher);
		ArgumentNullException.ThrowIfNull(connectionMetadata);
		this.dispatcher = dispatcher;
		this.connectionMetadata = connectionMetadata;
		this.worldId = worldId ?? WorldId.Primary;
		directory = new TerrariaPlayerDirectory(connectionMetadata, this.worldId);
		directory.Closing += OnSessionClosing;
		soundEffects = new(dispatcher, directory);
		ghosts = new(dispatcher, directory);
		GodMode = new TerrariaPlayerGodMode(dispatcher, directory);
	}

	public void Attach()
	{
		if (attached)
		{
			return;
		}

		HookEvents.Terraria.Main.Update += OnUpdate;
		global::Terraria.Main.OnTickForThirdPartySoftwareOnly += OnIdleUpdate;
		Hooks.Netplay.ServerConnectionClosing += OnConnectionClosing;
		Hooks.Netplay.ServerPlayerEnteringWorld += OnPlayerEnteringWorld;
		Hooks.Main.DedicatedWorldStopping += OnWorldStopping;
		attached = true;
	}

	public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => directory.SnapshotOnlinePlayers();

	public ValueTask<PlayerOperationResult> RedirectToDimensionAsync(PlayerSnapshot player, string serverName,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(player);
		if (DimensionsTransferPacket.TryCreateNamed(serverName) is not { } packet)
			return ValueTask.FromResult(PlayerOperationResult.Failed("player.dimensions_invalid_server"));
		return DispatchAsync("player.dimensions", () =>
		{
			if (!TryGetSessionPlayer(player, out _)) return PlayerOperationResult.NotFound();
			int slot = player.Id.Slot;
			var client = global::Terraria.Netplay.Clients[slot];
			var socket = client.Socket;
			if (!client.IsActive || client.State != (int)TerrariaConnectionState.FullyConnected || socket is null)
				return PlayerOperationResult.NotFound();
			if (!connectionMetadata.CanRedirectToDimension(slot, socket.GetRemoteAddress().GetIdentifier()))
				return PlayerOperationResult.Failed("player.dimensions_untrusted");
			// Keep the original socket across a possible network-thread slot reset.
			if (!TryGetSessionPlayer(player, out _) || !ReferenceEquals(socket, client.Socket))
				return PlayerOperationResult.NotFound();
			socket.AsyncSend(packet, 0, packet.Length, static _ => { });
			return PlayerOperationResult.Applied();
		}, "player.dimensions_send_failed", cancellationToken);
	}

	public bool TryGetCombatSnapshot(PlayerId playerId, out PlayerCombatSnapshot? snapshot) =>
		directory.TryGetCombatSnapshot(playerId, out snapshot);

	public bool TryGet(PlayerId id, out PlayerSnapshot? player) => directory.TryGet(id, out player);
	public bool TryFindExact(string name, out PlayerSnapshot? player) => directory.TryFindExact(name, out player);

	public event Action<PlayerSessionOpened>? Opened
	{
		add => directory.Opened += value;
		remove => directory.Opened -= value;
	}

	public event Action<PlayerSessionClosed>? Closed
	{
		add => directory.Closed += value;
		remove => directory.Closed -= value;
	}

	public event Action<PlayerSessionClosed>? Closing;
	public event Action<PlayerSnapshot>? EnteredWorld;

	public ValueTask<PlayerOperationResult> KickAsync(
		PlayerId id,
		string reason,
		CancellationToken cancellationToken = default) => KickCoreAsync(id,
		TryGet(id, out var snapshot) ? snapshot?.SessionId : null, reason, cancellationToken);

	public bool SupportsSessionBoundKicks => true;

	public ValueTask<PlayerOperationResult> KickAsync(PlayerId id, PlayerSessionId sessionId, string reason,
		CancellationToken cancellationToken = default) => KickCoreAsync(id, sessionId, reason, cancellationToken);

	public ValueTask<PlayerOperationResult> KickAsync(PlayerSnapshot player, string reason,
		CancellationToken cancellationToken = default) => KickCoreAsync(player.Id,
		player.WorldId == worldId ? player.SessionId : null, reason, cancellationToken);

	private ValueTask<PlayerOperationResult> KickCoreAsync(PlayerId id, PlayerSessionId? expected, string reason,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(reason);

		return DispatchAsync(
			"player.kick",
			() =>
			{
				if (expected is not { } session || !directory.TryGetSessionPlayer(id, session, out _))
				{
					return PlayerOperationResult.NotFound();
				}

				global::Terraria.NetMessage.SendData(
					MessageID.Kick,
					id.Slot,
					-1,
					NetworkText.FromLiteral(reason));

				return PlayerOperationResult.Applied();
			},
			"player.kick_failed",
			cancellationToken);
	}

	public ValueTask<PlayerOperationResult> SendMessageAsync(
		PlayerId id,
		string message,
		CancellationToken cancellationToken = default) => SendMessageCoreAsync(id, null, message, cancellationToken);

	public bool SupportsSessionBoundMessages => true;

	public ValueTask<PlayerOperationResult> SendMessageAsync(PlayerSnapshot player, string message, CancellationToken cancellationToken = default) =>
		SendMessageCoreAsync(player.Id, player, message, cancellationToken);

	public ValueTask<PlayerOperationResult> SendChatMessageAsync(PlayerSnapshot player, string message,
		Vega.Contracts.Messaging.ChatColor? color, CancellationToken cancellationToken = default) =>
		SendMessageCoreAsync(player.Id, player, message, cancellationToken,
			color is { } rgb ? new Color(rgb.Red, rgb.Green, rgb.Blue) : Color.White);

	private ValueTask<PlayerOperationResult> SendMessageCoreAsync(PlayerId id, PlayerSnapshot? expected, string message, CancellationToken cancellationToken,
		Color? color = null)
	{
		ArgumentNullException.ThrowIfNull(message);

		return DispatchAsync(
			"player.message",
			() =>
			{
				if (expected is null ? !TryGetActivePlayer(id, out _) : !TryGetSessionPlayer(expected, out _))
				{
					return PlayerOperationResult.NotFound();
				}

				foreach (var line in message.ReplaceLineEndings("\n").Split('\n'))
				{
					ChatHelper.SendChatMessageToClient(
						NetworkText.FromLiteral(line),
						color ?? Color.White,
						id.Slot);
				}

				return PlayerOperationResult.Applied();
			},
			"player.message_failed",
			cancellationToken);
	}

	public ValueTask<PlayerOperationResult> TeleportAsync(
		PlayerId id,
		PlayerPosition destination,
		CancellationToken cancellationToken = default)
	{
		if (!float.IsFinite(destination.X) || !float.IsFinite(destination.Y))
		{
			return ValueTask.FromResult(PlayerOperationResult.Failed("player.teleport.invalid_destination"));
		}

		return DispatchAsync(
			"player.teleport",
			() =>
			{
				if (!TryGetActivePlayer(id, out var player))
				{
					return PlayerOperationResult.NotFound();
				}
				return ApplyTeleport(player, destination);
			},
			"player.teleport_failed",
			cancellationToken);
	}

	public ValueTask<PlayerOperationResult> ToPositionAsync(PlayerSnapshot player, PlayerPosition destination, CancellationToken cancellationToken = default) =>
		NavigateAsync(player, live => ApplyPositionTeleport(live, destination), cancellationToken);

	public ValueTask<PlayerOperationResult> ToSceneAsync(PlayerSnapshot player, PlayerPosition destination, SceneBounds bounds,
		Func<bool> commit, CancellationToken cancellationToken) =>
		NavigateAsync(player, live =>
		{
			if (destination.X < bounds.X * 16f || destination.Y < bounds.Y * 16f ||
				destination.X + live.width > bounds.Right * 16f || destination.Y + live.height > bounds.Bottom * 16f)
				return PlayerOperationResult.Failed("sandbox.scene.invalid_spawn");
			return ApplyPositionTeleport(live, destination, commit);
		}, cancellationToken);

	public ValueTask<PlayerOperationResult> ToAuthenticatedPositionAsync(PlayerSnapshot player, PlayerPosition destination,
		Guid worldFileId, Vega.Contracts.Accounts.IPlayerAccountSessionService accounts, Vega.Contracts.Accounts.PlayerAccountBinding binding,
		CancellationToken cancellationToken = default) =>
		NavigateAsync(player, live => worldFileId != Guid.Empty && global::Terraria.Main.ActiveWorldFileData?.UniqueId == worldFileId &&
			binding.PlayerId == player.Id && binding.SessionId == player.SessionId &&
			accounts.TryRunWithBinding(binding, () => ApplyPositionTeleport(live, destination), out var result)
				? result : PlayerOperationResult.NotFound(), cancellationToken);

	internal ValueTask<PlayerOperationResult> ToRandomPositionAsync(PlayerSnapshot player, CancellationToken token) =>
		NavigateAsync(player, static live =>
		{
			var origin = live.position;
			live.TeleportationPotion();
			if (live.position == origin) return PlayerOperationResult.Failed("player.teleport_failed");
			const int duration = 3600;
			live.AddBuff(BuffID.Sunflower, duration);
			global::Terraria.NetMessage.SendData((int)Multiplicity.Packets.PacketTypes.PlayerAddBuff, live.whoAmI, -1, null, live.whoAmI, BuffID.Sunflower, duration);
			return PlayerOperationResult.Applied();
		}, token);

	internal static PlayerOperationResult ApplyPositionTeleport(global::Terraria.Player live, PlayerPosition destination, Func<bool>? commit = null)
	{
		if (!float.IsFinite(destination.X) || !float.IsFinite(destination.Y) || destination.X < 640f || destination.Y < 640f ||
			destination.X > global::Terraria.Main.rightWorld - 640f - live.width ||
			destination.Y > global::Terraria.Main.bottomWorld - 640f - live.height)
			return PlayerOperationResult.Failed("player.teleport.invalid_destination");
		return ApplyTeleport(live, destination, commit);
	}

	public ValueTask<PlayerOperationResult> ToPlayerAsync(PlayerSnapshot player, PlayerSnapshot destination, CancellationToken cancellationToken = default) =>
		NavigateAsync(player, live =>
		{
			if (!TryGetSessionPlayer(destination, out var target) || target.dead)
				return PlayerOperationResult.NotFound();
			return ApplyTeleport(live, new PlayerPosition(target.Center.X - live.width / 2f, target.Bottom.Y - live.height));
		}, cancellationToken);

	public ValueTask<PlayerOperationResult> ToWorldSpawnAsync(PlayerSnapshot player, CancellationToken cancellationToken = default) =>
		NavigateAsync(player, live => ApplyTeleport(live, SpawnPosition(live, global::Terraria.Main.spawnTileX, global::Terraria.Main.spawnTileY)), cancellationToken);

	public ValueTask<PlayerOperationResult> ToHomeAsync(PlayerSnapshot player, CancellationToken cancellationToken = default) =>
		NavigateAsync(player, live =>
		{
			int x = live.SpawnX, y = live.SpawnY;
			if (x < 0 || y < 0 || x >= global::Terraria.Main.maxTilesX || y >= global::Terraria.Main.maxTilesY ||
				!global::Terraria.Player.CheckSpawn(x, y))
			{
				x = global::Terraria.Main.spawnTileX;
				y = global::Terraria.Main.spawnTileY;
			}
			return ApplyTeleport(live, SpawnPosition(live, x, y));
		}, cancellationToken);

	private static PlayerPosition SpawnPosition(global::Terraria.Player player, int x, int y) =>
		new(x * 16f + 8f - player.width / 2f, y * 16f - player.height);

	private ValueTask<PlayerOperationResult> NavigateAsync(PlayerSnapshot player, Func<global::Terraria.Player, PlayerOperationResult> navigate, CancellationToken cancellationToken) =>
		DispatchAsync("player.navigation", () => !TryGetSessionPlayer(player, out var live)
			? PlayerOperationResult.NotFound()
			: live.dead ? PlayerOperationResult.Failed("player.teleport.dead") : navigate(live),
			"player.teleport_failed", cancellationToken);

	internal bool TryGetSessionPlayer(PlayerSnapshot expected, out global::Terraria.Player player) =>
		directory.TryGetSessionPlayer(expected, out player);

	internal bool TryGetCharacterForCapture(PlayerSnapshot expected, out global::Terraria.Player player) =>
		directory.TryGetCharacterForCapture(expected, out player);

	internal bool IsGameThread => dispatcher.IsGameThread;

	private static PlayerOperationResult ApplyTeleport(global::Terraria.Player player, PlayerPosition destination, Func<bool>? commit = null)
	{
		var x = Math.Clamp(destination.X, 640f, global::Terraria.Main.rightWorld - 640f - player.width);
		var y = Math.Clamp(destination.Y, 640f, global::Terraria.Main.bottomWorld - 640f - player.height);
		var position = new Vector2(x, y);
		var tileX = (short)(x / 16f - 7f);
		var tileY = (short)(y / 16f - 7f);

		global::Terraria.NetMessage.SendTileSquare(player.whoAmI, tileX, tileY, 15, 15, TileChangeType.None);
		global::Terraria.RemoteClient.CheckSection(player.whoAmI, position);
		if (commit is null)
		{
			player.Teleport(position, 1);
			Broadcast();
		}
		else
		{
			// Native movement and publication of the new room happen within one game-thread turn.
			var origin = player.position;
			bool moved = false;
			try
			{
				player.Teleport(position, 1);
				moved = player.position == position && commit();
				if (!moved) return PlayerOperationResult.Failed("sandbox.scene.cancelled");
			}
			finally
			{
				if (!moved && player.position != origin) player.Teleport(origin, 1);
			}
			// A delivery error after commit must not cause the plugin to retry admission.
			try { Broadcast(); }
			catch (Exception ex) { Console.Error.WriteLine($"Scene teleport broadcast failed: {ex}"); }
		}

		return PlayerOperationResult.Applied();

		void Broadcast() => global::Terraria.NetMessage.SendData(MessageID.TeleportEntity, -1, -1, NetworkText.Empty, 0, player.whoAmI, x, y, 1);
	}

	public void Dispose()
	{
		ghosts.Clear();
		soundEffects.StopAll();
		GodMode.Detach();
		if (attached)
		{
			HookEvents.Terraria.Main.Update -= OnUpdate;
			global::Terraria.Main.OnTickForThirdPartySoftwareOnly -= OnIdleUpdate;
			Hooks.Netplay.ServerConnectionClosing -= OnConnectionClosing;
			Hooks.Netplay.ServerPlayerEnteringWorld -= OnPlayerEnteringWorld;
			Hooks.Main.DedicatedWorldStopping -= OnWorldStopping;
			attached = false;
		}

		directory.Clear();
	}

	private void OnUpdate(global::Terraria.Main instance, HookEvents.Terraria.Main.UpdateEventArgs args)
	{
		RefreshOnGameThread();
		Previews.Update();
		GodMode.ObserveNpcContacts();
        if (contentRestrictions is { HasRestrictions: true } restrictions)
            EnforceHeldItemRestrictions(restrictions);
	}

	private void OnConnectionClosing(int slot, global::Terraria.Net.Sockets.ISocket closingSocket)
	{
		if (dispatcher.IsGameThread) directory.BeginClosing(slot, closingSocket);
	}

	private void OnSessionClosing(PlayerSessionClosed closing)
	{
		int slot = closing.PlayerId.Slot;
		if ((uint)slot < (uint)restrictionBuffPlayer.Length) restrictionBuffPlayer[slot] = null;
		if ((uint)slot < (uint)projectileSuppression.Length) projectileSuppression[slot] = default;
		soundEffects.Stop(closing.SessionId);
		ghosts.Remove(slot, closing.SessionId);
		Previews.Remove(slot, closing.SessionId);
		GodMode.Clear(slot, closing.SessionId);
		try { Closing?.Invoke(closing); }
		catch (Exception ex) { Console.Error.WriteLine(ServerText($"Vega pre-reset session capture failed: {ex}")); }
	}

	private void OnPlayerEnteringWorld(int slot, global::Terraria.Net.Sockets.ISocket socket)
	{
		if (!dispatcher.IsGameThread || !ReferenceEquals(GetSocket(slot), socket)) return;
		RefreshOnGameThread();
		if (TryGet(new PlayerId(slot), out var player) && player is { SessionId: not null } && TryGetSessionPlayer(player, out _))
		{
			GodMode.ClearStale(slot, player.SessionId.Value);
			try { EnteredWorld?.Invoke(player); }
			catch (Exception ex) { Console.Error.WriteLine(ServerText($"Vega world-entry snapshot failed: {ex}")); }
		}
	}

	private void OnWorldStopping()
	{
		if (!dispatcher.IsGameThread) return;
		ghosts.Clear();
		soundEffects.StopAll();
		for (int slot = 0; slot < directory.SlotCount; slot++)
			directory.BeginClosing(slot, GetSocket(slot));
	}

	WorldTilePosition? IWorldInteractionState.ActiveNpcPosition(int slot) =>
		dispatcher.IsGameThread && (uint)slot < global::Terraria.Main.maxNPCs &&
		global::Terraria.Main.npc[slot] is { active: true } npc
			? new((int)(npc.Center.X / 16), (int)(npc.Center.Y / 16)) : null;

	WorldTilePosition? IWorldInteractionState.DroppedItemPosition(int slot) =>
		dispatcher.IsGameThread && (uint)slot < global::Terraria.Main.maxItems &&
		global::Terraria.Main.item[slot] is { active: true } item
			? new((int)(item.position.X / 16), (int)(item.position.Y / 16)) : null;

	public bool TryGetActiveChest(PlayerId playerId, out int chestId)
	{
		global::Terraria.Player[] players = global::Terraria.Main.player;
		if ((uint)playerId.Slot >= (uint)players.Length || players[playerId.Slot] is not { active: true } player)
		{
			chestId = -1;
			return false;
		}

		chestId = player.chest;
		return chestId >= 0;
	}

	public bool TryGetChestPosition(int chestId, out WorldTilePosition position)
	{
		if (!dispatcher.IsGameThread || !NativeContainerRegistry.TryResolveSlot(chestId, out var chest))
		{
			position = default;
			return false;
		}

		position = new WorldTilePosition(chest.x, chest.y);
		return true;
	}

	public bool TryGetChestCapacity(int chestId, out int capacity)
	{
		capacity = 0;
		// Read only on the owning thread, where the native chest registry cannot
		// be concurrently replaced between the policy check and vanilla handling.
		if (!dispatcher.IsGameThread) return false;
		if (!NativeContainerRegistry.TryResolveSlot(chestId, out var chest) || !NativeContainerRegistry.ValidStorage(chest))
			return false;
		capacity = chest.maxItems;
		return true;
	}

	internal bool CanInsertAnchorItem(int x, int y, int itemType) =>
		dispatcher.IsGameThread && itemType > 0 && itemType < ItemID.Count &&
		TileEntity.TryGetAt<TELeashedEntityAnchorWithItem>(x, y, out var anchor) &&
		anchor.itemType == 0 && anchor.leashedEntity is not { active: true } && anchor.FitsItem(itemType);

	public bool TryGetTileEntityPosition(int tileEntityId, out WorldTilePosition position)
	{
		if (!global::Terraria.DataStructures.TileEntity.ByID.TryGetValue(
				tileEntityId,
				out global::Terraria.DataStructures.TileEntity? entity))
		{
			position = default;
			return false;
		}

		position = new WorldTilePosition(entity.Position.X, entity.Position.Y);
		return true;
	}

	private void OnIdleUpdate()
	{
		if (!global::Terraria.Netplay.HasFullyConnectedClients)
		{
			RefreshOnGameThread(idle: true);
		}
	}

	private void RefreshOnGameThread(bool idle = false)
	{
		try
		{
			dispatcher.AssertGameThread();
			if (idle) directory.RefreshIdle();
			else directory.Refresh();
			ghosts.Tick();
		}
		catch (Exception ex)
		{
			// Player read-model projection is observability/supporting infrastructure.
			// A bad snapshot must never tear down the Terraria update loop.
			Console.Error.WriteLine(ServerText($"Vega player snapshot refresh failed: {ex}"));
		}
	}

	private ValueTask<PlayerOperationResult> DispatchAsync(
		string name,
		Func<PlayerOperationResult> operation,
		string failureCode,
		CancellationToken cancellationToken)
	{
		if (cancellationToken.IsCancellationRequested)
		{
			return ValueTask.FromResult(PlayerOperationResult.Cancelled());
		}

		if (!dispatcher.IsGameThreadKnown)
		{
			return ValueTask.FromResult(PlayerOperationResult.DispatcherUnavailable());
		}

		if (dispatcher.IsGameThread)
		{
			return ValueTask.FromResult(ExecuteOperation(name, operation, failureCode));
		}

		var completion = new TaskCompletionSource<PlayerOperationResult>(
			TaskCreationOptions.RunContinuationsAsynchronously);
		// Retirement may run after the last game tick. Let cancellation finish a queued
		// operation, but disarm it before starting a mutation whose result must be observed.
		var registration = cancellationToken.UnsafeRegister(static state =>
			((TaskCompletionSource<PlayerOperationResult>)state!).TrySetResult(PlayerOperationResult.Cancelled()), completion);
		if (!dispatcher.TryPost(
				name,
				() =>
				{
					if (cancellationToken.CanBeCanceled && !registration.Unregister() && cancellationToken.IsCancellationRequested)
						return;
					completion.TrySetResult(cancellationToken.IsCancellationRequested
						? PlayerOperationResult.Cancelled()
						: ExecuteOperation(name, operation, failureCode));
				}))
		{
			registration.Unregister();
			return ValueTask.FromResult(PlayerOperationResult.DispatcherUnavailable());
		}

		return new ValueTask<PlayerOperationResult>(completion.Task);
	}

	private static PlayerOperationResult ExecuteOperation(
		string name,
		Func<PlayerOperationResult> operation,
		string failureCode)
	{
		try
		{
			return operation();
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine(ServerText($"Vega player operation '{name}' failed: {ex}"));
			return PlayerOperationResult.Failed(failureCode);
		}
	}
}
