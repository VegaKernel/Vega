using System.Data.Common;

namespace Vega.Persistence.Relational;

/// <summary>Built-in first-start roles and their TShock and Vega permission names.</summary>
internal static class DefaultGroups
{
    private sealed record Role(string Name, string? Parent, string[] Permissions);

    private static readonly Role[] Roles =
    [
        new("guest", null,
        [
            "tshock.world.modify", "tshock.account.register", "tshock.account.login", "tshock.partychat",
            "tshock.thirdperson", "tshock.canchat", "tshock.synclocalarea", "tshock.sendemoji",
            "vega.chat.party", "vega.chat.me", "vega.world.sync", "vega.commands.help", "vega.commands.aliases",
            "vega.commands.lang", "vega.commands.motd", "vega.commands.rules", "vega.commands.playing",
            "vega.commands.bossdamage", "vega.commands.playtime", "vega.players.deaths.self",
            "vega.players.deaths.others", "vega.players.platform.self"
        ]),
        new("default", "guest",
        [
            "mentions.player", "tshock.warp", "tshock.account.changepassword", "tshock.account.logout", "tshock.npc.summonboss",
            "tshock.npc.spawnpets", "tshock.world.worldupgrades", "tshock.whisper", "tshock.tp.wormhole",
            "tshock.world.paint", "tshock.tp.pylon", "tshock.tp.tppotion", "tshock.tp.magicconch",
            "tshock.tp.demonconch", "vega.chat.whisper", "vega.navigation.warp"
        ]),
        new("vip", "default",
        [
            "tshock.reservedslot", "tshock.npc.rename", "tshock.npc.startinvasion", "tshock.npc.summonboss",
            "tshock.whisper", "tshock.tp.wormhole", "vega.world.renamenpc"
        ]),
        new("insecure-guest", null,
        [
            "tshock.world.modify", "tshock.account.register", "tshock.account.login", "tshock.partychat",
            "tshock.thirdperson", "tshock.canchat", "tshock.synclocalarea", "tshock.sendemoji", "tshock.warp",
            "tshock.npc.summonboss", "tshock.npc.spawnpets", "tshock.world.worldupgrades",
            "tshock.npc.startinvasion", "tshock.whisper", "tshock.tp.wormhole", "tshock.world.paint",
            "tshock.tp.pylon", "tshock.tp.tppotion", "tshock.tp.magicconch", "tshock.tp.demonconch",
            "tshock.world.movenpc", "tshock.tp.rod", "tshock.npc.hurttown", "tshock.npc.startdd2",
            "vega.chat.party", "vega.chat.me", "vega.world.sync", "vega.chat.whisper", "vega.navigation.warp",
            "vega.commands.help", "vega.commands.aliases", "vega.commands.lang", "vega.commands.motd",
            "vega.commands.rules", "vega.commands.playing", "vega.commands.bossdamage", "vega.commands.playtime", "vega.players.deaths.self",
            "vega.players.deaths.others", "vega.players.platform.self"
        ]),
        new("newadmin", "vip",
        [
            "tshock.admin.kick", "tshock.world.editspawn", "tshock.reservedslot", "tshock.annoy",
            "tshock.accountinfo.check", "tshock.tp.getpos", "tshock.admin.mute", "tshock.tp.rod",
            "tshock.admin.savessi", "tshock.admin.seeplayerids", "tshock.world.time.*", "vega.admin.kick",
            "vega.admin.mute", "vega.navigation.pos", "vega.players.annoy", "vega.admin.seeplayerids",
            "vega.world.time", "vega.ssc.save", "vega.world.events", "vega.world.events.fullmoon",
            "vega.world.events.bloodmoon", "vega.world.events.eclipse", "vega.world.events.meteor"
        ]),
        new("admin", "newadmin",
        [
            "mentions.group", "mentions.everyone", "tshock.admin.ban", "tshock.cfg.whitelist", "tshock.npc.spawnboss", "tshock.npc.spawnmob",
            "tshock.admin.warp", "tshock.world.time.set", "tshock.tp.self", "tshock.slap", "tshock.kill",
            "tshock.admin.viewlogs", "tshock.admin.nokick", "tshock.tp.others", "tshock.accountinfo.details",
            "tshock.admin.broadcast", "tshock.tp.home", "tshock.tp.allothers", "tshock.tp.block",
            "tshock.tp.npc", "tshock.tp.pos", "tshock.tp.silent", "tshock.admin.userinfo", "tshock.tp.spawn",
            "vega.admin.ban", "vega.admin.whitelist", "vega.admin.broadcast", "vega.admin.nokick",
            "vega.world.spawnboss", "vega.world.spawnmob", "vega.navigation.tp", "vega.navigation.others",
            "vega.navigation.tppos", "vega.navigation.tpnpc", "vega.navigation.warp.manage",
            "vega.navigation.spawn", "vega.navigation.home", "vega.navigation.allow", "vega.players.slap",
            "vega.players.kill", "vega.operations.logs", "vega.players.inspect"
        ]),
        new("trustedadmin", "admin",
        [
            "tshock.cfg.maintenance", "tshock.npc.butcher", "tshock.item.spawn", "tshock.item.give",
            "tshock.heal", "tshock.admin.noban", "tshock.item.usebanned", "tshock.ignore.sendtilesquare",
            "tshock.buff.self", "tshock.buff.others", "tshock.clear", "tshock.npc.clearanglerquests",
            "tshock.godmode", "tshock.godmode.other", "tshock.ignore.damage", "tshock.ignore.hp",
            "tshock.ignore.removetile", "tshock.ignore.liquid", "tshock.ignore.mp", "tshock.ignore.paint",
            "tshock.ignore.placetile", "tshock.ignore.projectile", "tshock.ignore.itemstack",
            "tshock.npc.invade", "tshock.npc.startdd2", "tshock.ssc.upload", "tshock.ssc.upload.others",
            "tshock.npc.spawnpets", "tshock.journey.time.freeze", "tshock.journey.time.set",
            "tshock.journey.time.setspeed", "tshock.journey.godmode", "tshock.journey.wind.strength",
            "tshock.journey.wind.freeze", "tshock.journey.rain.strength", "tshock.journey.rain.freeze",
            "tshock.journey.placementrange", "tshock.journey.setdifficulty", "tshock.journey.biomespreadfreeze",
            "tshock.journey.setspawnrate", "tshock.journey.research", "tshock.cfg.*", "tshock.world.*",
            "vega.config.manage", "vega.cfg.maintenance", "vega.items.give", "vega.items.self",
            "vega.players.godmode", "vega.players.godmode.others", "vega.players.heal", "vega.players.buff",
            "vega.players.buff.others", "vega.world.butcher", "vega.world.clear", "vega.world.clearangler",
            "vega.world.events", "vega.world.events.*", "vega.ssc.upload"
        ]),
        new("owner", "trustedadmin",
        [
            "tshock.su", "tshock.ignore.dropbanneditem", "tshock.admin.antibuild",
            "tshock.projectiles.usebanned", "tshock.tiles.usebanned", "tshock.admin.group",
            "tshock.admin.itemban", "tshock.admin.projectileban", "tshock.admin.region", "tshock.admin.tileban",
            "tshock.npc.maxspawns", "tshock.info", "tshock.admin.tempgroup", "tshock.npc.spawnrate",
            "tshock.tp.override", "tshock.cfg.createdumps", "vega.groups.manage", "vega.accounts.manage",
            "vega.regions.manage", "vega.restrictions.manage", "vega.world.spawnrate", "vega.world.maxspawns",
            "vega.navigation.override", "vega.info"
        ]),
        new("administrator", "default",
        [
            "*"
        ]),
        new("superadmin", null,
        [
            "*"
        ]),
    ];

