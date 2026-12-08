using System.Text.Json;
using Microsoft.Data.Sqlite;
using NUnit.Framework;
using Vega.Contracts.Operations;
using Vega.Contracts.Accounts;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.Core.Modules;
using Vega.Persistence.Sqlite;
using Vega.Persistence;
using Vega.PluginSdk;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class PluginSdkServicesTests
{

    [Test]
    public async Task TypedServiceUsesWireContractsAndResolvesTheCurrentActivation()
    {
        var registry = new PluginServiceRegistry();
        await using var consumer = Scope("consumer", registry);
        var address = new PluginServiceAddress("Provider", "balance", 1);
        var endpoint = consumer.Services.Bind<ConsumerRequest, ConsumerResponse>(address);
        IPluginServices previousServices;
        await using (var provider = Scope("provider", registry))
        {
            previousServices = provider.Services;
            provider.Services.Register<ProviderRequest, ProviderResponse>("balance", 1, (request, _) => ValueTask.FromResult(new ProviderResponse(request.Account + 10)));
            Assert.That(consumer.Services.Snapshot(), Has.Count.EqualTo(1));
            Assert.Throws<InvalidOperationException>(() => provider.Services.Register<int, int>("Balance", 1, (value, _) => ValueTask.FromResult(value)));
            var result = await endpoint.CallAsync(new ConsumerRequest(42));
            Assert.That(result.Status, Is.EqualTo(PluginServiceStatus.Success));
            Assert.That(result.Value?.Balance, Is.EqualTo(52));
            Assert.That((await consumer.Services.CallAsync<int, int>(address with { Version = 2 }, 42)).Status,
                Is.EqualTo(PluginServiceStatus.Unavailable));
        }

        Assert.That(consumer.Services.Snapshot(), Is.Empty);
        Assert.That((await endpoint.CallAsync(new ConsumerRequest(42))).Status, Is.EqualTo(PluginServiceStatus.Unavailable));
        await using var replacement = Scope("provider", registry);
        replacement.Services.Register<int, int>("balance", 1, (value, _) => ValueTask.FromResult(value + 100));
        Assert.That(previousServices.Snapshot(), Is.Empty);
        Assert.That((await consumer.Services.CallAsync<int, int>(address, 42)).Value, Is.EqualTo(142));
    }

    [Test]
    public async Task RetirementCancelsAndDrainsServiceHandlersAndProviderFaultsStayIsolated()
    {
        var registry = new PluginServiceRegistry();
        await using var consumer = Scope("consumer", registry);
        await using var provider = Scope("provider", registry);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Services.Register<int, int>("fault", 1, (_, _) => throw new InvalidOperationException("fixture"));
        Assert.That((await consumer.Services.CallAsync<int, int>(new("provider", "fault", 1), 0)).Status,
            Is.EqualTo(PluginServiceStatus.Failed));
        Assert.That(provider.Faults.Count, Is.EqualTo(1));
        Assert.That(consumer.Faults.Count, Is.Zero);
        provider.Services.Register<int, int>("wait", 1, async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return 0;
        });
        Task<PluginServiceResult<int>> pending = consumer.Services.CallAsync<int, int>(new("provider", "wait", 1), 0).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await provider.DrainForRetirementAsync(timeout.Token);
        Assert.That((await pending.WaitAsync(timeout.Token)).Status, Is.EqualTo(PluginServiceStatus.Unavailable));
        Assert.That(consumer.Services.Snapshot(), Is.Empty);
    }

    [Test]
    public async Task AuthorizedServicesUseHostCallerIdentityAndDetachedGrants()
    {
        var registry = new PluginServiceRegistry();
        await using var consumer = Scope("Shop", registry);
        await using var other = Scope("Other", registry);
        await using var provider = Scope("Wallet", registry);
        var allowed = new List<string> { "shop" };
        int invoked = 0;
        provider.Services.RegisterAuthorized<string, string>("restricted", 1, allowed, (caller, payload, _) =>
        {
            invoked++;
            Assert.That(caller.ActivationId, Is.EqualTo(consumer.ActivationId));
            return ValueTask.FromResult(caller.Plugin);
        });
        allowed.Add("Other");
        var address = new PluginServiceAddress("Wallet", "restricted", 1);
        Assert.That((await other.Services.CallAsync<string, string>(address, "Shop")).Status, Is.EqualTo(PluginServiceStatus.AccessDenied));
        Assert.That(invoked, Is.Zero);
        Assert.That((await consumer.Services.CallAsync<string, string>(address, "Other")).Value, Is.EqualTo("Shop"));
        Assert.That(invoked, Is.EqualTo(1));
        provider.Services.RegisterAuthorized<int, int>("closed", 1, [], (_, value, _) => ValueTask.FromResult(value));
        Assert.That((await consumer.Services.CallAsync<int, int>(new("Wallet", "closed", 1), 1)).Status,
            Is.EqualTo(PluginServiceStatus.AccessDenied));
    }

    [Test]
    public async Task EconomyCapabilitiesAreSeparatedAndNeverFallback()
    {
        var registry = new PluginServiceRegistry();
        await using var consumer = Scope("Shop", registry);
        await using var other = Scope("Other", registry);
        var client = ((IVegaPluginContext)consumer).Economy.Bind(new("Wallet"));
        var wallet = EconomyWalletRef.ForAccount("global", "gold", new AccountId(5));
        var request = new EconomyReserveRequest("purchase:1", wallet, 10.25m);
        Assert.That((await client.GetBalanceAsync(wallet)).Status, Is.EqualTo(PluginServiceStatus.Unavailable));
        await using (var provider = Scope("Wallet", registry))
        {
            var implementation = new EconomyFixture();
            ((IVegaPluginContext)provider).Economy.Register(1, implementation,
                new Dictionary<EconomyCapability, IReadOnlyCollection<string>>
                {
                    [EconomyCapability.Read] = new[] { "Shop" },
                    [EconomyCapability.Reserve] = new[] { "Shop" }
                });
            Assert.That((await client.GetBalanceAsync(wallet)).Value?.Balance?.Available, Is.EqualTo(100m));
            Assert.That((await client.ReserveAsync(request)).Value?.Receipt?.OperationId, Is.EqualTo(request.OperationId));
            Assert.That(implementation.LastCaller, Is.EqualTo("Shop"));
            Assert.That((await client.ExecuteAsync(new("mint:1", [new(wallet, 100m)]))).Status, Is.EqualTo(PluginServiceStatus.AccessDenied));
            Assert.That((await ((IVegaPluginContext)other).Economy.Bind(new("Wallet")).ReserveAsync(request)).Status,
                Is.EqualTo(PluginServiceStatus.AccessDenied));
        }
        Assert.That((await client.ReserveAsync(request)).Status, Is.EqualTo(PluginServiceStatus.Unavailable));
    }

    private sealed class EconomyFixture : IPluginEconomyProvider
    {
        public string? LastCaller { get; private set; }
        public ValueTask<EconomyBalanceResult> GetBalanceAsync(PluginServiceCaller caller, EconomyWalletRef wallet, CancellationToken ct) =>
            ValueTask.FromResult(new EconomyBalanceResult(EconomyStatus.Applied, new(110m, 10m)));
        public ValueTask<EconomyResult> ReserveAsync(PluginServiceCaller caller, EconomyReserveRequest request, CancellationToken ct)
        {
            LastCaller = caller.Plugin;
            return ValueTask.FromResult(new EconomyResult(EconomyStatus.Applied, new(request.OperationId, EconomyOperationState.Reserved)));
        }
        public ValueTask<EconomyResult> TransferAsync(PluginServiceCaller caller, EconomyTransferRequest request, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<EconomyResult> ExecuteAsync(PluginServiceCaller caller, EconomyExecuteRequest request, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<EconomyResult> SettleAsync(PluginServiceCaller caller, EconomySettleRequest request, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<EconomyResult> CancelAsync(PluginServiceCaller caller, EconomyCancelRequest request, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<EconomyResult> GetOperationAsync(PluginServiceCaller caller, EconomyOperationQuery request, CancellationToken ct) => throw new NotSupportedException();
    }

    [Test]
    public async Task DurableDocumentsAreOwnerScopedAndBatchCasSurvivesReopen()
    {
        string path = Path.Combine(Path.GetTempPath(), "vega-plugin-documents-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = new SqliteVegaDatabaseOptions(Path.Combine(path, "vega.sqlite3"));
            var first = await SqliteVegaDatabase.OpenAsync(options);
            var registry = new PluginServiceRegistry();
            await using (var owner = Scope("Wallet", registry, first.PluginData))
            {
                await using var other = Scope("Other", registry, first.PluginData);
                var collection = owner.Data.Collection<int>("Wallets");
                var otherCollection = other.Data.Collection<int>("wallets");
                Assert.That(await owner.Data.CommitAsync([collection.Set("Alice", 0, 100),
                    collection.Set("bob", 0, 20)]), Is.True);
                Assert.That(await other.Data.ReadAsync("wallets", "alice"), Is.Null);
                Assert.That(await other.Data.CommitAsync([otherCollection.Set("alice", 0, 7)]), Is.True);
                var alice = (await collection.ReadAsync("alice"))!;
                var bob = (await collection.ReadAsync("bob"))!;
                Assert.That(alice.Value, Is.EqualTo(100));
                Assert.That(await owner.Data.CommitAsync([collection.Set("alice", alice.Revision, 90),
                    collection.Set("bob", bob.Revision + 1, 30)]), Is.False);
                Assert.That((await collection.ReadAsync("alice"))!.Value, Is.EqualTo(100));
                Assert.That(await owner.Data.CommitAsync([collection.Set("alice", alice.Revision, 90),
                    collection.Set("bob", bob.Revision, 30)]), Is.True);
                Assert.That((await owner.Data.ListAsync("wallets", limit: 1)).Single().Key, Is.EqualTo("alice"));
                Assert.That((await owner.Data.ListAsync("wallets", afterKey: "alice")).Single().Key, Is.EqualTo("bob"));
            }

            var reopened = await SqliteVegaDatabase.OpenAsync(options);
            await using var reloaded = Scope("wallet", registry, reopened.PluginData);
            var wallets = reloaded.Data.Collection<int>("wallets");
            var current = (await wallets.ReadAsync("alice"))!;
            Assert.That(current.Value, Is.EqualTo(90));
            Assert.That(await wallets.TryDeleteAsync("alice", current.Revision), Is.True);
            Assert.That(await reloaded.Data.ReadAsync("wallets", "alice"), Is.Null);
            Assert.That(await wallets.TrySetAsync("alice", 0, 100), Is.True);
            Assert.That(await wallets.TryDeleteAsync("alice", current.Revision), Is.False,
                "An old CAS revision cannot delete the newly created record.");
            Assert.That(await wallets.ReadAsync("alice"), Is.Not.Null);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
    }

    private static HotModuleRegistrationScope Scope(string name, PluginServiceRegistry registry,
        Vega.Contracts.Modules.IPluginDocumentStore? documents = null) => new(
            new(new CommandDispatcher([]), new Logger()) { Extensions = new(Documents: documents) },
            new(name, Path.GetTempPath()),
            registry);

    [Test]
    public async Task NamedNpcEconomyChecksActorOwnerBeforeCallingProvider()
    {
        var provider = new NpcCallerProbe();
        var router = new PluginNpcEconomyRegistry(new NpcCallerProbe());
        await using var plugin = new HotModuleRegistrationScope(
            new(new CommandDispatcher([]), new Logger()) { Extensions = new(NpcEconomy: router) },
            new("Wallet", Path.GetTempPath()));
        var names = new List<string> { "Shop" };
        plugin.NpcEconomy.RegisterAuthorized("wallet", 1, provider,
            new Dictionary<NpcEconomyCapability, IReadOnlyCollection<string>>
            {
                [NpcEconomyCapability.Read] = names,
                [NpcEconomyCapability.Debit] = names,
                [NpcEconomyCapability.Credit] = new[] { "Rewards" }
            });
        names.Add("Intruder");
        var scope = new NpcAccountScope(WorldId.Primary, "merchant", new AccountId(5))
            { EconomyProvider = new("Wallet", "wallet", 1), CallerPlugin = "Shop" };
        var grant = new NpcEconomyPrice("coins", 100);
        Assert.That((await router.CreditAsync(scope, grant, Guid.NewGuid())).Status, Is.EqualTo(NpcEconomyStatus.Unavailable));
        Assert.That((await router.CreditAsync(scope with { CallerPlugin = null }, grant, Guid.NewGuid())).Status, Is.EqualTo(NpcEconomyStatus.Unavailable));
        Assert.That(provider.Calls, Is.Zero);
        Assert.That((await router.CreditAsync(scope with { CallerPlugin = "Rewards" }, grant, Guid.NewGuid())).Status, Is.EqualTo(NpcEconomyStatus.Applied));
        Assert.That(provider.LastCaller, Is.EqualTo("Rewards"));
        Assert.That((await router.ReadBalanceAsync(scope, "coins")).Balance, Is.EqualTo(100));
        Assert.That(provider.LastCaller, Is.EqualTo("Shop"));
        var op = Guid.NewGuid();
        Assert.That((await router.ReserveDebitAsync(scope with { CallerPlugin = "Intruder" }, grant, op)).Status, Is.EqualTo(NpcEconomyStatus.Unavailable));
        Assert.That((await router.ReserveDebitAsync(scope, grant, op)).Status, Is.EqualTo(NpcEconomyStatus.Applied));
        Assert.That(await router.FinalizeDebitAsync(scope with { CallerPlugin = "Intruder" }, op, true), Is.False);
        Assert.That(await router.FinalizeDebitAsync(scope, op, true), Is.True);
        Assert.That(provider.Calls, Is.EqualTo(4));
    }

    private sealed class NpcCallerProbe : INpcEconomyProvider
    {
        public int Calls { get; private set; }
        public string? LastCaller { get; private set; }
        private void Observe(NpcAccountScope scope) { Calls++; LastCaller = scope.CallerPlugin; }
        public ValueTask<NpcEconomyBalanceResult> ReadBalanceAsync(NpcAccountScope scope, string currencyId, CancellationToken ct = default)
        { Observe(scope); return ValueTask.FromResult(new NpcEconomyBalanceResult(NpcEconomyStatus.Applied, 100)); }
        public ValueTask<NpcEconomyBalanceResult> CreditAsync(NpcAccountScope scope, NpcEconomyPrice credit, Guid operationId, CancellationToken ct = default)
        { Observe(scope); return ValueTask.FromResult(new NpcEconomyBalanceResult(NpcEconomyStatus.Applied, 100)); }
        public ValueTask<NpcEconomyReservationResult> ReserveDebitAsync(NpcAccountScope scope, NpcEconomyPrice price, Guid operationId, CancellationToken ct = default)
        { Observe(scope); return ValueTask.FromResult(new NpcEconomyReservationResult(NpcEconomyStatus.Applied, operationId)); }
        public ValueTask<bool> FinalizeDebitAsync(NpcAccountScope scope, Guid operationId, bool committed, CancellationToken ct = default)
        { Observe(scope); return ValueTask.FromResult(true); }
    }

    [Test]
    public async Task NamedNpcEconomyRetirementNeverFallsBackAndPendingReservationSurvivesReplacement()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-named-npc-wallet-" + Guid.NewGuid().ToString("N"));
        try
        {
            var builtin = new FileNpcAccountStore(Path.Combine(root, "builtin"));
            string externalPath = Path.Combine(root, "external");
            var router = new PluginNpcEconomyRegistry(builtin);
            var scope = new NpcAccountScope(WorldId.Primary, "merchant.wallet", new AccountId(5));
            var address = new NpcEconomyProviderAddress("WalletService", "coins", 1);
            var named = scope with { EconomyProvider = address };
            var grant = new NpcEconomyPrice("coins", 100);
            Guid operationId = Guid.NewGuid();
            await router.CreditAsync(scope, grant, Guid.NewGuid());
            Assert.That((await router.ReserveDebitAsync(named, grant, operationId)).Status, Is.EqualTo(NpcEconomyStatus.Unavailable));
            await using (var plugin = new HotModuleRegistrationScope(
                new(new CommandDispatcher([]), new Logger()) { Extensions = new(NpcEconomy: router) },
                new(address.Plugin, root)))
            {
                plugin.NpcEconomy.Register(address.Name, address.Version, new FileNpcAccountStore(externalPath));
                Assert.That(plugin.NpcEconomy.Snapshot().Single(), Is.EqualTo(address));
                await router.CreditAsync(named, grant, Guid.NewGuid());
                Assert.That((await router.ReserveDebitAsync(named, new("coins", 60), operationId)).Status, Is.EqualTo(NpcEconomyStatus.Applied));
            }
            Assert.That(await router.FinalizeDebitAsync(named, operationId, true), Is.False);
            Assert.That((await router.ReadBalanceAsync(scope, "coins")).Balance, Is.EqualTo(100));
            await using (var replacement = new HotModuleRegistrationScope(
                new(new CommandDispatcher([]), new Logger()) { Extensions = new(NpcEconomy: router) },
                new(address.Plugin, root)))
            {
                replacement.NpcEconomy.Register(address.Name, address.Version, new FileNpcAccountStore(externalPath));
                Assert.That((await router.ReserveDebitAsync(named, new("coins", 60), operationId)).Status, Is.EqualTo(NpcEconomyStatus.RecoveryRequired));
                Assert.That(await router.FinalizeDebitAsync(named, operationId, true), Is.True);
                Assert.That((await router.ReserveDebitAsync(named, new("coins", 60), operationId)).Status, Is.EqualTo(NpcEconomyStatus.AlreadyApplied));
                Assert.That((await router.ReadBalanceAsync(named, "coins")).Balance, Is.EqualTo(40));
                Assert.That((await router.ReadBalanceAsync(named with { EconomyProvider = address with { Version = 2 } }, "coins")).Status, Is.EqualTo(NpcEconomyStatus.Unavailable));
            }
            Assert.That((await router.ReadBalanceAsync(scope, "coins")).Balance, Is.EqualTo(100));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    public sealed record ProviderRequest(int Account);
    public sealed record ConsumerRequest(int Account);
    public sealed record ProviderResponse(int Balance);
    public sealed record ConsumerResponse(int Balance);

    private sealed class Logger : IOperationsLogger
    {
        public void Log(OperationsLogLevel level, string source, string text, Exception? exception = null, string? correlationId = null) { }
    }
}
