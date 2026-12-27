using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;
using Vega.Contracts.Commands;
using Vega.Contracts.Threading;
using Vega.Core.Commands;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope
{
    private sealed class PluginCommands(HotModuleRegistrationScope owner, ICommandRegistry commands,
        IPlayerAccountSessionService? sessions, IPlayerAuthorizationService? permissions, IGameThreadDispatcher? thread) : IPluginCommands
    {
        public IPluginCommandEvents Events => owner.Activity;
        public bool CatalogAvailable => commands is ICommandCatalog;

        // Only an existing player invocation can supply an actor, output and argument suffix.
        // The scheduled operation cannot nominate a player or acquire console privileges.
        public DeferredPlayerCommand? PrepareDeferredCommand(PluginCommandContext source, int index)
        {
            if (thread?.IsGameThread != true || commands is not CommandDispatcher dispatcher ||
                source.Player is not { SessionId: { } session } player ||
                source.Principal is not IPlayerCommandPrincipal { CanDeferCommands: true, IsServer: false } actor ||
                sessions is null || !sessions.TryGetBinding(player.Snapshot, out var binding) ||
                permissions?.GetAssignedGroupName(player.Id, session) is not { } group ||
                (uint)index >= (uint)source.Arguments.Count || source.Arguments.Count - index > 64 ||
                dispatcher.Resolve(source.Invocation.Name) is not { } origin)
                return null;

            int remaining = 2048;
            for (int i = index; i < source.Arguments.Count; i++)
                if ((remaining -= source.Arguments[i].Length) < 0 || source.Arguments[i].Any(char.IsControl)) return null;
            string name = source.Arguments[index];
            bool silent = name.StartsWith('.');
            if (silent || name.StartsWith('/')) name = name[1..];
            if (name.Length is 0 or > 96 || dispatcher.Resolve(name) is not { } target || ReferenceEquals(target, origin) ||
                !target.Descriptor.IsAvailableTo(actor) || target.Descriptor.Name.ToLowerInvariant() is
                    "timecmd" or "cancel" or "su" or "sudo" or "setup" or "user" or "account" or "group" or "tempgroup" or
                    "login" or "logout" or "password" or "register" or "serverpassword" or "tglink" or "tgunlink" or
                    "plugin" or "softrestart" or "off" or "off-nosave" or "config" or "reload" or "rest" or "wipe")
                return null;

            var targetReference = new WeakReference<ICommandHandler>(target);
            var invocation = new CommandInvocation(name, Array.AsReadOnly(source.Arguments.Skip(index + 1).ToArray()),
                actor, source.Invocation.Output, silent) { WorldId = player.WorldId };
            var required = origin.Descriptor.Permissions;
            bool Authorized() => thread.IsGameThread && owner.executionGuard.AcceptsCallbacks &&
                !owner.stopping.IsCancellationRequested && actor.CanDeferCommands && player.Refresh() is not null &&
                sessions.TryGetBinding(player.Snapshot, out var current) && current == binding &&
                permissions.GetAssignedGroupName(player.Id, session) == group &&
                permissions.GetEffectiveGroupName(player.Id) == group &&
                (required.Count == 0 || required.Any(actor.HasPermission));

            async ValueTask<CommandExecutionStatus> RunAsync(CancellationToken token)
            {
                if (!Authorized() || !targetReference.TryGetTarget(out var registered)) return CommandExecutionStatus.Forbidden;
                token.ThrowIfCancellationRequested();
                var result = await dispatcher.DispatchCore(invocation, token, registered, Authorized).ConfigureAwait(false);
                if (!token.IsCancellationRequested && sessions.TryGetBinding(player.Snapshot, out var current) && current == binding &&
                    result.Messages is { } messages)
                    foreach (var message in messages) player.SendMessage(message);
                return result.Status;
            }

            if (!Authorized()) return null;
            return async token =>
            {
                try
                {
                    return await owner.work.RunTrackedOperationAsync(RunAsync, token, offload: false,
                        discardAfterRetirement: true).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return CommandExecutionStatus.Failed; }
                catch (PluginScopeBusyException) { return CommandExecutionStatus.Failed; }
                catch (Exception ex)
                {
                    owner.logger.Log(Vega.Contracts.Operations.OperationsLogLevel.Error, owner.logSource,
                        $"Deferred command '{name}' failed ({ex.GetType().Name}).");
                    return CommandExecutionStatus.Failed;
                }
            };
        }

        public IReadOnlyList<CommandDescriptor> Snapshot() => owner.stopping.IsCancellationRequested ||
            commands is not ICommandCatalog catalog ? [] : Array.AsReadOnly(catalog.SnapshotCommands().Select(static descriptor => descriptor with
            {
                Aliases = Array.AsReadOnly(descriptor.Aliases.ToArray()),
                Permissions = Array.AsReadOnly(descriptor.Permissions.ToArray())
            }).ToArray());

        public void Register(ICommandHandler handler) => RegisterCommand(handler);

        public void Register(CommandDescriptor descriptor, Func<PluginCommandContext, CancellationToken, ValueTask<CommandExecutionResult>> handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            Register(new DelegateCommand(owner, descriptor, handler));
        }

        private sealed class DelegateCommand(HotModuleRegistrationScope owner, CommandDescriptor descriptor,
            Func<PluginCommandContext, CancellationToken, ValueTask<CommandExecutionResult>> handler) : ICommandHandler
        {
            public CommandDescriptor Descriptor => descriptor;
            public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken)
            {
                owner.Players.TryGetCommandPlayer(invocation, out var player);
                // The native parser normally returns a List. A plugin must not be able to change
                // the original player-supplied suffix before preparing a delayed command.
                if (invocation.Arguments is List<string> arguments)
                    invocation = invocation with { Arguments = arguments.AsReadOnly() };
                else if (invocation.Arguments is string[] { Length: > 0 } array)
                    invocation = invocation with { Arguments = Array.AsReadOnly(array) };
                return handler(new(invocation, player, descriptor.Syntax, owner.Commands), cancellationToken);
            }
        }

        internal IDisposable RegisterCommand(ICommandHandler handler)
        {
            ArgumentNullException.ThrowIfNull(handler);
            var guarded = new GuardedCommandHandler(owner, handler);
            return owner.RegisterOwned(() => commands.Register(guarded));
        }

        private sealed class GuardedCommandHandler : ICommandHandler
        {
            private readonly HotModuleRegistrationScope owner;
            private readonly ICommandHandler inner;
            private readonly string operation;

            public GuardedCommandHandler(HotModuleRegistrationScope owner, ICommandHandler inner)
            {
                this.owner = owner;
                this.inner = inner;
                Descriptor = inner.Descriptor with { PluginName = owner.pluginName };
                operation = $"command:{Descriptor.Name}";
            }

            public CommandDescriptor Descriptor { get; }

            public ValueTask<CommandExecutionResult> ExecuteAsync(
                CommandInvocation invocation,
                CancellationToken cancellationToken) =>
                owner.executionGuard.InvokeCommandAsync(
                    operation,
                    inner,
                    invocation,
                    cancellationToken, owner.stopping);
        }
    }
}
