using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Accounts;
using Vega.Contracts.Networking;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using System.Globalization;
using System.Collections.Concurrent;

namespace Vega.Sandboxes;

public enum SscCharacterReadiness
{
    Unavailable,
    Unauthenticated,
    NotManaged,
    Restoring,
    Ready,
    Failed
}

/// <summary>
/// Reconciles a server-authenticated sandbox transfer or opt-in primary character persistence
/// with account/session identity. Character I/O remains behind the native game-thread adapter.
/// </summary>
public sealed class SandboxSscSessionCoordinator : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan CheckpointInterval = TimeSpan.FromSeconds(5);
    private const int MaxRestores = 8;

    private readonly object sync = new();
    private readonly IPlayerDirectory players;
    private readonly IPlayerSessionLifecycle lifecycle;
    private readonly IPlayerAccountSessionService accounts;
    private readonly IPlayerOperations playerOperations;
    private readonly ISandboxSscStore store;
    private readonly ISandboxSscStore? primaryCharacterStore;
    private readonly ISandboxSscCharacterAdapter characters;
    private readonly WorldId worldId;
    private readonly SandboxSscMode mode;
    private readonly IOperationsLogger logger;
    private readonly TimeProvider timeProvider;
    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim reconciliation = new(0, 1);
    private readonly Dictionary<PlayerSessionId, SessionState> sessions = [];
    private readonly SscJoinSnapshots? joinSnapshots;
    private readonly ConcurrentDictionary<AccountId, byte> explicitPrimaryOperations = new();
    private readonly SscDisconnectCheckpoints finalWrites;
    private readonly SscAccountAccess? accountAccess;
    private readonly SandboxTransferAdmissionService? admissions;
    private readonly Task worker;
    // Owned by the reconciliation worker. A slow restore may occupy one slot, never the game thread.
    private readonly Dictionary<string, Task> restores = new(StringComparer.OrdinalIgnoreCase);
    private Task checkpointBatch = Task.CompletedTask;
    private bool disposed;

    public SandboxSscSessionCoordinator(
        IPlayerDirectory players,
        IPlayerSessionLifecycle lifecycle,
        IPlayerAccountSessionService accounts,
        IPlayerOperations playerOperations,
        ISandboxSscStore store,
        ISandboxSscCharacterAdapter characters,
        WorldId worldId,
        SandboxSscMode mode,
        IOperationsLogger logger,
        TimeProvider? timeProvider = null,
        ISandboxSscStore? primaryCharacterStore = null,
        SscAccountAccess? accountAccess = null,
        SandboxTransferAdmissionService? admissions = null)
    {
        this.players = players ?? throw new ArgumentNullException(nameof(players));
        this.lifecycle = lifecycle ?? throw new ArgumentNullException(nameof(lifecycle));
        this.accounts = accounts ?? throw new ArgumentNullException(nameof(accounts));
        this.playerOperations = playerOperations ?? throw new ArgumentNullException(nameof(playerOperations));
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.characters = characters ?? throw new ArgumentNullException(nameof(characters));
        this.worldId = worldId;
        this.mode = mode;
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.primaryCharacterStore = worldId == WorldId.Primary ? primaryCharacterStore : null;
        this.accountAccess = accountAccess;
        this.admissions = admissions;
        CommandAuthorization = new(worldId, players, accounts);
        finalWrites = new(RequestReconciliation);
        lifecycle.Closed += OnClosed;
        if (lifecycle is IPlayerSessionClosing closing) closing.Closing += OnClosing;
        if (worldId == WorldId.Primary && lifecycle is IPlayerSessionEnteredWorld entering)
            joinSnapshots = new(lifecycle, entering, characters, worldId, logger);
        accounts.BindingClosing += OnBindingClosing;
        accounts.BindingEstablished += OnBindingEstablished;
        worker = RunAsync(stopping.Token);
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            lifecycle.Closed -= OnClosed;
            if (lifecycle is IPlayerSessionClosing closing) closing.Closing -= OnClosing;
            joinSnapshots?.Dispose();
            accounts.BindingClosing -= OnBindingClosing;
            accounts.BindingEstablished -= OnBindingEstablished;
        }

        stopping.Cancel();
        try
        {
            worker.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            finalWrites.DrainAsync().GetAwaiter().GetResult();
            lock (sync)
            {
                foreach (var session in sessions.Values) session.Access?.Dispose();
                sessions.Clear();
            }
            stopping.Dispose();
            reconciliation.Dispose();
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try { await ReconcileAsync(cancellationToken).ConfigureAwait(false); }
        finally { await Task.WhenAll(restores.Values.Append(checkpointBatch)).ConfigureAwait(false); }
    }

    private async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        // Periodic reconciliation is a fallback for lifecycle implementations
        // without an authentication event; a successful login wakes it immediately.
        using var timer = timeProvider.CreateTimer(_ => RequestReconciliation(), null, PollInterval, PollInterval);
        while (!cancellationToken.IsCancellationRequested)
        {
            await reconciliation.WaitAsync(cancellationToken).ConfigureAwait(false);
            foreach (var (account, restore) in restores)
            {
                if (!restore.IsCompleted) continue;
                restores.Remove(account);
                await restore.ConfigureAwait(false);
            }
            bool canCheckpoint = checkpointBatch.IsCompleted;
            if (canCheckpoint) await checkpointBatch.ConfigureAwait(false);
            PlayerSnapshot[] snapshot = [.. players.SnapshotOnlinePlayers()];
            List<SessionState>? checkpoints = null;
            foreach (PlayerSnapshot player in snapshot)
            {
                if (player.SessionId is not PlayerSessionId sessionId ||
                    player.Connection is not ConnectionMetadataSnapshot connection ||
                    connection.LoginPhase < ConnectionLoginPhase.WorldRequested || player.WorldId != worldId)
                {
                    continue;
                }

                string? accountId = connection.TrustedTransferAccountId;
                PlayerAccountBinding? binding = null;
                if (string.IsNullOrWhiteSpace(accountId))
                {
                    if (primaryCharacterStore is null || connection.LoginPhase != ConnectionLoginPhase.FullyConnected ||
                        !accounts.TryGetBinding(player, out PlayerAccountBinding authenticated))
                    {
                        // Logout ends this authenticated tenure even if the socket remains alive.
                        lock (sync)
                        {
                            if (sessions.TryGetValue(sessionId, out var previous) && previous.Binding.HasValue)
                            {
                                previous.Closing = true;
                                sessions.Remove(sessionId);
                                previous.Access?.Dispose();
                            }
                        }
                        continue;
                    }
                    binding = authenticated;
                    accountId = authenticated.AccountId.Value.ToString(CultureInfo.InvariantCulture);
                }

                if (restores.ContainsKey(accountId)) continue;
                SessionState session;
                lock (sync)
                {
                    if (sessions.TryGetValue(sessionId, out var previous) && previous.Binding != binding)
                    {
                        // A transferred connection remains a transfer session until native close,
                        // even if its metadata disappears or the player explicitly relogs.
                        if (previous.Binding is null) continue;
                        previous.Closing = true;
                        sessions.Remove(sessionId);
                        previous.Access?.Dispose();
                    }
                    if (!sessions.TryGetValue(sessionId, out session!))
                    {
                        // Do not stall restoration of other accounts behind this
                        // account's final checkpoint. The next wake retries it.
                        if (!finalWrites.Pending(accountId).IsCompleted)
                            continue;
                        session = new SessionState(
                            sessionId,
                            player,
                            accountId,
                            timeProvider.GetUtcNow(), binding);
                        sessions.Add(sessionId, session);
                    }
                }

                try
                {
                    if (session.PendingRestore)
                    {
                        if (restores.Count >= MaxRestores || session.RetryAt > timeProvider.GetUtcNow() || session.Closing) continue;
                        var restore = Task.Run(() => RestoreAsync(session, cancellationToken));
                        restores.Add(accountId, restore);
                        _ = restore.ContinueWith(_ => RequestReconciliation(), TaskScheduler.Default);
                        continue;
                    }
                    else if (session.Delivery is { IsCompleted: true } receipt)
                    {
                        if (!receipt.IsCompletedSuccessfully || !await receipt.ConfigureAwait(false) || !IsCurrent(session))
                            session.Failed = true;
                        else
                        {
                            session.Initialized = true;
                            session.LastCheckpoint = timeProvider.GetUtcNow();
                        }
                        session.Delivery = null;
                    }
                    else if (canCheckpoint && session.Initialized && !session.Failed && IsCurrent(session) &&
                             CharacterMode(session) != SandboxSscMode.Disabled && session.RetryAt <= timeProvider.GetUtcNow() &&
                             timeProvider.GetUtcNow() - session.LastCheckpoint >= CheckpointInterval)
                        (checkpoints ??= []).Add(session);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (OperationCanceledException) when (session.Closing) { }
                catch (Exception ex)
                {
                    session.Failed = true;
                    logger.Log(OperationsLogLevel.Error, "sandboxes", ServerText("Character persistence failed; existing persisted state was preserved."), ex,
                        correlationId: session.SessionId.ToString());
                }
                if (connection.TransferId is Guid id && !session.ArrivalReported)
                {
                    // Restoration may finish while the client still requests world sections.
                    // Never acknowledge an earlier session just because its slot is connected.
                    if (session.Failed || session.Closing)
                        admissions?.CompleteArrival(id, false);
                    else if (session.Initialized && connection.LoginPhase == ConnectionLoginPhase.FullyConnected &&
                        !session.HandoffPending && !session.Importing && IsCurrent(session))
                        admissions?.CompleteArrival(id, true);
                    else continue;
                    session.ArrivalReported = true;
                }
            }
            if (checkpoints is not null)
            {
                checkpointBatch = Parallel.ForEachAsync(checkpoints,
                    new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
                    async (session, token) => await CheckpointAsync(session, token).ConfigureAwait(false));
            }
        }
    }

    private void RequestReconciliation()
    {
        lock (sync)
        {
            if (!disposed && reconciliation.CurrentCount == 0) reconciliation.Release();
        }
    }

    private void OnBindingEstablished(PlayerAccountBinding binding)
    {
        // No persistence or native dispatch from an account callback; the
        // worker always resolves the exact current player/binding again.
        if (primaryCharacterStore is not null) RequestReconciliation();
    }

    private async Task RestoreAsync(SessionState session, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, session.RestoreCancellation.Token);
        session.PendingRestore = false;
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            await InitializeAsync(session, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            session.Failed = true;
            logger.Log(OperationsLogLevel.Error, "sandboxes", ServerText("Character persistence failed; existing persisted state was preserved."), ex,
                correlationId: session.SessionId.ToString());
        }
    }

    // Only retry the initial read. A write or native apply may have succeeded before reporting an error.
    private bool TryReadForRestore(SessionState session, out SandboxSscStateSnapshot? state)
    {
        try
        {
            state = CharacterStore(session).Read(session.AccountId, worldId, CharacterMode(session));
            session.ClearDelay();
            return IsCurrent(session);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            state = null;
            session.PendingRestore = true;
            session.DelayRetry(timeProvider.GetUtcNow());
            logger.Log(OperationsLogLevel.Warning, "sandboxes", ServerText("SSC read failed. Character restoration will retry."), ex,
                correlationId: session.SessionId.ToString());
            return false;
        }
    }

    private async Task InitializeAsync(SessionState session, CancellationToken cancellationToken)
    {
        // A previous login's final write must finish before this account reads
        // its state. An unrelated account's pending write is not a dependency.
        await finalWrites.Pending(session.AccountId).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!IsCurrent(session)) return;
        if (session.Access is null && accountAccess is not null &&
            int.TryParse(session.AccountId, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int id) && id != 0)
        {
            var access = accountAccess.TryEnterSession(new(id));
            lock (sync)
            {
                if (session.Closing || disposed || sessions.GetValueOrDefault(session.SessionId) != session)
                {
                    access?.Dispose();
                    return;
                }
                if (access is null)
                {
                    // Retry this account on the next wake without delaying unrelated restores.
                    session.PendingRestore = true;
                    session.RetryAt = timeProvider.GetUtcNow() + PollInterval;
                    return;
                }
                session.Access = access;
            }
        }
        if (session.Binding.HasValue)
        {
            await InitializePrimaryAsync(session, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (session.AccountBinding is null && int.TryParse(session.AccountId, out int numericAccountId) && numericAccountId != 0)
        {
            PlayerAccountBinding? authenticated = await accounts.EstablishTrustedTransferBindingAsync(
                session.Player,
                session.AccountId,
                cancellationToken).ConfigureAwait(false);
            if (!IsCurrent(session)) return;
            if (authenticated is not { } binding || binding.AccountId.Value != numericAccountId ||
                binding.SessionId != session.SessionId || binding.PlayerId != session.PlayerId)
            {
                await FailAsync(
                    session,
                    "sandbox.transfer.account_restore_failed",
                    GetText("Transferred account identity could not be restored."),
                    cancellationToken).ConfigureAwait(false);
                return;
            }
            session.SetTransferBinding(binding);
        }

        if (!IsCurrent(session)) return;

        if (mode != SandboxSscMode.Disabled)
        {
            if (!TryReadForRestore(session, out var state)) return;
            if (state is null)
            {
                await FailAsync(
                    session,
                    "sandbox.ssc.state_missing",
                    GetText("Sandbox character state is unavailable for this transfer."),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            SandboxSscCharacterApplyResult applied = session.AccountBinding is { } accountBinding
                ? await characters.ApplyAuthenticatedAsync(session.Player, accounts, accountBinding, state.Payload, cancellationToken).ConfigureAwait(false)
                : await characters.ApplyAsync(session.Player, state.Payload, cancellationToken).ConfigureAwait(false);
            if (!IsCurrent(session)) return;
            if (!applied.Succeeded)
            {
                await FailAsync(
                    session,
                    applied.ErrorCode ?? "sandbox.ssc.apply_failed",
                    GetText("Sandbox character state could not be applied."),
                    cancellationToken).ConfigureAwait(false);
                return;
            }

            session.Revision = state.Revision;
            session.Delivery = applied.Delivery;
        }

        if (!IsCurrent(session)) return;
        session.Initialized = session.Delivery is null;
        session.LastCheckpoint = timeProvider.GetUtcNow();
        logger.Log(
            OperationsLogLevel.Information,
            "sandboxes",
            ServerText($"Accepted transferred player slot {session.PlayerId.Slot} into world '{worldId}' with SSC mode {ServerText(mode.ToString())}."),
            correlationId: session.SessionId.ToString());
    }

    private async Task InitializePrimaryAsync(SessionState session, CancellationToken cancellationToken)
    {
        if (!IsCurrent(session) || session.Binding is not { } binding) return;
        ISandboxSscStore persistence = CharacterStore(session);
        if (!TryReadForRestore(session, out var state)) return;
        if (state is null)
        {
            var initial = await characters.CreateInitialAsync(session.Player, accounts, binding, cancellationToken).ConfigureAwait(false);
            if (!IsCurrent(session)) return;
            if (!initial.Succeeded || initial.Payload is null)
            {
                await FailAsync(session, initial.ErrorCode ?? "ssc.initial_failed", GetText("Unable to provision character."), cancellationToken).ConfigureAwait(false);
                return;
            }
            var saved = persistence.Save(session.AccountId, worldId, SandboxSscMode.Inherit, initial.Payload, 0, timeProvider.GetUtcNow());
            state = saved.IsSuccess ? saved.State : saved.Status == SandboxSscWriteStatus.Conflict
                ? persistence.Read(session.AccountId, worldId, SandboxSscMode.Inherit) : null;
            if (state is null)
            {
                await FailAsync(session, saved.ErrorCode ?? "ssc.initial_save_failed", GetText("Unable to provision character."), cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        if (!IsCurrent(session)) return;
        var applied = await characters.ApplyAuthenticatedAsync(session.Player, accounts, binding, state.Payload, cancellationToken).ConfigureAwait(false);
        if (!IsCurrent(session)) return;
        if (!applied.Succeeded)
        {
            await FailAsync(session, applied.ErrorCode ?? "ssc.apply_failed", GetText("Unable to restore character."), cancellationToken).ConfigureAwait(false);
            return;
        }
        session.Revision = state.Revision;
        session.LastCheckpoint = timeProvider.GetUtcNow();
        session.Delivery = applied.Delivery;
        session.Initialized = session.Delivery is null;
        logger.Log(OperationsLogLevel.Information, "sandboxes", ServerText("Authenticated primary character restored."), correlationId: session.SessionId.ToString());
    }

    internal SscCommandAuthorization CommandAuthorization { get; }

    internal (PlayerSnapshot Player, PlayerAccountBinding Binding)[] SnapshotSaveTargets()
    {
        if (worldId == WorldId.Primary && primaryCharacterStore is null)
        {
            var targets = new List<(PlayerSnapshot, PlayerAccountBinding)>();
            foreach (var player in players.SnapshotOnlinePlayers())
                if (TryResolveConnectedPlayer(player, out var live) && accounts.TryGetBinding(live, out var binding))
                    targets.Add((live, binding));
            return targets.ToArray();
        }
        lock (sync)
            return sessions.Values.Where(session => session.AccountBinding.HasValue && session.Initialized &&
                !session.Failed && !session.Closing && CharacterMode(session) != SandboxSscMode.Disabled)
                .Select(session => (session.Player, session.AccountBinding!.Value)).ToArray();
    }

    internal ValueTask<SscManagementResult> SaveCurrentAsync(PlayerSnapshot target, Func<bool> authorized,
        CancellationToken cancellationToken, PlayerAccountBinding? expectedBinding = null)
    {
        if (worldId == WorldId.Primary && primaryCharacterStore is null)
            return SaveExplicitPrimaryAsync(target, expectedBinding, authorized, cancellationToken);
        var session = ManagementSession(target);
        if (session is null || expectedBinding.HasValue && session.AccountBinding != expectedBinding)
            return ValueTask.FromResult(SscManagementResult.Failure("ssc.authenticated_session_not_ready"));
        return SaveCurrentAsync(session, authorized, cancellationToken);
    }

    // Explicit administrator checkpoint on a client-character world. Do not enable automatic restores or starter profiles.
    private async ValueTask<SscManagementResult> SaveExplicitPrimaryAsync(PlayerSnapshot target, PlayerAccountBinding? expected,
        Func<bool> authorized, CancellationToken token)
    {
        if (!TryResolveConnectedPlayer(target, out var live) || !accounts.TryGetBinding(live, out var binding) ||
            expected.HasValue && expected != binding) return SscManagementResult.Failure("ssc.authenticated_session_not_ready");
        if (!authorized()) return SscManagementResult.Failure("ssc.command_identity_changed");
        if (!explicitPrimaryOperations.TryAdd(binding.AccountId, 0)) return SscManagementResult.Failure("ssc.operation_busy");
        try
        {
            return await PersistExplicitPrimaryAsync(live, binding, authorized, joinPayload: null, token).ConfigureAwait(false);
        }
        finally { explicitPrimaryOperations.TryRemove(binding.AccountId, out _); }
    }

    private async ValueTask<SscManagementResult> PersistExplicitPrimaryAsync(PlayerSnapshot live, PlayerAccountBinding binding,
        Func<bool> authorized, string? joinPayload, CancellationToken token)
    {
        string key = binding.AccountId.Value.ToString(CultureInfo.InvariantCulture);
        var revision = await Task.Run(() => store.Read(key, worldId, SandboxSscMode.Inherit)?.Revision ?? 0, token).ConfigureAwait(false);
        var capture = joinPayload is null
            ? await characters.CaptureAuthenticatedAsync(live, accounts, binding, token).ConfigureAwait(false)
            : new SandboxSscCharacterCaptureResult(true, joinPayload);
        if (!capture.Succeeded || capture.Payload is null) return SscManagementResult.Failure(capture.ErrorCode ?? "ssc.capture_failed");
        return await Task.Run(() =>
        {
            if (!authorized() || !TryResolveConnectedPlayer(live, out var current) ||
                !accounts.TryGetBinding(current, out var actual) || actual != binding)
                return SscManagementResult.Failure("ssc.command_identity_changed");
            var result = store.Save(key, worldId, SandboxSscMode.Inherit, capture.Payload, revision, timeProvider.GetUtcNow());
            return result.IsSuccess && result.State is not null ? SscManagementResult.Success : SscManagementResult.Failure(result.ErrorCode ?? "ssc.save_failed");
        }, token).ConfigureAwait(false);
    }

    /// <summary>Persist native inventory after an actor transaction before its external ledger may finalize.</summary>
    public async ValueTask<bool> CheckpointActorTransactionAsync(PlayerSnapshot player, PlayerAccountBinding expectedBinding,
        CancellationToken cancellationToken = default)
    {
        var session = ManagementSession(player);
        if (session is null || session.AccountBinding != expectedBinding) return false;
        bool StillBound() => accounts.TryGetBinding(player, out var binding) && binding == expectedBinding;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try { return (await SaveCurrentAsync(session, StillBound, timeout.Token, waitForGate: true).ConfigureAwait(false)).Succeeded; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
    }

    internal async ValueTask<SscManagementResult> LoadSavedAsync(PlayerSnapshot target, Func<bool> authorized, CancellationToken token)
    {
        if (!characters.SupportsLiveRestore) return SscManagementResult.Failure("ssc.native_authority_required");
        var session = ManagementSession(target);
        if (session?.AccountBinding is not { } binding) return SscManagementResult.Failure("ssc.authenticated_session_not_ready");
        if (!authorized()) return SscManagementResult.Failure("ssc.command_identity_changed");
        if (!session.OperationGate.Wait(0)) return SscManagementResult.Failure("ssc.operation_busy");
        session.Importing = true;
        try
        {
            if (!Ready(session) || !authorized()) return SscManagementResult.Failure("ssc.command_identity_changed");
            var saved = await Task.Run(() => CharacterStore(session).Read(session.AccountId, worldId, CharacterMode(session)), token).ConfigureAwait(false);
            if (saved is null) return SscManagementResult.Failure("ssc.saved_character_missing");
            if (saved.Revision != session.Revision || !Ready(session) || !authorized())
                return SscManagementResult.Failure("ssc.command_identity_changed");
            var result = await characters.ApplyAuthenticatedAsync(session.Player, accounts, binding, saved.Payload, token).ConfigureAwait(false);
            if (!result.Succeeded || result.Delivery is { } delivery && !await delivery.ConfigureAwait(false) || !IsCurrent(session))
            {
                session.Failed = true;
                return SscManagementResult.Failure(result.ErrorCode ?? "ssc.import_saved_apply_failed");
            }
            session.LastCheckpoint = timeProvider.GetUtcNow();
            return SscManagementResult.Success;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.Log(OperationsLogLevel.Error, "sandboxes", ServerText("Explicit SSC join import failed."), ex, correlationId: session.SessionId.ToString());
            return SscManagementResult.Failure("ssc.import_failed");
        }
        finally { session.Importing = false; session.OperationGate.Release(); }
    }

    internal async ValueTask<SscManagementResult> UploadJoinAsync(PlayerSnapshot target, Func<bool> authorized, CancellationToken cancellationToken)
    {
        if (!characters.SupportsLiveRestore) return SscManagementResult.Failure("ssc.native_authority_required");
        if (worldId == WorldId.Primary && primaryCharacterStore is null)
            return await UploadExplicitPrimaryAsync(target, authorized, cancellationToken).ConfigureAwait(false);
        var session = ManagementSession(target);
        if (session?.Binding is not { } binding) return SscManagementResult.Failure("ssc.primary_session_not_ready");
        string? joinPayload = joinSnapshots?.Get(session.SessionId);
        if (joinPayload is null) return SscManagementResult.Failure("ssc.join_snapshot_unavailable");
        if (!authorized()) return SscManagementResult.Failure("ssc.command_identity_changed");
        if (!session.OperationGate.Wait(0)) return SscManagementResult.Failure("ssc.operation_busy");
        bool persisted = false;
        session.Importing = true;
        try
        {
            if (!Ready(session)) return SscManagementResult.Failure("ssc.authenticated_session_not_ready");
            var saved = await PersistPayloadAsync(session, joinPayload, authorized, cancellationToken).ConfigureAwait(false);
            if (!saved.Succeeded) return saved;
            persisted = true;
            // Persist first with CAS. If native apply cannot finish (including disconnect),
            // preserve the imported revision for next login rather than saving stale live data.
            if (!Ready(session))
            {
                session.Failed = true;
                return SscManagementResult.Failure("ssc.import_saved_apply_failed");
            }
            var applied = await characters.ApplyAuthenticatedAsync(session.Player, accounts, binding, joinPayload, cancellationToken).ConfigureAwait(false);
            if (!applied.Succeeded || applied.Delivery is { } delivery && !await delivery.ConfigureAwait(false) || !IsCurrent(session))
            {
                session.Failed = true;
                return SscManagementResult.Failure("ssc.import_saved_apply_failed");
            }
            return SscManagementResult.Success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (persisted) session.Failed = true;
            throw;
        }
        catch (Exception ex)
        {
            if (persisted) session.Failed = true;
            logger.Log(OperationsLogLevel.Error, "sandboxes", ServerText("Explicit SSC join import failed."), ex, correlationId: session.SessionId.ToString());
            return SscManagementResult.Failure(persisted ? "ssc.import_saved_apply_failed" : "ssc.import_failed");
        }
        finally { session.Importing = false; session.OperationGate.Release(); }
    }

    // Explicit import is independent of automatic primary persistence/SSC, just like an explicit save.
    private async ValueTask<SscManagementResult> UploadExplicitPrimaryAsync(PlayerSnapshot target, Func<bool> authorized, CancellationToken token)
    {
        if (!TryResolveConnectedPlayer(target, out var live) || !accounts.TryGetBinding(live, out var binding))
            return SscManagementResult.Failure("ssc.authenticated_session_not_ready");
        string? payload = joinSnapshots?.Get(binding.SessionId);
        if (payload is null) return SscManagementResult.Failure("ssc.join_snapshot_unavailable");
        if (!authorized()) return SscManagementResult.Failure("ssc.command_identity_changed");
        if (!explicitPrimaryOperations.TryAdd(binding.AccountId, 0)) return SscManagementResult.Failure("ssc.operation_busy");
        bool persisted = false;
        try
        {
            var saved = await PersistExplicitPrimaryAsync(live, binding, authorized, payload, token).ConfigureAwait(false);
            if (!saved.Succeeded) return saved;
            persisted = true;
            if (!authorized() || !TryResolveConnectedPlayer(live, out var current) ||
                !accounts.TryGetBinding(current, out var actual) || actual != binding)
                return SscManagementResult.Failure("ssc.import_saved_apply_failed");
            var applied = await characters.ApplyAuthenticatedAsync(current, accounts, binding, payload, token).ConfigureAwait(false);
            return applied.Succeeded && (applied.Delivery is null || await applied.Delivery.ConfigureAwait(false)) ? SscManagementResult.Success : SscManagementResult.Failure("ssc.import_saved_apply_failed");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.Log(OperationsLogLevel.Error, "sandboxes", ServerText("Explicit SSC join import failed."), ex, correlationId: binding.SessionId.ToString());
            return SscManagementResult.Failure(persisted ? "ssc.import_saved_apply_failed" : "ssc.import_failed");
        }
        finally { explicitPrimaryOperations.TryRemove(binding.AccountId, out _); }
    }

    private SessionState? ManagementSession(PlayerSnapshot target)
    {
        if (target.WorldId != worldId || target.SessionId is not { } sessionId) return null;
        SessionState? session;
        lock (sync) sessions.TryGetValue(sessionId, out session);
        return session is not null && session.PlayerId == target.Id && session.AccountBinding.HasValue && Ready(session) ? session : null;
    }

    /// <summary>Exclusively freezes checkpoint/admin writes for an exact authenticated session
    /// while a local handoff is prepared. The normal disconnect checkpoint is suppressed only
    /// after the source has durably staged its final state and relinquished its socket.</summary>
    public DirectHandoff? TryBeginDirectHandoff(PlayerSnapshot player)
    {
        SessionState? session = ManagementSession(player);
        if (session is null || !session.OperationGate.Wait(0)) return null;
        if (!Ready(session) || session.Importing)
        {
            session.OperationGate.Release();
            return null;
        }
        session.HandoffPending = true;
        return new DirectHandoff(this, session);
    }

    public sealed class DirectHandoff : IDisposable
    {
        private readonly SandboxSscSessionCoordinator owner;
        private readonly SessionState session;
        private int disposed;
        internal DirectHandoff(SandboxSscSessionCoordinator owner, SessionState session)
        {
            this.owner = owner;
            this.session = session;
        }

        public bool IsCurrent => owner.IsCurrent(session) && !session.Failed && !session.HandoffRetired;
        public void MarkRetired() => session.HandoffRetired = true;

        // Stage the transfer first, then durably checkpoint the exact live
        // character before relinquishing the source socket. Both mutations are
        // revision-checked; if either fails, source gameplay can resume.
        // The existing transfer plan accepts an origin already saved with the
        // identical staged payload (including shared Inherit scope).
        public bool StageCheckpoint(Guid leaseId, string payload)
        {
            lock (session.WriteSync)
            {
                if (!IsCurrent || Volatile.Read(ref disposed) != 0) return false;
                var store = owner.CharacterStore(session);
                var now = owner.timeProvider.GetUtcNow();
                if (!store.StageTransferState(leaseId, session.AccountId, payload, now).Accepted) return false;
                var saved = store.SaveCheckpoint(session.AccountId, owner.worldId, owner.CharacterMode(session), payload,
                    session.Revision, now);
                if (!saved.IsSuccess || saved.State is null) return false;
                session.Revision = saved.State.Revision;
                session.LastCheckpoint = now;
                return true;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            session.HandoffPending = false;
            session.OperationGate.Release();
        }
    }
    private bool Ready(SessionState session) => !Volatile.Read(ref disposed) && session.Initialized && !session.Failed && !session.HandoffPending &&
        CharacterMode(session) != SandboxSscMode.Disabled && IsCurrent(session);

    /// <summary>Checks the exact live authentication tenure, optionally also requiring its character restore.</summary>
    public bool IsGameplayAllowed(PlayerSnapshot player, bool requireCharacterReady)
    {
        return requireCharacterReady ? IsCharacterReady(player) :
            TryResolveConnectedPlayer(player, out var live) && accounts.TryGetBinding(live, out _);
    }

    public bool IsCharacterReady(PlayerSnapshot player) => GetCharacterReadiness(player) == SscCharacterReadiness.Ready;

    /// <summary>Reports readiness only for the exact currently connected authentication tenure.</summary>
    public SscCharacterReadiness GetCharacterReadiness(PlayerSnapshot player)
    {
        if (!TryResolveConnectedPlayer(player, out var live)) return SscCharacterReadiness.Unavailable;
        PlayerSessionId sessionId = live.SessionId!.Value;
        string? trustedIdentity = live.Connection!.TrustedTransferAccountId;

        SessionState? session;
        lock (sync) sessions.TryGetValue(sessionId, out session);

        if (!accounts.TryGetBinding(live, out var binding))
        {
            // Legacy guest transfers are server-authenticated admissions, not
            // ordinary unauthenticated primary connections. Keep them bound to
            // the exact transfer/session identity and never grant numeric accounts
            // readiness without their corresponding authentication tenure.
            if (worldId == WorldId.Primary || string.IsNullOrWhiteSpace(trustedIdentity) ||
                (int.TryParse(trustedIdentity, out int numericId) && numericId > 0))
                return SscCharacterReadiness.Unauthenticated;
            if (mode == SandboxSscMode.Disabled) return SscCharacterReadiness.NotManaged;
            return session is not null && session.PlayerId == live.Id && session.AccountBinding is null &&
                string.Equals(session.AccountId, trustedIdentity, StringComparison.Ordinal)
                ? ReadinessOf(session) : SscCharacterReadiness.Restoring;
        }
        if (session is not null && session.PlayerId == live.Id && session.AccountBinding == binding)
            return ReadinessOf(session);
        bool managed = !string.IsNullOrWhiteSpace(trustedIdentity)
            ? mode != SandboxSscMode.Disabled : primaryCharacterStore is not null;
        return managed ? SscCharacterReadiness.Restoring : SscCharacterReadiness.NotManaged;
    }

    private SscCharacterReadiness ReadinessOf(SessionState session)
    {
        if (CharacterMode(session) == SandboxSscMode.Disabled) return SscCharacterReadiness.NotManaged;
        if (session.Closing) return SscCharacterReadiness.Restoring;
        if (session.Failed) return SscCharacterReadiness.Failed;
        return !session.Importing && Ready(session) ? SscCharacterReadiness.Ready : SscCharacterReadiness.Restoring;
    }

    private bool TryResolveConnectedPlayer(PlayerSnapshot player, out PlayerSnapshot live)
    {
        live = null!;
        if (Volatile.Read(ref disposed) || player.WorldId != worldId || player.SessionId is not { } sessionId ||
            player.Connection?.LoginPhase != ConnectionLoginPhase.FullyConnected ||
            !players.TryGet(player.Id, out var current) || current?.SessionId != sessionId || current.WorldId != worldId ||
            current.Connection?.LoginPhase != ConnectionLoginPhase.FullyConnected)
            return false;
        live = current;
        return true;
    }

    private async Task CheckpointAsync(SessionState session, CancellationToken cancellationToken)
    {
        var result = await SaveCurrentAsync(session, null, cancellationToken, checkpoint: true).ConfigureAwait(false);
        if (result.Succeeded) session.ClearDelay();
        else if (result.ErrorCode is not ("ssc.operation_busy" or "ssc.authenticated_session_not_ready" or "sandbox.ssc.revision_conflict"))
        {
            session.DelayRetry(timeProvider.GetUtcNow());
            logger.Log(OperationsLogLevel.Warning, "sandboxes", ServerText($"SSC checkpoint failed for slot {session.PlayerId.Slot}: {result.ErrorCode}."),
                correlationId: session.SessionId.ToString());
        }
    }

    private async ValueTask<SscManagementResult> SaveCurrentAsync(SessionState session, Func<bool>? authorized, CancellationToken cancellationToken,
        bool checkpoint = false, bool waitForGate = false)
    {
        if (!Ready(session)) return SscManagementResult.Failure("ssc.authenticated_session_not_ready");
        if (waitForGate) await session.OperationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        else if (!session.OperationGate.Wait(0)) return SscManagementResult.Failure("ssc.operation_busy");
        try
        {
            if (!Ready(session) || authorized?.Invoke() == false) return SscManagementResult.Failure("ssc.command_identity_changed");
            var captured = await CaptureAsync(session, cancellationToken).ConfigureAwait(false);
            if (!captured.Succeeded || captured.Payload is null) return SscManagementResult.Failure(captured.ErrorCode ?? "ssc.capture_failed");
            return await PersistPayloadAsync(session, captured.Payload, authorized, cancellationToken, checkpoint).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.Log(OperationsLogLevel.Error, "sandboxes", ServerText("SSC character save failed."), ex, correlationId: session.SessionId.ToString());
            return SscManagementResult.Failure("ssc.save_failed");
        }
        finally { session.OperationGate.Release(); }
    }

    private async ValueTask<SscManagementResult> PersistPayloadAsync(SessionState session, string payload, Func<bool>? authorized, CancellationToken cancellationToken,
        bool checkpoint = false)
    {
        // Manual commands can begin on the game thread. Keep the synchronous
        // cross-process file lock and durable write on a worker.
        SandboxSscWriteResult? saved = await Task.Run(() =>
        {
            lock (session.WriteSync)
            {
                if (!Ready(session) || authorized?.Invoke() == false) return null;
                var store = CharacterStore(session);
                var result = checkpoint
                    ? store.SaveCheckpoint(session.AccountId, worldId, CharacterMode(session), payload, session.Revision, timeProvider.GetUtcNow())
                    : store.Save(session.AccountId, worldId, CharacterMode(session), payload, session.Revision, timeProvider.GetUtcNow());
                if (result.IsSuccess && result.State is not null)
                {
                    session.Revision = result.State.Revision;
                    session.LastCheckpoint = timeProvider.GetUtcNow();
                }
                return result;
            }
        }, cancellationToken).ConfigureAwait(false);
        if (saved is null) return SscManagementResult.Failure("ssc.command_identity_changed");
        if (saved.Status == SandboxSscWriteStatus.Conflict)
            await FailAsync(session, "sandbox.ssc.revision_conflict", GetText("Sandbox character state changed concurrently; reconnect to avoid overwriting it."), cancellationToken).ConfigureAwait(false);
        return saved.IsSuccess && saved.State is not null ? SscManagementResult.Success : SscManagementResult.Failure(saved.ErrorCode ?? "ssc.save_failed");
    }

    private bool IsCurrent(SessionState session) => !Volatile.Read(ref disposed) && !session.Closing &&
        players.TryGet(session.PlayerId, out PlayerSnapshot? player) && player?.SessionId == session.SessionId && player.WorldId == worldId &&
        (session.AccountBinding is not { } binding || accounts.TryGetBinding(player, out var current) && current == binding);

    private ISandboxSscStore CharacterStore(SessionState session) => session.Binding.HasValue ? primaryCharacterStore! : store;
    private SandboxSscMode CharacterMode(SessionState session) => session.Binding.HasValue ? SandboxSscMode.Inherit : mode;
    private ValueTask<SandboxSscCharacterCaptureResult> CaptureAsync(SessionState session, CancellationToken token = default) =>
        session.AccountBinding is { } binding
            ? characters.CaptureAuthenticatedAsync(session.Player, accounts, binding, token)
            : characters.CaptureAsync(session.Player, token);

    private void OnClosing(PlayerSessionClosed closed) => CaptureBeforeClosing(closed.SessionId, null);

    private void OnBindingClosing(PlayerAccountBinding binding)
    {
        CaptureBeforeClosing(binding.SessionId, binding);
        RequestReconciliation();
    }

    private void CaptureBeforeClosing(PlayerSessionId sessionId, PlayerAccountBinding? binding)
    {
        SessionState? session;
        IDisposable? access;
        TaskCompletionSource<Func<Task>?>? checkpoint = null;
        lock (sync)
        {
            if (disposed || !sessions.TryGetValue(sessionId, out session) || session.Closing ||
                binding.HasValue && session.AccountBinding != binding) return;
            session.Closing = true;
            access = session.Access;
            session.Access = null;
            // Reserve the account before releasing the session lock. A reconnect during
            // synchronous native capture must wait for this exact disconnect checkpoint.
            if (session.Initialized && !session.Failed && !session.Importing && !session.HandoffRetired && CharacterMode(session) != SandboxSscMode.Disabled)
                checkpoint = finalWrites.Reserve(session.AccountId);
        }
        Func<Task>? persist = null;
        try
        {
            session.RestoreCancellation.Cancel();
            if (checkpoint is null) return;
            using var captureCancellation = new CancellationTokenSource();
            var capture = CaptureAsync(session, captureCancellation.Token);
            if (!capture.IsCompletedSuccessfully)
            {
                captureCancellation.Cancel();
                logger.Log(OperationsLogLevel.Warning, "sandboxes",
                    ServerText($"SSC disconnect checkpoint failed for slot {session.PlayerId.Slot}."),
                    correlationId: session.SessionId.ToString());
                return;
            }
            var result = capture.Result;
            if (result is { Succeeded: true, Payload: { } payload })
                persist = async () => { using (access) await PersistClosedAsync(session, payload).ConfigureAwait(false); };
            else
                logger.Log(OperationsLogLevel.Warning, "sandboxes",
                    ServerText($"SSC checkpoint failed for slot {session.PlayerId.Slot}: {result.ErrorCode}."),
                    correlationId: session.SessionId.ToString());
        }
        finally
        {
            if (persist is null) access?.Dispose();
            checkpoint?.SetResult(persist);
        }
    }

    private void OnClosed(PlayerSessionClosed closed)
    {
        SessionState? session;
        lock (sync)
        {
            if (!sessions.Remove(closed.SessionId, out session) || session is null) return;
            session.Closing = true;
        }

        if (session.Player.Connection?.TransferId is Guid id) admissions?.CompleteArrival(id, false);
        session.RestoreCancellation.Cancel();
        session.Access?.Dispose();
    }

    private static int NextRetrySeconds(int previous) => Math.Clamp(previous * 2, 2, 30);

    private async Task PersistClosedAsync(SessionState session, string payload)
    {
        try
        {
            // Closing prevents new writers. Wait for any active checkpoint, then pin its revision
            // across retries, including a lost acknowledgement after a successful commit.
            long revision;
            lock (session.WriteSync)
            {
                if (session.Failed) return;
                revision = session.Revision;
            }
            var started = timeProvider.GetTimestamp();
            var limit = TimeSpan.FromMinutes(5);
            int seconds = 0;
            SandboxSscWriteResult saved;
            while (true)
            {
                try
                {
                    saved = CharacterStore(session).Save(session.AccountId, worldId, CharacterMode(session), payload,
                        revision, timeProvider.GetUtcNow());
                    break;
                }
                catch (Exception ex) when (ex is IOException or TimeoutException)
                {
                    var remaining = limit - timeProvider.GetElapsedTime(started);
                    if (remaining <= TimeSpan.Zero || stopping.IsCancellationRequested) throw;
                    if (seconds == 0)
                        logger.Log(OperationsLogLevel.Warning, "sandboxes",
                            ServerText($"SSC disconnect checkpoint pending for slot {session.PlayerId.Slot}. Retrying for up to five minutes."),
                            ex, correlationId: session.SessionId.ToString());
                    seconds = NextRetrySeconds(seconds);
                    var delay = TimeSpan.FromSeconds(seconds);
                    try { await Task.Delay(delay < remaining ? delay : remaining, timeProvider, stopping.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (stopping.IsCancellationRequested) { /* One last attempt on shutdown. */ }
                    if (timeProvider.GetElapsedTime(started) >= limit) throw;
                }
            }
            if (saved.Status == SandboxSscWriteStatus.Conflict)
            {
                logger.Log(
                    OperationsLogLevel.Error,
                    "sandboxes",
                    ServerText($"SSC disconnect checkpoint conflicted for slot {session.PlayerId.Slot}; newer persisted state was preserved."),
                    correlationId: session.SessionId.ToString());
            }
            else if (!saved.IsSuccess)
                logger.Log(OperationsLogLevel.Error, "sandboxes",
                    ServerText($"SSC disconnect checkpoint rejected for slot {session.PlayerId.Slot}: {saved.ErrorCode}."),
                    correlationId: session.SessionId.ToString());
        }
        catch (Exception ex)
        {
            logger.Log(
                OperationsLogLevel.Warning,
                "sandboxes",
                ServerText($"SSC disconnect checkpoint failed for slot {session.PlayerId.Slot}."),
                ex,
                correlationId: session.SessionId.ToString());
        }
    }

    private async Task FailAsync(
        SessionState session,
        string code,
        string message,
        CancellationToken cancellationToken)
    {
        session.Failed = true;
        logger.Log(
            OperationsLogLevel.Error,
            "sandboxes",
            ServerText($"Sandbox session for slot {session.PlayerId.Slot} failed: {code}."),
            correlationId: session.SessionId.ToString());
        // Primary persistence is a foundation, not full character authority. Never
        // kick a newly authenticated tenure for a stale persistence failure.
        if (!session.Binding.HasValue && IsCurrent(session) &&
            (session.AccountBinding.HasValue || !accounts.TryGetBinding(session.Player, out _)))
            await playerOperations.KickAsync(session.Player, message, cancellationToken).ConfigureAwait(false);
    }

    internal sealed class SessionState(
        PlayerSessionId sessionId,
        PlayerSnapshot player,
        string accountId,
        DateTimeOffset now,
        PlayerAccountBinding? binding)
    {
        public PlayerSessionId SessionId { get; } = sessionId;
        public PlayerSnapshot Player { get; } = player;
        public PlayerId PlayerId => Player.Id;
        public string AccountId { get; } = accountId;
        public PlayerAccountBinding? Binding { get; } = binding;
        public IDisposable? Access { get; set; }
        private TransferBinding? transferBinding;
        public PlayerAccountBinding? AccountBinding => Binding ?? Volatile.Read(ref transferBinding)?.Value;
        public void SetTransferBinding(PlayerAccountBinding value) => Volatile.Write(ref transferBinding, new(value));
        public long Revision { get; set; }
        public DateTimeOffset LastCheckpoint { get; set; } = now;
        public bool PendingRestore = true;
        public DateTimeOffset RetryAt { get; set; }
        private int retrySeconds;
        public void DelayRetry(DateTimeOffset now)
        {
            retrySeconds = NextRetrySeconds(retrySeconds);
            RetryAt = now.AddSeconds(retrySeconds);
        }
        public void ClearDelay()
        {
            retrySeconds = 0;
            RetryAt = default;
        }
        public volatile Task<bool>? Delivery;
        private volatile bool initialized;
        public bool Initialized
        {
            get => initialized || Delivery is { IsCompletedSuccessfully: true, Result: true };
            set => initialized = value;
        }
        public bool ArrivalReported;
        public volatile bool Failed;
        public volatile bool Closing;
        public volatile bool Importing;
        public volatile bool HandoffPending;
        public volatile bool HandoffRetired;
        public CancellationTokenSource RestoreCancellation { get; } = new();
        public object WriteSync { get; } = new();
        public SemaphoreSlim OperationGate { get; } = new(1, 1);
        private sealed record TransferBinding(PlayerAccountBinding Value);
    }
}

internal readonly record struct SscManagementResult(bool Succeeded, string? ErrorCode = null)
{
    public static SscManagementResult Success => new(true);
    public static SscManagementResult Failure(string errorCode) => new(false, errorCode);
}
