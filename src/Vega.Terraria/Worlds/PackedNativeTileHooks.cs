using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.IO;
using TileGrid = TerrariaRuntime.ICollection<Terraria.ITile>;

namespace Vega.Terraria.Worlds;

/// <summary>Specialize the private implementation of the pinned native codecs, preserving their outer hooks.</summary>
internal sealed class PackedNativeTileHooks : IDisposable
{
    private readonly List<IDisposable> hooks = [];
    private static readonly object Present = new();

    public PackedNativeTileHooks()
    {
        try
        {
            Add(typeof(WorldGen), "terraria_runtime_hook_clearWorld", PatchClear);
            Add(typeof(WorldFile), "terraria_runtime_hook_LoadWorldTiles", PatchLoad);
            Add(typeof(WorldFile), "terraria_runtime_hook_SaveWorldTiles", PatchSave);
            Add(typeof(WorldFile), "terraria_runtime_hook_ClearTempTiles", il => PatchFieldReads(il, 2));
            Add(typeof(WorldGen.Skyblock), "ScanTiles", il => PatchFieldReads(il, 3));
            Add(typeof(Liquid), "QuickWater", il => PatchFieldReads(il, 1));
            Add(typeof(WorldGen), "terraria_runtime_hook_WaterCheck",
                il => PatchScan(il, nameof(WaterTile), row: 1, descending: true));
            Add(typeof(WorldFile), "terraria_runtime_hook_ConvertOldTileEntities",
                il => PatchScan(il, nameof(LegacyEntityTile), row: 3, descending: false));
            var method = typeof(Collision).GetMethod(nameof(Collision.SolidTiles),
                [typeof(int), typeof(int), typeof(int), typeof(int)])!;
            hooks.Add(new Hook(method, (CollisionHook)SolidTiles));
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        for (int i = hooks.Count - 1; i >= 0; i--) hooks[i].Dispose();
        hooks.Clear();
    }

    private void Add(Type type, string name, ILContext.Manipulator patch) =>
        hooks.Add(new ILHook(type.GetMethod(name, BindingFlags.Static | BindingFlags.Public)!, patch));

    private static Instruction[] GetTileReads(ILContext il, int expected = 2)
    {
        var reads = il.Instrs.Where(i => i.Operand is MethodReference { Name: "get_Item" } m &&
            m.DeclaringType.FullName == "TerrariaRuntime.ICollection`1<Terraria.ITile>").ToArray();
        if (reads.Length != expected) throw new InvalidOperationException($"Unexpected native tile reads in {il.Method.FullName}: {reads.Length}.");
        return reads;
    }

    private static void Call(ILContext il, Instruction instruction, string name)
    {
        instruction.OpCode = OpCodes.Call;
        instruction.Operand = il.Import(typeof(PackedNativeTileHooks).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!);
    }

    private static void Expect(Instruction instruction, string name)
    {
        if (instruction.Operand is not MethodReference method || method.Name != name)
            throw new InvalidOperationException($"Expected native tile operation {name}.");
    }

    private static void PatchClear(ILContext il)
    {
        var reads = GetTileReads(il);
        Expect(reads[1].Next, nameof(ITile.ClearEverything));
        Call(il, reads[0], nameof(CheckForClear));
        Call(il, reads[1], nameof(ClearCell));
        reads[1].Next.OpCode = OpCodes.Nop;
        reads[1].Next.Operand = null;
    }

    private static object? CheckForClear(TileGrid grid, int x, int y) =>
        grid is PackedNativeTileCollection && global::TerrariaRuntime.Hooks.Tile.Create is null
            ? Present : grid[x, y];

    private static void ClearCell(TileGrid grid, int x, int y)
    {
        if (grid is PackedNativeTileCollection packed) packed.ClearCell(x, y);
        else grid[x, y].ClearEverything();
    }

    private static void PatchLoad(ILContext il)
    {
        var read = GetTileReads(il)[1];
        var copy = read.Next.Next;
        Expect(copy, nameof(ITile.CopyFrom));
        read.OpCode = OpCodes.Nop;
        read.Operand = null;
        Call(il, copy, nameof(Copy));
    }

    private static void Copy(TileGrid grid, int x, int y, ITile source)
    {
        if (grid is PackedNativeTileCollection packed) packed.CopyCell(x, y, source);
        else grid[x, y].CopyFrom(source);
    }

    private static void PatchSave(ILContext il)
    {
        foreach (var read in GetTileReads(il))
        {
            var scratch = new VariableDefinition(il.Import(typeof(Tile)));
            il.Body.Variables.Add(scratch);
            read.OpCode = OpCodes.Ldloca;
            read.Operand = scratch;
            var cursor = new ILCursor(il).Goto(read, MoveType.After);
            cursor.Emit(OpCodes.Call, typeof(PackedNativeTileHooks).GetMethod(nameof(ReadForSave), BindingFlags.NonPublic | BindingFlags.Static)!);
        }
    }

    private static ITile ReadForSave(TileGrid grid, int x, int y, ref Tile? scratch) =>
        grid is PackedNativeTileCollection packed ? packed.ReadForSave(x, y, ref scratch) : grid[x, y];

    private static void PatchFieldReads(ILContext il, int count)
    {
#if NATIVE_TILE_DATA
        count -= il.Instrs.Count(i => i.Operand is MethodReference m && m.DeclaringType.FullName == "TerrariaRuntime.NativeTileReads" &&
            m.Name is "ReadType" or "ReadWall" or "ReadLiquid" or "ReadActive");
#endif
        foreach (var read in GetTileReads(il, count))
        {
            var property = read.Next;
            string helper = (property.Operand as MethodReference)?.Name switch
            {
                "get_type" => nameof(TileType),
                "get_wall" => nameof(Wall),
                "get_liquid" => nameof(LiquidAmount),
                "active" => nameof(Active),
                _ => throw new InvalidOperationException($"Unexpected tile field in {il.Method.FullName}.")
            };
            read.OpCode = OpCodes.Nop;
            read.Operand = null;
            Call(il, property, helper);
        }
    }

    private static ushort TileType(TileGrid g, int x, int y) => g is PackedNativeTileCollection p &&
        p.TryReadPrivate(x, y, out var v) ? v.Type : g[x, y].type;
    private static ushort Wall(TileGrid g, int x, int y) => g is PackedNativeTileCollection p &&
        p.TryReadPrivate(x, y, out var v) ? v.Wall : g[x, y].wall;
    private static byte LiquidAmount(TileGrid g, int x, int y) => g is PackedNativeTileCollection p &&
        p.TryReadPrivate(x, y, out var v) ? v.Liquid : g[x, y].liquid;
    private static bool Active(TileGrid g, int x, int y) => g is PackedNativeTileCollection p &&
        p.TryReadPrivate(x, y, out var v) ? (v.STileHeader & 0x20) != 0 : g[x, y].active();

    // Skip only a private cell for which the complete native loop body has no remaining work.
    private static void PatchScan(ILContext il, string selector, int row, bool descending)
    {
        var cursor = new ILCursor(il);
        cursor.GotoNext(i => i.Operand is MethodReference { Name: "get_Item" });
        var read = cursor.Next!;
        if (!read.Previous.MatchLdloc(row) || !read.Next.MatchStloc(out int tile) || !read.Next.Next.MatchLdloc(tile))
            throw new InvalidOperationException($"Unexpected tile scan in {il.Method.FullName}.");
        cursor.GotoNext(i => i.MatchLdloc(row), i => i.MatchLdcI4(1),
            i => descending ? i.MatchSub() : i.MatchAdd(), i => i.MatchStloc(row));
        var nextRow = cursor.Next!;
        Call(il, read, selector);
        cursor.Goto(read.Next, MoveType.After);
        cursor.Emit(OpCodes.Ldloc, il.Body.Variables[tile]);
        cursor.Emit(OpCodes.Brfalse, nextRow);
    }

    private static ITile? LegacyEntityTile(TileGrid g, int x, int y) =>
        g is PackedNativeTileCollection p && p.TryReadPrivate(x, y, out var value) &&
            value.Type is not (49 or 128 or 269 or 334) ? null : g[x, y] ?? throw new NullReferenceException();

    private static ITile? WaterTile(TileGrid g, int x, int y) =>
        g is PackedNativeTileCollection p && p.CompleteDryWaterCheck(x, y) ? null :
            g[x, y] ?? throw new NullReferenceException();

    private delegate bool OriginalCollision(int left, int right, int top, int bottom);
    private delegate bool CollisionHook(OriginalCollision original, int left, int right, int top, int bottom);
    private static bool SolidTiles(OriginalCollision original, int left, int right, int top, int bottom) =>
        global::Terraria.Main.tile is PackedNativeTileCollection packed
            ? packed.SolidTiles(left, right, top, bottom) : original(left, right, top, bottom);
}
