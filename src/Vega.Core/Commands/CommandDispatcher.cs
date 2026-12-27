using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;

namespace Vega.Core.Commands;

public sealed class CommandDispatcher : ICommandDispatcher, ICommandRegistry, ICommandCatalog, ICommandCompletionObservations, ICommandPolicyEvents
{
    public event Action<CommandCompletedObservation>? Completed;
    public event Func<PlayerCommandPolicyContext, CommandPolicyDecision>? BeforePlayerCommand;
    private readonly object sync = new();
    private IReadOnlyDictionary<string, ICommandHandler> handlers;

    public CommandDispatcher(IEnumerable<ICommandHandler> handlers)
    {
        ArgumentNullException.ThrowIfNull(handlers);

        var map = new Dictionary<string, ICommandHandler>(StringComparer.OrdinalIgnoreCase);
        RegisterHandlers(map, handlers);

        this.handlers = map;
    }

    public bool CanDispatch(string name) =>
        !string.IsNullOrWhiteSpace(name) && Volatile.Read(ref handlers).ContainsKey(name);

    public IReadOnlyList<CommandDescriptor> SnapshotCommands() => Array.AsReadOnly(
        Volatile.Read(ref handlers)
            .Values
            .Select(static handler => handler.Descriptor)
            .DistinctBy(static descriptor => descriptor.Name, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static descriptor => descriptor.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray());

    public IDisposable Register(ICommandHandler handler) => RegisterBatch([handler]);

    /// <summary>Publish a whole command family atomically; one copy-on-write map and one lifetime handle.</summary>
    public IDisposable RegisterBatch(IEnumerable<ICommandHandler> commandFamily)
    {
        ArgumentNullException.ThrowIfNull(commandFamily);
        ICommandHandler[] batch = commandFamily.ToArray();

        lock (sync)
        {
            var updated = new Dictionary<string, ICommandHandler>(handlers, StringComparer.OrdinalIgnoreCase);
            RegisterHandlers(updated, batch);
            Volatile.Write(ref handlers, updated);
        }

        return new Registration(this, batch);
    }

    public ValueTask<CommandExecutionResult> DispatchAsync(
        CommandInvocation invocation,
        CancellationToken cancellationToken = default) => DispatchCore(invocation, cancellationToken);

    internal ICommandHandler? Resolve(string name) => Volatile.Read(ref handlers).GetValueOrDefault(name);

    internal ValueTask<CommandExecutionResult> DispatchCore(CommandInvocation invocation, CancellationToken cancellationToken,
        ICommandHandler? expected = null, Func<bool>? stillAuthorized = null)
    {
        ArgumentNullException.ThrowIfNull(invocation);

        if (!Volatile.Read(ref handlers).TryGetValue(invocation.Name, out ICommandHandler? handler))
        {
            return ValueTask.FromResult(CreateFailure(
                CommandExecutionStatus.Failed,
                "command.not_found",
                GetText("Unknown command.")));
        }

        CommandDescriptor descriptor = handler.Descriptor;
        if (expected is not null && !ReferenceEquals(handler, expected))
            return ValueTask.FromResult(new CommandExecutionResult(CommandExecutionStatus.Forbidden, "command.registration_changed"));
        // Resolve aliases and check the grant against the exact handler retained for this call.
        if (invocation.Principal is AccountCommandPrincipal delegated && !delegated.Allows(descriptor))
            return ValueTask.FromResult(CreateFailure(CommandExecutionStatus.Forbidden,
                "command.permission_denied", GetText("You do not have permission to use this command.")));
        if (!descriptor.AllowPlayer && !invocation.Principal.IsServer)
            return ValueTask.FromResult(CreateFailure(CommandExecutionStatus.Forbidden, "command.console_only", GetText("This command requires the server console.")));
        if (!descriptor.AllowServer && invocation.Principal.IsServer)
        {
            return ValueTask.FromResult(CreateFailure(
                CommandExecutionStatus.Forbidden,
                "command.server_not_allowed",
                GetText("This command cannot be executed from the server console.")));
        }

        if (descriptor.Permissions.Count > 0 && !descriptor.Permissions.Any(invocation.Principal.HasPermission))
        {
            return ValueTask.FromResult(CreateFailure(
                CommandExecutionStatus.Forbidden,
                "command.permission_denied",
                GetText("You do not have permission to use this command.")));
        }

        // Player-only restrictive policy, after normal authorization. The callback sees
        // names and exact session identity, never arguments, output, or the principal.
        if (BeforePlayerCommand is { } policies && !invocation.Principal.IsServer &&
            invocation.Principal is IPlayerCommandPrincipal { SessionId: { } session } policyPlayer)
        {
            var context = new PlayerCommandPolicyContext(invocation.WorldId, descriptor.Name, invocation.Name, policyPlayer.PlayerId, session);
            foreach (var policy in Delegate.EnumerateInvocationList(policies))
            {
                CommandPolicyDecision decision;
                try { decision = policy(context); }
                catch (Exception) { global::System.Diagnostics.Trace.TraceWarning(ServerText("Command policy callback failed.")); continue; }
                if (!decision.Rejected) continue;
                string reason = decision.Reason is { Length: > 0 and <= 256 } candidate && !candidate.Any(char.IsControl)
                    ? candidate : GetText("Command rejected by server policy.");
                return ValueTask.FromResult(new CommandExecutionResult(CommandExecutionStatus.Forbidden, "command.policy_rejected",
                    [MessageDescriptor.Error("command.policy_rejected", reason).WithDefaultText("{0}")]));
            }
            // A policy callback may have yielded the authority held by this principal.
            // Never execute using a permission check made before the callback invoked.
            if (descriptor.Permissions.Count > 0 && !descriptor.Permissions.Any(invocation.Principal.HasPermission))
                return ValueTask.FromResult(CreateFailure(CommandExecutionStatus.Forbidden, "command.permission_denied", GetText("You do not have permission to use this command.")));
        }

        if (stillAuthorized is not null && !stillAuthorized())
            return ValueTask.FromResult(new CommandExecutionResult(CommandExecutionStatus.Forbidden, "command.permission_denied"));

        var player = invocation.Principal as IPlayerCommandPrincipal;
        CommandCompletedObservation? observation = Completed is not null && (invocation.Principal.IsServer || player?.SessionId is not null)
            ? new CommandCompletedObservation(invocation.WorldId, descriptor.Name, player?.PlayerId, player?.SessionId, invocation.Principal.IsServer, default)
            : null;
        var pending = handler.ExecuteAsync(invocation, cancellationToken);
        return pending.IsCompletedSuccessfully
            ? ValueTask.FromResult(Finish(pending.Result, descriptor, observation))
            : AwaitResultAsync(pending, descriptor, observation);
    }

    private async ValueTask<CommandExecutionResult> AwaitResultAsync(ValueTask<CommandExecutionResult> pending,
        CommandDescriptor descriptor, CommandCompletedObservation? observation) =>
        Finish(await pending.ConfigureAwait(false), descriptor, observation);

    private CommandExecutionResult Finish(CommandExecutionResult result, CommandDescriptor descriptor, CommandCompletedObservation? observation)
    {
        if (observation is { } observed) NotifyCompleted(observed with { Status = result.Status });
        return result.Status == CommandExecutionStatus.InvalidUsage && result.Messages is not { Count: > 0 }
            ? result with { Messages = [MessageDescriptor.Error("command.syntax", "/" + (string.IsNullOrEmpty(descriptor.Syntax) ? descriptor.Name : descriptor.Syntax)).WithDefaultText("Usage: {0}.")] }
            : result;
    }

    private void NotifyCompleted(CommandCompletedObservation observation)
    {
        if (Completed is not { } handlers) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(observation); }
            catch (Exception) { global::System.Diagnostics.Trace.TraceWarning(ServerText("Command observation callback failed.")); }
        }
    }

    private static CommandExecutionResult CreateFailure(
        CommandExecutionStatus status,
        string errorCode,
        string defaultText) =>
        new(
            status,
            errorCode,
            [MessageDescriptor.Error(errorCode).WithDefaultText(defaultText)]);

    private static void Register(
        IDictionary<string, ICommandHandler> handlers,
        string name,
        ICommandHandler handler)
    {
        if (string.IsNullOrEmpty(name) || name.Any(c => c is < '!' or > '~'))
            throw new ArgumentException(GetText("Command names and aliases must be single printable ASCII tokens."), nameof(name));

        if (!handlers.TryAdd(name, handler))
            throw new InvalidOperationException(GetText($"Command name or alias '{name}' is already registered."));
    }

    private static void RegisterHandlers(IDictionary<string, ICommandHandler> map, IEnumerable<ICommandHandler> commandFamily)
    {
        foreach (ICommandHandler handler in commandFamily)
        {
            ArgumentNullException.ThrowIfNull(handler);
            Register(map, handler.Descriptor.Name, handler);
            foreach (string alias in handler.Descriptor.Aliases) Register(map, alias, handler);
        }
    }

    private void Unregister(ICommandHandler[] commandFamily)
    {
        var removing = new HashSet<ICommandHandler>(commandFamily, ReferenceEqualityComparer.Instance);
        lock (sync)
        {
            var updated = new Dictionary<string, ICommandHandler>(handlers, StringComparer.OrdinalIgnoreCase);
            foreach (string name in updated
                .Where(pair => removing.Contains(pair.Value))
                .Select(static pair => pair.Key)
                .ToArray())
            {
                updated.Remove(name);
            }

            Volatile.Write(ref handlers, updated);
        }
    }

    private sealed class Registration(CommandDispatcher owner, ICommandHandler[] commandFamily) : IDisposable
    {
        private ICommandHandler[]? family = commandFamily;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref family, null) is { } current) owner.Unregister(current);
        }
    }
}
