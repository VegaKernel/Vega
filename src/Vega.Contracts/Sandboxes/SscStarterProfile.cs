namespace Vega.Contracts.Sandboxes;

/// <summary>Server-owned initial stats and slots for a newly provisioned SSC character.</summary>
public sealed record SscStarterProfile(int Health = 100, int Mana = 20, IReadOnlyList<SscStarterItem>? Inventory = null);

/// <summary>One ordinary inventory slot in a starter profile.</summary>
public sealed record SscStarterItem(int Slot, int ItemId, int Stack = 1, byte Prefix = 0);
