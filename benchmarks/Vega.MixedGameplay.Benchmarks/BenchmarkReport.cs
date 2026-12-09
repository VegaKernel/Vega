using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vega.MixedGameplay.Benchmarks;

internal static class BenchmarkReport
{
    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };

    public static void Write(string path, object report) =>
        File.WriteAllText(path, ToNode(report)!.ToJsonString(Format));

    private static JsonNode? ToNode(object? value)
    {
        if (value is null) return null;
        // Arrays of benchmark-owned records must be detached element by element;
        // their reflected SyncRoot would otherwise point back to the array.
        if (value is Array items)
        {
            var array = new JsonArray();
            foreach (object? item in items) array.Add(ToNode(item));
            return array;
        }
        Type type = value.GetType();
        if (type.Assembly != typeof(BenchmarkReport).Assembly)
            return JsonSerializer.SerializeToNode(value, type);

        // The serializer's reflection cache can outlive a collectible plugin.
        // Only framework values enter it. Report records are detached here.
        var node = new JsonObject();
        foreach (var property in type.GetProperties())
            node[property.Name] = ToNode(property.GetValue(value));
        return node;
    }
}
