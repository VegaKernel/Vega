using System.Buffers.Binary;
using Terraria.ID;
using Main = Terraria.Main;
using Blocks = Terraria.ID.TileID.Sets.Conversion;
using Walls = Terraria.ID.WallID.Sets.Conversion;

namespace Vega.Terraria.Networking;

// WorldGen.Convert sends the wall and block separately. Only classify the exact
// single-cell changes made by green solution. Never mutate the world from a rate policy.
internal static class PurificationUpdate
{
    internal static bool Matches(int slot, ReadOnlySpan<byte> data)
    {
        if (data.Length is < 12 or > 20 || data[4] != 1 || data[5] != 1 || data[6] != 0 ||
            (uint)slot >= Main.player.Length || Main.player[slot] is not { active: true, dead: false } player ||
            (uint)player.selectedItem >= player.inventory.Length ||
            player.inventory[player.selectedItem]?.type is not (ItemID.Clentaminator or ItemID.Clentaminator2))
            return false;

        int x = BinaryPrimitives.ReadInt16LittleEndian(data);
        int y = BinaryPrimitives.ReadInt16LittleEndian(data[2..]);
        var grid = Main.tile;
        if (grid is null || x < 3 || y < 3 || x >= grid.Width - 3 || y >= grid.Height - 3) return false;
        var center = player.Center;
        float dx = center.X / 16 - x, dy = center.Y / 16 - y;
        // Includes the outer cells of a Terraformer spray and player movement in flight.
        if (!(dx * dx + dy * dy <= 112 * 112)) return false;
        return MatchesCell(grid[x, y], data[7..]);
    }

    private static bool MatchesCell(NativeTile t, ReadOnlySpan<byte> data)
    {
        // The client never transmits liquid here. Match all three headers, including
        // wires, actuator, paint, coatings and shape, against the authoritative cell.
        bool active = t.active(), wall = t.wall != 0;
        bool tilePaint = active && t.color() != 0, wallPaint = wall && t.wallColor() != 0;
        int a = (active ? 1 : 0) | (wall ? 4 : 0) | (t.wire() ? 16 : 0) | (t.halfBrick() ? 32 : 0) |
            (t.actuator() ? 64 : 0) | (t.inActive() ? 128 : 0);
        int b = (t.wire2() ? 1 : 0) | (t.wire3() ? 2 : 0) | (tilePaint ? 4 : 0) |
            (wallPaint ? 8 : 0) | (t.slope() << 4) | (t.wire4() ? 128 : 0);
        int c = (t.fullbrightBlock() ? 1 : 0) | (t.fullbrightWall() ? 2 : 0) |
            (t.invisibleBlock() ? 4 : 0) | (t.invisibleWall() ? 8 : 0);
        if (data[0] != a || data[1] != b || data[2] != c || (active && t.type >= TileID.Count) || t.wall >= WallID.Count)
            return false;

        bool framed = active && Main.tileFrameImportant[t.type];
        int length = 3 + (tilePaint ? 1 : 0) + (wallPaint ? 1 : 0) +
            (active ? framed ? 6 : 2 : 0) + (wall ? 2 : 0);
        if (data.Length != length) return false;
        int p = 3;
        if (tilePaint && data[p++] != t.color() || wallPaint && data[p++] != t.wallColor()) return false;
        ushort targetWall = wall ? BinaryPrimitives.ReadUInt16LittleEndian(data[^2..]) : (ushort)0;
        if (!active) return wall && t.wall != targetWall && IsCleanWall(t.wall, targetWall);
        ushort target = BinaryPrimitives.ReadUInt16LittleEndian(data[p..]);
        if (framed && (target != t.type || BinaryPrimitives.ReadInt16LittleEndian(data[(p + 2)..]) != t.frameX ||
            BinaryPrimitives.ReadInt16LittleEndian(data[(p + 4)..]) != t.frameY)) return false;
        return target == t.type
            ? wall && t.wall != targetWall && IsCleanWall(t.wall, targetWall)
            : !framed && t.wall == targetWall && IsCleanTile(t.type, target);
    }

    private static bool IsCleanTile(ushort from, ushort to) => to switch
    {
        TileID.Stone => Blocks.Stone[from],
        TileID.Grass => Blocks.Grass[from] && from is not (477 or 492) && !Blocks.JungleGrass[from],
        TileID.JungleGrass => Blocks.JungleGrass[from] || Blocks.MushroomGrass[from],
        TileID.Sand => Blocks.Sand[from],
        TileID.HardenedSand => Blocks.HardenedSand[from],
        TileID.Sandstone => Blocks.Sandstone[from],
        TileID.IceBlock => Blocks.Ice[from],
        477 => from == 492,
        _ => false
    };

    private static bool IsCleanWall(ushort from, ushort to) => from switch
    {
        69 or 70 or 81 => to is 63 or 64 or 65,
        80 => to is 15 or 64,
        262 => to == 61,
        274 => to == 185,
        >= 292 and <= 295 => to == from - 88,
        61 or 185 or >= 204 and <= 207 => false,
        _ => to switch
        {
            349 => Walls.Stone[from],
            212 => Walls.NewWall1[from],
            213 => Walls.NewWall2[from],
            214 => Walls.NewWall3[from],
            215 => Walls.NewWall4[from],
            216 => Walls.HardenedSand[from],
            187 => Walls.Sandstone[from],
            _ => false
        }
    };
}
