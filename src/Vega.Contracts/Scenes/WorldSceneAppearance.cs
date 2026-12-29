using Vega.Contracts.Players;

namespace Vega.Contracts.Scenes;

/// <summary>Optional visual overrides for one client. Null fields follow the authoritative world.
/// World identity, dimensions, progression, character mode and spawn data are never replaced.</summary>
public sealed record WorldSceneAppearance
{
    /// <summary>Seconds since dawn (04:30) or dusk (19:30), using Terraria's day/night clock.</summary>
    public int? Time { get; init; }
    public string? WorldName { get; init; }
    public bool? DayTime { get; init; }
    public short? SunModY { get; init; }
    public short? MoonModY { get; init; }
    /// <summary>Client surface depth in tiles. Only affects this viewer's world information.</summary>
    public short? WorldSurface { get; init; }
    /// <summary>Client cavern depth in tiles. Does not move terrain or alter server simulation.</summary>
    public short? RockLayer { get; init; }
    public bool? BloodMoon { get; init; }
    public bool? Eclipse { get; init; }
    public byte? MoonPhase { get; init; }
    public byte? MoonType { get; init; }
    public byte? TreeBG1 { get; init; }
    public byte? TreeBG2 { get; init; }
    public byte? TreeBG3 { get; init; }
    public byte? TreeBG4 { get; init; }
    public byte? CorruptBG { get; init; }
    public byte? JungleBG { get; init; }
    public byte? SnowBG { get; init; }
    public byte? HallowBG { get; init; }
    public byte? CrimsonBG { get; init; }
    public byte? DesertBG { get; init; }
    public byte? OceanBG { get; init; }
    public byte? MushroomBG { get; init; }
    public byte? UnderworldBG { get; init; }
    public byte? IceBackStyle { get; init; }
    public byte? JungleBackStyle { get; init; }
    public byte? HellBackStyle { get; init; }
    public float? WindSpeedTarget { get; init; }
    public byte? NumClouds { get; init; }
    public float? MaxRaining { get; init; }
    public float? CloudBackGroundActive { get; init; }
    public bool? PumpkinMoon { get; init; }
    public bool? SnowMoon { get; init; }
    public bool? SlimeRain { get; init; }
    public bool? PartyIsUp { get; init; }
    public bool? SandstormHappening { get; init; }
    public float? SandstormIntendedSeverity { get; init; }
    public bool? LanternsUp { get; init; }
    public int? TreeX0 { get; init; }
    public int? TreeX1 { get; init; }
    public int? TreeX2 { get; init; }
    public int? CaveBackX0 { get; init; }
    public int? CaveBackX1 { get; init; }
    public int? CaveBackX2 { get; init; }
    public byte? TreeStyle0 { get; init; }
    public byte? TreeStyle1 { get; init; }
    public byte? TreeStyle2 { get; init; }
    public byte? TreeStyle3 { get; init; }
    public byte? CaveBackStyle0 { get; init; }
    public byte? CaveBackStyle1 { get; init; }
    public byte? CaveBackStyle2 { get; init; }
    public byte? CaveBackStyle3 { get; init; }

    /// <summary>Validate before persisting. The host also rejects invalid projections at application time.</summary>
    public bool IsValid()
    {
        if (Time is < 0 or >= 54000 || DayTime == false && Time >= 32400 ||
            WorldName is { Length: 0 or > 64 } || WorldName?.Any(char.IsControl) == true)
            return false;
        if (WorldSurface is < 0 or > 2400 || RockLayer is < 0 or > 2400 || WorldSurface > RockLayer) return false;
        if (MoonPhase > 7) return false;
        if (MoonType > 8) return false;
        if (TreeBG1 > 13) return false;
        if (TreeBG2 > 13) return false;
        if (TreeBG3 > 13) return false;
        if (TreeBG4 > 13) return false;
        if (CorruptBG > 1) return false;
        if (JungleBG > 1) return false;
        if (SnowBG > 7) return false;
        if (HallowBG > 2) return false;
        if (CrimsonBG > 2) return false;
        if (DesertBG > 4) return false;
        if (OceanBG > 5) return false;
        if (MushroomBG > 1) return false;
        if (UnderworldBG > 2) return false;
        if (IceBackStyle > 3) return false;
        if (JungleBackStyle > 1) return false;
        if (HellBackStyle > 2) return false;
        if (WindSpeedTarget is float windSpeedTarget && (!float.IsFinite(windSpeedTarget) || windSpeedTarget is < -1 or > 1)) return false;
        if (NumClouds > 200) return false;
        if (MaxRaining is float maxRaining && (!float.IsFinite(maxRaining) || maxRaining is < 0 or > 1)) return false;
        if (CloudBackGroundActive is float cloudBackGroundActive && (!float.IsFinite(cloudBackGroundActive) || cloudBackGroundActive is < 0 or > 1)) return false;
        if (SandstormIntendedSeverity is float sandstormIntendedSeverity && (!float.IsFinite(sandstormIntendedSeverity) || sandstormIntendedSeverity is < 0 or > 1)) return false;
        if (TreeX0 is < 0 or > 8400) return false;
        if (TreeX1 is < 0 or > 8400) return false;
        if (TreeX2 is < 0 or > 8400) return false;
        if (CaveBackX0 is < 0 or > 8400) return false;
        if (CaveBackX1 is < 0 or > 8400) return false;
        if (CaveBackX2 is < 0 or > 8400) return false;
        if (TreeStyle0 > 5) return false;
        if (TreeStyle1 > 5) return false;
        if (TreeStyle2 > 5) return false;
        if (TreeStyle3 > 5) return false;
        if (CaveBackStyle0 > 7) return false;
        if (CaveBackStyle1 > 7) return false;
        if (CaveBackStyle2 > 7) return false;
        if (CaveBackStyle3 > 7) return false;
        return true;
    }
}

/// <summary>Plugin-owned visual overrides, bound to exact player sessions in one world.
/// Call on the game thread. Disposal restores native visuals for any remaining viewers.</summary>
public interface IWorldScenePresentation : IDisposable
{
    /// <summary>Apply an appearance, or null to restore vanilla visuals. Force resends even when unchanged.
    /// Returns false if the session, execution thread, or supplied appearance is invalid.</summary>
    bool Set(PlayerSnapshot player, WorldSceneAppearance? appearance, bool force = false);
}
