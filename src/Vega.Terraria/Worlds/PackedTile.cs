using System.Runtime.InteropServices;

namespace Vega.Terraria.Worlds;

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal readonly record struct PackedTile(
    ushort Type,
    ushort Wall,
    byte Liquid,
    ushort STileHeader,
    byte BTileHeader,
    byte BTileHeader2,
    byte BTileHeader3,
    short FrameX,
    short FrameY)
{
    public static PackedTile From(global::Terraria.ITile tile) =>
        new(
            tile.type,
            tile.wall,
            tile.liquid,
            tile.sTileHeader,
            tile.bTileHeader,
            tile.bTileHeader2,
            tile.bTileHeader3,
            tile.frameX,
            tile.frameY);

    public void CopyTo(global::Terraria.ITile tile)
    {
        tile.type = Type;
        tile.wall = Wall;
        tile.liquid = Liquid;
        tile.sTileHeader = STileHeader;
        tile.bTileHeader = BTileHeader;
        tile.bTileHeader2 = BTileHeader2;
        tile.bTileHeader3 = BTileHeader3;
        tile.frameX = FrameX;
        tile.frameY = FrameY;
    }

    public void Write(BinaryWriter writer, ushort runLength)
    {
        writer.Write(Type);
        writer.Write(Wall);
        writer.Write(Liquid);
        writer.Write(STileHeader);
        writer.Write(BTileHeader);
        writer.Write(BTileHeader2);
        writer.Write(BTileHeader3);
        writer.Write(FrameX);
        writer.Write(FrameY);
        writer.Write(runLength);
    }
}
