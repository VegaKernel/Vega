using System.Globalization;
using Vega.Contracts.Accounts;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.Sandboxes;
using Vega.Terraria.Players;
using static Vega.Contracts.Localization.VegaText;

namespace Vega.Runtime;

/// <summary>Only detached item slots cross the plugin boundary. SSC owns the rest of the profile.</summary>
internal sealed class OfflineInventoryService(IAccountService accounts, IPlayerDirectory players, IPlayerAccountSessionService sessions,
    ISandboxSscAdmissionStore store, SscAccountAccess access, TerrariaSandboxSscCharacterAdapter characters,
    IOperationsLogger logger) : IOfflineInventoryService
{
    public ValueTask<OfflineInventoryResult> CaptureAsync(AccountId account, CancellationToken token, InventoryScope scope) =>
        new(Task.Run(() => ExecuteAsync(account, scope, null, null, null, token), token));

    public ValueTask<OfflineInventoryResult> ReplaceSlotsAsync(OfflineInventorySnapshot expected,
        IReadOnlyList<InventorySlotReplacement> replacements, string actor, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(replacements);
        token.ThrowIfCancellationRequested();
        var changes = TerrariaPlayerInventoryService.CopyReplacements(replacements, out _, expected.Scope);
        return changes is null
            ? ValueTask.FromResult(new OfflineInventoryResult(OfflineInventoryStatus.InvalidItem))
            : new(Task.Run(() => ExecuteAsync(expected.AccountId, expected.Scope, expected.Revision, changes, actor, token), token));
    }

    private async Task<OfflineInventoryResult> ExecuteAsync(AccountId account, InventoryScope scope, long? revision,
        InventorySlotReplacement[]? changes, string? actor, CancellationToken token)
    {
        if (!Enum.IsDefined(scope)) return new(OfflineInventoryStatus.Rejected);
        if (account.Value == 0 || await accounts.FindByIdAsync(account, token).ConfigureAwait(false) is null)
            return new(OfflineInventoryStatus.NotFound);
        string key = account.Value.ToString(CultureInfo.InvariantCulture);
        SandboxSscStateSnapshot? state;
        using (var handle = access.TryEnterOffline(account))
        {
            if (handle is null || IsOnline(account, key)) return new(OfflineInventoryStatus.AccountBusy);
            state = store.Read(key, WorldId.Primary, SandboxSscMode.Inherit);
        }
        if (state is null) return new(OfflineInventoryStatus.NotFound);
        if (revision.HasValue && state.Revision != revision) return new(OfflineInventoryStatus.RevisionConflict);

        // Never block a restore on a queued game-thread validation. Check both ownership and
        // the persisted revision again at commit, even if the player logged in and out meanwhile.
        OfflineInventorySnapshot snapshot;
        string? payload;
        try
        {
            payload = changes is null ? state.Payload :
                await characters.ReplaceInventoryAsync(state.Payload, changes, token, scope).ConfigureAwait(false);
            if (payload is null) return new(OfflineInventoryStatus.InvalidItem);
            var items = characters.ReadInventory(payload, scope, out var currentLoadoutIndex);
            snapshot = new(account, state.Revision, items) { Scope = scope, CurrentLoadoutIndex = currentLoadoutIndex };
        }
        catch (InvalidDataException) { return new(OfflineInventoryStatus.Rejected); }
        if (changes is null) return new(OfflineInventoryStatus.Success, snapshot);
        return await Task.Run<OfflineInventoryResult>(() =>
        {
            using var handle = access.TryEnterOffline(account);
            if (handle is null || IsOnline(account, key)) return new(OfflineInventoryStatus.AccountBusy);
            token.ThrowIfCancellationRequested();
            var result = store.SaveOffline(key, payload, state.Revision, DateTimeOffset.UtcNow);
            if (result.Status == SandboxSscWriteStatus.Conflict) return new(OfflineInventoryStatus.RevisionConflict);
            if (!result.IsSuccess || result.State is not { } saved)
                return new(result.ErrorCode == "sandbox.ssc.offline_unavailable" ? OfflineInventoryStatus.AccountBusy : OfflineInventoryStatus.Rejected);
            logger.Log(OperationsLogLevel.Information, "character-persistence",
                ServerText($"{actor} changed {changes.Length} offline inventory slots for account {key} at revision {saved.Revision}."));
            return new(OfflineInventoryStatus.Success, snapshot with { Revision = saved.Revision });
        }, token).ConfigureAwait(false);
    }

    private bool IsOnline(AccountId account, string key)
    {
        foreach (var player in players.SnapshotOnlinePlayers())
            if (player.Connection?.TrustedTransferAccountId == key ||
                sessions.TryGetBinding(player, out var binding) && binding.AccountId == account) return true;
        return false;
    }
}
