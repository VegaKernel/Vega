using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Core.Authorization;

namespace Vega.Core.Commands.Players;

public sealed class SuperUserCommand(PlayerSessionAuthorizationService authorization) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("su", [], ["vega.su"], AllowServer: false, Syntax: "su") { HelpText = "Temporarily elevates you to Super Admin." };

    public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
    {
        if (invocation.Arguments.Count != 0)
            return ValueTask.FromResult(CommandExecutionResult.Failed("su.usage", MessageDescriptor.Error("su.usage").WithDefaultText("Usage: /su.")));
        bool? enabled = invocation.Principal is IPlayerCommandPrincipal { SessionId: { } session } player
            ? authorization.ToggleElevation(player.PlayerId, session) : null;
        return ValueTask.FromResult(enabled switch
        {
            true => CommandExecutionResult.WithMessages(MessageDescriptor.Success("su.enabled").WithDefaultText("Your account has been elevated to superadmin for 10 minutes.")),
            false => CommandExecutionResult.WithMessages(MessageDescriptor.Success("su.disabled").WithDefaultText("Your previous permission set has been restored.")),
            null => CommandExecutionResult.Failed("su.denied", MessageDescriptor.Error("su.denied").WithDefaultText("An authorized account session is required."))
        });
    }
}

public sealed class SuperUserDoCommand(ICommandDispatcher commands) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("sudo", [], ["vega.su"], AllowServer: false, Syntax: "sudo /command [arguments]") { HelpText = "Executes a command as the super admin." };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
    {
        if (invocation.Principal is not IPlayerCommandPrincipal { SessionId: not null, AccountName: not null } caller ||
            !caller.HasPermission("vega.su"))
            return CommandExecutionResult.Failed("su.denied", MessageDescriptor.Error("su.denied").WithDefaultText("An authorized account session is required."));
        string? name = invocation.Arguments.FirstOrDefault()?.TrimStart('/', '.');
        if (string.IsNullOrWhiteSpace(name) || caller is ElevatedPrincipal)
            return CommandExecutionResult.Failed("sudo.usage", MessageDescriptor.Error("sudo.usage").WithDefaultText("Usage: /sudo /command [arguments]."));
        using var principal = new ElevatedPrincipal(caller);
        return await commands.DispatchAsync(invocation with
        {
            Name = name, Arguments = invocation.Arguments.Skip(1).ToArray(), Principal = principal
        }, token).ConfigureAwait(false);
    }

    // Only the nested dispatch sees elevation. Other commands from the same player
    // can execute concurrently while the nested command awaits I/O.
    private sealed class ElevatedPrincipal(IPlayerCommandPrincipal caller) : IPlayerCommandPrincipal, IDisposable
    {
        private volatile bool active = true;
        public string Name => caller.Name;
        public bool IsServer => false;
        public string CultureSubjectId => caller.CultureSubjectId;
        public PlayerId PlayerId => caller.PlayerId;
        public PlayerSessionId? SessionId => caller.SessionId;
        public string PlayerName => caller.PlayerName;
        public string? AccountName => caller.AccountName;
        public bool HasPermission(string permission) => active && caller.HasPermission("vega.su");
        public void Dispose() => active = false;
    }
}
