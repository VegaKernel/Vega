# Plugin cluster notifications

Vega can exchange typed plugin notifications between independently running servers. This transport is optional, explicitly configured, and separate from Terraria player routing and the local administrative REST API. It does not expose remote commands, arbitrary requests, account mutation, bans or whitelist operations. Existing persistent ban/whitelist authority remains unchanged. Sandbox child processes do not inherit the primary process's cluster listener or identity.

## Server configuration

Create `config/cluster.json` in each participating server installation. Absence of this file keeps standalone behavior. Give each server a distinct, stable ID.

### Named pipes on one machine

Set `transport` to `pipe` on all participating processes. Start them under the same OS account. Vega opens local named pipes and skips the HTTP listener and client. Omit `listenPort` and every peer's `endpoint`. The following configuration connects Survival to Fun.

```json
{
  "transport": "pipe",
  "serverId": "survival",
  "peers": [
    {
      "serverId": "fun",
      "sendTokenEnvironmentVariable": "VEGA_SURVIVAL_TO_FUN",
      "receiveTokenEnvironmentVariable": "VEGA_FUN_TO_SURVIVAL"
    }
  ]
}
```

On Fun, exchange the two server IDs and reverse the send and receive variables. Give each process only its own pairwise secrets. The local OS account check and the directional keys identify the peer before a notification is dispatched. A receiver proves it has the correct key before the sender transmits chat. Messages and acknowledgements use fresh challenges. No token is sent to the other end.

Each peer has a separate inbound pipe. A missing peer has a 250 ms connection timeout. The next notification can reconnect after a restart. Peer shutdown does not trigger HTTP fallback. The same SDK topic and schema checks apply in both modes.

### HTTP and HTTPS

HTTP is the default when `transport` is omitted. Set a distinct listener port for each local instance. The following example connects Lobby to a remote Survival node.

```json
{
  "serverId": "lobby",
  "listenPort": 8765,
  "role": "lobby",
  "displayName": "Lobby",
  "peers": [
    {
      "serverId": "survival",
      "role": "game",
      "endpoint": "https://survival.example.net/v1/cluster/notifications",
      "sendTokenEnvironmentVariable": "VEGA_LOBBY_TO_SURVIVAL",
      "receiveTokenEnvironmentVariable": "VEGA_SURVIVAL_TO_LOBBY"
    }
  ]
}
```

On `survival`, configure its local role as `game` and `lobby` as a peer with role `lobby` and the inverse environment-variable roles. Both transports read high-entropy base64url-style secrets (32–128 characters) from process environment variables. Keep raw tokens out of configuration files. Each peer pair must use secrets distinct from every other pair. Distinct secrets per direction are recommended. The recipient checks the peer's configured token and binds the notification sender to that authenticated peer.

Roles are optional for existing configurations (`unspecified` is the default). A status observation becomes eligible for routing only if the sender's advertised role matches the recipient's explicit peer configuration. No peer can enable itself as a routing destination by merely announcing a different role.

The HTTP listener binds only to `127.0.0.1`. For local HTTP, use literal loopback endpoints with different ports. For separate machines, route the exact notification path through an operator-managed HTTPS reverse proxy to the local listener, with ordinary valid TLS certificates; the proxy must preserve headers and `Content-Length` and must not log authorization tokens. Vega rejects non-loopback HTTP endpoints and does not follow redirects. Clients never supply raw URLs or tokens through the plugin facade.

Configuration limits: at most 32 explicit peers, 16 KiB typed payload, 32 KiB outer wire body, eight concurrent inbound operations, 32 concurrent outbound operations and a five-second request deadline. Remote payload and metadata are verified before dispatch. Timestamps outside a one-minute clock-skew window are rejected, so synchronize clocks. Duplicate IDs are bounded and sender-scoped. Startup fails if an explicitly configured listener cannot bind or a peer configuration is invalid.

## Plugin API

Each server loads the same logical plugin name. Declare the protocol DTO in the plugin; Vega serializes it automatically. For example:

