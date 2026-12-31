# TerraZ administration compatibility

The built-in commands reuse the account/role-lease, moderation, world item and tick-rate services rather than loading the TShock plugins. Existing Vega commands remain available.

| Original plugin | Commands |
| --- | --- |
| TempGroup | `/tg help`, `/tg add <account name/id> <group> [duration]`, `/tg del <account>`, `/tg info <account>`, `/tg list [page]`, `/tempstatus` (`/temps`, `/ts`); `/tempg` and `/tempgroup` are aliases for `/tg` |
| ExtendedBans | `/bt add <player/account> <reason> [time]`, `/bt addip <ip> <reason> [time]`, `/bt addrange <range> [reason] [time]`, `/bt delrange <range>`, `/bt listrange [page]`, `/bt info <player/IP>`, `/mute add <player/account> [time] [reason]`, `/mute del <player/account>`, `/mute list [page]` |
| TSExt_ItemCommands | `/item <item name/id> [amount] [prefix]`, `/give <item name/id> <player> [amount] [prefix]` (`/i`, `/g`); omitted or zero amount means native maximum stack |
| TSExt_UICommand | `/ui <player>`, `/ai <account>`, `/ai-id <id>`; separate sensitive information permissions and platform on `/ui` |
| TPSChecker | `/tps`, `/tpsstats`, `/tpsalerts`, `/tpsreset`; Vega-specific percentile diagnostics remain available via `/tpsmetrics` |

Durations accept combinations such as `1d2h` and `10h-30m+2m`. TempGroup without expiry lasts until revoked. TPS administration requires `tickrate.admin`. Low-TPS alerts are sent at most once every five seconds when TPS is below 15.

## Player bans and tickets

Use `/bt add ExamplePlayer "griefing" 30m` or `/ban add ExamplePlayer "griefing" 30m`. For a connected player the default subjects are the **authenticated account**, client UUID and effective IP, when available. A guest has no account binding. A character name may differ from the login. To block the name itself use `/ban add ExamplePlayer "griefing" 30m -n`. Use `-a` for the authenticated account alone. When no player matches, `/bt add` can look up an offline account and its last known connection details by account name.

Each subject has a separate ticket with the same expiry. The player sees the matching ticket, reason and remaining time or a permanent ban notice. Use `/bt info <account>` to look up active bans, `/ban details <ticket>` to inspect a ticket and `/ban del <ticket>` to revoke that ticket. Review all related tickets when lifting a ban. IP and UUID values require `vega.moderation.sensitive` for inspection.

## IP range bans

`/bt` is short for `/bantools`. Use `/bt addrange 100.100.100.* "chat spam" 1h` to block `100.100.100.0` through `100.100.100.255` for an hour. The equivalent CIDR is `100.100.100.0/24`. Either form works with `/bt delrange` regardless of which one you used to add the ban.

- `/bt addrange 100.100.100.* 30m` uses the default reason and expires in 30 minutes. Quote multi-word reasons. Omitting the duration or specifying `0` makes the ban permanent.
- `/bt addrange 100.100.*.*` permanently blocks all 65,536 addresses in `100.100.0.0/16`. New IPv4 bans accept prefixes from `/16` through `/32`. You can still remove an older, broader ban by its CIDR. Use CIDR for IPv6, for example `2001:db8::/64`.
- `/bt info 100.100.100.42` includes bans covering the address. `/bt listrange [page]` lists up to ten active ranges per page. Both require `vega.admin.ban`. Viewing addresses, networks and UUIDs requires `vega.moderation.sensitive`.
- Adding or removing a range also requires `vega.admin.ban.iprange`, including removal by ticket with `/ban del <id>`. Removing a narrower range leaves any overlapping bans in effect.

## ControlGroupOption

Optional `data/ControlGroupOption.json` at the server installation root, read at startup:

```json
{
  "Groups": {
    "moderator": ["default", "vip"],
    "administrator": ["*"]
  }
}
```

When configured, the allowlist applies to account creation, permanent group changes, temporary grants and revocations, account deletion and administrative password changes. This includes `/user del`, `/user password`, `/account delete`, `/account password` and their aliases. Callers need the command and subcommand permissions. The allowlist controls which groups they can manage, even if those groups have permissions the caller lacks. Temporary assignments check the permanent group, the requested group and any existing assignment being replaced. Concurrent account or temporary assignment changes invalidate the grant.

Deletion, password resets and permanent group changes also account for the current temporary group. These commands recheck the observed account and lease in the write transaction. A concurrent grant invalidates an earlier observation of no temporary group.

With a file present, an unlisted source group is denied and `*` permits every target group. Without the file, command permissions alone allow assignments to any existing group, including `superadmin`. The server console is exempt. Restart after editing the file.

Linked Telegram accounts use their permanent group. In-game sessions use the assigned group before session elevation. On servers sharing an account table, a permanent change applies across servers. Check the permissions of each target group on every server before allowing it. Editing group definitions with `/group`, administrative REST and direct data-service calls retain their own authorization rules.

## Persistence

The initial release schema includes account registration/last connection metadata and optional mute identity associations to the shared relational schema (SQLite, MySQL and PostgreSQL). Old account rows without a registration timestamp remain unknown rather than being assigned an invented history. TShock account import preserves registration, last IP and UUID when the source has those fields. Ordinary plugin identity snapshots and REST account listings do not expose raw connection identifiers. Live external-provider verification uses the existing `VEGA_TEST_MYSQL` / `VEGA_TEST_POSTGRESQL` test connections to disposable databases.
