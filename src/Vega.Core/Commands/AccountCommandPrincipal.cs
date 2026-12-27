using Vega.Contracts.Authorization;
using Vega.Contracts.Commands;

namespace Vega.Core.Commands;

/// <summary>An authenticated external account has neither a console nor a player slot.</summary>
internal sealed class AccountCommandPrincipal(string name, string group, IGroupPermissionReader permissions,
    string[] grantedCommands) : IAccountCommandPrincipal
{
    public string Name => name;
    public string GroupName => group;
    public bool IsServer => false;
    public bool HasPermission(string permission) => permissions.HasPermission(group, permission);
    internal bool Allows(CommandDescriptor descriptor) =>
        descriptor.AllowPlayer && descriptor.AllowServer &&
        (grantedCommands is ["*"] || grantedCommands.Contains(descriptor.Name, StringComparer.OrdinalIgnoreCase));
}
