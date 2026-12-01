using System.Text.Json.Serialization.Metadata;
using Vega.Contracts.Operations;

namespace Vega.PluginSdk;

/// <summary>Contains the application status and optional response body for a plugin REST operation.</summary>
/// <param name="Status">The status that the REST host will map to its response.</param>
/// <param name="Value">The response value to serialize when supplied.</param>
public sealed record PluginRestReply<T>(PluginRestStatus Status, T? Value = default);

/// <summary>Plugin-owned operations on Vega's authenticated, administrator-only loopback API.</summary>
public interface IPluginRest
{
    /// <summary>Reports whether this host accepts plugin REST registrations.</summary>
    bool IsAvailable { get; }
    /// <summary>Publishes GET /v1/plugins/&lt;plugin&gt;/&lt;operation&gt; with no request body.</summary>
    void RegisterQuery<TResponse>(string operation, Func<CancellationToken, ValueTask<PluginRestReply<TResponse>>> handler,
        JsonTypeInfo<TResponse>? responseType = null);

    /// <summary>Publishes POST /v1/plugins/&lt;plugin&gt;/&lt;operation&gt; with a bounded JSON object.</summary>
    void RegisterAction<TRequest, TResponse>(string operation, Func<TRequest, CancellationToken, ValueTask<PluginRestReply<TResponse>>> handler,
        JsonTypeInfo<TRequest>? requestType = null, JsonTypeInfo<TResponse>? responseType = null);
}
