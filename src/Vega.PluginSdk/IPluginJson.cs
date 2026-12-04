namespace Vega.PluginSdk;

internal interface IPluginJson
{
    string Serialize<T>(T value);
    T? Deserialize<T>(string json);
    byte[] SerializeBytes<T>(T value);
    T? DeserializeBytes<T>(byte[] json);
}
