using Vega.Contracts.Players;

namespace Vega.Contracts.Items;

public enum RestrictedContentKind { Item, Projectile, Tile }

public interface IContentRestrictionPolicy
{
    bool HasRestrictions => true;
    bool IsAllowed(PlayerId player, RestrictedContentKind kind, int type);
}

/// <summary>Live inventory selection lookup for packet policy on the authoritative game thread.</summary>
public interface IPlayerItemSelection
{
    bool TryGetSelectedItemType(PlayerId player, out int type);
    void SuppressItemUse(PlayerId player, int selectedSlot);
    bool TryGetItemType(PlayerId player, int slot, out int type);
    /// <summary>Looks up an ammo-independent projectile of the specified or currently selected item.</summary>
    bool TryGetDirectProjectileType(PlayerId player, int? slot, out int type);
    void SuppressProjectileUse(PlayerId player, int type, int? selectedSlot = null);
    bool TryGetSuppressedProjectileType(PlayerId player, out int type);
}
