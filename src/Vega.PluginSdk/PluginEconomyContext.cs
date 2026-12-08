using System.Globalization;
using Vega.Contracts.Accounts;

namespace Vega.PluginSdk;

/// <summary>Explicit economy provider. No default provider or fallback ledger is implied.</summary>
public sealed record EconomyProviderAddress(string Plugin, int Version = 1);
/// <summary>Wallet owner category.</summary>
public enum EconomyOwnerKind
{
    /// <summary>Authenticated account owner.</summary>
    Player,
    /// <summary>Named service or treasury owner.</summary>
    System,
}

/// <summary>A stable owner in an explicit economy scope and currency. Amounts use exact decimal units.</summary>
public sealed record EconomyWalletRef(string Scope, string Currency, EconomyOwnerKind OwnerKind, string OwnerKey)
{
    /// <summary>Creates a wallet reference for an authenticated Vega account.</summary>
    public static EconomyWalletRef ForAccount(string scope, string currency, AccountId account) =>
        new(scope, currency, EconomyOwnerKind.Player, account.Value.ToString(CultureInfo.InvariantCulture));
    /// <summary>Creates a wallet reference for a named system owner.</summary>
    public static EconomyWalletRef ForSystem(string scope, string currency, string key) =>
        new(scope, currency, EconomyOwnerKind.System, key);
}

/// <summary>Independently granted provider capabilities.</summary>
public enum EconomyCapability
{
    /// <summary>Read wallet balances.</summary>
    Read,
    /// <summary>Move funds within one currency and scope.</summary>
    Transfer,
    /// <summary>Apply privileged signed balance changes.</summary>
    Execute,
    /// <summary>Hold available funds.</summary>
    Reserve,
    /// <summary>Consume owned reservations and credit recipients.</summary>
    Settle,
    /// <summary>Release owned reservations.</summary>
    Cancel,
    /// <summary>Read caller-owned operation receipts.</summary>
    ReadOperation,
}
/// <summary>Business outcome returned by the economy provider.</summary>
public enum EconomyStatus
{
    /// <summary>The request was applied or the read succeeded.</summary>
    Applied,
    /// <summary>A matching durable operation was previously applied.</summary>
    AlreadyApplied,
    /// <summary>Requested resource does not exist.</summary>
    NotFound,
    /// <summary>The request is malformed or violates a business rule.</summary>
    InvalidRequest,
    /// <summary>Available funds are insufficient.</summary>
    InsufficientFunds,
    /// <summary>The operation ID or resource state conflicts.</summary>
    Conflict,
    /// <summary>The outcome requires reconciliation with the original operation ID.</summary>
    RecoveryRequired,
    /// <summary>The provider cannot currently process the request.</summary>
    Unavailable,
    /// <summary>The provider rejected business-level authorization.</summary>
    AccessDenied,
}
/// <summary>Durable operation lifecycle.</summary>
public enum EconomyOperationState
{
    /// <summary>Funds remain held.</summary>
    Reserved,
    /// <summary>Operation completed.</summary>
    Committed,
    /// <summary>Reservation released.</summary>
    Cancelled,
    /// <summary>Operation failed without applying the requested changes.</summary>
    Failed,
}

/// <summary>Total and reserved balance snapshot in currency units.</summary>
public sealed record EconomyBalance(decimal Balance, decimal Reserved)
{
    /// <summary>Funds not held by reservations.</summary>
    public decimal Available => Balance - Reserved;
}
/// <summary>A signed adjustment to a wallet.</summary>
public sealed record EconomyChange(EconomyWalletRef Wallet, decimal Amount);
/// <summary>Positive amount to consume from a caller-owned reservation.</summary>
public sealed record EconomyConsumption(string ReservationId, decimal Amount);
/// <summary>Atomic same-currency transfer with a stable operation ID.</summary>
public sealed record EconomyTransferRequest(string OperationId, EconomyWalletRef Source, EconomyWalletRef Target, decimal Amount);
/// <summary>Privileged atomic batch of signed adjustments with a stable operation ID.</summary>
public sealed record EconomyExecuteRequest(string OperationId, EconomyChange[] Changes, string? Metadata = null);
/// <summary>Reserve a positive amount of available funds.</summary>
public sealed record EconomyReserveRequest(string OperationId, EconomyWalletRef Wallet, decimal Amount);
/// <summary>Atomically consume reservations and credit recipients.</summary>
public sealed record EconomySettleRequest(string OperationId, EconomyConsumption[] Consumptions, EconomyChange[] Credits);
/// <summary>Cancellation itself has a stable operation ID, separate from the reservation it releases.</summary>
public sealed record EconomyCancelRequest(string OperationId, string ReservationId);
/// <summary>Query the durable state of a caller-owned operation.</summary>
public sealed record EconomyOperationQuery(string OperationId);
/// <summary>Stable caller-visible operation identifier and durable state.</summary>
public sealed record EconomyOperationReceipt(string OperationId, EconomyOperationState State);
/// <summary>Business result of a balance read.</summary>
public sealed record EconomyBalanceResult(EconomyStatus Status, EconomyBalance? Balance = null);
/// <summary>Business result of a financial operation or receipt lookup.</summary>
public sealed record EconomyResult(EconomyStatus Status, EconomyOperationReceipt? Receipt = null, string? Message = null);

