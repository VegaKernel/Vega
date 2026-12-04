using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;

namespace Vega.Modules.Administration;

public sealed class UserCommand(AccountCommand accounts) : ICommandHandler, IUserCommandEvents
{
    private sealed record ActionSpec(UserCommandAction Kind, string Name, string Right, string Syntax, int Count);

    private static readonly ActionSpec[] Actions =
    [
        new(UserCommandAction.Add, "add", "add", "add <name> <password> <group>", 4),
        new(UserCommandAction.Delete, "del", "delete", "del <name>", 2),
        new(UserCommandAction.Password, "password", "password", "password <name> <password>", 3),
        new(UserCommandAction.Group, "group", "group", "group <name> <group>", 3)
    ];

    public event Func<UserCommandContext, CommandPolicyDecision>? Before;
    public event Action<UserCommandCompleted>? Completed;
    public CommandDescriptor Descriptor { get; } = new("user", [], ["vega.superadmin.user", "vega.accounts.manage"], Syntax: "user help") { HelpText = "Manages user accounts." };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
    {
        var args = invocation.Arguments;
        string? name = args.FirstOrDefault();
        bool help = string.Equals(name, "help", StringComparison.OrdinalIgnoreCase);
        var spec = Array.Find(Actions, item => string.Equals(name, item.Name, StringComparison.OrdinalIgnoreCase));
        bool May(string right) => invocation.Principal.IsServer || invocation.Principal.HasPermission("vega.accounts.manage") ||
            invocation.Principal.HasPermission("vega.superadmin.user." + right);

        if (!help && spec is null) return Usage("help");
        if (spec is not null)
        {
            if (!May(spec.Right)) return new(CommandExecutionStatus.Forbidden, "command.permission_denied");
            if (args.Count != spec.Count) return Usage(spec.Syntax);
        }

        var player = invocation.Principal as IPlayerCommandPrincipal;
        var action = spec?.Kind ?? UserCommandAction.Help;
        var context = new UserCommandContext(invocation.WorldId, action, invocation.Principal.Name, invocation.Principal.IsServer,
            player?.PlayerId, player?.SessionId, help ? null : args[1],
            action switch { UserCommandAction.Add => args[3], UserCommandAction.Group => args[2], _ => null });
        CommandExecutionResult result;
        try
        {
            if (Before is { } policies)
            {
                if (CheckPolicy(policies, context) is { } rejection) return Finish(context, rejection);
                if (!invocation.Principal.IsServer && (!Descriptor.Permissions.Any(invocation.Principal.HasPermission) ||
                    (spec is not null && !May(spec.Right))))
                    return Finish(context, new(CommandExecutionStatus.Forbidden, "command.permission_denied"));
            }
            token.ThrowIfCancellationRequested();
            result = help
                ? CommandExecutionResult.WithMessages(Actions.Where(a => May(a.Right))
                    .Select(a => MessageDescriptor.Info("command.help.line", "/user " + a.Syntax).WithDefaultText("{0}")).ToArray())
                : await accounts.ExecuteAsync(invocation, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Finish(context, CommandExecutionResult.Failed("command.cancelled"));
            throw;
        }
        catch
        {
            Finish(context, CommandExecutionResult.Failed("command.failed"));
            throw;
        }
        return Finish(context, result);
    }

    private static CommandExecutionResult? CheckPolicy(Func<UserCommandContext, CommandPolicyDecision> policies, UserCommandContext context)
    {
        foreach (Func<UserCommandContext, CommandPolicyDecision> policy in policies.GetInvocationList())
        {
            CommandPolicyDecision decision;
            try { decision = policy(context); }
            catch (Exception) { System.Diagnostics.Trace.TraceWarning(ServerText("Command policy callback failed.")); continue; }
            if (!decision.Rejected) continue;
            string reason = decision.Reason is { Length: > 0 and <= 256 } text && !text.Any(char.IsControl)
                ? text : GetText("Command rejected by server policy.");
            return new(CommandExecutionStatus.Forbidden, "command.policy_rejected",
                [MessageDescriptor.Error("command.policy_rejected", reason).WithDefaultText("{0}")]);
        }
        return null;
    }

    private CommandExecutionResult Finish(UserCommandContext context, CommandExecutionResult result)
    {
        if (Completed is { } observers)
        {
            var observation = new UserCommandCompleted(context, result.Status, result.ErrorCode);
            foreach (Action<UserCommandCompleted> observer in observers.GetInvocationList())
            {
                try { observer(observation); }
                catch (Exception) { System.Diagnostics.Trace.TraceWarning(ServerText("Command observation callback failed.")); }
            }
        }
        return result;
    }

    private static CommandExecutionResult Usage(string syntax) => new(CommandExecutionStatus.InvalidUsage, "command.user.usage",
        [MessageDescriptor.Error("command.syntax", "/user " + syntax).WithDefaultText("Usage: {0}.")]);
}
