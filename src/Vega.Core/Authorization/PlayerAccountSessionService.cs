using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;
using Vega.Contracts.Bans;
using Vega.Contracts.Localization;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Contracts.Runtime;
using System.Net;
using Vega.Contracts.Networking;

namespace Vega.Core.Authorization;

public sealed class PlayerAccountSessionService : IPlayerAccountSessionService, IAuthenticationPolicyEvents, IRuntimeStartupParticipant, IDisposable
{
    private readonly object sync = new();
    private readonly IAccountService accounts;
    private readonly IAuthorizationService authorization;
    private readonly PlayerSessionAuthorizationService playerAuthorization;
    private readonly IPlayerCultureService cultures;
    private readonly IPlayerSessionLifecycle lifecycle;
    private readonly IBanService? bans;
    private readonly IRoleLeaseService? roleLeases;
    private readonly Dictionary<PlayerId, AccountSnapshot> authenticated = [];
    private readonly Dictionary<PlayerId, Guid> authenticationIds = [];
    private readonly Dictionary<PlayerId, SessionStamp> sessionStamps = [];
    private readonly AuthenticationOptions options;
    private readonly LoginAttemptLimiter loginAttempts;
    private readonly bool uuidLoginEnabled;
    internal sealed record RequiredPolicy(Func<PlayerAuthenticationAttempt, AuthenticationPolicyDecision> Evaluate, Func<bool> IsActive);
    private RequiredPolicy? requiredPolicy;
    private bool disposed;

    internal bool RequiresPolicy(string plugin) =>
        string.Equals(options.RequiredPolicyPlugin, plugin, StringComparison.OrdinalIgnoreCase);

