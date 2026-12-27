namespace Vega.Contracts.Accounts;

/// <summary>Stable account key. Zero is unassigned. Imported accounts may have negative IDs.</summary>
public readonly record struct AccountId(int Value);
