using Vega.Contracts.Commands;
using Vega.Contracts.Accounts;
using Vega.Contracts.Messaging;

namespace Vega.Modules.Administration;

/// <summary>Vega bootstraps owners via the trusted console rather than an in-game shared setup token.</summary>
public sealed class SetupCommand(IAccountService accounts) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("setup", [], ["vega.accounts.manage"], Syntax: "setup <registered-account>") { AllowPlayer = false };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
    {
        if (!invocation.Principal.IsServer)
            return new(CommandExecutionStatus.Forbidden, "command.console_only");
        if (invocation.Arguments.Count != 1)
            return new(CommandExecutionStatus.InvalidUsage, "setup.usage", [MessageDescriptor.Info("setup.usage")
                .WithDefaultText("After registering in game, use setup <account> in the server console to grant superadmin.")]);
        var account = await accounts.FindByNameAsync(invocation.Arguments[0], token).ConfigureAwait(false);
        if (account is null) return CommandExecutionResult.Failed("setup.unknown", MessageDescriptor.Error("setup.unknown").WithDefaultText("Account not found."));
        var result = await accounts.SetGroupAsync(account.Name, "superadmin", account.Revision, invocation.Principal.Name, token).ConfigureAwait(false);
        return result.Succeeded ? CommandExecutionResult.WithMessages(MessageDescriptor.Success("setup.granted", account.Name)
            .WithDefaultText("Granted superadmin to {0}.")) : CommandExecutionResult.Failed(result.Code);
    }
}

public sealed class UserCommand(AccountCommand accounts) : ICommandHandler
{
    private static readonly (string Name, string Right, string Syntax, int Count)[] Actions =
    [
        ("add", "add", "add <name> <password> <group>", 4),
        ("del", "delete", "del <name>", 2),
        ("password", "password", "password <name> <password>", 3),
        ("group", "group", "group <name> <group>", 3)
    ];

    public CommandDescriptor Descriptor { get; } = new("user", [], ["tshock.superadmin.user", "vega.accounts.manage"], Syntax: "user help");
    public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
    {
        string? action = invocation.Arguments.FirstOrDefault()?.ToLowerInvariant();
        bool May(string right) => invocation.Principal.IsServer || invocation.Principal.HasPermission("vega.accounts.manage") ||
            invocation.Principal.HasPermission("tshock.superadmin.user." + right);
        if (action is null or "help")
            return ValueTask.FromResult(CommandExecutionResult.WithMessages(Actions.Where(a => May(a.Right))
                .Select(a => MessageDescriptor.Info("command.help.line", "/user " + a.Syntax).WithDefaultText("{0}")).ToArray()));
        foreach (var entry in Actions)
        {
            if (action != entry.Name) continue;
            if (!May(entry.Right)) return ValueTask.FromResult(new CommandExecutionResult(CommandExecutionStatus.Forbidden, "command.permission_denied"));
            if (invocation.Arguments.Count == entry.Count) return accounts.ExecuteAsync(invocation, token);
            return ValueTask.FromResult(new CommandExecutionResult(CommandExecutionStatus.InvalidUsage, "command.user.usage",
                [MessageDescriptor.Error("command.syntax", "/user " + entry.Syntax).WithDefaultText("Usage: {0}.")]));
        }
        return ValueTask.FromResult(new CommandExecutionResult(CommandExecutionStatus.InvalidUsage, "command.user.usage"));
    }
}

