using Terraria.ID;
using Vega.Contracts.Accounts;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Game = Terraria.Main;
using Item = Terraria.Item;
using Player = Terraria.Player;
using Slots = Vega.Contracts.Players.CharacterInventorySlots;

namespace Vega.Terraria.Players;

public sealed partial class TerrariaPlayerInventoryService(IGameThreadDispatcher dispatcher, TerrariaPlayerBoundary players,
    IPlayerAccountSessionService? accounts = null, Func<PlayerSnapshot, bool>? characterReady = null) : IPlayerInventoryService
{
    private readonly InventoryRevision[] revisions = new InventoryRevision[Game.maxPlayers];
    private InventoryRevision[]? characterRevisions;

    private struct InventoryRevision
    {
        public long Number;
        public long AuthenticationEpoch;
        public long FirstRevision;
        public PlayerSessionId? Session;
        public int Selection;
        public bool Authoritative;
        public int Loadout;
        public bool ExtraAccessory;
        public bool Invalidated;
        public InventorySlotReplacement[]? Items;
    }

    public ValueTask<PlayerInventorySnapshot?> CaptureAsync(
        PlayerId playerId,
        CancellationToken cancellationToken = default, InventoryScope scope = InventoryScope.Main) =>
        players.TryGet(playerId, out var player) && player is not null
        ? CaptureAsync(player, cancellationToken, scope) : ValueTask.FromResult<PlayerInventorySnapshot?>(null);

    private long? Epoch(PlayerSnapshot player) => accounts is null ? 0 : accounts.GetAuthenticationEpoch(player);

    public ValueTask<PlayerInventorySnapshot?> CaptureAsync(PlayerSnapshot player, CancellationToken cancellationToken = default,
        InventoryScope scope = InventoryScope.Main) =>
        Epoch(player) is { } epoch
            ? DispatchAsync("inventory.capture", () => Capture(player, scope, epoch), cancellationToken)
            : ValueTask.FromResult<PlayerInventorySnapshot?>(null);

    public ValueTask<InventoryMutationResult> ReplaceSlotAsync(PlayerInventorySnapshot expected, InventorySlotReplacement replacement,
        CancellationToken cancellationToken = default) => ReplaceSlotsAsync(expected, [replacement], cancellationToken);

    public ValueTask<InventoryMutationResult> RefillAsync(PlayerInventorySnapshot expected, bool all,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (expected.Scope != InventoryScope.Main || expected.SessionId is null ||
            !players.TryGet(expected.PlayerId, out var current) || current is null ||
            current.SessionId != expected.SessionId || current.WorldId != expected.WorldId)
            return ValueTask.FromResult(IdentityChanged());
        return DispatchAsync("inventory.refill",
            () => ReplaceSlots(current, expected.Revision, [], cancellationToken, InventoryScope.Main, all),
            cancellationToken,
            new InventoryMutationResult(InventoryMutationStatus.DispatcherUnavailable, ErrorCode: "inventory.dispatcher_unavailable"),
            new InventoryMutationResult(InventoryMutationStatus.Cancelled, ErrorCode: "inventory.cancelled"));
    }

    public ValueTask<InventoryMutationResult> ReplaceSlotsAsync(PlayerInventorySnapshot expected, IReadOnlyList<InventorySlotReplacement> replacements,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(replacements);
        if (expected.SessionId is null || !players.TryGet(expected.PlayerId, out var current) || current is null ||
            current.SessionId != expected.SessionId || current.WorldId != expected.WorldId)
            return ValueTask.FromResult(new InventoryMutationResult(InventoryMutationStatus.RevisionConflict));
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromResult(new InventoryMutationResult(InventoryMutationStatus.Cancelled, ErrorCode: "inventory.cancelled"));

        var changes = CopyReplacements(replacements, out var error, expected.Scope);
        return changes is null
            ? ValueTask.FromResult(new InventoryMutationResult(InventoryMutationStatus.InvalidItem, ErrorCode: error))
            : DispatchReplacements(current, expected.Revision, changes, cancellationToken, expected.Scope);
    }

    // Read plugin-owned data once, before queuing work. Never run its collection code on the game thread later.
    internal static InventorySlotReplacement[]? CopyReplacements(IReadOnlyList<InventorySlotReplacement> replacements, out string? error,
        InventoryScope scope = InventoryScope.Main)
    {
        int capacity = scope switch { InventoryScope.Main => Slots.MainCount, InventoryScope.Character => Slots.Count, _ => 0 };
        int count = replacements.Count;
        error = "inventory.invalid_batch_size";
        if (count < 1 || count > capacity) return null;
        Span<bool> seen = stackalloc bool[capacity];
        seen.Clear();
        var changes = new InventorySlotReplacement[count];
        error = "inventory.invalid_or_duplicate_slot";
        for (int i = 0; i < count; i++)
        {
            var change = replacements[i];
            if ((uint)change.Slot >= (uint)capacity || seen[change.Slot]) return null;
            seen[change.Slot] = true;
            changes[i] = change;
        }
        error = null;
        return changes;
    }

    public ValueTask<InventoryMutationResult> ReplaceSlotAsync(
        PlayerId playerId,
        long expectedRevision,
        InventorySlotReplacement replacement,
        CancellationToken cancellationToken = default) => players.TryGet(playerId, out var player) && player is not null
        ? ReplaceSlotAsync(player, expectedRevision, replacement, cancellationToken)
        : ValueTask.FromResult(new InventoryMutationResult(InventoryMutationStatus.PlayerNotFound, ErrorCode: "player.not_found"));

    public ValueTask<InventoryMutationResult> ReplaceSlotAsync(PlayerSnapshot player, long expectedRevision, InventorySlotReplacement replacement,
        CancellationToken cancellationToken = default) => DispatchReplacements(player, expectedRevision, [replacement], cancellationToken);

    private ValueTask<InventoryMutationResult> DispatchReplacements(PlayerSnapshot player, long expectedRevision,
        InventorySlotReplacement[] replacements, CancellationToken cancellationToken, InventoryScope scope = InventoryScope.Main) =>
        DispatchAsync(
            "inventory.replace-slots",
            () => ReplaceSlots(player, expectedRevision, replacements, cancellationToken, scope),
            cancellationToken,
            new InventoryMutationResult(
                InventoryMutationStatus.DispatcherUnavailable,
                ErrorCode: "inventory.dispatcher_unavailable"),
            new InventoryMutationResult(
                InventoryMutationStatus.Cancelled,
                ErrorCode: "inventory.cancelled"));

    private PlayerInventorySnapshot? Capture(PlayerSnapshot expected, InventoryScope scope = InventoryScope.Main, long? requestedEpoch = null)
    {
        dispatcher.AssertGameThread();
        if (!players.TryGetSessionPlayer(expected, out var player))
        {
            return null;
        }

        if (Epoch(expected) is not { } epoch || requestedEpoch is not null && requestedEpoch != epoch) return null;
        if (characterReady?.Invoke(expected) == false) return null;
        var inventory = ReadSlots(player, scope);
        if (inventory is null) return null;
        long revision = RefreshRevision(expected, player, inventory: inventory, scope: scope, epoch: epoch);
        var snapshot = CreateSnapshot(expected, player, revision, inventory, scope);
        return Epoch(expected) == epoch && characterReady?.Invoke(expected) != false ? snapshot : null;
    }

    private static InventoryMutationResult IdentityChanged() =>
        new(InventoryMutationStatus.RevisionConflict, ErrorCode: "inventory.authentication_changed");

    private static InventoryMutationResult CharacterUnavailable() =>
        new(InventoryMutationStatus.Failed, ErrorCode: "ssc.authenticated_session_not_ready");

    private InventoryMutationResult Conflict(PlayerSnapshot expected, Player player, long revision, Item[] inventory,
        InventoryScope scope, long epoch)
    {
        var current = CreateSnapshot(expected, player, revision, inventory, scope);
        if (characterReady?.Invoke(expected) == false) return CharacterUnavailable();
        return Epoch(expected) == epoch ? new(InventoryMutationStatus.RevisionConflict, current, "inventory.revision_conflict")
            : IdentityChanged();
    }

    private InventoryMutationResult ReplaceSlots(
        PlayerSnapshot expected,
        long expectedRevision,
        InventorySlotReplacement[] replacements,
        CancellationToken cancellationToken, InventoryScope scope, bool? refillAll = null)
    {
        dispatcher.AssertGameThread();
        if (!players.TryGetSessionPlayer(expected, out var player))
        {
            return new InventoryMutationResult(
                InventoryMutationStatus.PlayerNotFound,
                ErrorCode: "player.not_found");
        }

        if (Epoch(expected) is not { } epoch) return IdentityChanged();
        if (characterReady?.Invoke(expected) == false) return CharacterUnavailable();
        var inventory = ReadSlots(player, scope);
        if (inventory is null) return new(InventoryMutationStatus.Failed, ErrorCode: "inventory.invalid_layout");
        long currentRevision = RefreshRevision(expected, player, inventory: inventory, scope: scope, epoch: epoch);
        var states = scope == InventoryScope.Character ? characterRevisions! : revisions;
        // Only a conflict from this exact identity may return a more recent snapshot.
        if (expectedRevision < states[expected.Id.Slot].FirstRevision || expectedRevision > currentRevision)
            return IdentityChanged();
        if (currentRevision != expectedRevision)
            return Conflict(expected, player, currentRevision, inventory, scope, epoch);

        if (refillAll is { } all)
        {
            // The plugin's snapshot is only a concurrency token. Derive both identity and limits from live items.
            if (player.preventAllItemPickups)
                return new(InventoryMutationStatus.InvalidItem, ErrorCode: "inventory.pickup_disabled");
            var changes = new List<InventorySlotReplacement>();
            for (int slot = 0; slot < inventory.Length; slot++)
            {
                if (!all && slot != player.selectedItem) continue;
                var item = inventory[slot];
                if (item.type <= 0 || item.stack <= 0 || item.stack >= item.maxStack || (all && item.IsACoin)) continue;
                if (!players.CanGiveItem(expected.Id, item.type))
                {
                    if (all) continue;
                    return new(InventoryMutationStatus.InvalidItem, ErrorCode: "inventory.item_banned");
                }
                changes.Add(new(slot, item.type, item.maxStack, item.prefix, item.favorited));
            }
            if (changes.Count == 0) return new(InventoryMutationStatus.InvalidItem, ErrorCode: "inventory.no_refill");
            replacements = changes.ToArray();
        }

        // Vanilla ignores SyncEquipment for its own unlocked, client-owned inventory.
        // Deliver only the missing amounts as private pickups, never also edit the server mirror.
        if (refillAll.HasValue && !Game.ServerSideCharacter)
        {
            if (player.dead) return new(InventoryMutationStatus.PlayerNotFound, ErrorCode: "player.dead");
            if (cancellationToken.IsCancellationRequested)
                return new(InventoryMutationStatus.Cancelled, ErrorCode: "inventory.cancelled");
            int free = 0;
            for (int i = 0; i < Game.maxItems && free < replacements.Length; i++)
                if (!Game.item[i].active && Game.timeItemSlotCannotBeReusedFor[i] == 0) free++;
            if (free < replacements.Length) return new(InventoryMutationStatus.Failed, ErrorCode: "item.no_free_slot");
            if (Epoch(expected) != epoch || !players.TryGetSessionPlayer(expected, out var live) || !ReferenceEquals(live, player))
                return IdentityChanged();

            // Consume this revision before the first external side effect. The client will report the pickup later.
            long revision = RefreshRevision(expected, player, committed: true, inventory: inventory, scope: scope, epoch: epoch);
            int sent = 0;
            foreach (var change in replacements)
            {
                var item = inventory[change.Slot];
                var delivery = TerrariaPlayerBoundary.SpawnAndDeliverItem(player, item, item.type, change.Stack - item.stack, item.prefix, null);
                if (!delivery.IsSuccess)
                    return sent == 0 ? new(InventoryMutationStatus.Failed, ErrorCode: delivery.ErrorCode)
                        : new(InventoryMutationStatus.Applied, CreateSnapshot(expected, player, revision, inventory, scope), "inventory.partial_delivery");
                sent++;
            }
            return new(InventoryMutationStatus.Applied, CreateSnapshot(expected, player, revision, inventory, scope));
        }

        // Stage detached items and the entire result first. No callbacks can observe a partially written live inventory.
        var staged = (Item[])inventory.Clone();
        foreach (var change in replacements)
        {
            if (refillAll.HasValue)
            {
                var copy = inventory[change.Slot].Clone();
                copy.stack = change.Stack;
                staged[change.Slot] = copy;
                continue;
            }
            if ((uint)change.Slot >= (uint)staged.Length || !TryPrepareReplacement(change, out var item))
                return new(InventoryMutationStatus.InvalidItem, ErrorCode: "inventory.invalid_item");
            if (item.type != 0 && !players.CanGiveItem(expected.Id, item.type))
                return new(InventoryMutationStatus.InvalidItem, ErrorCode: "restriction.item_give");
            staged[change.Slot] = item;
        }
        if (scope == InventoryScope.Character && !CheckLoadouts(player, inventory, replacements))
            return new(InventoryMutationStatus.InvalidItem, ErrorCode: "inventory.invalid_equipment");
        var snapshot = CreateSnapshot(expected, player, checked(currentRevision + 1), staged, scope);
        if (cancellationToken.IsCancellationRequested)
            return new(InventoryMutationStatus.Cancelled, ErrorCode: "inventory.cancelled");
        if (!players.TryGetSessionPlayer(expected, out var current) || !ReferenceEquals(current, player))
            return new(InventoryMutationStatus.PlayerNotFound, ErrorCode: "player.not_found");
        var latest = ReadSlots(player, scope);
        if (latest is null) return new(InventoryMutationStatus.Failed, ErrorCode: "inventory.invalid_layout");
        if (Epoch(expected) != epoch) return IdentityChanged();
        if (characterReady?.Invoke(expected) == false) return CharacterUnavailable();
        long verified = RefreshRevision(expected, player, inventory: latest, scope: scope, epoch: epoch);
        if (verified != expectedRevision)
            return Conflict(expected, player, verified, latest, scope, epoch);

        void Commit()
        {
            if (scope == InventoryScope.Character)
            {
                foreach (var change in replacements)
                {
                    CharacterSlot(player, change.Slot) = staged[change.Slot];
                    if (change.Slot < Slots.MainCount) revisions[expected.Id.Slot].Invalidated = true;
                }
            }
            else Array.ConstrainedCopy(staged, 0, player.inventory, 0, staged.Length);
        }
        if (accounts is null) Commit();
        else if (!accounts.TryRunWithAuthenticationEpoch(expected, epoch, Commit)) return IdentityChanged();
        RefreshRevision(expected, player, committed: true, inventory: staged, scope: scope, epoch: epoch);
        string? warning = null;
        int recipient = expected.Id.Slot;
        foreach (var change in replacements)
        {
            // Once committed, a network error must not invite a second debit. Continue syncing the remaining slots.
            try
            {
                int packetSlot = ToPacketSlot(change.Slot);
                global::Terraria.NetMessage.SendData(MessageID.SyncEquipment, recipient, -1, null, recipient, packetSlot, change.Prefix);
                if (change.Slot is < Slots.Piggy or >= Slots.Loadout1Armor)
                    global::Terraria.NetMessage.SendData(MessageID.SyncEquipment, -1, recipient, null, recipient, packetSlot, change.Prefix);
            }
            catch (Exception) { warning = "inventory.sync_failed"; }
        }
        return new(InventoryMutationStatus.Applied, snapshot, warning);
    }

    // Game thread only. Shared by live edits and offline SSC validation. Callers bound the slot and reject duplicates.
    internal static bool TryPrepareReplacement(InventorySlotReplacement replacement, out Item item)
    {
        item = new Item();
        if ((uint)replacement.Slot >= Slots.Count) return false;
        if (replacement.ItemType == 0)
        {
            item.TurnToAir();
            return replacement is { Stack: 0, Prefix: 0, Favorited: false };
        }
        if (replacement.ItemType < 0 || replacement.ItemType >= ItemID.Count ||
            replacement.Stack <= 0 || replacement.Prefix >= PrefixID.Count) return false;
        item.SetDefaults(replacement.ItemType);
        if (item.type != replacement.ItemType || replacement.Stack > item.maxStack ||
            replacement.Prefix != 0 && (!item.CanRollPrefix(replacement.Prefix) || !item.Prefix(replacement.Prefix)) ||
            item.prefix != replacement.Prefix) return false;
        if (replacement.Slot is >= Game.InventoryCoinSlotsStart and < Game.InventoryAmmoSlotsStart && !item.IsACoin ||
            replacement.Slot is >= Game.InventoryAmmoSlotsStart and < Game.InventorySlotsTotal && !item.FitsAmmoSlot()) return false;
        if (replacement.Slot >= Slots.Armor && !FitsCharacterSlot(replacement.Slot, item)) return false;
        item.stack = replacement.Stack;
        item.favorited = replacement.Favorited;
        return true;
    }

    private static PlayerInventorySnapshot CreateSnapshot(PlayerSnapshot expected, Player player, long revision, Item[] inventory, InventoryScope scope)
    {
        var items = new InventoryItemSnapshot[inventory.Length];
        for (int i = 0; i < inventory.Length; i++)
        {
            var item = inventory[i];
            items[i] = IsActiveLoadoutSlot(i, player.CurrentLoadoutIndex)
                ? new(i, 0, 0, 0, false, string.Empty)
                : new(i, item.type, item.stack, item.prefix, item.favorited, item.Name);
        }
        return new(expected.Id, player.name, revision, Array.AsReadOnly(items), DateTimeOffset.UtcNow)
        {
            SessionId = expected.SessionId, WorldId = expected.WorldId, IsServerAuthoritative = Game.ServerSideCharacter,
            Scope = scope, CurrentLoadoutIndex = scope == InventoryScope.Character ? player.CurrentLoadoutIndex : null,
            SelectedSlot = (uint)player.selectedItem < (uint)player.inventory.Length ? player.selectedItem : null
        };
    }

    private long RefreshRevision(PlayerSnapshot expected, Player player, bool committed = false, Item[]? inventory = null,
        InventoryScope scope = InventoryScope.Main, long? epoch = null)
    {
        // Compare the complete editable state. A 32-bit hash collision must not authorize an exchange.
        inventory ??= player.inventory;
        bool full = scope == InventoryScope.Character;
        var states = full ? (characterRevisions ??= new InventoryRevision[Game.maxPlayers]) : revisions;
        ref var state = ref states[expected.Id.Slot];
        if (committed && !full && characterRevisions is not null) characterRevisions[expected.Id.Slot].Invalidated = true;
        long currentEpoch = epoch ?? Epoch(expected) ?? -1;
        bool identityChanged = state.Session != expected.SessionId || state.AuthenticationEpoch != currentEpoch;
        // Main supports operations on the selected stack. Character edits address explicit slots.
        bool changed = committed || state.Invalidated || identityChanged || (!full && state.Selection != player.selectedItem) ||
            state.Authoritative != Game.ServerSideCharacter || state.Items?.Length != inventory.Length ||
            full && (state.Loadout != player.CurrentLoadoutIndex || state.ExtraAccessory != player.extraAccessory);
        if (state.Items is null || state.Items.Length != inventory.Length)
            state.Items = new InventorySlotReplacement[inventory.Length];
        for (int i = 0; i < inventory.Length; i++)
        {
            var item = inventory[i];
            var value = new InventorySlotReplacement(i, item.type, item.stack, item.prefix, item.favorited);
            if (state.Items[i] == value) continue;
            state.Items[i] = value;
            changed = true;
        }
        state.Session = expected.SessionId;
        state.AuthenticationEpoch = currentEpoch;
        state.Selection = player.selectedItem;
        state.Authoritative = Game.ServerSideCharacter;
        state.Invalidated = false;
        if (full)
        {
            state.Loadout = player.CurrentLoadoutIndex;
            state.ExtraAccessory = player.extraAccessory;
        }
        // Give every player slot and inventory scope a disjoint range of 48-bit counters.
        if (state.Number == 0) state.Number = (expected.Id.Slot * 2L + (full ? 1 : 0)) << 48;
        if (changed) state.Number++;
        if (identityChanged) state.FirstRevision = state.Number;
        return state.Number;
    }

    private ValueTask<T> DispatchAsync<T>(
        string operation,
        Func<T> action,
        CancellationToken cancellationToken,
        T? unavailable = default,
        T? cancelled = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(cancelled!);
        }

        if (!dispatcher.IsGameThreadKnown)
        {
            return ValueTask.FromResult(unavailable!);
        }

        if (dispatcher.IsGameThread)
        {
            return ValueTask.FromResult(action());
        }

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Retirement can finish while this work is still queued. Once dequeued, only the game
        // thread decides the outcome, so cancellation cannot conceal an applied exchange.
        var registration = cancellationToken.UnsafeRegister(_ => completion.TrySetResult(cancelled!), null);
        if (!dispatcher.TryPost(
                operation,
                () =>
                {
                    registration.Unregister();
                    if (completion.Task.IsCompleted) return;
                    try { completion.TrySetResult(cancellationToken.IsCancellationRequested ? cancelled! : action()); }
                    catch (Exception ex) { completion.TrySetException(ex); }
                }))
        {
            registration.Unregister();
            return ValueTask.FromResult(unavailable!);
        }

        return new ValueTask<T>(completion.Task);
    }
}