/// <summary>Provider contract for durable virtual currency. Implementations own authorization of
/// scope, account ownership and operation IDs, exact currency arithmetic and atomic storage.
/// IDs are scoped to the authenticated caller's stable plugin identity. Reject mismatched replays.
/// A transfer conserves one currency in one scope; Execute is privileged signed balance mutation.
/// Settle consumes only owned reservations; credits must conserve the consumed amount per scope/currency
/// unless a separate explicitly authorized issuance operation is used. Never auto-refund an uncertain grant.
/// Methods run in guarded background work and must honor cancellation.</summary>
public interface IPluginEconomyProvider
{
    /// <summary>Reads total and reserved funds.</summary>
    ValueTask<EconomyBalanceResult> GetBalanceAsync(PluginServiceCaller caller, EconomyWalletRef wallet, CancellationToken ct);
    /// <summary>Transfers funds atomically within the same scope and currency.</summary>
    ValueTask<EconomyResult> TransferAsync(PluginServiceCaller caller, EconomyTransferRequest request, CancellationToken ct);
    /// <summary>Applies privileged signed changes atomically.</summary>
    ValueTask<EconomyResult> ExecuteAsync(PluginServiceCaller caller, EconomyExecuteRequest request, CancellationToken ct);
    /// <summary>Durably reserves available funds.</summary>
    ValueTask<EconomyResult> ReserveAsync(PluginServiceCaller caller, EconomyReserveRequest request, CancellationToken ct);
    /// <summary>Atomically consumes reservations and credits recipients.</summary>
    ValueTask<EconomyResult> SettleAsync(PluginServiceCaller caller, EconomySettleRequest request, CancellationToken ct);
    /// <summary>Releases a reservation with a stable cancellation ID.</summary>
    ValueTask<EconomyResult> CancelAsync(PluginServiceCaller caller, EconomyCancelRequest request, CancellationToken ct);
    /// <summary>Reads the receipt for a stable caller-owned operation.</summary>
    ValueTask<EconomyResult> GetOperationAsync(PluginServiceCaller caller, EconomyOperationQuery request, CancellationToken ct);
}

/// <summary>Registers economy providers and binds clients to explicit addresses.</summary>
public interface IPluginEconomy
{
    /// <summary>Registers one provider under this plugin's name and wire version.
    /// Missing or empty capability grants deny all callers for that capability.</summary>
    void Register(int version, IPluginEconomyProvider provider,
        IReadOnlyDictionary<EconomyCapability, IReadOnlyCollection<string>> grants);
    /// <summary>Binds a client without retaining a provider instance.</summary>
    PluginEconomyClient Bind(EconomyProviderAddress address);
}

/// <summary>Typed client over host-owned, versioned service endpoints. Failed or cancelled write
/// calls may have committed: reconcile with the same operation ID, never retry using a new ID.</summary>
public sealed class PluginEconomyClient
{
    private readonly IPluginServices services;
    internal PluginEconomyClient(IPluginServices services, EconomyProviderAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentException.ThrowIfNullOrWhiteSpace(address.Plugin);
        if (address.Version < 1) throw new ArgumentOutOfRangeException(nameof(address));
        this.services = services;
        Address = address;
    }
    /// <summary>Explicit provider name and version.</summary>
    public EconomyProviderAddress Address { get; }
    private ValueTask<PluginServiceResult<TResponse>> Call<TRequest, TResponse>(string name, TRequest request, CancellationToken ct) =>
        services.Bind<TRequest, TResponse>(new(Address.Plugin, "economy." + name, Address.Version)).CallAsync(request, ct);

