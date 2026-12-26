using Vega.Contracts.Worlds;

namespace Vega.Contracts.Players;

/// <summary>TShock-compatible name-prefix/slot selectors, restricted to the command's world.</summary>
public static class PlayerTargetLookup
{
    /// <summary>Matches one online snapshot. A numeric slot comes first, followed by name prefixes.
    /// Use <c>tsi:</c> for a slot only or <c>tsn:</c> for an exact name only.</summary>
    public static IReadOnlyList<PlayerSnapshot> FindByNameOrSlot(IPlayerDirectory players, WorldId worldId, string rawSearch)
    {
        ArgumentNullException.ThrowIfNull(rawSearch);
        var search = rawSearch.AsSpan().Trim();
        bool exactIndexOnly = search.StartsWith("tsi:", StringComparison.OrdinalIgnoreCase);
        bool exactNameOnly = search.StartsWith("tsn:", StringComparison.OrdinalIgnoreCase);
        if (exactIndexOnly || exactNameOnly) search = search[4..];
        if (search.IsEmpty) return [];

        bool numeric = int.TryParse(search, out int slot);
        if (exactIndexOnly && !numeric) return [];
        var online = players.SnapshotOnlinePlayers();
        List<PlayerSnapshot>? matches = null;
        for (int i = 0; i < online.Count; i++)
        {
            var player = online[i];
            if (player.WorldId != worldId) continue;
            if (!exactNameOnly && numeric && player.Id.Slot == slot)
            {
                if (exactIndexOnly) return [player];
                // The slot can also match its own name prefix. Return it only once.
                (matches ??= []).Insert(0, player);
            }
            else if (!exactIndexOnly && (!exactNameOnly || player.Name.Length == search.Length) &&
                player.Name.AsSpan().StartsWith(search, StringComparison.OrdinalIgnoreCase))
                (matches ??= []).Add(player);
        }
        return matches is null ? [] : matches;
    }
}
