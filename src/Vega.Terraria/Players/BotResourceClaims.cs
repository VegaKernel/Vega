namespace Vega.Terraria.Players;

/// <summary>World-thread reservations avoid several bots pursuing the same resource.</summary>
internal sealed class BotResourceClaims
{
    private readonly Dictionary<(bool Tile, int X, int Y), BotActions> claims = [];

    internal bool Available(bool tile, int x, int y, BotActions owner) =>
        !claims.TryGetValue((tile, x, y), out var existing) || ReferenceEquals(existing, owner);

    internal void Claim(bool tile, int x, int y, BotActions owner) => claims[(tile, x, y)] = owner;

    internal void Release(bool tile, int x, int y, BotActions owner)
    {
        if (claims.TryGetValue((tile, x, y), out var existing) && ReferenceEquals(existing, owner))
            claims.Remove((tile, x, y));
    }
}
