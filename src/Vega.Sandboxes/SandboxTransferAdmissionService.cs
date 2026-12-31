using static Vega.Contracts.Localization.VegaText;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Vega.Contracts.Networking;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.Sandboxes;

/// <summary>
/// Shared, short-lived rendezvous used when Dimensions switches a client between Vega processes.
/// Dimensions' manual-switch packet only carries host and port, so admission is correlated by the
/// trusted forwarded client address and exact opaque client UUID instead of being exposed to the client.
/// </summary>
public sealed class SandboxTransferAdmissionService : ISandboxTransferAdmissionService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly object sync = new();
    private readonly string path;
    private readonly string lockPath;
    private readonly ISandboxTransferTicketService tickets;
    private readonly ISandboxSscStore? sscStore;
    private readonly Guid instanceId;
    private readonly ISandboxDirectory? directory;
    // A receipt belongs only to this launch. Reading it never consumes a ticket or replays SSC.
    private readonly Dictionary<Guid, (WorldId Source, DateTimeOffset Expires, bool? Ready)> arrivals = [];
    private readonly Lock arrivalLock = new();
    private byte[]? cachedJson;
    private PersistedState? cachedState;

    public SandboxTransferAdmissionService(
        string path,
        ISandboxTransferTicketService tickets,
        ISandboxSscStore? sscStore = null,
        Guid instanceId = default,
        ISandboxDirectory? directory = null)
    {
        this.path = Path.GetFullPath(path);
        lockPath = this.path + ".lock";
        this.tickets = tickets ?? throw new ArgumentNullException(nameof(tickets));
        this.sscStore = sscStore;
        this.instanceId = instanceId;
        this.directory = directory;
    }

    public SandboxTransferAdmissionResult Register(
        SandboxTransferTicket ticket,
        string effectiveEndpoint,
        string clientUuid,
        DateTimeOffset now)
    {
        if (ticket.ExpiresAt <= now)
        {
            return Reject("sandbox.transfer.expired", GetText("Transfer ticket is already expired."));
        }

        if (!TryNormalizeEndpoint(effectiveEndpoint, out string endpoint) ||
            !ClientUuidToken.IsValid(clientUuid))
        {
            return Reject("sandbox.transfer.identity_invalid", GetText("Transfer identity is incomplete or invalid."));
        }

        if (tickets is ISandboxTransferTicketVerifier verifier)
        {
            var validation = verifier.Validate(ticket, ticket.TargetWorldId, now);
            if (validation != SandboxTransferValidationStatus.Accepted) return InvalidTicket(validation);
        }

        // Never call the supervisor while holding the interprocess admission lock.
        SandboxStatus? target = null;
        if (directory is not null && ticket.TargetWorldId != WorldId.Primary)
        {
            target = directory.Snapshot().FirstOrDefault(s => s.Descriptor.WorldId == ticket.TargetWorldId);
            if (target is not { State: SandboxLifecycleState.Ready } || target.InstanceId != ticket.TargetInstanceId)
                return Reject("sandbox.transfer.not_ready", GetText("Target world is not ready."));
        }
        return WithLockedState(state =>
        {
            Prune(state, now);
            if (state.ClosedTickets.ContainsKey(ticket.TicketId)) return MissingAdmission();
            var existing = state.Admissions.Find(candidate => candidate.Ticket.TicketId == ticket.TicketId);
            if (existing is not null)
                return existing.Ticket == ticket && existing.Matches(ticket.TargetWorldId, endpoint, clientUuid)
                    ? new SandboxTransferAdmissionResult(true) : MissingAdmission();

            // Two sources can see the same final vacancy. Claim it before either tells
            // Dimensions to disconnect the player from their current world.
            if (target is not null)
            {
                int pending = state.Admissions.Count(a => a.Ticket.TargetInstanceId == ticket.TargetInstanceId &&
                    !a.Matches(ticket.TargetWorldId, endpoint, clientUuid));
                pending += state.Joining.Values.Count(j => j.Instance == ticket.TargetInstanceId &&
                    (j.ConfirmedAt is null || target.LastHeartbeatAt is null || target.LastHeartbeatAt < j.ConfirmedAt));
                if (target.OnlinePlayers + pending >= target.Descriptor.PlayerCapacity)
                    return Reject("sandbox.transfer.full", GetText("Target world is full."));
            }

            // A freshly issued transfer supersedes any older pending grant for this identity.
            for (int i = state.Admissions.Count - 1; i >= 0; i--)
                if (state.Admissions[i].Matches(ticket.TargetWorldId, endpoint, clientUuid)) state.Close(i);
            state.Admissions.Add(new PersistedAdmission(
                ticket,
                endpoint,
                clientUuid,
                now));
            return new SandboxTransferAdmissionResult(true);
        });
    }

    public void Withdraw(Guid ticketId) => WithLockedState(state =>
    {
        int index = state.Admissions.FindIndex(entry => entry.Ticket.TicketId == ticketId);
        if (index >= 0) state.Close(index);
        return new SandboxTransferAdmissionResult(true);
    });

    public SandboxTransferAdmissionResult Consume(
        WorldId receivingWorldId,
        string effectiveEndpoint,
        string clientUuid,
        DateTimeOffset now)
    {
        if (!TryNormalizeEndpoint(effectiveEndpoint, out string endpoint) ||
            !ClientUuidToken.IsValid(clientUuid))
        {
            return Reject("sandbox.transfer.identity_invalid", GetText("Transfer identity is incomplete or invalid."));
        }

        long started = Stopwatch.GetTimestamp();
        var lookup = WithLockedState(state =>
        {
            var admission = state.Admissions.Find(candidate => candidate.Ticket.ExpiresAt > now &&
                candidate.Matches(receivingWorldId, endpoint, clientUuid));
            return admission is null ? MissingAdmission() : new SandboxTransferAdmissionResult(true, Ticket: admission.Ticket);
        }, write: false);
        if (lookup.Ticket is not { } ticket) return lookup;
        // The same endpoint and world name may now belong to another process.
        // Check the receiving launch before claiming the admission or committing SSC.
        if (ticket.TargetInstanceId != instanceId) return InvalidTicket(SandboxTransferValidationStatus.WrongTarget);

        // A signed SSC admission is consumed by the durable single-use grant below.
        // Retain it until the store acknowledges both character revisions.
        var recoverable = ticket.SscLeaseId.HasValue && tickets is ISandboxTransferTicketVerifier
            ? sscStore as ISandboxSscAdmissionStore : null;
        var validation = recoverable is not null
            ? ((ISandboxTransferTicketVerifier)tickets).Validate(ticket, receivingWorldId, now)
            : tickets.ValidateAndConsume(ticket, receivingWorldId, now);
        if (validation != SandboxTransferValidationStatus.Accepted) return InvalidTicket(validation);

        if (ticket.SscLeaseId is Guid leaseId)
        {
            if (sscStore is null)
            {
                return Reject("sandbox.ssc.store_unavailable", GetText("SSC persistence is unavailable on the receiving process."));
            }

            var committed = recoverable is not null
                ? recoverable.CommitTransfer(leaseId, ticket.AccountId, receivingWorldId, now, ticket.TicketId)
                : sscStore.CommitTransfer(leaseId, ticket.AccountId, receivingWorldId, now);
            if (!committed.Accepted)
            {
                return Reject(
                    committed.ErrorCode ?? "sandbox.ssc.commit_failed",
                    committed.Message ?? GetText("SSC transfer commit failed."));
            }
        }

        var consumed = WithLockedState(state =>
        {
            if (ticket.ExpiresAt <= now + Stopwatch.GetElapsedTime(started))
                return Reject("sandbox.transfer.expired", GetText("Transfer ticket is already expired."));
            int index = state.Admissions.FindIndex(entry => entry.Ticket == ticket &&
                entry.Matches(receivingWorldId, endpoint, clientUuid));
            if (index < 0) return MissingAdmission();
            state.Close(index);
            if (directory is not null && ticket.TargetWorldId != WorldId.Primary)
                state.Joining[ticket.TicketId] = new(instanceId, null);
            return new SandboxTransferAdmissionResult(true, Ticket: ticket);
        });
        if (consumed.Accepted)
        {
            lock (arrivalLock)
            {
                foreach (var entry in arrivals)
                    if (entry.Value.Expires <= now) arrivals.Remove(entry.Key);
                if (arrivals.Count < 4096)
                    arrivals.Add(ticket.TicketId, (ticket.OriginWorldId, ticket.ExpiresAt, null));
            }
        }
        return consumed;
    }

    internal void CompleteArrival(Guid id, bool ready)
    {
        lock (arrivalLock)
            if (arrivals.TryGetValue(id, out var current) && current.Ready is null)
                arrivals[id] = (current.Source, current.Expires, ready);
    }

    internal SandboxPlayerTransferResult? ReadArrival(WorldId source, Guid id)
    {
        lock (arrivalLock)
            return arrivals.TryGetValue(id, out var current) && current.Source == source &&
                current.Expires > DateTimeOffset.UtcNow && current.Ready is bool ready
                ? new(ready, ready ? null : "sandbox.transfer.destination_failed") : null;
    }

    // The destination has consumed the grant but may not yet appear in a heartbeat.
    // Keep the seat charged against older snapshots. A lost reply expires with the ticket.
    internal void ObserveArrival(Guid id, bool joined)
    {
        if (directory is null) return;
        WithLockedState(state =>
        {
            if (state.Joining.TryGetValue(id, out var seat) && seat.ConfirmedAt is null)
            {
                if (joined) state.Joining[id] = seat with { ConfirmedAt = DateTimeOffset.UtcNow };
                else state.Joining.Remove(id);
            }
            return new(true);
        });
    }

    /// <summary>Validate a ticket delivered exclusively by the authenticated local handoff channel.
    /// Unlike Dimensions admission, this does not publish an IP/UUID rendezvous for a new client.</summary>
    public bool ValidateDirect(SandboxTransferTicket ticket, WorldId receivingWorldId, DateTimeOffset now)
    {
        if (ticket.TargetInstanceId != instanceId || tickets is not ISandboxTransferTicketVerifier verifier ||
            verifier.Validate(ticket, receivingWorldId, now) != SandboxTransferValidationStatus.Accepted) return false;
        return WithLockedState(state => new(!state.ClosedTickets.ContainsKey(ticket.TicketId) &&
            !state.Admissions.Any(entry => entry.Ticket.TicketId == ticket.TicketId)), write: false).Accepted;
    }

    /// <summary>Consume a direct handoff only after its source connection has retired. A failed
    /// persistence transaction never authorizes a second live connection with this ticket.</summary>
    public SandboxTransferAdmissionResult ConsumeDirect(SandboxTransferTicket ticket, WorldId receivingWorldId, DateTimeOffset now)
    {
        if (ticket.TargetInstanceId != instanceId) return InvalidTicket(SandboxTransferValidationStatus.WrongTarget);
        if (tickets is not ISandboxTransferTicketVerifier verifier) return MissingAdmission();
        var validation = verifier.Validate(ticket, receivingWorldId, now);
        if (validation != SandboxTransferValidationStatus.Accepted) return InvalidTicket(validation);
        var claimed = WithLockedState(state =>
        {
            Prune(state, now);
            if (state.ClosedTickets.ContainsKey(ticket.TicketId) ||
                state.Admissions.Any(entry => entry.Ticket.TicketId == ticket.TicketId)) return MissingAdmission();
            state.ClosedTickets.Add(ticket.TicketId, ticket.ExpiresAt);
            return new SandboxTransferAdmissionResult(true);
        });
        if (!claimed.Accepted) return claimed;
        if (ticket.SscLeaseId is Guid leaseId)
        {
            if (sscStore is not ISandboxSscAdmissionStore durable)
                return Reject("sandbox.ssc.store_unavailable", GetText("Durable SSC transfer persistence is unavailable."));
            var result = durable.CommitTransfer(leaseId, ticket.AccountId, receivingWorldId, now, ticket.TicketId);
            if (!result.Accepted) return Reject(result.ErrorCode ?? "sandbox.ssc.commit_failed",
                result.Message ?? GetText("SSC transfer commit failed."));
        }
        return new(true, Ticket: ticket);
    }
    private SandboxTransferAdmissionResult WithLockedState(Func<PersistedState, SandboxTransferAdmissionResult> action, bool write = true)
    {
        lock (sync)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using FileStream lease = AcquireFileLock();
            PersistedState state = Load();
            // A failing mutation or atomic replace must never publish a half-mutated cache.
            if (write) cachedState = null;
            SandboxTransferAdmissionResult result = action(state);
            if (write) Save(state);
            return result;
        }
    }

    private FileStream AcquireFileLock()
    {
        IOException? last = null;
        for (int attempt = 0; attempt < 40; attempt++)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                last = ex;
                Thread.Sleep(5);
            }
        }

        throw new IOException(GetText("Sandbox transfer admission store is busy."), last);
    }

    private PersistedState Load()
    {
        if (!File.Exists(path))
        {
            return new PersistedState();
        }

        try
        {
            // Another process can replace the file between lookup and delivery. Compare its
            // bytes under the file lock before reusing a parsed snapshot, including on Windows
            // where length and timestamps can be identical for different writes.
            byte[] json = File.ReadAllBytes(path);
            if (cachedState is not null && json.AsSpan().SequenceEqual(cachedJson)) return cachedState;
            ReadOnlySpan<byte> document = json;
            if (document.StartsWith(Encoding.UTF8.Preamble)) document = document[Encoding.UTF8.Preamble.Length..];
            cachedState = JsonSerializer.Deserialize<PersistedState>(document, JsonOptions) ?? new PersistedState();
            cachedJson = json;
            return cachedState;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(GetText($"Sandbox transfer admission store '{path}' is invalid: {ex.Message}"), ex);
        }
    }

    private void Save(PersistedState state)
    {
        string temporary = path + ".tmp." + Environment.ProcessId;
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
        File.WriteAllBytes(temporary, json);
        File.Move(temporary, path, true);
        cachedJson = json;
        cachedState = state;
    }

    private static void Prune(PersistedState state, DateTimeOffset now)
    {
        state.Admissions.RemoveAll(candidate => candidate.Ticket.ExpiresAt <= now);
        foreach (var (id, expiry) in state.ClosedTickets)
            if (expiry <= now)
            {
                state.ClosedTickets.Remove(id);
                state.Joining.Remove(id);
            }
    }

    private static bool TryNormalizeEndpoint(string value, out string endpoint)
    {
        endpoint = string.Empty;
        if (IPAddress.TryParse(value, out IPAddress? address))
        {
            endpoint = address.ToString();
            return true;
        }

        if (IPEndPoint.TryParse(value, out IPEndPoint? parsed))
        {
            endpoint = parsed.Address.ToString();
            return true;
        }

        return false;
    }

    private static SandboxTransferAdmissionResult InvalidTicket(SandboxTransferValidationStatus validation) =>
        Reject($"sandbox.transfer.{validation.ToString().ToLowerInvariant()}", GetText($"Transfer admission ticket was rejected: {validation}."));

    private static SandboxTransferAdmissionResult MissingAdmission() =>
        Reject("sandbox.transfer.admission_required", GetText("No matching sandbox transfer admission exists."));

    private static SandboxTransferAdmissionResult Reject(string code, string message) =>
        new(false, code, message);

    public sealed class PersistedState
    {
        public List<PersistedAdmission> Admissions { get; init; } = [];
        public Dictionary<Guid, DateTimeOffset> ClosedTickets { get; init; } = [];
        public Dictionary<Guid, JoiningSeat> Joining { get; init; } = [];

        internal void Close(int index)
        {
            var ticket = Admissions[index].Ticket;
            Admissions.RemoveAt(index);
            ClosedTickets[ticket.TicketId] = ticket.ExpiresAt;
        }
    }

    public sealed record JoiningSeat(Guid Instance, DateTimeOffset? ConfirmedAt);

    public sealed record PersistedAdmission(
        SandboxTransferTicket Ticket,
        string EffectiveEndpoint,
        string ClientUuid,
        DateTimeOffset RegisteredAt)
    {
        internal bool Matches(WorldId world, string endpoint, string uuid) => Ticket.TargetWorldId == world &&
            string.Equals(EffectiveEndpoint, endpoint, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(ClientUuid, uuid, StringComparison.Ordinal);
    }
}