/// <summary>Read-only account inspection uses the same account service and output as account show.</summary>
public sealed class AccountInfoCommand(AccountCommand account, bool byId = false) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new(byId ? "ai-id" : "accountinfo", byId ? ["accountinfo-id"] : ["ai"], ["vega.accounts.inspect", "vega.accounts.manage", "tshock.accountinfo.check"], Syntax: byId ? "ai-id <account id>" : "accountinfo <account>");
    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
    {
        static string LocalDate(DateTimeOffset value)
        {
            var culture = Vega.Contracts.Localization.VegaText.CurrentCulture is { } language
                ? System.Globalization.CultureInfo.GetCultureInfo(language.Name) : System.Globalization.CultureInfo.CurrentCulture;
            var local = value.ToLocalTime();
            return $"{local.ToString("g", culture)} UTC{local:zzz}";
        }
        if (invocation.Arguments.Count == 0 || (byId && (invocation.Arguments.Count != 1 || !int.TryParse(invocation.Arguments[0], out _))))
            return new(CommandExecutionStatus.InvalidUsage, "command.accountinfo.usage");
        string name = string.Join(" ", invocation.Arguments);
        var resolved = await (byId ? account.ResolveAccountAsync(name, token) : account.FindAccountByNameAsync(name, token)).ConfigureAwait(false);
        if (resolved is null) return CommandExecutionResult.Failed("command.account.not-found", MessageDescriptor.Error("command.account.not-found", name).WithDefaultText(byId ? "User with account id {0} does not exist." : "User {0} does not exist."));
        var messages = new List<MessageDescriptor>();
        if (resolved.LastSeenUtc is { } lastSeen)
            messages.Add(MessageDescriptor.Success("command.ai.last-login", resolved.DisplayName, LocalDate(lastSeen)).WithDefaultText("{0}'s last login occurred {1}."));
        else messages.Add(MessageDescriptor.Info("command.ai.never", resolved.DisplayName).WithDefaultText("{0} has never logged in."));
        if (invocation.Principal.HasPermission("vega.accounts.inspect") || invocation.Principal.HasPermission("vega.accounts.manage") || invocation.Principal.HasPermission("tshock.accountinfo.details"))
        {
            messages.Add(MessageDescriptor.Success("command.ai.id", resolved.DisplayName, resolved.Id.Value).WithDefaultText("{0}'s ID is {1}."));
            messages.Add(MessageDescriptor.Success("command.ai.group", resolved.DisplayName, resolved.GroupName).WithDefaultText("{0}'s group is {1}."));
            if (invocation.Principal.HasPermission("vega.players.sensitive") || invocation.Principal.HasPermission("tshock.accountinfo.details.ip"))
                messages.Add(MessageDescriptor.Success("command.ai.ip", resolved.DisplayName, resolved.LastKnownIp ?? "N/A").WithDefaultText("{0}'s last known IP is {1}."));
            if (invocation.Principal.HasPermission("vega.players.sensitive") || invocation.Principal.HasPermission("tshock.accountinfo.details.uuid"))
                messages.Add(MessageDescriptor.Success("command.ai.uuid", resolved.DisplayName, UserInfoCommand.ShortUuid(resolved.LastKnownUuid)).WithDefaultText("{0}'s Short UUID is {1}."));
            if (resolved.RegisteredUtc is { } registered)
                messages.Add(MessageDescriptor.Success("command.ai.registered", resolved.DisplayName, LocalDate(registered)).WithDefaultText("{0} registered on {1}."));
        }
        return CommandExecutionResult.WithMessages([.. messages]);
    }
}

/// <summary>Temporary groups are durable bounded account leases, not an untracked slot override.</summary>
public sealed class TempGroupCommand(AccountCommand account, bool extended = false) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new(extended ? "tempg" : "tempgroup", extended ? ["tg"] : [], ["vega.accounts.manage", "tshock.admin.tempgroup"],
        Syntax: extended ? "tempg add <account name/id> <group> [duration] | tempg del <account> | tempg info <account> | tempg list [page] | tempg help" : "tempgroup <username> <new group> [time]");
    public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
    {
        var args = invocation.Arguments;
        if (args.Count == 1 && args[0].Equals("help", StringComparison.OrdinalIgnoreCase))
            return ValueTask.FromResult(CommandExecutionResult.WithMessages(MessageDescriptor.Info("command.tempgroup.help", Descriptor.Syntax).WithDefaultText("{0}")));
        IReadOnlyList<string>? forwarded = invocation.Arguments.Count switch
        {
            1 or 2 when args[0].Equals("list", StringComparison.OrdinalIgnoreCase) => ["temp-list", .. args.Skip(1)],
            2 when args[0].Equals("info", StringComparison.OrdinalIgnoreCase) => ["temp-info", args[1]],
            2 when args[0].Equals("del", StringComparison.OrdinalIgnoreCase) => ["temp-clear", args[1]],
            3 or 4 when args[0].Equals("add", StringComparison.OrdinalIgnoreCase) => ["temp", .. args.Skip(1)],
            2 when invocation.Arguments[1].Equals("clear", StringComparison.OrdinalIgnoreCase) => ["temp-clear", invocation.Arguments[0]],
            2 or 3 => ["temp", .. invocation.Arguments],
            _ => null
        };
        return forwarded is not null ? account.ExecuteAsync(invocation with { Arguments = forwarded }, token)
            : ValueTask.FromResult(new CommandExecutionResult(CommandExecutionStatus.InvalidUsage, "command.tempgroup.usage"));
    }
}

public sealed class TempStatusCommand(AccountCommand account) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("tempstatus", ["temps", "ts"], ["tshock.admin.tempgroup.status", "vega.accounts.manage"], AllowServer: false, Syntax: "tempstatus");
    public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token) =>
        invocation.Arguments.Count == 0 && invocation.Principal is IPlayerCommandPrincipal { AccountName: { } name }
            ? account.TemporaryGroupInfoAsync(invocation with { Arguments = ["temp-info", name] }, token)
            : ValueTask.FromResult(CommandExecutionResult.Failed("command.tempstatus.login", MessageDescriptor.Error("command.tempstatus.login").WithDefaultText("You're not logged in.")));
}
