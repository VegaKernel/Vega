using static Vega.Contracts.Localization.VegaText;
using System.Collections.Frozen;
using Vega.Contracts.Bans;
using Vega.Contracts.Cluster.Events;
using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;
using Vega.Contracts.Players;
using Vega.Contracts.Threading;
using Vega.Contracts.Worlds;
using Vega.PluginSdk;
using Vega.Core.Authorization;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope
{
    private sealed class PluginIdentity(HotModuleRegistrationScope owner, WorldId? worldId, IPlayerDirectory? directory,
        IPlayerAccountSessionService? authentication, IAccountService? accounts, IAuthorizationService? groups,
        IPlayerAuthorizationService? playerPermissions, IGameThreadDispatcher? gameThread, IRoleLeaseService? roleLeases,
        IReadOnlyList<string>? identityAssignmentGroups, SessionBenefitSource? benefits, IBanService? recoveryBans, IOfflineInventoryService? offlineInventory) : IPluginIdentity
    {
        public bool AccountsAvailable => accounts is not null;
        public bool GroupsAvailable => groups is not null;
        public bool AuthenticatedPermissionsAvailable => worldId.HasValue && directory is not null &&
            authentication is not null && playerPermissions is not null;
        public bool AccountChangesAvailable => gameThread is not null && accounts is IAccountChangeSource;
        public bool GroupChangesAvailable => gameThread is not null && groups is IGroupChangeSource;
        public bool TemporaryGroupChangesAvailable => gameThread is not null && roleLeases is IRoleLeaseChangeSource;
        private readonly HashSet<string> assignable = new(identityAssignmentGroups ?? [], StringComparer.OrdinalIgnoreCase);
        public bool GroupAssignmentsAvailable => accounts is not null && groups is not null && assignable.Count != 0;
        public bool SessionBenefitsAvailable => benefits is not null && AuthenticatedPermissionsAvailable;
        public bool TrySetSessionBenefits(PlayerAccountBinding binding, string? template, DateTimeOffset expiresAt = default,
            int chatPriority = 0)
        {
            if (!SessionBenefitsAvailable || !IsActive() || playerPermissions is not PlayerSessionAuthorizationService sessions ||
                !directory!.TryGet(binding.PlayerId, out var player) || player is null || player.WorldId != worldId ||
                player.SessionId != binding.SessionId) return false;
            return authentication!.TryRunWithBinding(binding,
                () => sessions.SetBenefits(binding, benefits!, template, expiresAt, chatPriority), out bool applied) && applied;
        }

        public bool AccountRecoveryAvailable => recoveryBans is not null && accounts is not null && groups is not null;

        public ValueTask<PluginIdentityMutationResult> ResetPasswordAsync(PluginAccountIdentity expected, string password,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(password);
            return RecoverAsync(expected, password, cancellationToken);
        }

        public ValueTask<PluginIdentityMutationResult> ToggleSelfBanAsync(PluginAccountIdentity expected,
            CancellationToken cancellationToken = default) => RecoverAsync(expected, null, cancellationToken);

        private ValueTask<PluginIdentityMutationResult> RecoverAsync(PluginAccountIdentity expected, string? password, CancellationToken cancellationToken)
        {
            Ensure(AccountRecoveryAvailable);
            ArgumentNullException.ThrowIfNull(expected);
            return owner.work.ReadServiceAsync<PluginIdentityMutationResult>(token => new(Task.Run<PluginIdentityMutationResult>(async () =>
            {
                var account = await accounts!.FindByIdAsync(expected.Id, token).ConfigureAwait(false);
                if (account is null || Detach(account) != expected ||
                    !groups!.HasPermission(account.GroupName, "vega.account.changepassword"))
                    return new(false, "account.changed");
                var now = DateTimeOffset.UtcNow;
                if (password is not null)
                {
                    var lease = roleLeases?.FindActive(account.Id, now);
                    var result = await accounts.ChangePasswordAsync(account.Name, password, account.Revision, owner.logSource, token,
                        new AccountGroupCheck(account.Id, now, lease?.Id, lease?.Revision)).ConfigureAwait(false);
                    return new(result.Succeeded, result.Code, result.After is null ? null : Detach(result.After));
                }

                string issuer = $"{owner.logSource}:self:{account.Id.Value}";
                var own = recoveryBans!.SnapshotActive(now).Where(b => b.CreatedBy == issuer &&
                    b.Subject.Kind == GlobalBanSubjectKind.Account &&
                    b.Subject.Value.Equals(account.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (own.Length == 0)
                {
                    bool created = await recoveryBans.CreateAsync(new(GlobalBanId.New(), new(GlobalBanSubjectKind.Account, account.Name),
                        "Account locked by its owner.", issuer, now, null, 1), token).ConfigureAwait(false);
                    return created ? new(true, "account.locked") : new(false, "account.lock-failed");
                }
                foreach (var entry in own)
                    if (!await recoveryBans.RevokeAsync(new(entry.Id, issuer, now, checked(entry.Revision + 1)), token).ConfigureAwait(false))
                        return new(false, "account.unlock-failed");
                return new(true, "account.unlocked");
            }, token)), cancellationToken);
        }

        public bool OfflineInventoryAvailable => offlineInventory is not null;

        public ValueTask<OfflineInventoryResult> CaptureOfflineInventoryAsync(AccountId account, CancellationToken cancellationToken = default,
            InventoryScope scope = InventoryScope.Main)
        {
            Ensure(OfflineInventoryAvailable);
            return owner.work.ReadServiceAsync(token => offlineInventory!.CaptureAsync(account, token, scope), cancellationToken);
        }

        public ValueTask<OfflineInventoryResult> ReplaceOfflineInventorySlotsAsync(OfflineInventorySnapshot expected,
            IReadOnlyList<InventorySlotReplacement> replacements, CancellationToken cancellationToken = default)
        {
            Ensure(OfflineInventoryAvailable);
            return owner.work.ReadServiceAsync(token => offlineInventory!.ReplaceSlotsAsync(expected, replacements, owner.logSource, token), cancellationToken);
        }

        public ValueTask<PluginIdentityMutationResult> AssignGroupAsync(AccountId account, string group, CancellationToken cancellationToken = default)
        {
            Ensure(GroupAssignmentsAvailable);
            return owner.work.ReadServiceAsync<PluginIdentityMutationResult>(token => new(Task.Run<PluginIdentityMutationResult>(async () =>
            {
                var before = await accounts!.FindByIdAsync(account, token).ConfigureAwait(false);
                if (before is null) return new(false, "account.not-found");
                var now = DateTimeOffset.UtcNow;
                var active = roleLeases?.FindActive(account, now);
                if (!assignable.Contains(before.GroupName) || !assignable.Contains(group) ||
                    (active is not null && !assignable.Contains(active.GroupName)))
                    return new(false, "plugin.identity.group-denied");
                var result = await accounts.SetGroupAsync(before.Name, group, before.Revision, owner.logSource, token,
                    new AccountGroupCheck(account, now, active?.Id, active?.Revision)).ConfigureAwait(false);
                return new(result.Succeeded, result.Code, result.After is null ? null : Detach(result.After));
            }, token)), cancellationToken);
        }

        public ValueTask<PluginIdentityMutationResult> GrantTemporaryGroupAsync(AccountId account, string group, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
        {
            Ensure(GroupAssignmentsAvailable && roleLeases is not null);
            return owner.work.ReadServiceAsync<PluginIdentityMutationResult>(token => new(Task.Run<PluginIdentityMutationResult>(async () =>
            {
                var before = await accounts!.FindByIdAsync(account, token).ConfigureAwait(false);
                if (before is null) return new(false, "account.not-found");
                var now = DateTimeOffset.UtcNow;
                var active = roleLeases!.FindActive(account, now);
                if (!assignable.Contains(group)) return new(false, "plugin.identity.group-denied");
                if (!assignable.Contains(before.GroupName)) return new(false, "plugin.identity.group-source-denied");
                if (active is not null && (!assignable.Contains(active.GroupName) || !active.IssuedBy.Equals(owner.logSource, StringComparison.Ordinal)))
                    return new(false, "plugin.identity.group-lease-conflict");
                var result = await roleLeases.GrantConditionalAsync(account, group, now, expiresAt, owner.logSource, before.Revision, active?.Id, active?.Revision, token).ConfigureAwait(false);
                return new(result.Succeeded, result.Code, Detach(before), result.After);
            }, token)), cancellationToken);
        }

        public ValueTask<PluginIdentityMutationResult> RevokeOwnTemporaryGroupAsync(AccountId account, CancellationToken cancellationToken = default)
        {
            Ensure(GroupAssignmentsAvailable && roleLeases is not null);
            return owner.work.ReadServiceAsync<PluginIdentityMutationResult>(token => new(Task.Run<PluginIdentityMutationResult>(async () =>
            {
                var active = roleLeases!.FindActive(account, DateTimeOffset.UtcNow);
                if (active is null) return new(false, "role-lease.not-found");
                if (!assignable.Contains(active.GroupName) || !active.IssuedBy.Equals(owner.logSource, StringComparison.Ordinal)) return new(false, "plugin.identity.group-denied");
                var result = await roleLeases.RevokeAsync(active.Id, active.Revision, owner.logSource, token).ConfigureAwait(false);
                return new(result.Succeeded, result.Code, TemporaryGroup: result.After);
            }, token)), cancellationToken);
        }

        public void OnAccountChanged(Action<PluginAccountChanged> handler)
        {
            Ensure(AccountChangesAvailable);
            var source = (IAccountChangeSource)accounts!;
            Subscribe<AccountChange, PluginAccountChanged>("account-changed", handler,
                callback => source.AccountChanged += callback, callback => source.AccountChanged -= callback,
                change => new(change.Operation, change.Actor, change.Before is null ? null : Detach(change.Before), change.After is null ? null : Detach(change.After)));
        }

        public void OnGroupChanged(Action<PluginGroupChanged> handler)
        {
            Ensure(GroupChangesAvailable);
            var source = (IGroupChangeSource)groups!;
            Subscribe<GroupChange, PluginGroupChanged>("group-changed", handler,
                callback => source.GroupChanged += callback, callback => source.GroupChanged -= callback,
                change => new(change.Operation, change.Actor, change.Before is null ? null : Detach(change.Before), change.After is null ? null : Detach(change.After)));
        }

        public void OnTemporaryGroupChanged(Action<RoleLeaseChange> handler)
        {
            Ensure(TemporaryGroupChangesAvailable);
            var source = (IRoleLeaseChangeSource)roleLeases!;
            Subscribe<RoleLeaseChange, RoleLeaseChange>("temporary-group-changed", handler,
                callback => source.RoleLeaseChanged += callback, callback => source.RoleLeaseChanged -= callback, change => change);
        }

        public ValueTask<RoleLeaseSnapshot?> FindTemporaryGroupAsync(AccountId account, CancellationToken cancellationToken = default)
        {
            Ensure(roleLeases is not null);
            if (account.Value == 0) throw new ArgumentOutOfRangeException(nameof(account));
            return owner.work.ReadServiceAsync<RoleLeaseSnapshot?>(token => new(Task.Run(() => roleLeases!.FindActive(account, DateTimeOffset.UtcNow), token)), cancellationToken);
        }

        private void Subscribe<TInput, TOutput>(string operation, Action<TOutput> handler,
            Action<Action<TInput>> attach, Action<Action<TInput>> detach, Func<TInput, TOutput> project)
        {
            SynchronousCallback.Validate(handler);
            Action<TOutput>? active = handler;
            void Observe(TInput value)
            {
                if (!IsActive()) return;
                // Detach account metadata and group collections before leaving the SQL writer callback.
                TOutput snapshot = project(value);
                gameThread!.TryPost(operation, () =>
                {
                    if (IsActive() && Volatile.Read(ref active) is { } current)
                        owner.executionGuard.TryInvoke(operation, current, snapshot);
                });
            }
            owner.Subscribe(() => attach(Observe), () =>
            {
                Interlocked.Exchange(ref active, null);
                detach(Observe);
            });
        }

        public ValueTask<(IReadOnlyList<string> Names, int Total)> ReadGroupMembersAsync(
            string groupName, int page = 1, int size = 20, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(groupName);
            Ensure(AccountsAvailable);
            return owner.work.ReadServiceAsync<(IReadOnlyList<string>, int)>(token => new(Task.Run(async () =>
                await accounts!.ReadGroupMembersAsync(groupName, page, size, token).ConfigureAwait(false), token)), cancellationToken);
        }

        public ValueTask<PluginAccountIdentity?> FindAccountAsync(string name, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            Ensure(AccountsAvailable);
            // SQLite providers may perform synchronous I/O even through async ADO methods.
            return owner.work.ReadServiceAsync<PluginAccountIdentity?>(token => new(Task.Run(async () =>
            {
                AccountSnapshot? account = await accounts!.FindByNameAsync(name, token).ConfigureAwait(false);
                return account is null ? null : Detach(account);
            }, token)), cancellationToken);
        }

        public ValueTask<PluginAccountIdentity?> FindAccountByIdAsync(AccountId id, CancellationToken cancellationToken = default)
        {
            Ensure(AccountsAvailable);
            if (id.Value == 0) throw new ArgumentOutOfRangeException(nameof(id));
            return owner.work.ReadServiceAsync<PluginAccountIdentity?>(token => new(Task.Run(async () =>
            {
                AccountSnapshot? account = await accounts!.FindByIdAsync(id, token).ConfigureAwait(false);
                return account is null ? null : Detach(account);
            }, token)), cancellationToken);
        }

        public bool TryGetAuthenticatedAccount(PlayerSnapshot player, out PluginAccountIdentity? account)
        {
            account = null;
            if (!TryBinding(player, out PlayerAccountBinding binding) || !authentication!.TryRunWithBinding(binding,
                () => authentication.TryGetAccount(player.Id, out var current) && current?.Id == binding.AccountId
                    ? Detach(current) : null, out PluginAccountIdentity? result) || result is null || !IsActive()) return false;
            account = result;
            return true;
        }

        public ValueTask<IReadOnlyList<GroupSnapshot>> SnapshotGroupsAsync(CancellationToken cancellationToken = default)
        {
            Ensure(GroupsAvailable);
            return owner.work.ReadServiceAsync<IReadOnlyList<GroupSnapshot>>(token => new(Task.Run<IReadOnlyList<GroupSnapshot>>(
                () => Array.AsReadOnly(groups!.SnapshotGroups().Select(Detach).ToArray()), token)), cancellationToken);
        }

        public ValueTask<GroupSnapshot?> FindGroupAsync(string name, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            Ensure(GroupsAvailable);
            return owner.work.ReadServiceAsync<GroupSnapshot?>(token => new(Task.Run(() =>
                groups!.TryGetGroup(name, out var group) && group is not null ? Detach(group) : null, token)), cancellationToken);
        }

        public ValueTask<bool> GroupHasPermissionAsync(string groupName, string permission, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(groupName);
            ArgumentException.ThrowIfNullOrWhiteSpace(permission);
            Ensure(GroupsAvailable);
            return owner.work.ReadServiceAsync<bool>(token => new(Task.Run(() => groups!.HasPermission(groupName, permission), token)), cancellationToken);
        }

        public bool TryHasAuthenticatedPermission(PlayerSnapshot player, string permission, out bool allowed)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(permission);
            allowed = false;
            if (!AuthenticatedPermissionsAvailable || !TryBinding(player, out PlayerAccountBinding binding) ||
                !authentication!.TryRunWithBinding(binding, () => playerPermissions!.HasPermission(player.Id, permission), out bool result) ||
                !IsActive()) return false;
            allowed = result;
            return true;
        }

        private bool TryBinding(PlayerSnapshot player, out PlayerAccountBinding binding)
        {
            ArgumentNullException.ThrowIfNull(player);
            binding = default;
            return IsActive() && worldId.HasValue && player.WorldId == worldId && player.SessionId is { } session &&
                directory is not null && directory.TryGet(player.Id, out var current) && current is not null &&
                current.WorldId == player.WorldId && current.SessionId == session &&
                authentication is not null && authentication.TryGetBinding(current, out binding);
        }

        private bool IsActive() => owner.executionGuard.AcceptsCallbacks && !owner.stopping.IsCancellationRequested;
        private static PluginAccountIdentity Detach(AccountSnapshot account) =>
            new(account.Id, account.Name, account.GroupName) { Revision = account.Revision };
        private static GroupSnapshot Detach(GroupSnapshot group) => group with
        {
            Permissions = group.Permissions.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            DeniedPermissions = group.DeniedPermissions.ToFrozenSet(StringComparer.OrdinalIgnoreCase)
        };
        private static void Ensure(bool available)
        {
            if (!available) throw new NotSupportedException(GetText("Identity query is unavailable in this host."));
        }
    }

    private sealed class PluginWarps(HotModuleRegistrationScope owner, WorldId? worldId, IWorldPublicWarpReader? reader) : IPluginWarps
    {
        public bool IsAvailable => worldId.HasValue && reader is not null;
        public ValueTask<WorldWarpCatalogSnapshot?> SnapshotAsync(CancellationToken cancellationToken = default)
        {
            if (!IsAvailable) throw new NotSupportedException(GetText("Warp queries are unavailable in this host."));
            return owner.work.ReadServiceAsync<WorldWarpCatalogSnapshot?>(async token =>
            {
                WorldWarpCatalogSnapshot? catalog = await reader!.ReadAsync(worldId!.Value, token).ConfigureAwait(false);
                return catalog is not null && catalog.WorldId == worldId && catalog.FileIdentity != Guid.Empty
                    ? catalog with { Warps = Array.AsReadOnly(catalog.Warps.ToArray()) } : null;
            }, cancellationToken);
        }
    }
}
