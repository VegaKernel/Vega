using System.Text.Json.Serialization.Metadata;

namespace Vega.PluginSdk;

/// <summary>A service contract has an owner, name and explicit wire-schema version.</summary>
/// <param name="Provider">Name of the plugin that publishes the service.</param>
/// <param name="Name">Service name within the provider's namespace.</param>
/// <param name="Version">Wire-schema version accepted by this endpoint.</param>
public sealed record PluginServiceAddress(string Provider, string Name, int Version);

/// <summary>Describes the outcome of a call to a versioned plugin service.</summary>
public enum PluginServiceStatus
{
    /// <summary>The service returned successfully.</summary>
    Success,
    /// <summary>The requested service could not be reached or resolved.</summary>
    Unavailable,
    /// <summary>The service call failed.</summary>
    Failed
}

/// <summary>Contains the status and optional typed response of a plugin service call.</summary>
/// <param name="Status">The outcome of the service call.</param>
/// <param name="Value">The deserialized response when available.</param>
public readonly record struct PluginServiceResult<T>(PluginServiceStatus Status, T? Value)
{
    /// <summary>Returns true when the service returned successfully.</summary>
    public bool Succeeded => Status == PluginServiceStatus.Success;
}

/// <summary>Versioned request/reply services, isolated from collectible plugin assembly identities.</summary>
public interface IPluginServices
{
    /// <summary>Binds a versioned endpoint and its wire types once. Each call resolves the current activation.</summary>
    PluginService<TRequest, TResponse> Bind<TRequest, TResponse>(PluginServiceAddress address,
        JsonTypeInfo<TRequest>? requestType = null, JsonTypeInfo<TResponse>? responseType = null);

    /// <summary>Lists published service addresses and their schema versions.</summary>
    IReadOnlyList<PluginServiceAddress> Snapshot();

    /// <summary>Publishes a versioned endpoint using activation-local JSON metadata by default.</summary>
    void Register<TRequest, TResponse>(string name, int version, Func<TRequest, CancellationToken, ValueTask<TResponse>> handler,
        JsonTypeInfo<TRequest>? requestType = null, JsonTypeInfo<TResponse>? responseType = null);

    /// <summary>Publishes an endpoint for this activation. The host removes it on retirement.</summary>
    internal void Register<TRequest, TResponse>(string name, int version, JsonTypeInfo<TRequest> requestType,
        JsonTypeInfo<TResponse> responseType, Func<TRequest, CancellationToken, ValueTask<TResponse>> handler);

    /// <summary>Resolve at call time; no reference to another plugin instance survives reload.</summary>
    internal ValueTask<PluginServiceResult<TResponse>> CallAsync<TRequest, TResponse>(PluginServiceAddress address, TRequest request,
        JsonTypeInfo<TRequest> requestType, JsonTypeInfo<TResponse> responseType, CancellationToken cancellationToken = default);
}

/// <summary>A typed reference to a versioned wire service, never a reference to a provider instance.</summary>
public sealed class PluginService<TRequest, TResponse>
{
    private readonly IPluginServices services;
    private readonly JsonTypeInfo<TRequest> requestType;
    private readonly JsonTypeInfo<TResponse> responseType;

    internal PluginService(IPluginServices services, PluginServiceAddress address,
        JsonTypeInfo<TRequest> requestType, JsonTypeInfo<TResponse> responseType)
    {
        this.services = services;
        Address = address;
        this.requestType = requestType;
        this.responseType = responseType;
    }

    /// <summary>The provider, endpoint and wire version.</summary>
    public PluginServiceAddress Address { get; }
    /// <summary>Calls the current provider activation using the bound wire types.</summary>
    public ValueTask<PluginServiceResult<TResponse>> CallAsync(TRequest request, CancellationToken cancellationToken = default) =>
        services.CallAsync(Address, request, requestType, responseType, cancellationToken);
}