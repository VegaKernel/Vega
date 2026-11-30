using System.Data.Common;
using Vega.Contracts.Authorization;
using static Vega.Persistence.Relational.RelationalSchemaBaseline;

namespace Vega.Persistence.Relational;

internal static class GroupStorageUpgrade
{
    internal static async Task ApplyAsync(DbConnection db, DbTransaction? tx, bool mysql, bool sqlite, CancellationToken token)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT * FROM vega_groups WHERE 1=0";
        HashSet<string> columns;
        using (var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false))
            columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (column, type) in new[] {
            ("permissions", mysql ? "MEDIUMTEXT NULL" : "TEXT NULL"), ("chat_prefix", "VARCHAR(64) NOT NULL DEFAULT ''"),
            ("chat_suffix", "VARCHAR(64) NOT NULL DEFAULT ''"), ("chat_color", "VARCHAR(6) NULL") })
        {
            if (!columns.Contains(column))
                await ExecuteAsync(db, tx, $"ALTER TABLE vega_groups ADD COLUMN {column} {type}", token).ConfigureAwait(false);
        }

        // MySQL commits DDL implicitly. Copy each source completely before dropping it.
        // A retry can repeat either copy while its source still exists.
        cmd.CommandText = sqlite ? "SELECT name FROM sqlite_master WHERE type='table'" :
            "SELECT table_name FROM information_schema.tables WHERE table_schema=" + (mysql ? "DATABASE()" : "current_schema()");
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var rows = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await rows.ReadAsync(token).ConfigureAwait(false)) tables.Add(rows.GetString(0));
        if (tables.Contains("vega_group_permissions"))
        {
            await CopyPermissionsAsync(cmd, token).ConfigureAwait(false);
            await ExecuteAsync(db, tx, "DROP TABLE vega_group_permissions", token).ConfigureAwait(false);
        }
        if (tables.Contains("vega_group_presentation"))
        {
            await ExecuteAsync(db, tx, """
                UPDATE vega_groups SET
                    chat_prefix=(SELECT p.chat_prefix FROM vega_group_presentation p WHERE p.group_name=vega_groups.name),
                    chat_suffix=(SELECT p.chat_suffix FROM vega_group_presentation p WHERE p.group_name=vega_groups.name),
                    chat_color=(SELECT p.chat_color FROM vega_group_presentation p WHERE p.group_name=vega_groups.name)
                WHERE EXISTS (SELECT 1 FROM vega_group_presentation p WHERE p.group_name=vega_groups.name)
                """, token).ConfigureAwait(false);
            await ExecuteAsync(db, tx, "DROP TABLE vega_group_presentation", token).ConfigureAwait(false);
        }
    }

    private static async Task CopyPermissionsAsync(DbCommand cmd, CancellationToken token)
    {
        cmd.CommandText = "SELECT group_name,permission,effect FROM vega_group_permissions";
        var groups = new Dictionary<string, Dictionary<string, PermissionEffect?>>(StringComparer.OrdinalIgnoreCase);
        using (var rows = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await rows.ReadAsync(token).ConfigureAwait(false))
            {
                string group = rows.GetString(0);
                if (!groups.TryGetValue(group, out var rules))
                    groups.Add(group, rules = new(StringComparer.OrdinalIgnoreCase));
                rules.Add(rows.GetString(1), (PermissionEffect)Convert.ToInt32(rows.GetValue(2)));
            }
        }

        var known = LegacyPermissions.Concat(groups.Values.SelectMany(group => group.Keys)
            .Where(key => key.StartsWith("tshock.", StringComparison.OrdinalIgnoreCase) && !key.EndsWith(".*", StringComparison.Ordinal))
            .Select(key => key[7..])).ToHashSet(StringComparer.OrdinalIgnoreCase);
        cmd.CommandText = "UPDATE vega_groups SET permissions=@rules WHERE name=@name";
        var name = cmd.AddParameter("@name", "");
        var csv = cmd.AddParameter("@rules", "");
        foreach (var (group, rules) in groups)
        {
            name.Value = group;
            csv.Value = GroupPermissions.Format(Rename(rules, known));
            await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }

    private static Dictionary<string, PermissionEffect?> Rename(Dictionary<string, PermissionEffect?> rules, HashSet<string> known)
    {
        var result = new Dictionary<string, PermissionEffect?>(StringComparer.OrdinalIgnoreCase);
        void Merge(string key, PermissionEffect? effect)
        {
            if (effect == PermissionEffect.Deny || !result.ContainsKey(key)) result[key] = effect;
        }
        foreach (var (key, effect) in rules)
        {
            if (!key.StartsWith("tshock.", StringComparison.OrdinalIgnoreCase)) Merge(key, effect);
            else if (!key.EndsWith(".*", StringComparison.Ordinal)) Merge("vega." + key[7..], effect);
        }
        // Translating tshock.* directly to vega.* would grant access to Vega-only administration.
        // Resolve old wildcards against v5 nodes, respecting the longest match and exact exceptions.
        var patterns = rules.Where(pair => pair.Key.StartsWith("tshock.", StringComparison.OrdinalIgnoreCase) &&
                pair.Key.EndsWith(".*", StringComparison.Ordinal)).OrderByDescending(pair => pair.Key.Length).ToArray();
        if (patterns.Length != 0)
            foreach (string node in known)
            {
                string old = "tshock." + node;
                if (rules.ContainsKey(old)) continue;
                foreach (var pattern in patterns)
                    if (old.StartsWith(pattern.Key[..^1], StringComparison.OrdinalIgnoreCase))
                    {
                        Merge("vega." + node, pattern.Value);
                        break;
                    }
            }
        return result;
    }

    // Frozen list for the v5 upgrade, including command subpermissions built at runtime.
    private static readonly string[] LegacyPermissions = """
        account.changepassword account.login account.logout account.register accountinfo.check accountinfo.details
        accountinfo.details.ip accountinfo.details.uuid admin.antibuild admin.ban admin.ban.iprange admin.broadcast
        admin.group admin.itemban admin.kick admin.mute admin.noban admin.nokick admin.projectileban admin.region
        admin.savessi admin.seeplayerids admin.tempgroup admin.tempgroup.status admin.tileban admin.userinfo
        admin.userinfo.ip admin.viewlogs admin.warp annoy buff.others buff.self canchat cfg.createdumps
        cfg.maintenance cfg.whitelist clear godmode godmode.other heal ignore.damage ignore.dropbanneditem ignore.hp
        ignore.itemstack ignore.liquid ignore.mp ignore.paint ignore.placetile ignore.projectile ignore.removetile
        ignore.sendtilesquare info item.give item.spawn item.usebanned journey.biomespreadfreeze journey.godmode
        journey.placementrange journey.rain.freeze journey.rain.strength journey.research journey.setdifficulty
        journey.setspawnrate journey.time.freeze journey.time.set journey.time.setspeed journey.wind.freeze
        journey.wind.strength kill npc.butcher npc.clearanglerquests npc.hurttown npc.invade npc.maxspawns
        npc.rename npc.spawnboss npc.spawnmob npc.spawnpets npc.spawnrate npc.startdd2 npc.startinvasion
        npc.summonboss partychat projectiles.usebanned reservedslot sendemoji slap ssc.upload ssc.upload.others su
        superadmin.user superadmin.user.add superadmin.user.delete superadmin.user.group superadmin.user.password
        synclocalarea thirdperson tiles.usebanned tp.allothers tp.block tp.demonconch tp.getpos tp.home
        tp.magicconch tp.npc tp.others tp.override tp.pos tp.pylon tp.rod tp.self tp.silent tp.spawn tp.tppotion
        tp.wormhole warp whisper world.editregion world.editspawn world.events world.events.bloodmoon
        world.events.eclipse world.events.fullmoon world.events.invasion world.events.lanternsnight
        world.events.meteor world.events.meteorshower world.events.rain world.events.sandstorm world.hardmode
        world.modify world.movenpc world.paint world.rain world.sandstorm world.time.bloodmoon world.time.dropmeteor
        world.time.eclipse world.time.fullmoon world.time.set world.worldupgrades
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
}
