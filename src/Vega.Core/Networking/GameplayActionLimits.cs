namespace Vega.Core.Networking;

/// <summary>Inbound action budgets for one player in a one-second window. Zero disables that budget.</summary>
public sealed record GameplayActionLimits(
    int ChestGetContents = 2, int PlaceChest = 3, int SpectatePlayer = 2, int PlayerDeathV2 = 2,
    int LiquidSet = 60, int MassWireOperation = 60, int TileBreak = 0, int TilePlace = 0,
    int TilePaint = 0, int TileSquareCells = 0, int ProjectileUpdates = 0, int HealOther = 0,
    bool DisconnectOnLimit = false)
{
    internal GameplayActionLimits Validate()
    {
        if (ChestGetContents < 0 || PlaceChest < 0 || SpectatePlayer < 0 || PlayerDeathV2 < 0 ||
            LiquidSet < 0 || MassWireOperation < 0 || TileBreak < 0 || TilePlace < 0 || TilePaint < 0 ||
            TileSquareCells < 0 || ProjectileUpdates < 0 || HealOther < 0)
            throw new InvalidDataException(Vega.Contracts.Localization.VegaText.ServerText("Action budgets must be zero or greater."));
        return this;
    }
}
