using Vega.Contracts.Worlds;

namespace Vega.Contracts.Players;

/// <summary>Selects the inventory covered by a snapshot and its revision.</summary>
public enum InventoryScope
{
    /// <summary>Backpack, hotbar, coins, ammunition and the cursor item.</summary>
    Main,
    /// <summary>All item slots, including equipment, personal banks, trash and the three loadout buffers.</summary>
    Character
}

/// <summary>Logical offsets for <see cref="InventoryScope.Character"/>. These are not network packet indices.
/// Active equipment resides in Armor and Dye. The buffer of the current loadout must remain empty.</summary>
public static class CharacterInventorySlots
{
    /// <summary>Start of the main inventory, including the hotbar.</summary>
    public const int Inventory = 0;
    /// <summary>Slot count for <see cref="InventoryScope.Main"/>, including the cursor item.</summary>
    public const int MainCount = 59;
    /// <summary>Equipped armor and accessories, followed by their vanity slots.</summary>
    public const int Armor = MainCount;
    /// <summary>Equipped armor and accessory dyes.</summary>
    public const int Dye = 79;
    /// <summary>Pet, light pet, minecart, mount and grappling hook.</summary>
    public const int MiscEquips = 89;
    /// <summary>Dyes for miscellaneous equipment.</summary>
    public const int MiscDyes = 94;
    /// <summary>First private piggy bank slot.</summary>
    public const int Piggy = 99;
    /// <summary>First private safe slot.</summary>
    public const int Safe = 139;
    /// <summary>Private trash slot.</summary>
    public const int Trash = 179;
    /// <summary>First private Defender's Forge slot.</summary>
    public const int Forge = 180;
    /// <summary>First private Void Vault slot.</summary>
    public const int VoidVault = 220;
    /// <summary>Armor and accessory buffer for loadout index 0.</summary>
    public const int Loadout1Armor = 260;
    /// <summary>Dye buffer for loadout index 0.</summary>
    public const int Loadout1Dye = 280;
    /// <summary>Armor and accessory buffer for loadout index 1.</summary>
    public const int Loadout2Armor = 290;
    /// <summary>Dye buffer for loadout index 1.</summary>
    public const int Loadout2Dye = 310;
    /// <summary>Armor and accessory buffer for loadout index 2.</summary>
    public const int Loadout3Armor = 320;
    /// <summary>Dye buffer for loadout index 2.</summary>
    public const int Loadout3Dye = 340;
    /// <summary>Total slot count for <see cref="InventoryScope.Character"/>.</summary>
    public const int Count = 350;
}

public readonly record struct InventoryItemSnapshot(
    int Slot,
    int ItemType,
    int Stack,
    byte Prefix,
    bool Favorited,
    string Name);

public sealed record PlayerInventorySnapshot(
    PlayerId PlayerId,
    string PlayerName,
    long Revision,
    IReadOnlyList<InventoryItemSnapshot> Items,
    DateTimeOffset CapturedAt)
{
    public PlayerSessionId? SessionId { get; init; }
    public WorldId WorldId { get; init; } = WorldId.Primary;
    /// <summary>Defines both the slot layout and the revision checked on write.</summary>
    public InventoryScope Scope { get; init; }
    /// <summary>Active equipment loadout (0–2) for a full character snapshot, otherwise null.</summary>
    public int? CurrentLoadoutIndex { get; init; }
    /// <summary>Current held inventory slot, or null when unavailable. Only Main revisions track selection.
    /// A Character edit always targets explicit slots.</summary>
    public int? SelectedSlot { get; init; }
    /// <summary>True if native server-side characters control this live inventory. A client-owned character
    /// can overwrite server edits. This flag does not indicate a completed persistence checkpoint.</summary>
    public bool IsServerAuthoritative { get; init; }
}

/// <summary>One complete inventory slot value. Use (slot, 0, 0) to clear a slot.</summary>
public readonly record struct InventorySlotReplacement(
    int Slot,
    int ItemType,
    int Stack,
    byte Prefix = 0,
    bool Favorited = false);

public enum InventoryMutationStatus
{
    Applied,
    PlayerNotFound,
    RevisionConflict,
    InvalidItem,
    DispatcherUnavailable,
    Cancelled,
    Failed
}

