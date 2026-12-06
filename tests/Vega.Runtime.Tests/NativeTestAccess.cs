using System.Reflection;
using Terraria;
using Terraria.DataStructures;
using Terraria.IO;
using Terraria.ObjectData;
using Terraria.UI;

namespace Vega.Runtime.Tests;

// Native fixture state formerly publicized by the IL patcher. Keep it
// test-only instead of expanding the production runtime's public surface.
internal static class NativeTestAccess
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static FieldInfo Field(Type type, string name, BindingFlags flags = Static) => type.GetField(name, flags)!;
    private static T Read<T>(Type type, string name) => (T)Field(type, name).GetValue(null)!;
    private static void Write(Type type, string name, object? value) => Field(type, name).SetValue(null, value);

    internal static INetDiagnosticsUI Diagnostics { get => Read<INetDiagnosticsUI>(typeof(Main), "_activeNetDiagnosticsUI"); set => Write(typeof(Main), "_activeNetDiagnosticsUI", value); }
    internal static List<TileObjectData> TileData { get => Read<List<TileObjectData>>(typeof(TileObjectData), "_data"); set => Write(typeof(TileObjectData), "_data", value); }
    internal static int WorldVersion { get => Read<int>(typeof(WorldFile), "_versionNumber"); set => Write(typeof(WorldFile), "_versionNumber", value); }
    internal static int[,] ProjectileIndex => Read<int[,]>(typeof(Projectile), "keyToIndex");
    internal static uint GameUpdateCount { get => Main.GameUpdateCount; set => Write(typeof(Main), "_gameUpdateCount", value); }
    internal static int[] GlowTime { get => Read<int[]>(typeof(ItemSlot), "inventoryGlowTimeChest"); set => Write(typeof(ItemSlot), "inventoryGlowTimeChest", value); }
    internal static float[] GlowHue { get => Read<float[]>(typeof(ItemSlot), "inventoryGlowHueChest"); set => Write(typeof(ItemSlot), "inventoryGlowHueChest", value); }
    internal static Array CoinEntries { get => Read<Array>(typeof(CoinSlot), "ChestEntries"); set => Write(typeof(CoinSlot), "ChestEntries", value); }
    internal static Array NewCoinEntries(int length) => Array.CreateInstance(Field(typeof(CoinSlot), "ChestEntries").FieldType.GetElementType()!, length);
    internal static NPC WithGeneration(NPC npc, byte generation)
    {
        typeof(NPC).GetProperty(nameof(NPC.generation))!.SetValue(npc, generation);
        return npc;
    }
    internal static void SetTalkNpc(Player player, int value) => typeof(Player).GetProperty(nameof(Player.talkNPC))!.SetValue(player, value);
    internal static int Shop { get => Main.npcShop; set => typeof(Main).GetProperty(nameof(Main.npcShop))!.SetValue(null, value); }
    internal static TileEntitiesManager CreateEntityManager(int next, Dictionary<int, TileEntity> types)
    {
        var manager = new TileEntitiesManager();
        Field(typeof(TileEntitiesManager), "_nextEntityID", Instance).SetValue(manager, next);
        Field(typeof(TileEntitiesManager), "_types", Instance).SetValue(manager, types);
        return manager;
    }
    internal static void SetupBaseObject(TileObjectData data) => typeof(TileObjectData).GetMethod("SetupBaseObject", Instance)!.Invoke(data, null);
    internal static void Calculate(TileObjectData data) => typeof(TileObjectData).GetMethod("Calculate", Instance)!.Invoke(data, null);
}
