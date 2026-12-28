using System.Collections.Frozen;

namespace Vega.Contracts.Authorization;

/// <summary>One-way permission names used by imported groups. Never alias an administrative capability to a wider one.</summary>
internal static class ImportedPermissions
{
    internal static readonly FrozenDictionary<string, string> LegacyByCurrent = new Dictionary<string, string>
    {
        ["vega.restrictions.bypass.item"] = "vega.item.usebanned",
        ["vega.restrictions.bypass.projectile"] = "vega.projectiles.usebanned",
        ["vega.restrictions.bypass.tile"] = "vega.tiles.usebanned",
        ["vega.operations.logs"] = "vega.admin.viewlogs",
        ["vega.players.annoy"] = "vega.annoy",
        ["vega.players.rocket"] = "vega.annoy",
        ["vega.players.firework"] = "vega.annoy",
        ["vega.admin.whitelist"] = "vega.cfg.whitelist",
        ["vega.world.butcher"] = "vega.npc.butcher",
        ["vega.world.renamenpc"] = "vega.npc.rename",
        ["vega.world.spawnboss"] = "vega.npc.spawnboss",
        ["vega.world.spawnmob"] = "vega.npc.spawnmob",
        ["vega.world.clearangler"] = "vega.npc.clearanglerquests",
        ["vega.world.mode"] = "vega.world.toggleexpert",
        ["vega.world.forcehalloween"] = "vega.world.sethalloween",
        ["vega.world.forcexmas"] = "vega.world.setxmas",
        ["vega.world.evil"] = "vega.world.switchevil",
        ["vega.world.settle"] = "vega.world.settleliquids",
        ["vega.world.time"] = "vega.world.time.set",
        ["vega.players.buff"] = "vega.buff.self",
        ["vega.world.clear"] = "vega.clear",
        ["vega.players.buff.others"] = "vega.buff.others",
        ["vega.players.godmode"] = "vega.godmode",
        ["vega.players.heal"] = "vega.heal",
        ["vega.players.kill"] = "vega.kill",
        ["vega.operations.rest.manage"] = "vega.rest.manage",
        ["vega.players.slap"] = "vega.slap",
        ["vega.world.reference"] = "vega.cfg.createdumps",
        ["vega.world.sync"] = "vega.synclocalarea",
        ["vega.players.respawn"] = "vega.respawn",
        ["vega.players.godmode.others"] = "vega.godmode.other",
        ["vega.players.respawn.others"] = "vega.respawn.other",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
}
