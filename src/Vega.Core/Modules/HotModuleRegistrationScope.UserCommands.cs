using Vega.Contracts.Commands;

namespace Vega.Core.Modules;

internal sealed partial class HotModuleRegistrationScope
{
    private sealed partial class PluginActivity
    {
        public bool UserCommandsAvailable => worldId.HasValue && gameThread is not null && identityServices.UserCommands is not null;

        public void BeforeUserCommand(Func<UserCommandContext, CommandPolicyDecision> policy)
        {
            Ensure(UserCommandsAvailable);
            var events = identityServices.UserCommands!;
            SubscribePolicy("before-user-command", policy, callback => events.Before += callback, callback => events.Before -= callback,
                value => value.WorldId == worldId && (value.IsServer ||
                    (players is not null && value.PlayerId is { } player && value.SessionId is { } session &&
                     IsCurrentSession(value.WorldId, player, session))));
        }

        public void OnUserCommandCompleted(Action<UserCommandCompleted> handler)
        {
            Ensure(UserCommandsAvailable);
            var events = identityServices.UserCommands!;
            Subscribe("user-command-completed", handler, callback => events.Completed += callback,
                callback => events.Completed -= callback, value => value.Command.WorldId == worldId);
        }
    }
}