```csharp
public sealed record LobbyStatus(string DisplayName, int Players);

// Owned by the plugin activation; callbacks may overlap.
var cache = new ConcurrentDictionary<ServerId, LobbyStatus>();

var topic = Cluster.Topic<LobbyStatus>("status", version: 1);

// During activation:
if (Cluster.IsAvailable)
{
    topic.Subscribe(
        (message, token) =>
        {
            // message.Sender is assigned by the authenticated transport, not the DTO.
            // This callback runs outside the game thread. Native state changes need the
            // existing game-thread-aware SDK and current session validation.
            cache[message.Sender] = message.Payload;
            return ValueTask.CompletedTask;
        });
}

// Send or broadcast an immutable snapshot with the same topic/version:
var result = await topic.SendAsync(new ServerId("survival"),
    new LobbyStatus("Lobby", 20), cancellationToken);

var receipts = await topic.BroadcastAsync(new LobbyStatus("Lobby", 20), cancellationToken);
```

`LocalServerId` and `Peers` expose only configured IDs, not addresses, secrets or a liveness guarantee. A topic/version is scoped to the plugin's declared name (case-insensitive); it is not a global route. The receiving handler and DTO decoder are registered in the current activation and retired automatically, with pending operations tracked and cancellation propagated. Callback failures count against the receiving plugin's fault boundary, not the sender. The SDK never executes packet data as commands.

## Server discovery and advisory routing

The runtime publishes a presence heartbeat to configured peers every five seconds, with a 20-second lease. Status contains the server's declared display name, lifecycle stage, world readiness, number of connected players and configured maximum. The heartbeat is host-owned, and the typed plugin event namespace cannot update it. Withdrawals on clean shutdown and bounded expiry remove unavailable peers; delayed announcements cannot override a newer withdrawal. The plugin presence API exposes aggregate status only.

For `/who`, the host also sends the names of players in its own world and active sandboxes to its authenticated direct peers. It never forwards a peer's list. No account IDs, slots, client addresses or UUIDs are sent. The host reports only the count when names would exceed the frame limit. Routing capacity continues to use primary-world occupancy. A sandbox requests the list from its parent over the local pipe and can still show its own players if the parent is unavailable.

```csharp
// Read the latest authenticated observations. Configured peers that have not
// reported recently are absent from this snapshot.
foreach (var server in plugin.Cluster.SnapshotServers())
    plugin.Log.Info($"{server.DisplayName}: {server.OnlinePlayers}/{server.MaximumPlayers} ({server.Role})");

// The lowest observed utilization among ready Game peers with free capacity.
// Equal utilization is ordered by player count and stable server ID.
var suggestion = plugin.Cluster.SelectRoute(ClusterServerRole.Game);
if (suggestion is not null)
    plugin.Log.Info($"Suggested game server: {suggestion.ServerId}");
```

`SelectRoute` is advisory. A candidate must have an explicitly confirmed role, a ready world, a network-ready lifecycle state (not stopping), a positive known maximum and observed spare capacity. The result does not allocate a slot, authorize a user, grant admission, disconnect a source session or initiate a transfer. It is useful for lobby menus and route decisions; the application must re-check availability at the actual admission boundary.

The existing sandbox transfer admission and SSC coordination remain local to the managing deployment. Independent deployments cannot safely consume each other's local admission tickets or assume the same account/SSC ownership, ban state or authorization. Cross-deployment player handoff still requires an authenticated destination reservation and a shared or transactional identity/character handoff protocol; this transport deliberately does not enable remote player-moving commands.

## Delivery semantics

This is a bounded, direct event transport, not a durable cluster queue or automatic peer configuration service. A successful result means the receiving dispatcher acknowledged the callback; an unknown or retired subscription is not reported as successful. Duplicate acknowledgement means that the bounded receiver deduplication cache has already accepted that message ID. Broadcast returns a receipt for each configured peer and excludes the local server. There is no automatic retry after a timeout or unavailable result, and an admitted callback may have completed just before a timeout. For operations that require durable exactly-once business effects, carry an application operation ID in your DTO and use the durable data SDK's compare-and-set transactions. Use the host presence directory for server observations, rather than treating the configured peer list as an online list.

The original `InMemoryClusterBus` remains useful for isolation and scenario tests. This optional transport intentionally makes only typed plugin notifications and host presence announcement/withdrawal available across processes; existing experimental request/command/transfer scenarios are not remotely enabled by this configuration.