    /// <summary>Reads total and reserved funds.</summary>
    public ValueTask<PluginServiceResult<EconomyBalanceResult>> GetBalanceAsync(EconomyWalletRef wallet, CancellationToken ct = default) =>
        Call<EconomyWalletRef, EconomyBalanceResult>("balance", wallet, ct);
    /// <summary>Transfers funds atomically within the same scope and currency.</summary>
    public ValueTask<PluginServiceResult<EconomyResult>> TransferAsync(EconomyTransferRequest request, CancellationToken ct = default) =>
        Call<EconomyTransferRequest, EconomyResult>("transfer", request, ct);
    /// <summary>Applies privileged signed changes atomically.</summary>
    public ValueTask<PluginServiceResult<EconomyResult>> ExecuteAsync(EconomyExecuteRequest request, CancellationToken ct = default) =>
        Call<EconomyExecuteRequest, EconomyResult>("execute", request, ct);
    /// <summary>Durably reserves available funds.</summary>
    public ValueTask<PluginServiceResult<EconomyResult>> ReserveAsync(EconomyReserveRequest request, CancellationToken ct = default) =>
        Call<EconomyReserveRequest, EconomyResult>("reserve", request, ct);
    /// <summary>Atomically consumes reservations and credits recipients.</summary>
    public ValueTask<PluginServiceResult<EconomyResult>> SettleAsync(EconomySettleRequest request, CancellationToken ct = default) =>
        Call<EconomySettleRequest, EconomyResult>("settle", request, ct);
    /// <summary>Releases a reservation with a stable cancellation ID.</summary>
    public ValueTask<PluginServiceResult<EconomyResult>> CancelAsync(EconomyCancelRequest request, CancellationToken ct = default) =>
        Call<EconomyCancelRequest, EconomyResult>("cancel", request, ct);
    /// <summary>Reads the receipt for a stable caller-owned operation.</summary>
    public ValueTask<PluginServiceResult<EconomyResult>> GetOperationAsync(EconomyOperationQuery request, CancellationToken ct = default) =>
        Call<EconomyOperationQuery, EconomyResult>("operation", request, ct);
}

internal sealed class PluginEconomy(IPluginServices services) : IPluginEconomy
{
    public PluginEconomyClient Bind(EconomyProviderAddress address) => new(services, address);

    public void Register(int version, IPluginEconomyProvider provider,
        IReadOnlyDictionary<EconomyCapability, IReadOnlyCollection<string>> grants)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(grants);
        if (version < 1) throw new ArgumentOutOfRangeException(nameof(version));
        // Validate and detach all grants before registering any endpoint.
        var allowed = new Dictionary<EconomyCapability, string[]>();
        foreach (var (capability, names) in grants)
        {
            if (!Enum.IsDefined(capability)) throw new ArgumentOutOfRangeException(nameof(grants));
            ArgumentNullException.ThrowIfNull(names);
            var copy = names.ToArray();
            foreach (string name in copy)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(name);
                if (name.Length > 255 || name != name.Trim()) throw new ArgumentException("Invalid caller plugin name.", nameof(grants));
            }
            allowed.Add(capability, copy);
        }
        Register<EconomyWalletRef, EconomyBalanceResult>("balance", EconomyCapability.Read, provider.GetBalanceAsync);
        Register<EconomyTransferRequest, EconomyResult>("transfer", EconomyCapability.Transfer, provider.TransferAsync);
        Register<EconomyExecuteRequest, EconomyResult>("execute", EconomyCapability.Execute, provider.ExecuteAsync);
        Register<EconomyReserveRequest, EconomyResult>("reserve", EconomyCapability.Reserve, provider.ReserveAsync);
        Register<EconomySettleRequest, EconomyResult>("settle", EconomyCapability.Settle, provider.SettleAsync);
        Register<EconomyCancelRequest, EconomyResult>("cancel", EconomyCapability.Cancel, provider.CancelAsync);
        Register<EconomyOperationQuery, EconomyResult>("operation", EconomyCapability.ReadOperation, provider.GetOperationAsync);

        void Register<TRequest, TResponse>(string name, EconomyCapability capability,
            Func<PluginServiceCaller, TRequest, CancellationToken, ValueTask<TResponse>> callback) =>
            services.RegisterAuthorized("economy." + name, version,
                allowed.TryGetValue(capability, out var names) ? names : [], callback);
    }
}
