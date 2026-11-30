# Group commands and chat presentation

On SQLite, MySQL and PostgreSQL each group in this chain inherits the preceding group's grants: `guest` → `default` → `vip` → `newadmin` → `admin` → `trustedadmin` → `owner`. The independent `insecure-guest` group is available for explicit assignment. Fresh databases also have `superadmin` and Vega's `administrator` with the wildcard grant. Built-in command and game permissions formerly prefixed with `tshock.` now use `vega.`. Inspect a profile with `/group show NAME`.

Schema version 2 upgrades the previous release database in place. It fills missing startup roles and grants on untouched roles under the schema lock. It preserves roles created, edited or deleted by an operator and never promotes a pre-existing custom role named `superadmin` during the upgrade. Review customized guest groups for the new command permissions, including `vega.account.login`, `vega.commands.help` and `vega.world.modify`. Subsequent starts preserve edits.

To bootstrap a newly registered account from the server console, run `setup NAME`. In game, authenticated players with `vega.su` can use `/su` to elevate their current session for ten minutes, or `/sudo /command [arguments]` to elevate one dispatch with their player identity. A second `/su` restores the prior group. Logout and disconnect end session elevation.

An open unauthenticated session uses `guest`. Registration uses `default`, login applies the account's assigned group, and logout restores `guest` until disconnect.

The existing `vega.groups.manage` command permission, group delegation checks,
optimistic revisions and account/group inheritance semantics remain in force.
The following aliases are supported alongside Vega's existing commands:

| Command | Meaning |
| --- | --- |
| `group help [PAGE]` | Page through the available group syntax. |
| `group list [PAGE]` | Page through the group names. |
| `group show NAME` | Show direct grants, denies, parent, revision and presentation. |
| `group listperm NAME [PAGE]` | Page through the effective grants including inherited permissions. |
| `group create NAME [PARENT]` / `group add NAME [PERMISSIONS...]` | Create a group with a parent or with explicit grants and denies. |
| `group rename OLD NEW` | Rename a group and transfer its child groups, presentation, permissions, member accounts, temporary role leases and region ACLs in one transaction. The session and bootstrap roles `guest`, `default`, `superadmin` have reserved names. |
| `group delete NAME` / `group del NAME` | Delete an unreferenced group using the existing group mutation. |
| `group grant NAME PERMISSION` / `group addperm NAME PERMISSION` | Grant one or more permissions as one transaction. Separate nodes with spaces or commas. Prefix a node with `!` to deny it. |
| `group revoke NAME PERMISSION` / `group delperm NAME PERMISSION` | Remove one or more explicit permission entries as one transaction. |
| `group deny NAME PERMISSION` | Explicitly deny a permission. |
| `group parent NAME [PARENT_OR_NONE]` | Read, change or clear the parent. |
| `group prefix NAME ["TEXT"]` | Read or set a display prefix (up to 64 characters). |
| `group suffix NAME ["TEXT"]` | Read or set a display suffix (up to 64 characters). |
| `group color NAME [RRGGBB]` | Read or set the RGB chat color. The setter also accepts decimal `r,g,b`. |

Use `*` as the target of `addperm`, `delperm`, or `deny` to apply the change to every group except `superadmin`. Delegation and revision checks cover every target before changes commit. Plugin configuration files that refer to a renamed group require an operator edit.

The reserved value `none` clears an individual presentation field. Include
spaces in quoted affixes where separation is desired, e.g.
`group prefix builders "[Builder] "`. The result is `[Builder] Alice: hello`.
Presentation is resolved from the account's current effective group, including
an active temporary role lease; it is not inherited across parents and does not
affect permissions. Groups without configured presentation use the default chat
format. Moderation, recipient/world filtering,
mention rendering and session-bound delivery remain active.

The initial release schema creates `vega_group_presentation` on SQLite, PostgreSQL and MySQL. Presentation mutations use the group's existing revision and audit transaction.

Schema 6 stores the parent, prefix, suffix, six-digit RGB chat color, revision and comma-separated permissions in each row of `vega_groups`. The default style uses empty text and a null color. A leading `!` denies a permission. Keys containing a comma, a percent sign or a literal leading exclamation mark are percent-encoded. Permission checks use the in-memory snapshot. Group commands refresh it after committing their transaction.

On upgrade, exact `tshock.` nodes change prefix. When two old names map to the same permission, denial wins. Legacy wildcard entries are expanded against the built-in v5 names and explicit legacy names found in the database. This keeps a former `tshock.*` grant from authorizing Vega-only operations. Plugins using additional dynamically constructed names under that old prefix need explicit grants for those names. Stop processes sharing the database before upgrading them to schema 6.
