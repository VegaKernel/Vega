using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;

namespace Vega.PluginSdk;

/// <summary>Small adapters over the existing guarded SDK. No second command dispatcher or lifecycle.</summary>
public static class PluginCommandExtensions
{
    /// <summary>Return a localized response to the current command's caller.</summary>
    public static CommandExecutionResult Reply(this CommandInvocation invocation, MessageDescriptor message) =>
        CommandExecutionResult.WithMessages(message);

    /// <summary>Registers an asynchronous command handler using the supplied descriptor.</summary>
    public static void Register(this IPluginCommands commands, CommandDescriptor descriptor,
        Func<CommandInvocation, CancellationToken, ValueTask<CommandExecutionResult>> handler) =>
        commands.Register(new DelegateCommand(descriptor, handler));

    /// <summary>Registers a synchronous command handler using the supplied descriptor.</summary>
    public static void Register(this IPluginCommands commands, CommandDescriptor descriptor,
        Func<CommandInvocation, CommandExecutionResult> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        commands.Register(descriptor, (invocation, _) => ValueTask.FromResult(handler(invocation)));
    }

    /// <summary>Registers a synchronous command with its permission, aliases and optional syntax.</summary>
    public static void Register(this IPluginCommands commands, string name, string permission,
        Func<CommandInvocation, CommandExecutionResult> handler, string[]? aliases = null, bool allowServer = true, string? syntax = null) =>
        commands.Register(Describe(name, permission, aliases, allowServer, syntax), handler);

    /// <summary>Registers an asynchronous command with its permission, aliases and optional syntax.</summary>
    public static void Register(this IPluginCommands commands, string name, string permission,
        Func<CommandInvocation, CancellationToken, ValueTask<CommandExecutionResult>> handler,
        string[]? aliases = null, bool allowServer = true, string? syntax = null) =>
        commands.Register(Describe(name, permission, aliases, allowServer, syntax), handler);

    private static CommandDescriptor Describe(string name, string permission, string[]? aliases, bool allowServer, string? syntax) =>
        new(name, Array.AsReadOnly(aliases?.ToArray() ?? []), string.IsNullOrEmpty(permission) ? [] : [permission], allowServer, syntax ?? name);

    private sealed class DelegateCommand(CommandDescriptor descriptor,
        Func<CommandInvocation, CancellationToken, ValueTask<CommandExecutionResult>> handler) : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        private readonly Func<CommandInvocation, CancellationToken, ValueTask<CommandExecutionResult>> execute = handler ?? throw new ArgumentNullException(nameof(handler));
        public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken) => execute(invocation, cancellationToken);
    }
}

/// <summary>Creates standard command results that Vega can deliver to the caller.</summary>
public static class PluginReply
{
    /// <summary>Creates an informational command reply.</summary>
    public static CommandExecutionResult Info(string text) => CommandExecutionResult.WithMessages(MessageDescriptor.Info("plugin.reply.info", text).WithDefaultText("{0}"));
    /// <summary>Creates a success reply with the supplied text.</summary>
    public static CommandExecutionResult Success(string text) => CommandExecutionResult.WithMessages(MessageDescriptor.Success("plugin.reply.success", text).WithDefaultText("{0}"));
    /// <summary>Creates a failed command result with an error code and a message for the caller.</summary>
    public static CommandExecutionResult Error(string code, string text) => CommandExecutionResult.Failed(code, MessageDescriptor.Error(code, text).WithDefaultText("{0}"));
    /// <summary>Creates a reply describing the expected command syntax.</summary>
    public static CommandExecutionResult Usage(string syntax) => new(CommandExecutionStatus.InvalidUsage, "plugin.reply.usage",
        [MessageDescriptor.Error("plugin.reply.usage", syntax).WithDefaultText("Usage: {0}")]);
}

/// <summary>Provides convenience operations on player snapshots and sessions.</summary>
public static class PluginPlayerExtensions
{
    /// <summary>Resolve the original command's player, never a different connection reusing its slot.</summary>
    public static bool TryGetCommandPlayer(this IPluginPlayers players, CommandInvocation invocation, [NotNullWhen(true)] out PlayerSnapshot? player)
    {
        player = null;
        if (invocation.Principal is not IPlayerCommandPrincipal { SessionId: { } session } principal ||
            !players.TryGet(principal.PlayerId, out var current) || current is null || current.SessionId != session || current.WorldId != invocation.WorldId)
            return false;
        player = current;
        return true;
    }
}

/// <summary>Provides level-specific shortcuts for the plugin log.</summary>
public static class PluginLogExtensions
{
    /// <summary>Writes an informational plugin log entry.</summary>
    public static void Info(this IPluginLog log, string text) => log.Write(OperationsLogLevel.Information, text);
    /// <summary>Writes a warning to the plugin log.</summary>
    public static void Warn(this IPluginLog log, string text) => log.Write(OperationsLogLevel.Warning, text);
    /// <summary>Writes an error to the plugin log with optional exception details.</summary>
    public static void Error(this IPluginLog log, string text, Exception? exception = null) => log.Write(OperationsLogLevel.Error, text, exception);
}

/// <summary>Provides single-document mutations guarded by the expected revision.</summary>
public static class PluginDocumentConvenience
{
    /// <summary>Attempts to write a typed document at the expected revision.</summary>
    public static ValueTask<bool> TrySetAsync<T>(this IPluginData data, string collection, string key, long expectedRevision,
        T value, JsonTypeInfo<T> type, CancellationToken token = default) =>
        data.CommitAsync([PluginDataExtensions.Set(collection, key, expectedRevision, value, type)], token);

    /// <summary>Attempts to delete a document at the expected revision.</summary>
    public static ValueTask<bool> TryDeleteAsync(this IPluginData data, string collection, string key, long expectedRevision,
        CancellationToken token = default) => data.CommitAsync([PluginDataExtensions.Delete(collection, key, expectedRevision)], token);
}
