using Vega.Contracts.Commands;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope
{
    private sealed class PluginCommands(HotModuleRegistrationScope owner, ICommandRegistry commands) : IPluginCommands
    {
        public IPluginCommandEvents Events => owner.Activity;
        public bool CatalogAvailable => commands is ICommandCatalog;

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
                return handler(new(invocation, player, descriptor.Syntax), cancellationToken);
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
                Descriptor = inner.Descriptor;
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
