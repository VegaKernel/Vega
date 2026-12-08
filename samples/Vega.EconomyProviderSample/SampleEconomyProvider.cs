using Vega.Contracts.Modules;
using Vega.PluginSdk;

namespace Vega.EconomyProviderSample;

// Deliberately read-only. This sample is not a production ledger.
// A real provider must own durable atomic transactions and operation receipts.
[ApiVersion(1, 0)]
public sealed class SampleEconomyProvider : VegaPlugin, IPluginEconomyProvider
{
    public override VegaModuleDescriptor Descriptor { get; } =
        new("Vega.Samples.EconomyProvider", "1.0.0", ["Vega.PluginSdk"]);

    protected override void Configure()
    {
        Economy.Register(1, this, new Dictionary<EconomyCapability, IReadOnlyCollection<string>>
        {
            [EconomyCapability.Read] = new[] { "Vega.Samples.Usability" }
        });
    }

    public ValueTask<EconomyBalanceResult> GetBalanceAsync(PluginServiceCaller caller, EconomyWalletRef wallet, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool valid = wallet is not null && wallet.Scope == "demo" && wallet.Currency == "gold" &&
            wallet.OwnerKind == EconomyOwnerKind.Player && int.TryParse(wallet.OwnerKey, out int account) && account > 0;
        return ValueTask.FromResult(valid
            ? new EconomyBalanceResult(EconomyStatus.Applied, new(125m, 25m))
            : new EconomyBalanceResult(EconomyStatus.InvalidRequest));
    }

    private static ValueTask<EconomyResult> Denied() => ValueTask.FromResult(new EconomyResult(EconomyStatus.AccessDenied));
    public ValueTask<EconomyResult> TransferAsync(PluginServiceCaller caller, EconomyTransferRequest request, CancellationToken ct) => Denied();
    public ValueTask<EconomyResult> ExecuteAsync(PluginServiceCaller caller, EconomyExecuteRequest request, CancellationToken ct) => Denied();
    public ValueTask<EconomyResult> ReserveAsync(PluginServiceCaller caller, EconomyReserveRequest request, CancellationToken ct) => Denied();
    public ValueTask<EconomyResult> SettleAsync(PluginServiceCaller caller, EconomySettleRequest request, CancellationToken ct) => Denied();
    public ValueTask<EconomyResult> CancelAsync(PluginServiceCaller caller, EconomyCancelRequest request, CancellationToken ct) => Denied();
    public ValueTask<EconomyResult> GetOperationAsync(PluginServiceCaller caller, EconomyOperationQuery request, CancellationToken ct) => Denied();
}
