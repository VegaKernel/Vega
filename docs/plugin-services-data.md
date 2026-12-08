# Inter-plugin services and persistent documents

Two ordinary SDK capabilities are designed for ports of WalletService, NPCShop, RequestManager, session statistics and other TShock plugins that previously depended on a shared in-process singleton or direct access to the server's SQL connection.

## Versioned services

Use `plugin.Services.Register` to implement a named request/reply endpoint. The provider identity is taken from the plugin's module descriptor; consumers specify it explicitly. The wire contract is JSON with an explicit integer version. The provider and consumer can use independent C# DTO types with the same JSON shape, so their collectible load contexts do not need to share a custom DLL.

```csharp
using Vega.PluginSdk;

public record BalanceRequest(int AccountId);
public record BalanceReply(long Amount);

// Provider (descriptor name: WalletService), inside Configure:
var wallets = Data.Collection<BalanceReply>("wallets");
Services.Register<BalanceRequest, BalanceReply>("balance", 1, async (request, token) =>
{
    var record = await wallets.ReadAsync(request.AccountId.ToString(), token);
    return record?.Value ?? new BalanceReply(0);
});

// Consumer (e.g. NPCShop):
var endpoint = Services.Bind<BalanceRequest, BalanceReply>(new("WalletService", "balance", 1));
var result = await endpoint.CallAsync(new BalanceRequest(accountId), token);
if (!result.Succeeded) { /* provider unavailable or call failed */ }
```

- `Snapshot()` lists active addresses only. Callers resolve the current activation on each call, not a stale delegate.
- Do not assume a provider is started ahead of the consumer. A missing service/version, a retired provider or a full provider work queue returns `Unavailable`. A provider handler fault or incompatible reply returns `Failed`; faults are recorded against the provider. Caller cancellation is propagated.
- Vega serializes ordinary DTOs in an activation-local context, avoiding shared reflection caches. Use an explicit wire version for incompatible request/response changes. No exception, provider object or delegate crosses into the consumer.
- Each request and response is limited to 64 KiB of UTF-8 JSON. Calls run in host-tracked background work and are canceled and joined during activation retirement. Handlers must honor their token and use the existing dispatched world/player APIs instead of mutating native state directly. Endpoints are process-local; cluster-wide transport is not implied.
- Ordinary Register endpoints remain open to other installed plugins. Use RegisterAuthorized for privileged endpoints: the host checks an explicit case-insensitive allowlist before deserialization or invocation and supplies the immediate caller's stable descriptor name, activation ID and hosted world. Empty grants deny all; grants are copied at registration. This is a cooperative capability boundary for installed trusted code, not a security sandbox or end-user authentication. A provider still validates business rules and account/scope authorization. AccessDenied is distinct from Unavailable and Failed.

## Provider-neutral virtual economy

Plugins can depend solely on Vega's SDK. A provider registers `Context.Economy.Register(1, provider, grants)` with an `IPluginEconomyProvider`. Grants are per capability (Read, Transfer, Execute, Reserve, Settle, Cancel, ReadOperation), default deny. Configure them explicitly in the provider; Execute can issue/burn money and must not be granted just for transfers. The consumer chooses a stable provider address; no fallback or automatic provider selection.

```csharp
var wallet = EconomyWalletRef.ForAccount("global", "gold", accountId);
var economy = Economy.Bind(new("WalletService"));
var balance = await economy.GetBalanceAsync(wallet, token);
var reservation = await economy.ReserveAsync(new("order:42", wallet, 50m), token);
```

The provider owns its database, currencies, account mapping, scope isolation, atomic transactions, durable operation receipts and exact decimal arithmetic. Use authenticated caller plugin name plus stable operation ID as a durable namespace, never the activation ID. Validate all wallet references, positive amounts, precision, authorization and replay fingerprints. Transfer must conserve one currency/scope; settlement consumes caller-owned reservations and conserves per-currency amounts. Signed Execute is privileged. Failed/cancelled writes can be uncertain: query or retry with the same ID, never create another ID blindly. An unavailable provider never switches to another ledger. The existing INpcEconomyProvider remains independent; a provider may register both adapters over the same storage. This SDK does not implement a ledger, database migration, cross-process transport or automatic user authorization.

The [runnable read-only provider and consumer sample](../samples/Vega.EconomyProviderSample/README.md) demonstrates registration, explicit grants, balance queries and provider retirement without a production ledger.

## Persistent documents

`plugin.Storage` remains the file-based JSON mechanism. `plugin.Data` is backed by the server's configured SQLite, MySQL or PostgreSQL database. It is automatically isolated by the plugin's descriptor name. There is no raw SQL or database connection in the ordinary SDK. Changing the descriptor name changes the owning namespace; keep it stable across releases. Data is shared with the same plugin in processes connected to the same Vega database; include world identity in the collection/key if the records should be world-local.

Documents support typed JSON, revision compare-and-swap, paginated collection enumeration and atomic batches (up to 32 mutations across collections). This supports atomic transfers, for example:

```csharp
var wallets = Data.Collection<BalanceReply>("wallets");
var from = await wallets.ReadAsync("account-1", token);
var to = await wallets.ReadAsync("account-2", token);
if (from?.Value is not { } source || to?.Value is not { } destination || source.Amount < 10)
    return;

bool transferred = await Data.CommitAsync([
    wallets.Set("account-1", from.Revision, new BalanceReply(source.Amount - 10)),
    wallets.Set("account-2", to.Revision, new BalanceReply(checked(destination.Amount + 10)))
], token);
// false = concurrent conflict; read both again and recheck the policy before retrying.
```

- Revision `0` means create only if absent; positive revisions require an exact match. `PluginDataExtensions.Delete` removes a document only at the given revision. Deleting/recreating never reuses the previous revision. Tombstones retain only key and revision; payloads are removed.
- Failed revision checks roll back the entire batch. Database/validation errors are exceptions, not conflicts. No distributed transaction with game-world mutations is implied.
- Collection and document names accept case-insensitive ASCII letters/digits plus `.`, `_`, `-`, `:` (80/160 characters respectively). Names are normalized to lowercase. Maximum document size is 48 KiB of UTF-8 JSON. `ListAsync` yields at most 100 records per page, with an exclusive `afterKey` cursor; continue with the last key from the prior page.
- The host admits up to 64 simultaneous service/database operations per activation. Work is asynchronous and tied to activation/caller cancellation; a full local queue raises `InvalidOperationException`, allowing a caller to apply backpressure. Use `RunIo` or an asynchronous command callback, not synchronous waits on the game thread.
- Schema migration v5 creates `vega_plugin_documents` in the selected database. The records participate in ordinary database backup/restore. Legacy plugin schemas are not imported automatically; a port must explicitly map its old records into documents (or retain its own independently managed database).
