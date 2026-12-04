using System.Text.Json;
using System.Text.Json.Serialization;
using Vega.Contracts.Cluster;
using Vega.Contracts.Cluster.Events;
using Vega.Contracts.Accounts;
using Vega.Contracts.Moderation;
using Vega.PluginSdk;

namespace Vega.PluginSerialization;

// Loaded into the plugin ALC, alongside its private System.Text.Json.
// No JSON library type escapes via the shared SDK interface.
internal sealed class PluginJsonSerializer : IPluginJson
{
    private readonly JsonSerializerOptions options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public PluginJsonSerializer() { }

    public PluginJsonSerializer(IPluginJson shared)
    {
        // These host-owned contracts have annotations from the host's JSON assembly.
        // They have closed, non-polymorphic schemas and cannot contain plugin DTOs.
        options.Converters.Add(new SharedContractConverter<ServerId>(shared));
        options.Converters.Add(new SharedContractConverter<ClusterServerRole>(shared));
        options.Converters.Add(new SharedContractConverter<PluginClusterNotification>(shared));
        options.Converters.Add(new SharedContractConverter<AccountSnapshot>(shared));
        options.Converters.Add(new SharedContractConverter<MuteSnapshot>(shared));
        options.Converters.Add(new SharedContractConverter<GlobalBanCreated>(shared));
    }

    public string Serialize<T>(T value)
    {
        try { return JsonSerializer.Serialize(value, options); }
        catch (JsonException ex) { throw new InvalidDataException(ex.Message); }
    }
    public byte[] SerializeBytes<T>(T value)
    {
        try { return JsonSerializer.SerializeToUtf8Bytes(value, options); }
        catch (JsonException ex) { throw new InvalidDataException(ex.Message); }
    }
    public T? Deserialize<T>(string json)
    {
        try { return JsonSerializer.Deserialize<T>(json, options); }
        catch (JsonException ex) { throw new InvalidDataException(ex.Message); }
    }
    public T? DeserializeBytes<T>(byte[] json)
    {
        try { return JsonSerializer.Deserialize<T>(json, options); }
        catch (JsonException ex) { throw new InvalidDataException(ex.Message); }
    }

    private sealed class SharedContractConverter<T>(IPluginJson shared) : JsonConverter<T>
    {
        public override T? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            return shared.Deserialize<T>(document.RootElement.GetRawText());
        }
        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteRawValue(shared.Serialize(value));
    }
}
