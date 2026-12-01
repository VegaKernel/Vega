using Vega.Contracts.Players;
using Vega.Contracts.Worlds;

namespace Vega.PluginSdk;

/// <summary>Result of creating a plugin-owned actor; a failed request has no actor.</summary>
/// <param name="Status">Native creation outcome.</param>
/// <param name="Actor">Activation-bound actor if created.</param>
/// <param name="ErrorCode">Optional reason for failure.</param>
public sealed record PluginNpcActorResult(NpcOperationStatus Status, IPluginNpcActor? Actor = null, string? ErrorCode = null);

/// <summary>A plugin-owned NPC with exact actor identity and session-bound player interactions.</summary>
public interface IPluginNpcActor : IDisposable
{
    /// <summary>Stable actor identity, independent of native slot reuse.</summary>
    NpcActorId Id { get; }
    /// <summary>Whether the actor or its owning activation has retired.</summary>
    bool IsRetired { get; }
    /// <summary>Reads the current detached actor state. Null if the actor is gone.</summary>
    ValueTask<NpcActorSnapshot?> CaptureAsync(CancellationToken cancellationToken = default);
    /// <summary>Renames this actor.</summary>
    ValueTask<bool> RenameAsync(string name, CancellationToken cancellationToken = default);
    /// <summary>Moves this actor immediately.</summary>
    ValueTask<bool> TeleportAsync(PlayerPosition position, CancellationToken cancellationToken = default);
    /// <summary>Sets the authoritative movement or behavior intent.</summary>
    ValueTask<bool> SetIntentAsync(NpcActorIntent intent, CancellationToken cancellationToken = default);
    /// <summary>Walks towards a world pixel position using native movement and collision.</summary>
    ValueTask<bool> MoveToAsync(PlayerPosition position, CancellationToken cancellationToken = default) =>
        SetIntentAsync(new(NpcActorIntentKind.MoveTo, position), cancellationToken);
    /// <summary>Stops intentional movement while preserving native gravity.</summary>
    ValueTask<bool> StopAsync(CancellationToken cancellationToken = default) =>
        SetIntentAsync(new(NpcActorIntentKind.Stop), cancellationToken);
    /// <summary>Follows the exact observed player session.</summary>
    ValueTask<bool> FollowAsync(PluginPlayer player, CancellationToken cancellationToken = default) =>
        SetIntentAsync(new(NpcActorIntentKind.FollowPlayer, Follow: player.Snapshot), cancellationToken);
    /// <summary>Replaces the shop catalog; null removes it.</summary>
    ValueTask<bool> SetShopAsync(NpcShopCatalog? shop, CancellationToken cancellationToken = default);
    /// <summary>Presents a catalog in the player's already open native shop.</summary>
    ValueTask<NpcShopPresentationStatus> PresentShopAsync(PluginPlayer player, CancellationToken cancellationToken = default);
    /// <summary>Commits a revision-checked native inventory purchase.</summary>
    ValueTask<NpcShopPurchaseResult> PurchaseAsync(PluginPlayer player, string offerId, long expectedShopRevision, CancellationToken cancellationToken = default);
    /// <summary>Uses a caller-stable operation ID for a named-wallet purchase.</summary>
    ValueTask<NpcShopPurchaseResult> PurchaseCurrencyAsync(PluginPlayer player, string offerId, long expectedShopRevision,
        Guid operationId, CancellationToken cancellationToken = default);
    /// <summary>Replaces the dialogue graph; null removes it.</summary>
    ValueTask<bool> SetDialogueAsync(NpcDialogueDefinition? dialogue, CancellationToken cancellationToken = default);
    /// <summary>Starts a dialogue for the exact player session.</summary>
    ValueTask<NpcDialogueResult> BeginDialogueAsync(PluginPlayer player, CancellationToken cancellationToken = default);
    /// <summary>Selects a choice only at the observed dialogue revision.</summary>
    ValueTask<NpcDialogueResult> ChooseDialogueAsync(PluginPlayer player, long expectedViewRevision, string choiceId, CancellationToken cancellationToken = default);
    /// <summary>Replaces the quest catalog; null removes it.</summary>
    ValueTask<bool> SetQuestsAsync(NpcQuestCatalog? quests, CancellationToken cancellationToken = default);
    /// <summary>Lists quests available to the exact player session.</summary>
    ValueTask<IReadOnlyList<NpcQuestView>> GetQuestsAsync(PluginPlayer player, CancellationToken cancellationToken = default);
    /// <summary>Accepts a quest at the expected catalog revision.</summary>
    ValueTask<NpcQuestResult> AcceptQuestAsync(PluginPlayer player, string questId, long expectedCatalogRevision, CancellationToken cancellationToken = default);
    /// <summary>Completes a quest at the expected catalog revision.</summary>
    ValueTask<NpcQuestResult> TurnInQuestAsync(PluginPlayer player, string questId, long expectedCatalogRevision, CancellationToken cancellationToken = default);
    /// <summary>Reads the named currency balance.</summary>
    ValueTask<NpcEconomyBalanceResult> GetCurrencyBalanceAsync(PluginPlayer player, string currencyId, CancellationToken cancellationToken = default);
    /// <summary>Credits a named currency with an explicit retry-safe operation ID.</summary>
    ValueTask<NpcEconomyBalanceResult> CreditCurrencyAsync(PluginPlayer player, NpcEconomyPrice amount, Guid operationId,
        CancellationToken cancellationToken = default);
}
