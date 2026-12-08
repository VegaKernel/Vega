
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
    Failed,
    /// <summary>The host rejected the authenticated caller before invoking the provider.</summary>
    AccessDenied
}

/// <summary>Contains the status and optional typed response of a plugin service call.</summary>
/// <param name="Status">The outcome of the service call.</param>
/// <param name="Value">The deserialized response when available.</param>
public readonly record struct PluginServiceResult<T>(PluginServiceStatus Status, T? Value)
{
    /// <summary>Returns true when the service returned successfully.</summary>
    public bool Succeeded => Status == PluginServiceStatus.Success;
}

/// <summary>Immediate caller identity supplied by the host, not by the request payload.
/// ActivationId is diagnostic; use the stable plugin name for durable operation namespaces.</summary>
public sealed record PluginServiceCaller(string Plugin, Guid ActivationId, string? World);

/// <summary>Versioned request/reply services, isolated from collectible plugin assembly identities.</summary>
public interface IPluginServices
{
    /// <summary>Binds a versioned endpoint and its wire types once. Each call resolves the current activation.</summary>
    PluginService<TRequest, TResponse> Bind<TRequest, TResponse>(PluginServiceAddress address);

    /// <summary>Lists published service addresses and their schema versions.</summary>
    IReadOnlyList<PluginServiceAddress> Snapshot();

    /// <summary>Publishes a versioned endpoint using activation-local JSON serialization.</summary>
    void Register<TRequest, TResponse>(string name, int version, Func<TRequest, CancellationToken, ValueTask<TResponse>> handler);

    /// <summary>Publishes a restricted endpoint. Only explicitly allowed plugin descriptor names may invoke it.
    /// An empty list denies all calls. The host supplies the immediate caller identity.</summary>
    void RegisterAuthorized<TRequest, TResponse>(string name, int version, IReadOnlyCollection<string> allowedPlugins,
        Func<PluginServiceCaller, TRequest, CancellationToken, ValueTask<TResponse>> handler);

    /// <summary>Resolve at call time; no reference to another plugin instance survives reload.</summary>
    internal ValueTask<PluginServiceResult<TResponse>> CallAsync<TRequest, TResponse>(PluginServiceAddress address, TRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>A typed reference to a versioned wire service, never a reference to a provider instance.</summary>
public sealed class PluginService<TRequest, TResponse>
{
    private readonly IPluginServices services;

    internal PluginService(IPluginServices services, PluginServiceAddress address)
    {
        this.services = services;
        Address = address;
    }

    /// <summary>The provider, endpoint and wire version.</summary>
    public PluginServiceAddress Address { get; }
    /// <summary>Calls the current provider activation using the bound wire types.</summary>
    public ValueTask<PluginServiceResult<TResponse>> CallAsync(TRequest request, CancellationToken cancellationToken = default) =>
        services.CallAsync<TRequest, TResponse>(Address, request, cancellationToken);
}