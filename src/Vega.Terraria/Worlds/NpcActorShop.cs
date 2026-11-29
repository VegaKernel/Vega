using Multiplicity.Packets;
using Vega.Contracts.Worlds;

namespace Vega.Terraria.Worlds;

internal sealed class NpcActorShop(NpcShopCatalog? catalog)
{
    private readonly HashSet<string> soldOut = new(StringComparer.Ordinal);
    private byte[]? presentation;

    public NpcShopCatalog? Catalog { get; private set; } = catalog;
    public long Revision { get; private set; } = 1;
    public IReadOnlyList<string> SnapshotSoldOut() => Array.AsReadOnly(soldOut.ToArray());

    public void Replace(NpcShopCatalog? next)
    {
        Catalog = next;
        soldOut.Clear();
        Invalidate();
    }

    public bool IsAvailable(string offerId, long revision) => Revision == revision && !soldOut.Contains(offerId);

    public bool TryGetOffer(string id, out NpcShopOffer offer)
    {
        if (Catalog is { } current && !soldOut.Contains(id))
        {
            for (int i = 0; i < current.Offers.Count; i++)
            {
                var candidate = current.Offers[i];
                if (candidate.Id != id) continue;
                offer = candidate;
                return true;
            }
        }
        offer = default;
        return false;
    }

    public void RecordPurchase(NpcShopOffer offer)
    {
        if (offer.BuyOnce && soldOut.Add(offer.Id)) Invalidate();
    }

    private void Invalidate()
    {
        Revision++;
        presentation = null;
    }

    public byte[]? Presentation => Catalog is { } current ? presentation ??= Encode(current, soldOut) : null;

    internal static byte[] Encode(NpcShopCatalog catalog, IReadOnlySet<string>? soldOut = null)
    {
        using var stream = new MemoryStream(NpcShopCatalog.MaximumOffers * 14);
        // Native shop override addresses the current local UI. Empty slots clear leftover stock.
        var packet = new NpcShopItem();
        for (byte i = 0; i < NpcShopCatalog.MaximumOffers; i++)
        {
            NpcShopOffer offer = i < catalog.Offers.Count ? catalog.Offers[i] : default;
            if (offer.ItemPrice is not null || offer.EconomyPrice is not null || offer.Id is not null && soldOut?.Contains(offer.Id) == true) offer = default;
            packet.Slot = i;
            packet.ItemType = offer.ItemType;
            packet.Stack = offer.Stack;
            packet.Prefix = offer.Prefix;
            packet.Value = offer.BaseValue;
            packet.Flags = offer.BuyOnce ? NpcShopItemFlags.BuyOnce : NpcShopItemFlags.None;
            packet.ToStream(stream);
        }
        return stream.ToArray();
    }
}
