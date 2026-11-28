using Vega.Contracts.Authorization;
using Vega.Contracts.Accounts;
using Vega.Contracts.Players;

namespace Vega.Core.Authorization;

public sealed class PlayerSessionAuthorizationService :
	IPlayerAuthorizationService,
	IDisposable
{
	private readonly object sync = new();
	private readonly IPlayerSessionLifecycle lifecycle;
	private readonly TimeProvider timeProvider;
	private readonly Dictionary<PlayerId, SessionPermissions> permissions = [];
	private bool disposed;

	public PlayerSessionAuthorizationService(
		IPlayerSessionLifecycle lifecycle,
		TimeProvider? timeProvider = null)
	{
		this.lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
		this.timeProvider = timeProvider ?? TimeProvider.System;
		lifecycle.Closed += OnClosed;
	}

	public bool HasPermission(PlayerId playerId, string permission)
	{
		if (string.IsNullOrWhiteSpace(permission))
			return false;

		lock (sync)
		{
			ObjectDisposedException.ThrowIf(disposed, this);
			if (!permissions.TryGetValue(playerId, out SessionPermissions? session) ||
				session.Denied.Contains(permission) || session.Denied.Contains("*"))
			{
				return false;
			}

			if (session.Granted.Contains(permission) || session.Granted.Contains("*"))
			{
				return true;
			}

			if (session.Authorization is null || session.GroupName is null)
			{
				return false;
			}

			RoleLeaseSnapshot? lease = null;
			if (session.AccountId is { } accountId && session.RoleLeases is not null &&
				!session.RoleLeases.TryFindActiveForPermission(accountId, timeProvider.GetUtcNow(), out lease))
				return false;
			string effectiveGroup = lease?.GroupName ?? session.GroupName;
			return IsGroupMarker(permission, effectiveGroup, session.Authorization) ||
				session.Authorization.HasPermission(effectiveGroup, permission);
		}
	}

	/// <summary>Presentation of the same current effective group used by permission resolution.</summary>
	public GroupChatPresentation? GetChatPresentation(PlayerId playerId)
	{
		lock (sync)
		{
			if (disposed || !permissions.TryGetValue(playerId, out SessionPermissions? session) ||
				session.Authorization is null || session.GroupName is null) return null;
			RoleLeaseSnapshot? lease = null;
			if (session.AccountId is { } accountId && session.RoleLeases is not null &&
				!session.RoleLeases.TryFindActiveForPermission(accountId, timeProvider.GetUtcNow(), out lease))
				return null;
			string effectiveGroup = lease?.GroupName ?? session.GroupName;
			return session.Authorization.TryGetGroup(effectiveGroup, out GroupSnapshot? group) ? group?.Presentation : null;
		}
	}

	public void Replace(PlayerId playerId, IEnumerable<string> grantedPermissions)
		=> Replace(playerId, grantedPermissions, []);

	public void Replace(
		PlayerId playerId,
		IEnumerable<string> grantedPermissions,
		IEnumerable<string> deniedPermissions)
	{
		ArgumentNullException.ThrowIfNull(grantedPermissions);
		ArgumentNullException.ThrowIfNull(deniedPermissions);
		var granted = new HashSet<string>(
			grantedPermissions.Where(static permission => !string.IsNullOrWhiteSpace(permission)),
			StringComparer.OrdinalIgnoreCase);
		var denied = new HashSet<string>(
			deniedPermissions.Where(static permission => !string.IsNullOrWhiteSpace(permission)),
			StringComparer.OrdinalIgnoreCase);

		lock (sync)
		{
			ObjectDisposedException.ThrowIf(disposed, this);
			if (granted.Count == 0 && denied.Count == 0)
				permissions.Remove(playerId);
			else
				permissions[playerId] = new SessionPermissions(granted, denied, null, null, null, null);
		}
	}

	public void ReplaceAccountGroup(
		PlayerId playerId,
		string groupName,
		IAuthorizationService authorization,
		AccountId? accountId = null,
		IRoleLeaseService? roleLeases = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(groupName);
		ArgumentNullException.ThrowIfNull(authorization);
		lock (sync)
		{
			ObjectDisposedException.ThrowIf(disposed, this);
			permissions[playerId] = new SessionPermissions(
				new HashSet<string>(StringComparer.OrdinalIgnoreCase),
				new HashSet<string>(StringComparer.OrdinalIgnoreCase),
				groupName,
				authorization,
				accountId,
				roleLeases);
		}
	}

	public void Dispose()
	{
		lock (sync)
		{
			if (disposed) return;
			disposed = true;
			lifecycle.Closed -= OnClosed;
			permissions.Clear();
		}
	}

	private void OnClosed(PlayerSessionClosed closed)
	{
		lock (sync)
		{
			if (!disposed) permissions.Remove(closed.PlayerId);
		}
	}

	private static bool IsGroupMarker(
		string permission,
		string groupName,
		IAuthorizationService authorization)
	{
		const string prefix = "vega.group.";
		if (!permission.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}

		string sought = permission[prefix.Length..];
		var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		string? current = groupName;
		while (current is not null && visited.Add(current) && authorization.TryGetGroup(current, out GroupSnapshot? group) && group is not null)
		{
			if (current.Equals(sought, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}

			current = group.ParentName;
		}

		return false;
	}

	private sealed record SessionPermissions(
		HashSet<string> Granted,
		HashSet<string> Denied,
		string? GroupName,
		IAuthorizationService? Authorization,
		AccountId? AccountId,
		IRoleLeaseService? RoleLeases);
}
