using System.Data.Common;
using Vega.Contracts.Authorization;

namespace Vega.Persistence.Relational;

/// <summary>Built-in first-start roles and their Vega permission names.</summary>
internal static class DefaultGroups
{
    private sealed record Role(string Name, string? Parent, string[] Permissions);

    private static readonly Role[] Roles =
    [
        new("guest", null,
        [
            "vega.world.modify", "vega.account.register", "vega.account.login", "vega.partychat",
            "vega.thirdperson", "vega.canchat", "vega.synclocalarea", "vega.sendemoji", "vega.chat.party",
            "vega.chat.me", "vega.world.sync", "vega.commands.help", "vega.commands.aliases",
            "vega.commands.lang", "vega.commands.motd", "vega.commands.rules", "vega.commands.playing",
            "vega.commands.bossdamage", "vega.commands.playtime", "vega.players.deaths.self",
            "vega.players.deaths.others", "vega.players.platform.self"
        ]),
        new("default", "guest",
        [
            "mentions.player", "vega.warp", "vega.account.changepassword", "vega.account.logout",
            "vega.npc.summonboss", "vega.npc.spawnpets", "vega.world.worldupgrades", "vega.whisper",
            "vega.tp.wormhole", "vega.world.paint", "vega.tp.pylon", "vega.tp.tppotion", "vega.tp.magicconch",
            "vega.tp.demonconch", "vega.chat.whisper", "vega.navigation.warp"
        ]),
        new("vip", "default",
        [
            "vega.reservedslot", "vega.npc.rename", "vega.npc.startinvasion", "vega.npc.summonboss",
            "vega.whisper", "vega.tp.wormhole", "vega.world.renamenpc"
        ]),
        new("insecure-guest", null,
        [
            "vega.world.modify", "vega.account.register", "vega.account.login", "vega.partychat",
            "vega.thirdperson", "vega.canchat", "vega.synclocalarea", "vega.sendemoji", "vega.warp",
            "vega.npc.summonboss", "vega.npc.spawnpets", "vega.world.worldupgrades", "vega.npc.startinvasion",
            "vega.whisper", "vega.tp.wormhole", "vega.world.paint", "vega.tp.pylon", "vega.tp.tppotion",
            "vega.tp.magicconch", "vega.tp.demonconch", "vega.world.movenpc", "vega.tp.rod",
            "vega.npc.hurttown", "vega.npc.startdd2", "vega.chat.party", "vega.chat.me", "vega.world.sync",
            "vega.chat.whisper", "vega.navigation.warp", "vega.commands.help", "vega.commands.aliases",
            "vega.commands.lang", "vega.commands.motd", "vega.commands.rules", "vega.commands.playing",
            "vega.commands.bossdamage", "vega.commands.playtime", "vega.players.deaths.self",
            "vega.players.deaths.others", "vega.players.platform.self"
        ]),
        new("newadmin", "vip",
        [
            "vega.admin.kick", "vega.world.editspawn", "vega.reservedslot", "vega.annoy",
            "vega.accountinfo.check", "vega.tp.getpos", "vega.admin.mute", "vega.tp.rod", "vega.admin.savessi",
            "vega.admin.seeplayerids", "vega.world.time.bloodmoon", "vega.world.time.dropmeteor",
            "vega.world.time.eclipse", "vega.world.time.fullmoon", "vega.world.time.set", "vega.navigation.pos",
            "vega.players.annoy", "vega.world.time", "vega.ssc.save", "vega.world.events",
            "vega.world.events.fullmoon", "vega.world.events.bloodmoon", "vega.world.events.eclipse",
            "vega.world.events.meteor"
        ]),
        new("admin", "newadmin",
        [
            "mentions.group", "mentions.everyone", "vega.admin.ban", "vega.cfg.whitelist", "vega.npc.spawnboss",
            "vega.npc.spawnmob", "vega.admin.warp", "vega.world.time.set", "vega.tp.self", "vega.slap",
            "vega.kill", "vega.admin.viewlogs", "vega.admin.nokick", "vega.tp.others",
            "vega.accountinfo.details", "vega.admin.broadcast", "vega.tp.home", "vega.tp.allothers",
            "vega.tp.block", "vega.tp.npc", "vega.tp.pos", "vega.tp.silent", "vega.admin.userinfo",
            "vega.tp.spawn", "vega.admin.whitelist", "vega.world.spawnboss", "vega.world.spawnmob",
            "vega.navigation.tp", "vega.navigation.others", "vega.navigation.tppos", "vega.navigation.tpnpc",
            "vega.navigation.warp.manage", "vega.navigation.spawn", "vega.navigation.home",
            "vega.navigation.allow", "vega.players.slap", "vega.players.kill", "vega.operations.logs",
            "vega.players.inspect"
        ]),
        new("trustedadmin", "admin",
        [
            "vega.cfg.maintenance", "vega.npc.butcher", "vega.item.spawn", "vega.item.give", "vega.heal",
            "vega.admin.noban", "vega.item.usebanned", "vega.ignore.sendtilesquare", "vega.buff.self",
            "vega.buff.others", "vega.clear", "vega.npc.clearanglerquests", "vega.godmode",
            "vega.godmode.other", "vega.ignore.damage", "vega.ignore.hp", "vega.ignore.removetile",
            "vega.ignore.liquid", "vega.ignore.mp", "vega.ignore.paint", "vega.ignore.placetile",
            "vega.ignore.projectile", "vega.ignore.itemstack", "vega.npc.invade", "vega.npc.startdd2",
            "vega.ssc.upload", "vega.ssc.upload.others", "vega.npc.spawnpets", "vega.journey.time.freeze",
            "vega.journey.time.set", "vega.journey.time.setspeed", "vega.journey.godmode",
            "vega.journey.wind.strength", "vega.journey.wind.freeze", "vega.journey.rain.strength",
            "vega.journey.rain.freeze", "vega.journey.placementrange", "vega.journey.setdifficulty",
            "vega.journey.biomespreadfreeze", "vega.journey.setspawnrate", "vega.journey.research",
            "vega.cfg.createdumps", "vega.cfg.whitelist", "vega.world.editregion", "vega.world.editspawn",
            "vega.world.events", "vega.world.events.bloodmoon", "vega.world.events.eclipse",
            "vega.world.events.fullmoon", "vega.world.events.invasion", "vega.world.events.lanternsnight",
            "vega.world.events.meteor", "vega.world.events.meteorshower", "vega.world.events.rain",
            "vega.world.events.sandstorm", "vega.world.hardmode", "vega.world.modify", "vega.world.movenpc",
            "vega.world.paint", "vega.world.rain", "vega.world.sandstorm", "vega.world.time.bloodmoon",
            "vega.world.time.dropmeteor", "vega.world.time.eclipse", "vega.world.time.fullmoon",
            "vega.world.time.set", "vega.world.worldupgrades", "vega.config.manage", "vega.items.give",
            "vega.items.self", "vega.players.godmode", "vega.players.godmode.others", "vega.players.heal",
            "vega.players.buff", "vega.players.buff.others", "vega.world.butcher", "vega.world.clear",
            "vega.world.clearangler", "vega.world.events.*"
        ]),
        new("owner", "trustedadmin",
        [
            "vega.su", "vega.ignore.dropbanneditem", "vega.admin.antibuild", "vega.projectiles.usebanned",
            "vega.tiles.usebanned", "vega.admin.group", "vega.admin.itemban", "vega.admin.projectileban",
            "vega.admin.region", "vega.admin.tileban", "vega.npc.maxspawns", "vega.info",
            "vega.admin.tempgroup", "vega.npc.spawnrate", "vega.tp.override", "vega.cfg.createdumps",
            "vega.groups.manage", "vega.accounts.manage", "vega.regions.manage", "vega.restrictions.manage",
            "vega.world.spawnrate", "vega.world.maxspawns", "vega.navigation.override"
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
        var permissions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT name, revision, permissions FROM vega_groups";
        await using (var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await rows.ReadAsync(token).ConfigureAwait(false))
            {
                groups.Add(rows.GetString(0), Convert.ToInt64(rows.GetValue(1)));
                permissions.Add(rows.GetString(0), rows.IsDBNull(2) ? "" : rows.GetString(2));
            }
        command.CommandText = "SELECT DISTINCT target FROM vega_administration_audit WHERE operation LIKE 'group.%'";
        await using (var rows = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
            while (await rows.ReadAsync(token).ConfigureAwait(false)) edited.Add(rows.GetString(0));
        foreach (Role role in Roles)
        {
            bool exists = groups.TryGetValue(role.Name, out long revision);
            if (existingOnly && !exists) continue;
            if (edited.Contains(role.Name) || revision > 1 || (role.Name == "superadmin" && exists)) continue;
            var rules = GroupPermissions.Parse(permissions.GetValueOrDefault(role.Name, ""));
            foreach (string permission in role.Permissions) rules.TryAdd(permission, PermissionEffect.Grant);
            command.Parameters.Clear();
            command.AddParameter("@name", role.Name);
            command.AddParameter("@permissions", GroupPermissions.Format(rules));
            if (!exists)
            {
                if (role.Parent is not null && !groups.ContainsKey(role.Parent)) continue;
                command.CommandText = "INSERT INTO vega_groups (name,parent_name,revision,permissions) VALUES (@name,@parent,1,@permissions)";
                command.AddParameter("@parent", role.Parent);
                groups.Add(role.Name, 1);
            }
            else
                command.CommandText = "UPDATE vega_groups SET permissions=@permissions WHERE name=@name";
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
    }
}