    internal void AttachPolicy(RequiredPolicy policy)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (requiredPolicy is not null) throw new InvalidOperationException("Only one required login callback can be registered.");
            requiredPolicy = policy;
        }
    }

    internal void DetachPolicy(RequiredPolicy policy)
    {
        lock (sync)
            if (ReferenceEquals(requiredPolicy, policy)) requiredPolicy = null;
    }

    private bool PolicyAvailable(RequiredPolicy? captured) =>
        options.RequiredPolicyPlugin is null ||
        captured is not null && ReferenceEquals(Volatile.Read(ref requiredPolicy), captured) && captured.IsActive();

    public event Action<PlayerAccountBinding>? BindingClosing;
    public event Action<PlayerAccountBinding>? BindingEstablished;
    public event Func<PlayerAuthenticationAttempt, AuthenticationPolicyDecision>? BeforeAuthentication;
    public event Action<PlayerAuthenticationEnded>? AuthenticationEnded;
    public event Action<PlayerAccountBinding>? BindingEnded;

    public PlayerAccountSessionService(
        IAccountService accounts,
        IAuthorizationService authorization,
        PlayerSessionAuthorizationService playerAuthorization,
        IPlayerCultureService cultures,
        IPlayerSessionLifecycle lifecycle,
        IBanService? bans = null,
        IRoleLeaseService? roleLeases = null,
        bool uuidLoginEnabled = true,
        AuthenticationOptions? options = null, TimeProvider? clock = null)
    {
        this.uuidLoginEnabled = uuidLoginEnabled;
        this.accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        this.authorization = authorization ?? throw new ArgumentNullException(nameof(authorization));
        this.playerAuthorization = playerAuthorization ?? throw new ArgumentNullException(nameof(playerAuthorization));
        this.cultures = cultures ?? throw new ArgumentNullException(nameof(cultures));
        this.lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        this.options = options ?? new();
        loginAttempts = new(this.options, clock ?? TimeProvider.System);
        this.bans = bans;
        this.roleLeases = roleLeases;
        lifecycle.Closed += OnClosed;
        lifecycle.Opened += OnOpened;
        if (uuidLoginEnabled && lifecycle is IPlayerSessionEnteredWorld entry) entry.EnteredWorld += OnEnteredWorld;
        if (accounts is IAccountChangeSource changes) changes.AccountChanged += OnAccountChanged;
        if (accounts is IOnlineAccountRefreshSource refresh) refresh.OnlineAccountsRequested += SnapshotAuthenticated;
    }

    public bool TryGetAccount(PlayerId playerId, out AccountSnapshot? account)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return authenticated.TryGetValue(playerId, out account);
        }
    }

    string IRuntimeStartupParticipant.Name => "authentication";

    ValueTask IRuntimeStartupParticipant.InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options.ValidateGroups(authorization);
        return ValueTask.CompletedTask;
    }

    public bool AwaitingTelegramConfirmation(PlayerSnapshot player)
    {
        lock (sync)
            return CurrentEpoch(player) is not null &&
                sessionStamps[player.Id].TelegramConfirmation is { CanBeCanceled: true, IsCancellationRequested: false };
    }

    public long? GetAuthenticationEpoch(PlayerSnapshot player)
    {
        lock (sync) return CurrentEpoch(player);
    }

    private long? CurrentEpoch(PlayerSnapshot player) =>
        !disposed && player.SessionId is { } session && sessionStamps.TryGetValue(player.Id, out var stamp) &&
        stamp.Id == session ? stamp.AuthenticationEpoch : null;

    public bool TryRunWithAuthenticationEpoch(PlayerSnapshot player, long epoch, Action operation)
    {
        lock (sync)
        {
            if (CurrentEpoch(player) != epoch) return false;
            operation();
            return true;
        }
    }

    public bool TryGetBinding(PlayerSnapshot player, out PlayerAccountBinding binding)
    {
        lock (sync)
        {
            binding = default;
            if (disposed || player.SessionId is not PlayerSessionId sessionId ||
                sessionStamps.GetValueOrDefault(player.Id)?.Id != sessionId ||
                !authenticated.TryGetValue(player.Id, out var account) ||
                !authenticationIds.TryGetValue(player.Id, out var authenticationId)) return false;
            binding = new(player.Id, sessionId, account.Id, authenticationId);
            return true;
        }
    }

    public bool TryRunWithBinding<T>(PlayerAccountBinding binding, Func<T> operation, out T result)
    {
        lock (sync)
        {
            result = default!;
            if (disposed || sessionStamps.GetValueOrDefault(binding.PlayerId)?.Id != binding.SessionId ||
                !authenticated.TryGetValue(binding.PlayerId, out var account) || account.Id != binding.AccountId ||
                authenticationIds.GetValueOrDefault(binding.PlayerId) != binding.AuthenticationId) return false;
            result = operation();
            return true;
        }
    }

    public async ValueTask<bool> EstablishTrustedTransferAsync(
        PlayerId playerId,
        string accountId,
        CancellationToken cancellationToken = default) =>
        (await EstablishTrustedTransferCoreAsync(playerId, null, accountId, cancellationToken).ConfigureAwait(false)).Succeeded;

    public async ValueTask<bool> EstablishTrustedTransferAsync(PlayerSnapshot player, string accountId, CancellationToken cancellationToken = default) =>
        (await EstablishTrustedTransferCoreAsync(player.Id, player.SessionId, accountId, cancellationToken).ConfigureAwait(false)).Succeeded;

    public async ValueTask<PlayerAccountBinding?> EstablishTrustedTransferBindingAsync(PlayerSnapshot player, string accountId, CancellationToken cancellationToken = default)
    {
        if (player.SessionId is not { } sessionId) return null;
        return (await EstablishTrustedTransferCoreAsync(player.Id, sessionId, accountId, cancellationToken).ConfigureAwait(false)).Binding;
    }

    private async ValueTask<PlayerAccountSessionResult> EstablishTrustedTransferCoreAsync(PlayerId playerId, PlayerSessionId? expected, string accountId, CancellationToken cancellationToken)
    {
        if (!int.TryParse(accountId, out int numericId) || numericId == 0)
        {
            return PlayerAccountSessionResult.Failure("account.invalid-transfer-identity");
        }

        SessionStamp stamp;
        long authenticationEpoch;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!sessionStamps.TryGetValue(playerId, out var active) || active.Id is not { } sessionId ||
                expected is { } expectedId && expectedId != sessionId)
                return PlayerAccountSessionResult.Failure("account.session-changed");
            stamp = active;
            if (stamp.TrustedTransferConsumed) return PlayerAccountSessionResult.Failure("account.transfer-consumed");
            stamp.TrustedTransferConsumed = true;
            authenticationEpoch = stamp.AuthenticationEpoch;

            if (authenticated.TryGetValue(playerId, out var current))
            {
                return current.Id.Value == numericId && authenticationIds.TryGetValue(playerId, out Guid authenticationId)
                    ? PlayerAccountSessionResult.Success(current) with { Binding = new(playerId, sessionId, current.Id, authenticationId) }
                    : PlayerAccountSessionResult.Failure("account.already-authenticated");
            }
        }

        AccountSnapshot? account = await accounts.FindByIdAsync(new(numericId), cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            return PlayerAccountSessionResult.Failure("account.not-found");
        }

        return await EstablishAsync(
            playerId,
            account,
            stamp,
            PlayerAuthenticationMethod.TrustedTransfer,
            cancellationToken,
            expectedAuthenticationEpoch: authenticationEpoch, rememberConnection: false).ConfigureAwait(false);
    }

    public async ValueTask<bool> SetCultureAsync(
        PlayerId playerId,
        string? culture,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetAccount(playerId, out AccountSnapshot? account) || account is null)
        {
            return false;
        }

        AccountMutationResult changed = await accounts.SetCultureAsync(
            account.Name,
            culture,
            account.Revision,
            account.Name,
            cancellationToken).ConfigureAwait(false);
        if (!changed.Succeeded || changed.After is null)
        {
            return false;
        }

        lock (sync)
        {
            if (!disposed && ReferenceEquals(authenticated.GetValueOrDefault(playerId), account))
            {
                authenticated[playerId] = changed.After;
            }
        }

        return true;
    }

    public async ValueTask<PlayerAccountSessionResult> RegisterAsync(
        PlayerId playerId,
        string accountName,
        string password,
        CancellationToken cancellationToken = default,
        PlayerSessionId? expectedSession = null)
    {
        if (!TryCaptureSession(playerId, expectedSession, out var stamp)) return PlayerAccountSessionResult.Failure("account.session-changed");
        if (!IsValidAccountName(accountName))
        {
            return PlayerAccountSessionResult.Failure("account.invalid-name");
        }

        if (!IsValidPassword(password))
        {
            return PlayerAccountSessionResult.Failure("account.invalid-password");
        }

        if (TryGetAccount(playerId, out _))
        {
            return PlayerAccountSessionResult.Failure("account.already-authenticated");
        }

        if (!PolicyAvailable(Volatile.Read(ref requiredPolicy)))
            return PlayerAccountSessionResult.Failure("account.authentication-denied");
        AccountMutationResult created = await accounts.CreateAsync(
            accountName,
            password,
            options.RegistrationGroup,
            accountName,
            cancellationToken).ConfigureAwait(false);
        if (!created.Succeeded || created.After is null)
        {
            return PlayerAccountSessionResult.Failure(created.Code);
        }

        return await EstablishAsync(playerId, created.After, stamp, PlayerAuthenticationMethod.Registration, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<PlayerAccountSessionResult> LoginAsync(
        PlayerId playerId,
        string accountName,
        string password,
        CancellationToken cancellationToken = default,
        PlayerSessionId? expectedSession = null)
    {
        if (!TryCaptureSession(playerId, expectedSession, out var stamp)) return PlayerAccountSessionResult.Failure("account.session-changed");
        if (!IsValidAccountName(accountName))
        {
            return PlayerAccountSessionResult.Failure("account.invalid-credentials");
        }

        if (TryGetAccount(playerId, out _))
        {
            return PlayerAccountSessionResult.Failure("account.already-authenticated");
        }

        IPAddress? address = lifecycle is IPlayerDirectory directory && directory.TryGet(playerId, out var player) &&
            player is not null && player.SessionId == stamp?.Id ? ClientAddress(player) : null;
        var key = (address?.MapToIPv6().ToString() ?? "", accountName.Trim().ToLowerInvariant());
        if (!loginAttempts.TryBegin(key)) return PlayerAccountSessionResult.Failure("account.login-throttled");
        AccountSnapshot? account;
        bool invalid = false, verified = false;
        try
        {
            account = await accounts.FindByNameAsync(accountName, cancellationToken).ConfigureAwait(false);
            verified = account is not null && password is { Length: > 0 and <= 1024 } &&
                await accounts.VerifyPasswordAsync(accountName, password, cancellationToken).ConfigureAwait(false);
            if (!verified)
            {
                invalid = true;
                return PlayerAccountSessionResult.Failure("account.invalid-credentials");
            }
        }
        catch (ArgumentException)
        {
            invalid = true;
            return PlayerAccountSessionResult.Failure("account.invalid-credentials");
        }
        finally { loginAttempts.Finish(key, invalid, verified); }

        // EstablishAsync compares the revision obtained before password verification with the committed login.
        return await EstablishAsync(playerId, account!, stamp, PlayerAuthenticationMethod.Password, cancellationToken).ConfigureAwait(false);
    }

    public PlayerAccountSessionResult Logout(PlayerId playerId, PlayerSessionId? expectedSession = null)
    {
        AccountSnapshot? account;
        PlayerAccountBinding? endedBinding = null;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (expectedSession is not null && sessionStamps.GetValueOrDefault(playerId)?.Id != expectedSession)
                return PlayerAccountSessionResult.Failure("account.session-changed");
            if (!authenticated.TryGetValue(playerId, out account))
            {
                return PlayerAccountSessionResult.Failure("account.not-authenticated");
            }
            if (sessionStamps.GetValueOrDefault(playerId) is { } stamp)
            {
                stamp.TrustedTransferConsumed = true;
                stamp.AuthenticationEpoch++;
            }
            if (sessionStamps.GetValueOrDefault(playerId)?.Id is { } sessionId &&
                authenticationIds.TryGetValue(playerId, out var authenticationId))
            {
                var binding = new PlayerAccountBinding(playerId, sessionId, account.Id, authenticationId);
                endedBinding = binding;
                NotifyBinding(BindingClosing, binding, "closing");
            }
            authenticated.Remove(playerId);
            authenticationIds.Remove(playerId);
            RestoreGuest(playerId);
            cultures.ResetSession(CultureSubject(playerId));
        }
        if (endedBinding is { } ended)
        {
            NotifyBinding(BindingEnded, ended, "ended");
            NotifyAuthenticationEnded(ended, PlayerAuthenticationEndReason.Logout);
        }
        return PlayerAccountSessionResult.Success(account);
    }

    public async ValueTask<PlayerAccountSessionResult> ChangePasswordAsync(
        PlayerId playerId,
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default,
        PlayerSessionId? expectedSession = null)
    {
        if (!TryCaptureSession(playerId, expectedSession, out _)) return PlayerAccountSessionResult.Failure("account.session-changed");
        if (!IsValidPassword(newPassword))
        {
            return PlayerAccountSessionResult.Failure("account.invalid-password");
        }

        if (!TryGetAccount(playerId, out AccountSnapshot? account) || account is null)
        {
            return PlayerAccountSessionResult.Failure("account.not-authenticated");
        }

        if (!await accounts.VerifyPasswordAsync(account.Name, currentPassword, cancellationToken)
                .ConfigureAwait(false))
        {
            return PlayerAccountSessionResult.Failure("account.invalid-credentials");
        }

        AccountMutationResult changed = await accounts.ChangePasswordAsync(
            account.Name,
            newPassword,
            account.Revision,
            account.Name,
            cancellationToken).ConfigureAwait(false);
        if (!changed.Succeeded || changed.After is null)
        {
            return PlayerAccountSessionResult.Failure(changed.Code);
        }

        lock (sync)
        {
            if (!disposed && ReferenceEquals(authenticated.GetValueOrDefault(playerId), account))
            {
                authenticated[playerId] = changed.After;
            }
        }

        return PlayerAccountSessionResult.Success(changed.After);
    }

    public void Dispose()
    {
        PlayerId[] players;
        lock (sync)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            requiredPolicy = null;
            lifecycle.Closed -= OnClosed;
            lifecycle.Opened -= OnOpened;
            if (lifecycle is IPlayerSessionEnteredWorld entry) entry.EnteredWorld -= OnEnteredWorld;
            if (accounts is IAccountChangeSource changes) changes.AccountChanged -= OnAccountChanged;
            if (accounts is IOnlineAccountRefreshSource refresh) refresh.OnlineAccountsRequested -= SnapshotAuthenticated;
            players = authenticated.Keys.Union(sessionStamps.Where(pair => pair.Value.Id.HasValue).Select(pair => pair.Key)).ToArray();
            authenticated.Clear();
            authenticationIds.Clear();
        }

        foreach (PlayerId playerId in players)
        {
            playerAuthorization.Replace(playerId, []);
            cultures.RemoveSession(CultureSubject(playerId));
        }
    }

    private async ValueTask<PlayerAccountSessionResult> EstablishAsync(
        PlayerId playerId,
        AccountSnapshot account,
        SessionStamp? stamp,
        PlayerAuthenticationMethod method,
        CancellationToken cancellationToken,
        long? expectedAuthenticationEpoch = null,
        bool rememberConnection = true)
    {
        string? ip = null, uuid = null, characterName = null;
        if (stamp?.Id is { } capturedSessionId && lifecycle is IPlayerDirectory directory && directory.TryGet(playerId, out var player) && player?.SessionId == capturedSessionId)
        {
            characterName = player.Name;
            ip = ClientAddress(player)?.ToString();
            if (player.Connection?.ForwardingProvenance != Vega.Contracts.Networking.ConnectionForwardingProvenance.UntrustedForwardingMetadata)
                uuid = player.Connection?.ClientUuid;
        }
        if (bans is not null && await bans.FindActiveBanAsync(
                new BanIdentity(characterName ?? account.Name, account.Name, uuid, System.Net.IPAddress.TryParse(ip, out var addressForBan) ? addressForBan : null),
                cancellationToken).ConfigureAwait(false) is { } ban)
        {
            return PlayerAccountSessionResult.Failure("account.banned") with { Ban = ban };
        }

        var required = Volatile.Read(ref requiredPolicy);
        var policies = BeforeAuthentication;
        if (!PolicyAvailable(required)) return PlayerAccountSessionResult.Failure("account.authentication-denied");
        if (policies is not null || required is not null)
        {
            bool identified = ip is not null && ClientUuidToken.IsValid(uuid) && !uuid!.Any(char.IsControl);
            bool knownNetwork = identified && method != PlayerAuthenticationMethod.Registration &&
                await accounts.IsKnownIpv4NetworkAsync(account, ip!, uuid!, cancellationToken).ConfigureAwait(false);
            if (stamp?.Id is not { } session) return PlayerAccountSessionResult.Failure("account.session-changed");
            var attempt = new PlayerAuthenticationAttempt(playerId, session, account.Id, account.Name, method)
            {
                GroupName = account.GroupName,
                AccountRevision = account.Revision,
                HasConnectionIdentity = identified,
                MatchesLastConnection = identified && ip == account.LastKnownIp && uuid == account.LastKnownUuid,
                MatchesKnownIpv4Network = knownNetwork
            };
            if (EvaluatePolicies(policies, required, playerId, account, stamp, attempt, ref expectedAuthenticationEpoch) is { } denial)
                return PlayerAccountSessionResult.Failure(denial);
        }
        cancellationToken.ThrowIfCancellationRequested();

        AccountMutationResult seen = await accounts.RecordLoginWithConnectionAsync(
            account.Name,
            DateTimeOffset.UtcNow,
            account.Revision,
            account.Name,
            rememberConnection ? ip : null,
            rememberConnection ? uuid : null,
            cancellationToken).ConfigureAwait(false);
        if (!seen.Succeeded || seen.After is not { } current || current.Id != account.Id)
            return PlayerAccountSessionResult.Failure(seen.Succeeded ? "account.session-changed" : seen.Code);
        PlayerAccountBinding? establishedBinding = null;
        lock (sync)
        {
            // A reload or quarantine during the database operation invalidates the previous approval.
            if (!PolicyAvailable(required)) return PlayerAccountSessionResult.Failure("account.authentication-denied");
            if (BindingConflictLocked(playerId, current, stamp, expectedAuthenticationEpoch) is { } error)
                return PlayerAccountSessionResult.Failure(error);

            authenticated[playerId] = current;
            if (stamp is not null)
            {
                stamp.TelegramConfirmation = default;
                stamp.AuthenticationEpoch++;
            }
            Guid authenticationId = Guid.NewGuid();
            authenticationIds[playerId] = authenticationId;
            if (stamp?.Id is { } sessionId) establishedBinding = new(playerId, sessionId, current.Id, authenticationId);
            playerAuthorization.ReplaceAccountGroup(
                playerId,
                current.GroupName,
                authorization,
                current.Id,
                roleLeases,
                stamp?.Id);
            cultures.ResetSession(CultureSubject(playerId));
            if (current.Culture is not null)
                cultures.TrySetSession(CultureSubject(playerId), current.Culture, out _);
        }

        // Notifications run after releasing the account lock. A queued consumer
        // must revalidate the binding because logout may already have won the race.
        if (establishedBinding is { } binding) NotifyBinding(BindingEstablished, binding, "established");

        return PlayerAccountSessionResult.Success(current) with { Binding = establishedBinding };
    }

    private string? EvaluatePolicies(Func<PlayerAuthenticationAttempt, AuthenticationPolicyDecision>? policies, RequiredPolicy? required,
        PlayerId playerId, AccountSnapshot account, SessionStamp stamp, PlayerAuthenticationAttempt attempt, ref long? epoch)
    {
        lock (sync)
        {
            epoch ??= stamp.AuthenticationEpoch;
            if (BindingConflictLocked(playerId, account, stamp, epoch) is { } error) return error;
        }

        bool Denied(AuthenticationPolicyDecision decision)
        {
            if (decision.Rejected && decision.TelegramConfirmation.CanBeCanceled)
            {
                lock (sync)
                    if (ReferenceEquals(sessionStamps.GetValueOrDefault(playerId), stamp) && !authenticated.ContainsKey(playerId))
                        stamp.TelegramConfirmation = decision.TelegramConfirmation;
            }
            return decision.Rejected;
        }

        // External callbacks never hold the account lock. Check the same tenure again before recording the login.
        foreach (var policy in Delegate.EnumerateInvocationList(policies))
        {
            try { if (Denied(policy(attempt))) return "account.authentication-denied"; }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Authentication policy failed ({0}).", ex.GetType().Name); }
        }
        if (required is not null && (!PolicyAvailable(required) || Denied(required.Evaluate(attempt)) || !PolicyAvailable(required)))
            return "account.authentication-denied";
        lock (sync) return BindingConflictLocked(playerId, account, stamp, epoch);
    }

    private string? BindingConflictLocked(PlayerId playerId, AccountSnapshot account, SessionStamp? stamp, long? epoch)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!ReferenceEquals(sessionStamps.GetValueOrDefault(playerId), stamp)) return "account.session-changed";
        if (epoch.HasValue && stamp?.AuthenticationEpoch != epoch) return "account.authentication-changed";
        if (authenticated.ContainsKey(playerId)) return "account.already-authenticated";
        return authenticated.Any(pair => pair.Value.Name.Equals(account.Name, StringComparison.OrdinalIgnoreCase))
            ? "account.in-use" : null;
    }

    private void OnEnteredWorld(PlayerSnapshot player)
    {
        if (player.SessionId is null || player.Connection is not { } connection ||
            connection.ForwardingProvenance == Vega.Contracts.Networking.ConnectionForwardingProvenance.UntrustedForwardingMetadata ||
            !Vega.Contracts.Networking.ClientUuidToken.IsValid(connection.ClientUuid)) return;
        // The trusted transfer already states whether the player is a guest or
        // an authenticated account. Re-running ordinary UUID login here could
        // silently authenticate a guest who deliberately logged out.
        if (connection.TrustedTransferAccountId is not null) return;
        SessionStamp stamp;
        lock (sync)
        {
            if (disposed || !sessionStamps.TryGetValue(player.Id, out var current) || current.Id != player.SessionId ||
                current.EntryAttempted || current.AuthenticationEpoch != 0 || current.TrustedTransferConsumed) return;
            current.EntryAttempted = true;
            stamp = current;
        }
        // SQLite reads can complete synchronously. Keep them off the simulation thread.
        _ = Task.Run(async () =>
        {
            try { await TryReconnectAsync(player, stamp).ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Reconnect authentication failed ({0}).", ex.GetType().Name); }
        });
    }

    private async ValueTask<AccountSnapshot?> FindKnownAccountAsync(string name, IPAddress? ip, string? uuid, CancellationToken token)
    {
        if (!uuidLoginEnabled || ip is null || !ClientUuidToken.IsValid(uuid)) return null;
        var account = await accounts.FindByNameAsync(name, token).ConfigureAwait(false);
        return account is not null && await accounts.IsKnownConnectionAsync(account, ip.ToString(), uuid!, token).ConfigureAwait(false)
            ? account : null;
    }

    internal async ValueTask<AccountSnapshot?> IdentifyConnectionAsync(string name, ConnectionMetadataSnapshot connection, CancellationToken token)
    {
        if (connection.ForwardingProvenance == ConnectionForwardingProvenance.UntrustedForwardingMetadata) return null;
        return connection.TrustedTransferAccountId is { } transfer
            ? int.TryParse(transfer, out int id) && id != 0
                ? await accounts.FindByIdAsync(new(id), token).ConfigureAwait(false) : null
            : await FindKnownAccountAsync(name, ClientAddress(connection.EffectiveEndpoint), connection.ClientUuid, token).ConfigureAwait(false);
    }

    public async ValueTask<bool> CanUseReservedSlotAsync(string name, ConnectionMetadataSnapshot connection, CancellationToken token)
    {
        var ip = ClientAddress(connection.EffectiveEndpoint);
        var account = await IdentifyConnectionAsync(name, connection, token).ConfigureAwait(false);
        if (account is null || bans is not null && await bans.FindActiveBanAsync(
            new(name, account.Name, connection.ClientUuid, ip), token).ConfigureAwait(false) is not null) return false;
        token.ThrowIfCancellationRequested();
        var view = (authorization as IPlayerPermissionSnapshotSource)?.ReadAdmissionSnapshot(account.Id);
        return view is { Available: true } && view.ResolveGroup(account.Id, account.GroupName,
            roleLeases is not null, DateTimeOffset.UtcNow) is { } group && view.HasPermission(group, "vega.reservedslot");
    }

    private async Task TryReconnectAsync(PlayerSnapshot player, SessionStamp stamp)
    {
        var account = await FindKnownAccountAsync(player.Name, ClientAddress(player), player.Connection!.ClientUuid, default).ConfigureAwait(false);
        if (account is null) return;
        var result = await EstablishAsync(player.Id, account, stamp, PlayerAuthenticationMethod.UuidReconnect, default, 0, rememberConnection: false).ConfigureAwait(false);
        if (result.Succeeded && lifecycle is IPlayerMessenger messenger && cultures is ILocalizationService localization)
        {
            using var language = VegaText.Use(localization, cultures.ServerCulture, cultures.Resolve(CultureSubject(player.Id)));
            await messenger.SendChatMessageAsync(player, GetText($"Authenticated as {account.DisplayName}."), ChatColor.ForSeverity(MessageSeverity.Success)).ConfigureAwait(false);
        }
    }

    private static void NotifyBinding(Action<PlayerAccountBinding>? handlers, PlayerAccountBinding binding, string phase)
    {
        if (handlers is null) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(binding); }
            catch (Exception ex) { System.Diagnostics.Trace.TraceWarning(ServerText("Account {0} callback failed: {1}"), phase, ex.Message); }
        }
    }

    private void OnClosed(PlayerSessionClosed closed)
    {
        PlayerAccountBinding? ended = null;
        lock (sync)
        {
            if (!disposed)
            {
                if (sessionStamps.GetValueOrDefault(closed.PlayerId)?.Id is { } id && id != closed.SessionId) return;
                ended = CaptureBindingLocked(closed.PlayerId);
                sessionStamps[closed.PlayerId] = new SessionStamp(null);
                authenticated.Remove(closed.PlayerId);
                authenticationIds.Remove(closed.PlayerId);
                playerAuthorization.Replace(closed.PlayerId, []);
                cultures.RemoveSession(CultureSubject(closed.PlayerId));
            }
        }
        if (ended is { } binding) NotifyAuthenticationEnded(binding, PlayerAuthenticationEndReason.Disconnected);
    }

    private IReadOnlyList<AccountSnapshot> SnapshotAuthenticated()
    {
        lock (sync) return authenticated.Values.ToArray();
    }

    private void OnAccountChanged(AccountChange change)
    {
        AccountId? accountId = change.After?.Id ?? change.Before?.Id;
        if (accountId is null) return;
        List<PlayerAccountBinding>? ended = null;
        lock (sync)
        {
            if (disposed) return;
            foreach (var pair in authenticated.Where(pair => pair.Value.Id == accountId).ToArray())
            {
                if (change.After is { } updated)
                {
                    if (updated.Revision <= pair.Value.Revision) continue;
                    authenticated[pair.Key] = updated;
                    if (!updated.GroupName.Equals(pair.Value.GroupName, StringComparison.OrdinalIgnoreCase))
                        playerAuthorization.ReplaceAccountGroup(pair.Key, updated.GroupName, authorization, updated.Id, roleLeases, sessionStamps.GetValueOrDefault(pair.Key)?.Id);
                }
                else
                {
                    // The account has already been deleted; do not allow a stale authentication to keep its permissions.
                    if (CaptureBindingLocked(pair.Key) is { } binding) (ended ??= []).Add(binding);
                    authenticated.Remove(pair.Key);
                    authenticationIds.Remove(pair.Key);
                    if (sessionStamps.GetValueOrDefault(pair.Key) is { } stamp) stamp.AuthenticationEpoch++;
                    RestoreGuest(pair.Key);
                    cultures.ResetSession(CultureSubject(pair.Key));
                }
            }
        }
        if (ended is not null)
            foreach (var binding in ended)
            {
                NotifyBinding(BindingEnded, binding, "account-deleted");
                NotifyAuthenticationEnded(binding, PlayerAuthenticationEndReason.Logout);
            }
    }

    private void RestoreGuest(PlayerId id)
    {
        if (sessionStamps.GetValueOrDefault(id)?.Id is { } session)
            playerAuthorization.ReplaceAccountGroup(id, options.GuestGroup, authorization, sessionId: session);
        else
            playerAuthorization.Replace(id, []);
    }

    private void OnOpened(PlayerSessionOpened opened)
    {
        PlayerAccountBinding? ended;
        lock (sync)
        {
            if (disposed) return;
            ended = CaptureBindingLocked(opened.PlayerId);
            sessionStamps[opened.PlayerId] = new SessionStamp(opened.SessionId);
            authenticated.Remove(opened.PlayerId);
            authenticationIds.Remove(opened.PlayerId);
            RestoreGuest(opened.PlayerId);
            cultures.RemoveSession(CultureSubject(opened.PlayerId));
        }
        if (ended is { } binding) NotifyAuthenticationEnded(binding, PlayerAuthenticationEndReason.SessionReplaced);
    }

    private PlayerAccountBinding? CaptureBindingLocked(PlayerId playerId) =>
        sessionStamps.GetValueOrDefault(playerId)?.Id is { } sessionId &&
        authenticated.TryGetValue(playerId, out AccountSnapshot? account) &&
        authenticationIds.TryGetValue(playerId, out Guid authenticationId)
            ? new PlayerAccountBinding(playerId, sessionId, account.Id, authenticationId) : null;

    private void NotifyAuthenticationEnded(PlayerAccountBinding binding, PlayerAuthenticationEndReason reason)
    {
        if (AuthenticationEnded is not { } handlers) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(new(binding, reason)); }
            catch (Exception) { System.Diagnostics.Trace.TraceWarning(ServerText("Account observation callback failed.")); }
        }
    }

    private bool TryCaptureSession(PlayerId playerId, PlayerSessionId? expected, out SessionStamp? stamp)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            stamp = sessionStamps.GetValueOrDefault(playerId);
            return expected is null || stamp?.Id == expected;
        }
    }

    private sealed class SessionStamp(PlayerSessionId? id)
    {
        public PlayerSessionId? Id { get; } = id;
        public CancellationToken TelegramConfirmation { get; set; }
        public bool EntryAttempted { get; set; }
        public bool TrustedTransferConsumed { get; set; }
        public long AuthenticationEpoch { get; set; }
    }

    private static IPAddress? ClientAddress(PlayerSnapshot player) =>
        ClientAddress(player.Connection?.EffectiveEndpoint ?? player.RemoteEndpoint);

    private static IPAddress? ClientAddress(string? endpoint)
    {
        if (IPAddress.TryParse(endpoint, out var address)) return address;
        return endpoint is not null && IPEndPoint.TryParse(endpoint, out var parsed) ? parsed.Address : null;
    }

    private static string CultureSubject(PlayerId playerId) => $"player:{playerId.Slot}";

    private static bool IsValidPassword(string password) =>
        !string.IsNullOrWhiteSpace(password) && password.Length is >= 8 and <= 1024;

    private static bool IsValidAccountName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= 255;
}

public sealed record PlayerAccountSessionResult(bool Succeeded, string Code, AccountSnapshot? Account = null)
{
    internal BanSnapshot? Ban { get; init; }
    internal PlayerAccountBinding? Binding { get; init; }
    public static PlayerAccountSessionResult Success(AccountSnapshot account) =>
        new(true, "account.authenticated", account);

    public static PlayerAccountSessionResult Failure(string code) => new(false, code);
}
