using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Vega.Contracts.Modules;

namespace Vega.PluginSdk;

/// <summary>Contains a deserialized plugin document and its storage revision.</summary>
/// <param name="Key">The document key within its collection.</param>
/// <param name="Revision">The observed storage revision for conditional writes.</param>
/// <param name="Value">The deserialized document value.</param>
public sealed record PluginDataRecord<T>(string Key, long Revision, T? Value);

/// <summary>Durable transactional documents scoped to this plugin in the configured Vega database.</summary>
public interface IPluginData
{
    /// <summary>Reads one document by collection and key.</summary>
    ValueTask<PluginDocument?> ReadAsync(string collection, string key, CancellationToken cancellationToken = default);
    /// <summary>Lists a bounded page of documents for a collection using the supplied continuation key.</summary>
    ValueTask<IReadOnlyList<PluginDocument>> ListAsync(string collection, string? afterKey = null, int limit = 100, CancellationToken cancellationToken = default);
    /// <summary>Atomically commits up to 32 mutations. False means at least one expected revision no longer matches.</summary>
    ValueTask<bool> CommitAsync(IReadOnlyList<PluginDocumentMutation> mutations, CancellationToken cancellationToken = default);
}

/// <summary>Provides typed serialization and mutation helpers for plugin data.</summary>
public static class PluginDataExtensions
{
    /// <summary>Reads a document and deserializes it using the supplied type metadata.</summary>
    public static async ValueTask<PluginDataRecord<T>?> ReadAsync<T>(this IPluginData data, string collection, string key,
        JsonTypeInfo<T> type, CancellationToken cancellationToken = default)
    {
        PluginDocument? document = await data.ReadAsync(collection, key, cancellationToken).ConfigureAwait(false);
        return document is null ? null : new(document.Key, document.Revision, JsonSerializer.Deserialize(document.Json, type));
    }

    /// <summary>Builds a conditional mutation that writes a serialized value.</summary>
    public static PluginDocumentMutation Set<T>(string collection, string key, long expectedRevision, T value, JsonTypeInfo<T> type) =>
        new(collection, key, expectedRevision, JsonSerializer.Serialize(value, type));

    /// <summary>Builds a conditional mutation that deletes the specified document.</summary>
    public static PluginDocumentMutation Delete(string collection, string key, long expectedRevision) =>
        new(collection, key, expectedRevision, null);
}