    // Caller holds the provider's schema lock and a DML transaction. Preserve operator-owned
    // groups (including deleted ones) when upgrading the old three- or nine-group seed.
    internal static async Task ApplyAsync(DbConnection connection, DbTransaction transaction, CancellationToken token, bool existingOnly = false)
    {
        var groups = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var edited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var grants = new HashSet<(string Group, string Permission)>();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT name, revision FROM vega_groups";
        await using (var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await rows.ReadAsync(token).ConfigureAwait(false))
                groups.Add(rows.GetString(0), Convert.ToInt64(rows.GetValue(1)));
        command.CommandText = "SELECT DISTINCT target FROM vega_administration_audit WHERE operation LIKE 'group.%'";
        await using (var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await rows.ReadAsync(token).ConfigureAwait(false)) edited.Add(rows.GetString(0));
        command.CommandText = "SELECT group_name, permission FROM vega_group_permissions";
        await using (var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await rows.ReadAsync(token).ConfigureAwait(false))
                grants.Add((rows.GetString(0).ToLowerInvariant(), rows.GetString(1).ToLowerInvariant()));

        foreach (Role role in Roles)
        {
            bool exists = groups.TryGetValue(role.Name, out long revision);
            if (existingOnly && !exists) continue;
            if (edited.Contains(role.Name) || revision > 1 || (role.Name == "superadmin" && exists)) continue;
            if (!exists)
            {
                if (role.Parent is not null && !groups.ContainsKey(role.Parent)) continue;
                command.CommandText = "INSERT INTO vega_groups (name, parent_name, revision) VALUES (@name, @parent, 1)";
                command.Parameters.Clear();
                command.AddParameter("@name", role.Name);
                command.AddParameter("@parent", role.Parent);
                await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                groups.Add(role.Name, 1);
            }
            var missing = role.Permissions.Where(permission => !grants.Contains((role.Name, permission))).ToArray();
            if (missing.Length == 0) continue;
            command.Parameters.Clear();
            command.AddParameter("@name", role.Name);
            var values = new string[missing.Length];
            for (int i = 0; i < missing.Length; i++)
            {
                command.AddParameter($"@p{i}", missing[i]);
                values[i] = $"(@name, @p{i}, 1)";
            }
            command.CommandText = "INSERT INTO vega_group_permissions (group_name, permission, effect) VALUES " + string.Join(", ", values);
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }
}
