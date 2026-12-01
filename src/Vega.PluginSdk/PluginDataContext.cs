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
    /// <summary>Opens a typed collection; serialization metadata is bound once.</summary>
    PluginCollection<T> Collection<T>(string name, JsonTypeInfo<T>? type = null);

    /// <summary>Reads one document by collection and key.</summary>
    internal ValueTask<PluginDocument?> ReadAsync(string collection, string key, CancellationToken cancellationToken = default);
    /// <summary>Lists a bounded page of documents for a collection using the supplied continuation key.</summary>
    internal ValueTask<IReadOnlyList<PluginDocument>> ListAsync(string collection, string? afterKey = null, int limit = 100, CancellationToken cancellationToken = default);
    /// <summary>Atomically commits up to 32 mutations. False means at least one expected revision no longer matches.</summary>
    ValueTask<bool> CommitAsync(IReadOnlyList<PluginDocumentMutation> mutations, CancellationToken cancellationToken = default);
}

/// <summary>Provides typed serialization and mutation helpers for plugin data.</summary>
internal static class PluginDataExtensions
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

/// <summary>A typed, revisioned document collection owned by the current plugin activation.</summary>
public sealed class PluginCollection<T>
{
    private readonly IPluginData data;
    private readonly string name;
    private readonly JsonTypeInfo<T> type;

    internal PluginCollection(IPluginData data, string name, JsonTypeInfo<T> type)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(type);
        this.data = data;
        this.name = name;
        this.type = type;
    }

    /// <summary>Reads the record and its current revision, or null.</summary>
    public ValueTask<PluginDataRecord<T>?> ReadAsync(string key, CancellationToken cancellationToken = default) =>
        data.ReadAsync(name, key, type, cancellationToken);

    /// <summary>Lists a bounded page of typed records, ordered by key.</summary>
    public async ValueTask<IReadOnlyList<PluginDataRecord<T>>> ListAsync(string? afterKey = null, int limit = 100, CancellationToken cancellationToken = default)
    {
        var documents = await data.ListAsync(name, afterKey, limit, cancellationToken).ConfigureAwait(false);
        return Array.AsReadOnly(documents.Select(document => new PluginDataRecord<T>(document.Key, document.Revision,
            JsonSerializer.Deserialize(document.Json, type))).ToArray());
    }

    /// <summary>Writes only if the expected revision matches (zero for creation).</summary>
    public ValueTask<bool> TrySetAsync(string key, long expectedRevision, T value, CancellationToken cancellationToken = default) =>
        data.CommitAsync([Set(key, expectedRevision, value)], cancellationToken);

    /// <summary>Deletes only if the expected revision matches.</summary>
    public ValueTask<bool> TryDeleteAsync(string key, long expectedRevision, CancellationToken cancellationToken = default) =>
        data.CommitAsync([Delete(key, expectedRevision)], cancellationToken);

    /// <summary>Creates a write for a multi-document atomic commit using Data.CommitAsync.</summary>
    public PluginDocumentMutation Set(string key, long expectedRevision, T value) =>
        PluginDataExtensions.Set(name, key, expectedRevision, value, type);

    /// <summary>Creates a deletion for a multi-document atomic commit.</summary>
    public PluginDocumentMutation Delete(string key, long expectedRevision) =>
        PluginDataExtensions.Delete(name, key, expectedRevision);
}