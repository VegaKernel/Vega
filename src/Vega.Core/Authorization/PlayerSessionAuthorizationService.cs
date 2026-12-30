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

	public bool HasPermission(PlayerId playerId, string permission) => HasPermission(playerId, null, permission);

	public bool HasPermission(PlayerId playerId, PlayerSessionId? expectedSession, string permission)
	{
		if (string.IsNullOrWhiteSpace(permission))
			return false;

		lock (sync)
		{
			ObjectDisposedException.ThrowIf(disposed, this);
			if (!permissions.TryGetValue(playerId, out SessionPermissions? session) ||
				expectedSession is not null && session.SessionId != expectedSession ||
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

			string? effectiveGroup = GetEffectiveGroup(session, out var rules);
			if (effectiveGroup is null) return false;
			if (permission.StartsWith("vega.group.", StringComparison.OrdinalIgnoreCase))
				return IsGroupMarker(permission, effectiveGroup, rules!) || rules!.HasPermission(effectiveGroup, permission);
			if (session.Benefits is null || rules is not IPlayerPermissionSnapshot snapshot)
				return rules!.HasPermission(effectiveGroup, permission);
			return snapshot.Decide(effectiveGroup, permission) ??
				session.Benefits.Grants(snapshot, effectiveGroup, permission, timeProvider.GetUtcNow());
		}
	}

	public string? GetEffectiveGroupName(PlayerId playerId) => GetEffectiveGroupName(playerId, null);

	public string? GetEffectiveGroupName(PlayerId playerId, PlayerSessionId? expectedSession)
	{
		lock (sync)
			return !disposed && permissions.TryGetValue(playerId, out var session) &&
				(expectedSession is null || session.SessionId == expectedSession) ? GetEffectiveGroup(session, out _) : null;
	}

	public string? GetAssignedGroupName(PlayerId playerId, PlayerSessionId sessionId)
	{
		lock (sync)
			return !disposed && permissions.TryGetValue(playerId, out var session) && session.SessionId == sessionId
				? GetEffectiveGroup(session, out _, allowElevation: false) : null;
	}

	public bool IsAwaitingRefresh(PlayerId playerId, PlayerSessionId sessionId)
	{
		lock (sync)
			return !disposed && permissions.TryGetValue(playerId, out var session) && session.SessionId == sessionId &&
				session.Authorization is IPlayerPermissionSnapshotSource { PlayerPermissionSnapshot.Available: false };
	}

	/// <summary>Chat presentation may outlive permission expiry briefly, without carrying any grants.</summary>
	public GroupSnapshot? GetChatGroup(PlayerId playerId, PlayerSessionId sessionId)
	{
		lock (sync)
		{
			if (disposed || !permissions.TryGetValue(playerId, out SessionPermissions? session) ||
				session.SessionId != sessionId || session.Authorization is null || session.GroupName is null) return null;
			string? effectiveGroup = GetEffectiveGroup(session, out var rules);
			if (rules is IPlayerPermissionSnapshot { Available: false } && session.Authorization is IPlayerPermissionSnapshotSource source)
				return source.RecentChatGroup(session.AccountId, session.GroupName, session.RoleLeases is not null, timeProvider.GetUtcNow());
			if (effectiveGroup is null || !rules!.TryGetGroup(effectiveGroup, out var group) || group is null) return null;
			if (rules is not IPlayerPermissionSnapshot snapshot || session.AccountId is not { } account) return group;
			var now = timeProvider.GetUtcNow();
			if (session.RoleLeases is not null && snapshot.TryFindLease(account, now, out var active) && active is not null)
				return group with { PresentationPriority = 20 };
			return session.Benefits?.ChatGroup(snapshot, group, now) ?? group;
		}
	}

	private string? GetEffectiveGroup(SessionPermissions session, out IGroupPermissionReader? rules, bool allowElevation = true)
	{
		var now = timeProvider.GetUtcNow();
		var snapshot = (session.Authorization as IPlayerPermissionSnapshotSource)?.PlayerPermissionSnapshot;
		rules = (IGroupPermissionReader?)snapshot ?? session.Authorization;
		if (session.GroupName is null || snapshot is { Available: false }) return null;
		string? group;
		if (snapshot is not null)
			group = snapshot.ResolveGroup(session.AccountId, session.GroupName, session.RoleLeases is not null, now);
		else
		{
			RoleLeaseSnapshot? lease = null;
			if (session.AccountId is { } account && session.RoleLeases is not null &&
				!session.RoleLeases.TryFindActiveForPermission(account, now, out lease)) return null;
			group = lease?.GroupName ?? session.GroupName;
		}
		if (!allowElevation || session.ElevatedUntil is not { } until) return group;
		if (until > now && group is not null && rules!.HasPermission(group, "vega.su")) return "superadmin";
		session.ElevatedUntil = null;
		return group;
	}

	internal bool? ToggleElevation(PlayerId id, PlayerSessionId sessionId)
	{
		lock (sync)
		{
			if (disposed || !permissions.TryGetValue(id, out var session) || session.SessionId != sessionId ||
				session.AccountId is null || !HasPermission(id, "vega.su")) return null;
			bool enable = session.ElevatedUntil is null;
			session.ElevatedUntil = enable ? timeProvider.GetUtcNow().AddMinutes(10) : null;
			return enable;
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

	internal bool SetBenefits(PlayerAccountBinding binding, SessionBenefitSource source, string? template,
		DateTimeOffset expiresAt, int priority)
	{
		lock (sync)
		{
			if (disposed || !source.Active() || !permissions.TryGetValue(binding.PlayerId, out var session) ||
				session.SessionId != binding.SessionId || session.AccountId != binding.AccountId) return false;
			if (template is null)
			{
				session.RemoveBenefits(source);
				return true;
			}
			var now = timeProvider.GetUtcNow();
			if (expiresAt <= now || priority < 0 || !source.Groups.Contains(template) ||
				session.Authorization is not IPlayerPermissionSnapshotSource { PlayerPermissionSnapshot: { Available: true } snapshot } ||
				snapshot.ResolveGroup(binding.AccountId, session.GroupName!, false, now) is not { } group ||
				!source.Groups.Contains(group) || !snapshot.TryGetGroup(template, out _)) return false;
			session.Benefits ??= new(binding.AccountId);
			session.Benefits.Set(source, template, expiresAt, priority);
			return true;
		}
	}

	internal void RemoveBenefits(SessionBenefitSource source)
	{
		lock (sync)
			foreach (var session in permissions.Values)
				session.RemoveBenefits(source);
	}

	public void ReplaceAccountGroup(
		PlayerId playerId,
		string groupName,
		IAuthorizationService authorization,
		AccountId? accountId = null,
		IRoleLeaseService? roleLeases = null,
		PlayerSessionId? sessionId = null)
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
				roleLeases,
				sessionId);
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
			if (!disposed && permissions.TryGetValue(closed.PlayerId, out var current) &&
				(current.SessionId is null || current.SessionId == closed.SessionId))
				permissions.Remove(closed.PlayerId);
		}
	}

	private static bool IsGroupMarker(
		string permission,
		string groupName,
		IGroupPermissionReader authorization)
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
		IRoleLeaseService? RoleLeases,
		PlayerSessionId? SessionId = null)
	{
		public DateTimeOffset? ElevatedUntil { get; set; }
		public SessionBenefits? Benefits { get; set; }

		public void RemoveBenefits(SessionBenefitSource source)
		{
			if (Benefits?.Remove(source) == true) Benefits = null;
		}
	}
}
