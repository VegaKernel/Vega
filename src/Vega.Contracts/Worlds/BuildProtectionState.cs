using static Vega.Contracts.Localization.VegaText;

namespace Vega.Contracts.Worlds;

/// <summary>World-wide building and spawn-area protection. Radius is measured in tiles.</summary>
public sealed record BuildProtectionState(bool GlobalDisabled = false, bool SpawnProtected = false, int SpawnRadius = 20)
{
    public const int MaximumSpawnRadius = 1000;

    public BuildProtectionState Validate()
    {
        if (SpawnRadius is < 1 or > MaximumSpawnRadius) throw new InvalidDataException(GetText("Spawn protection radius must be 1–1000 tiles."));
        return this;
    }
}