public readonly record struct InventoryMutationResult(
    InventoryMutationStatus Status,
    PlayerInventorySnapshot? Snapshot = null,
    string? ErrorCode = null)
{
    public bool IsSuccess => Status == InventoryMutationStatus.Applied;
}

/// <summary>Private SSC view. Disposal discards client input and restores the viewer's own slots.
/// No edit is applied to either character by this handle.</summary>
public interface IInventoryPreview : IDisposable
{
    /// <summary>True while there are pending client changes or an item on the cursor.</summary>
    bool HasChanges { get; }

    /// <summary>Returns a detached delta against the original inventory, or null after retirement.
    /// Set finish to close the view atomically with reading the delta. A busy cursor keeps the view
    /// open. Recheck permissions and use a revision-checked replacement to commit valid changes.</summary>
    InventoryPreviewEdits? ReadChanges(bool finish = false);
}

/// <summary>Untrusted client edits in the original character slot layout. Never apply a partial drag.</summary>
public sealed record InventoryPreviewEdits(IReadOnlyList<InventorySlotReplacement> Changes, bool CursorOccupied);

public interface IPlayerInventoryService
{
    /// <summary>Project a complete character's slots privately for one SSC session.</summary>
    ValueTask<IInventoryPreview?> PreviewInventoryAsync(PlayerSnapshot viewer, IReadOnlyList<InventoryItemSnapshot> items,
        int currentLoadout, bool editable, CancellationToken activation, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IInventoryPreview?>(null);

    /// <summary>Fills the selected stack or eligible non-coin stacks against the observed main inventory.</summary>
    ValueTask<InventoryMutationResult> RefillAsync(PlayerInventorySnapshot expected, bool all,
        CancellationToken cancellationToken = default);

    ValueTask<PlayerInventorySnapshot?> CaptureAsync(
        PlayerId playerId,
        CancellationToken cancellationToken = default, InventoryScope scope = InventoryScope.Main);

    ValueTask<PlayerInventorySnapshot?> CaptureAsync(PlayerSnapshot player, CancellationToken cancellationToken = default,
        InventoryScope scope = InventoryScope.Main) => CaptureAsync(player.Id, cancellationToken, scope);

    ValueTask<InventoryMutationResult> ReplaceSlotAsync(
        PlayerId playerId,
        long expectedRevision,
        InventorySlotReplacement replacement,
        CancellationToken cancellationToken = default);

    ValueTask<InventoryMutationResult> ReplaceSlotAsync(PlayerSnapshot player, long expectedRevision, InventorySlotReplacement replacement,
        CancellationToken cancellationToken = default) => ReplaceSlotAsync(player.Id, expectedRevision, replacement, cancellationToken);

    /// <summary>Mutates only the observed inventory in its original world and player session.</summary>
    ValueTask<InventoryMutationResult> ReplaceSlotAsync(PlayerInventorySnapshot expected, InventorySlotReplacement replacement,
        CancellationToken cancellationToken = default) => ReplaceSlotsAsync(expected, [replacement], cancellationToken);

    /// <summary>Validates all distinct slots and commits them together against one original session and revision.</summary>
    ValueTask<InventoryMutationResult> ReplaceSlotsAsync(PlayerInventorySnapshot expected, IReadOnlyList<InventorySlotReplacement> replacements,
        CancellationToken cancellationToken = default);
}

public enum PlayerInspectionExposure
{
    Redacted,
    Sensitive
}

public sealed record PlayerInspectionSnapshot(
    PlayerSnapshot Player,
    PlayerInventorySnapshot Inventory);

public interface IPlayerInspectionService
{
    ValueTask<PlayerInspectionSnapshot?> CaptureAsync(
        PlayerId playerId,
        PlayerInspectionExposure exposure = PlayerInspectionExposure.Redacted,
        CancellationToken cancellationToken = default);

    ValueTask<PlayerInspectionSnapshot?> CaptureAsync(PlayerSnapshot player, PlayerInspectionExposure exposure = PlayerInspectionExposure.Redacted,
        CancellationToken cancellationToken = default) => CaptureAsync(player.Id, exposure, cancellationToken);
}
