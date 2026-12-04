# Vega relational schema audit (2026-12-04)

Read-only audit of the original schema v6 across SQLite, MySQL and PostgreSQL.
No migrations or database changes were made.

## Simplification candidates

The baseline has 20 tables. Four can be removed without changing semantics:

- Merge the 1:1 account metadata and login-profile tables into vega_accounts.
  Preserve separately last observed UUID/IP and trusted device UUID/known IPs.
  Clearing trusted login data after password changes must remain atomic.
- Merge vega_mute_identity into vega_mutes.
- Move region flags into a JSON column on vega_regions. Flags are always read
  together; there is no SQL query per flag. Use a single revision-checked update.
- Optional: unify region access members/groups in a typed ACL table with a reverse
  subject-kind/name index. Keep relational ACL rows rather than CSV or JSON.

Conservative target: 16 tables. A unified ACL produces 15, but has weaker
practical justification than the first three changes.

## Higher-value performance and consistency work

- RelationalRoleLeaseService.ReadActive (lines 287-307): filters revoked=false
  but reads expired grants. AuthorizationSnapshotRefresh (103-110, 158-169)
  repeats the read every 450 ms per process. Filter by expiration, preserve the
  latest-issued semantics and add an index for (revoked, expires_at_utc) after
  checking each provider's plan. SQLite in-memory probe on 100,000 historical rows
  (50,000 non-revoked, 100 current): current SQL 115.64 ms, expiry filter 6.80 ms,
  filtered indexed query 0.21 ms. Not a TPS or production database benchmark.
- RelationalRegionService.FindRegion (485-490): loads all regions and ACL in the
  world for a single mutation. Read directly by the existing (world_id, name)
  unique key; index group ACL reverse lookup.
- RelationalRegionService (26-39, 397-459): separate snapshot reads can mix
  revisions under interprocess writes; refresh on demand can perform SQL from
  the game pipeline (RegionBuildAuthorizationPolicy:36). Publish a consistent
  transactional snapshot in background and preserve authoritative invalidation.
- Check indexes on region group, account group, role group and parent group
  keys in PostgreSQL/SQLite; MySQL foreign-key indexing differs.

## Keep

- Ban GUID, local ticket, revision and tombstone protect distributed replication.
- SSC character rows and transfer leases are separate state ownership. The
  global SSC clock also serializes transactions in MySQL/PostgreSQL; removing it
  requires a redesigned atomic revision protocol, not merely a different ID.
- Play-session checkpoints are idempotent. Plugin-document revisions prevent ABA
  conflicts after deletion/recreation. Homes retain world-file identity.
- Administrative audit remains transactional; add a sensible retention policy
  rather than conflating it with operations JSONL.

## Implementation follow-up

The user requested no schema migration. V7 therefore initializes the final
16-table layout directly and rejects earlier markers without changing their
data. The conservative three storage changes were implemented; region ACL
tables, SSC, ban revisions, documents and session checkpoints remain separate.
Account/mute/import paths now write the merged rows. Flags update in the same
CAS command as the region revision. Targeted region reads use the unique
world/name key and child primary keys.

Role snapshots filter expirations; new indexes cover (revoked, expires_at_utc)
and reverse region group lookup, plus foreign-key indexes on PostgreSQL/SQLite.
Region snapshots read under one repeatable/deferred-read transaction. A
runtime-owned independent worker refreshes requested worlds; packet/section
authorization obtains one fresh immutable snapshot, otherwise fails closed.
Unchanged revisions reuse the published array. Administrative reads retain an
explicit synchronous refresh path. No database was migrated.


### Repeated SQL comparison

ABBA, SQLite in-memory, exact old and V7 baseline definitions, synthetic data.
Roles: 100,000 rows, 50,000 non-revoked, 100 not expired. Mean SQL plus
materialization time 123.749 ms to 0.152 ms. Returned rows 50,000 to 100.
EXPLAIN changed from a table scan to ix_role_leases_active_expiry.

Regions: one world with 10,000 regions, 20,000 member rows, 10,000 group rows
and 10,000 flag values. Three consecutive point lookups per measurement:
124.121 ms to 0.0275 ms. EXPLAIN uses the unique world/name index. Old reads
materialized all regions and ACLs; new reads one region and its ACLs.
These are local synthetic SQL measurements (including row materialization),
not full-server TPS or actual production database latency. Artifact:
D:/VegaBuilds/db-v7-abba/result.json.


### Qualification

Release build succeeded with zero errors or warnings. Full suite: 35 architecture
and 1,210 runtime tests passed; 12 external integration cases skipped. Final
focused regression: 45 passed, two external-provider cases skipped. The new
SQLite tests assert 16 tables, previous-schema rejection without mutation,
stable ban tickets, remote region revision publication and fail-closed behavior
on snapshot loss. MySQL/PostgreSQL definitions and their shared provider contract
were updated, but no disposable external SQL servers were configured locally.

Local Release publish and disposable native server smoke also succeeded (fresh
SQLite V7, world startup, loopback REST time/weather and schematic export).


## V8: SSC and local IPC

The global SSC clock was removed in the clean V8 baseline (15 tables). Each
existing character advances its own revision; new rows receive a random
62-bit generation seed (collision probability is negligible, not a global
ordering guarantee). Revision-checked writes and transaction-local transfer
receipts preserve CAS and single use. PostgreSQL/MySQL use serializable
transactions with bounded retry for definite conflicts; SQLite still uses
its immediate write transaction. Expired receipts are pruned in a separate
rate-limited transaction, not on every transfer. Offline imports retain
their original revisions.

A dedicated authenticated sandbox persistence-change lane sends only
coalesced authorization, region and ban invalidation flags after local commits.
It is separate from plugin messages and does not transmit secrets or permit
remote mutation. Receivers invalidate and wake authoritative refresh workers,
preventing stale permission or region publication. Periodic reconciliation
remains within the previous freshness bounds to cover dropped notifications,
crashes and external database writers. The committed SSC checkpoint remains
durable; the direct socket/session handoff protocol already uses IPC and
does not duplicate the persisted character payload over the pipe.
Plugin document storage remains because it is a durable SDK contract, not IPC.


SSC write microbenchmark: ABBA on 255 synthetic accounts, 20,000 saves per
run, 7,105-byte JSON payload, local in-memory SQLite. Mean 11.923 us/save
with global clock versus 8.936 us/save with per-character CAS (25.1% lower).
SQL statements per changed save (excluding transaction begin/commit) fall
from four to two. This is not a native TPS or MySQL/PostgreSQL contention
benchmark. Evidence: D:/VegaBuilds/ssc-v8-abba/result.json.

Qualification: 35 architecture tests and 1,211 runtime tests passed, zero
failures; 12 external DB integration cases skipped. The final focused
suite passed nine tests and skipped six external provider cases. Tests
cover independent per-character writes, recreation with rejected stale
revision, transfer recovery, lost acknowledgements, actual authenticated
named-pipe notifications and the two-child-process TRPC fixture.
