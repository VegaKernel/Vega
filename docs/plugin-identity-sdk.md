# Plugin identity SDK

`plugin.Identity` supports account lookups by name or `AccountId`, group and permission queries, exact authenticated session lookup, and the current temporary group. Account projections deliberately omit passwords, IPs and UUIDs.

`OnAccountChanged`, `OnGroupChanged` and `OnTemporaryGroupChanged` observe successful committed mutations in the current process. Their messages include operation, actor and detached before/after values. SDK callbacks are posted to the game-thread queue, isolated from the SQL writer, and retired with the plugin activation. The bounded queue can drop events; snapshots remain authoritative. Separate server processes and automatic expiry of a lease are not an event replication stream. Permanent group reassignment updates current local authenticated sessions immediately.

## Editing stored items

Enable primary SSC in `config/primary-character-persistence.json` and list the exact plugin name in `config/modules.json`, for example `"offlineInventoryPlugins": ["InvSee"]`. The default is an empty list. The entry grants access to all accounts, including private banks. The plugin must authorize the invoking administrator and restrict the recipients of its output. Use the primary server for these operations.

```csharp
if (!Identity.OfflineInventoryAvailable) return;
var read = await Identity.CaptureOfflineInventoryAsync(accountId, token, InventoryScope.Character);
if (read.Snapshot is not { } snapshot) return;
var result = await Identity.ReplaceOfflineInventorySlotsAsync(snapshot,
    [new(CharacterInventorySlots.Trash, 0, 0)], token);
if (!result.IsSuccess) return;
```

Omit `InventoryScope.Character` for the 59 main slots. Full snapshots include 350 logical item slots. Use `CharacterInventorySlots` for offsets. Equipment in use lives in `Armor` and `Dye`. The matching loadout buffer must remain empty. Item names in offline snapshots are empty. Only submitted slots can change. The API does not create accounts, provision starter profiles, or expose the complete character JSON.

An unsuccessful result can indicate a missing account or profile, a busy account, a stale revision, an invalid item or a rejected profile. Start from a fresh snapshot after a conflict. Never replay an old exchange automatically. A successful result includes the new revision. The primary process logs the plugin, account ID, slot count and revision.

The primary process and its local sandbox processes use shared handles under `data/sandboxes/ssc-active` through the last disconnect checkpoint. An offline writer must obtain exclusive access and pass a transactional revision and transfer check. A committed handoff can block a write until its ticket expires. Do not remove lock files while the server is running. The files contain no character data. Independent hosts sharing only a remote database lack this live-session coordination. Keep offline access disabled in that deployment.

## Delegated group assignment

Use the existing server plugin loader configuration `config/modules.json` (`identityGroupAssignments`) to explicitly authorize specific groups for a plugin, for example:

```json
{
  "identityGroupAssignments": {
    "TerraZ.Donations": ["default", "vip", "supporter"]
  }
}
```

Without an entry, `GroupAssignmentsAvailable` is false. With one, `AssignGroupAsync`, `GrantTemporaryGroupAsync` and `RevokeOwnTemporaryGroupAsync` perform typed persistent operations, audited as `plugin:<name>`. The old and new base groups and any active temporary group must be listed when assigning a permanent group. A temporary assignment cannot overwrite another issuer's active lease, and a plugin can revoke only its own lease. The persistence layer checks account identity, revision and the observed temporary assignment in the transaction, including a previously absent lease. A conflict requires a fresh authorization decision. Group definitions and credentials remain read-only.
