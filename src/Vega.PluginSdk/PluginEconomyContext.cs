using System.Globalization;
using Vega.Contracts.Accounts;

namespace Vega.PluginSdk;

/// <summary>Explicit economy provider. No default provider or fallback ledger is implied.</summary>
public sealed record EconomyProviderAddress(string Plugin, int Version = 1);
public enum EconomyOwnerKind { Player, System }

/// <summary>A stable owner in an explicit economy scope and currency. Amounts use exact decimal units.</summary>
public sealed record EconomyWalletRef(string Scope, string Currency, EconomyOwnerKind OwnerKind, string OwnerKey)
{
    public static EconomyWalletRef ForAccount(string scope, string currency, AccountId account) =>
        new(scope, currency, EconomyOwnerKind.Player, account.Value.ToString(CultureInfo.InvariantCulture));
    public static EconomyWalletRef ForSystem(string scope, string currency, string key) =>
        new(scope, currency, EconomyOwnerKind.System, key);
}

public enum EconomyCapability { Read, Transfer, Execute, Reserve, Settle, Cancel, ReadOperation }
public enum EconomyStatus { Applied, AlreadyApplied, NotFound, InvalidRequest, InsufficientFunds, Conflict, RecoveryRequired, Unavailable, AccessDenied }
public enum EconomyOperationState { Reserved, Committed, Cancelled, Failed }

public sealed record EconomyBalance(decimal Balance, decimal Reserved)
{
    public decimal Available => Balance - Reserved;
}
public sealed record EconomyChange(EconomyWalletRef Wallet, decimal Amount);
public sealed record EconomyConsumption(string ReservationId, decimal Amount);
public sealed record EconomyTransferRequest(string OperationId, EconomyWalletRef Source, EconomyWalletRef Target, decimal Amount);
public sealed record EconomyExecuteRequest(string OperationId, EconomyChange[] Changes, string? Metadata = null);
public sealed record EconomyReserveRequest(string OperationId, EconomyWalletRef Wallet, decimal Amount);
public sealed record EconomySettleRequest(string OperationId, EconomyConsumption[] Consumptions, EconomyChange[] Credits);
/// <summary>Cancellation itself has a stable operation ID, separate from the reservation it releases.</summary>
public sealed record EconomyCancelRequest(string OperationId, string ReservationId);
public sealed record EconomyOperationQuery(string OperationId);
public sealed record EconomyOperationReceipt(string OperationId, EconomyOperationState State);
public sealed record EconomyBalanceResult(EconomyStatus Status, EconomyBalance? Balance = null);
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
    ValueTask<EconomyBalanceResult> GetBalanceAsync(PluginServiceCaller caller, EconomyWalletRef wallet, CancellationToken ct);
    ValueTask<EconomyResult> TransferAsync(PluginServiceCaller caller, EconomyTransferRequest request, CancellationToken ct);
    ValueTask<EconomyResult> ExecuteAsync(PluginServiceCaller caller, EconomyExecuteRequest request, CancellationToken ct);
    ValueTask<EconomyResult> ReserveAsync(PluginServiceCaller caller, EconomyReserveRequest request, CancellationToken ct);
    ValueTask<EconomyResult> SettleAsync(PluginServiceCaller caller, EconomySettleRequest request, CancellationToken ct);
    ValueTask<EconomyResult> CancelAsync(PluginServiceCaller caller, EconomyCancelRequest request, CancellationToken ct);
    ValueTask<EconomyResult> GetOperationAsync(PluginServiceCaller caller, EconomyOperationQuery request, CancellationToken ct);
}

public interface IPluginEconomy
{
    /// <summary>Registers one provider under this plugin's name and wire version.
    /// Missing or empty capability grants deny all callers for that capability.</summary>
    void Register(int version, IPluginEconomyProvider provider,
        IReadOnlyDictionary<EconomyCapability, IReadOnlyCollection<string>> grants);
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
    public EconomyProviderAddress Address { get; }
    private ValueTask<PluginServiceResult<TResponse>> Call<TRequest, TResponse>(string name, TRequest request, CancellationToken ct) =>
        services.Bind<TRequest, TResponse>(new(Address.Plugin, "economy." + name, Address.Version)).CallAsync(request, ct);

    public ValueTask<PluginServiceResult<EconomyBalanceResult>> GetBalanceAsync(EconomyWalletRef wallet, CancellationToken ct = default) =>
        Call<EconomyWalletRef, EconomyBalanceResult>("balance", wallet, ct);
    public ValueTask<PluginServiceResult<EconomyResult>> TransferAsync(EconomyTransferRequest request, CancellationToken ct = default) =>
        Call<EconomyTransferRequest, EconomyResult>("transfer", request, ct);
    public ValueTask<PluginServiceResult<EconomyResult>> ExecuteAsync(EconomyExecuteRequest request, CancellationToken ct = default) =>
        Call<EconomyExecuteRequest, EconomyResult>("execute", request, ct);
    public ValueTask<PluginServiceResult<EconomyResult>> ReserveAsync(EconomyReserveRequest request, CancellationToken ct = default) =>
        Call<EconomyReserveRequest, EconomyResult>("reserve", request, ct);
    public ValueTask<PluginServiceResult<EconomyResult>> SettleAsync(EconomySettleRequest request, CancellationToken ct = default) =>
        Call<EconomySettleRequest, EconomyResult>("settle", request, ct);
    public ValueTask<PluginServiceResult<EconomyResult>> CancelAsync(EconomyCancelRequest request, CancellationToken ct = default) =>
        Call<EconomyCancelRequest, EconomyResult>("cancel", request, ct);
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
