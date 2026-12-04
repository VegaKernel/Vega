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
    /// <summary>Opens a typed collection; the host serializes the declared type automatically.</summary>
    PluginCollection<T> Collection<T>(string name);

    /// <summary>Reads one document by collection and key.</summary>
    internal ValueTask<PluginDocument?> ReadAsync(string collection, string key, CancellationToken cancellationToken = default);
    /// <summary>Lists a bounded page of documents for a collection using the supplied continuation key.</summary>
    internal ValueTask<IReadOnlyList<PluginDocument>> ListAsync(string collection, string? afterKey = null, int limit = 100, CancellationToken cancellationToken = default);
    /// <summary>Atomically commits up to 32 mutations. False means at least one expected revision no longer matches.</summary>
    ValueTask<bool> CommitAsync(IReadOnlyList<PluginDocumentMutation> mutations, CancellationToken cancellationToken = default);
}

/// <summary>A typed, revisioned document collection owned by the current plugin activation.</summary>
public sealed class PluginCollection<T>
{
    private readonly IPluginData data;
    private readonly string name;
    private readonly IPluginJson json;

    internal PluginCollection(IPluginData data, string name, IPluginJson json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(json);
        this.data = data;
        this.name = name;
        this.json = json;
    }

    /// <summary>Reads the record and its current revision, or null.</summary>
    public async ValueTask<PluginDataRecord<T>?> ReadAsync(string key, CancellationToken cancellationToken = default)
    {
        var document = await data.ReadAsync(name, key, cancellationToken).ConfigureAwait(false);
        return document is null ? null : new(document.Key, document.Revision, json.Deserialize<T>(document.Json));
    }

    /// <summary>Lists a bounded page of typed records, ordered by key.</summary>
    public async ValueTask<IReadOnlyList<PluginDataRecord<T>>> ListAsync(string? afterKey = null, int limit = 100, CancellationToken cancellationToken = default)
    {
        var documents = await data.ListAsync(name, afterKey, limit, cancellationToken).ConfigureAwait(false);
        return Array.AsReadOnly(documents.Select(document => new PluginDataRecord<T>(document.Key, document.Revision,
            json.Deserialize<T>(document.Json))).ToArray());
    }

    /// <summary>Writes only if the expected revision matches (zero for creation).</summary>
    public ValueTask<bool> TrySetAsync(string key, long expectedRevision, T value, CancellationToken cancellationToken = default) =>
        data.CommitAsync([Set(key, expectedRevision, value)], cancellationToken);

    /// <summary>Deletes only if the expected revision matches.</summary>
    public ValueTask<bool> TryDeleteAsync(string key, long expectedRevision, CancellationToken cancellationToken = default) =>
        data.CommitAsync([Delete(key, expectedRevision)], cancellationToken);

    /// <summary>Creates a write for a multi-document atomic commit using Data.CommitAsync.</summary>
    public PluginDocumentMutation Set(string key, long expectedRevision, T value) =>
        new(name, key, expectedRevision, json.Serialize(value));

    /// <summary>Creates a deletion for a multi-document atomic commit.</summary>
    public PluginDocumentMutation Delete(string key, long expectedRevision) =>
        new(name, key, expectedRevision, null);
}