using Vega.PluginSdk;
using Vega.PluginSerialization;

namespace Vega.Core.Modules;

// One lazily created serializer per activation; stale SDK handles cannot recreate it.
internal sealed class PluginJsonSession(ServerPluginLoadContext? context) : IPluginJson, IDisposable
{
    private Lazy<IPluginJson>? serializer = new(() => context is null
        ? new PluginJsonSerializer()
        : context.CreateJsonSerializer());

    private IPluginJson Current => Volatile.Read(ref serializer)?.Value ??
        throw new ObjectDisposedException(nameof(PluginJsonSession));

    public string Serialize<T>(T value) => Current.Serialize(value);
    public T? Deserialize<T>(string json) => Current.Deserialize<T>(json);
    public byte[] SerializeBytes<T>(T value) => Current.SerializeBytes(value);
    public T? DeserializeBytes<T>(byte[] json) => Current.DeserializeBytes<T>(json);
    public void Dispose() => Interlocked.Exchange(ref serializer, null);
}
