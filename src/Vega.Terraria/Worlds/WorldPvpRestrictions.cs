namespace Vega.Terraria.Worlds;

/// <summary>A nonzero allowed prefix exempts that exact weapon variant.</summary>
public sealed record PvpWeaponRule(int Type, byte AllowedPrefix = 0, bool BlockUse = false);
public sealed record PvpProjectileRule(int Type, bool BlockSpawn = false);

/// <summary>Optional additional rules for normal, voluntary PvP in this world.</summary>
public sealed record WorldPvpRestrictions
{
    public PvpWeaponRule[] Weapons { get; init; } = [];
    public PvpProjectileRule[] Projectiles { get; init; } = [];
    public int[] Armor { get; init; } = [];
    public int[] Accessories { get; init; } = [];
    public int[] Buffs { get; init; } = [];
    public string[] BlockedCommands { get; init; } = [];
    public bool BlockPortals { get; init; }
    public bool SolarArmorDebuff { get; init; }
    public bool BlockTeleport { get; init; }
    public bool DisallowDuplicateEquipment { get; init; }
    public bool ClearProjectilesOnToggle { get; init; }
    public bool DisableOnLoadoutChange { get; init; }

    internal void Validate()
    {
        if (Weapons is null || Weapons.Any(w => w is null || w.Type is <= 0 or > short.MaxValue) ||
            Weapons.DistinctBy(w => w.Type).Count() != Weapons.Length ||
            Projectiles is null || Projectiles.Any(p => p is null || p.Type is <= 0 or > short.MaxValue) ||
            Projectiles.DistinctBy(p => p.Type).Count() != Projectiles.Length ||
            Invalid(Armor) || Invalid(Accessories) || Invalid(Buffs) ||
            BlockedCommands is null || BlockedCommands.Any(name => string.IsNullOrWhiteSpace(name) ||
                name.Any(c => c is < '!' or > '~' || c is '/' or '.')))
            throw new InvalidDataException("Invalid PvP restrictions in world-rules.json.");

        static bool Invalid(int[] ids) => ids is null || ids.Any(i => i is <= 0 or > short.MaxValue);
    }
}
