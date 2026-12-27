using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;

namespace Vega.PluginSdk;

/// <summary>Run the caller's requested command on the game thread. Stop repeating on any non-success status.</summary>
public delegate ValueTask<CommandExecutionStatus> DeferredPlayerCommand(CancellationToken cancellationToken = default);

/// <summary>Arguments, caller and standard replies for a registered plugin command.</summary>
public readonly struct PluginCommandContext
{
    private readonly IPluginCommands? commands;
    internal PluginCommandContext(CommandInvocation invocation, PluginPlayer? player, string syntax, IPluginCommands? commands = null)
    {
        Invocation = invocation;
        Player = player;
        Syntax = syntax;
        this.commands = commands;
    }

    internal CommandInvocation Invocation { get; }
    /// <summary>The calling session, or null for console and unavailable sessions.</summary>
    public PluginPlayer? Player { get; }
    /// <summary>The caller identity, including a server console caller.</summary>
    public ICommandPrincipal Principal => Invocation.Principal;
    /// <summary>The parsed command arguments.</summary>
    public IReadOnlyList<string> Arguments => Invocation.Arguments;
    /// <summary>Registered command syntax.</summary>
    public string Syntax { get; }
    /// <summary>Prepare a command from the caller's arguments starting at the given zero-based index.
    /// Returns null for unauthenticated or elevated callers, sensitive commands and denied actions.
    /// Invoke from Tasks.Every on the game thread. The host rechecks the original session, login,
    /// role, permissions and target registration on every call, and delivers replies to that player.</summary>
    public DeferredPlayerCommand? PrepareDeferredCommand(int argumentIndex) =>
        commands?.PrepareDeferredCommand(this, argumentIndex);
    /// <summary>Informational response.</summary>
    public CommandExecutionResult Reply(string text) => PluginReply.Info(text);
    /// <summary>Localized informational response.</summary>
    public CommandExecutionResult Reply(MessageDescriptor message) => PluginReply.Info(message);
    /// <summary>Successful response.</summary>
    public CommandExecutionResult Success(string text) => PluginReply.Success(text);
    /// <summary>Localized successful response.</summary>
    public CommandExecutionResult Success(MessageDescriptor message) => PluginReply.Success(message);
    /// <summary>Failed response.</summary>
    public CommandExecutionResult Error(string text, string code = "plugin.command_failed") => PluginReply.Error(code, text);
    /// <summary>Localized failed response.</summary>
    public CommandExecutionResult Error(MessageDescriptor message, string code = "plugin.command_failed") => PluginReply.Error(code, message);
    /// <summary>Returns the registered syntax to the caller.</summary>
    public CommandExecutionResult Usage() => PluginReply.Usage(Syntax);
}
