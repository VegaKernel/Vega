using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Operations;
using Vega.Contracts.Localization;
using Vega.Contracts.Worlds;

namespace Vega.Operations.Actions;

public sealed class OperationsCommandService(
    ICommandDispatcher dispatcher,
    ILocalizationService localization,
    IPlayerCultureService cultures,
    WorldId? worldId = null) : IOperationsCommandService
{
    public async ValueTask<OperationsActionResult> ExecuteAsync(
        string commandText,
        CancellationToken cancellationToken = default)
    {
        if (!CommandTextParser.TryParse(commandText, out ParsedCommandText command))
        {
            return new OperationsActionResult(
                CommandExecutionStatus.InvalidUsage,
                "command.empty",
                [GetText("Enter a command.")]);
        }

        return await DispatchAsync(command, null, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<OperationsActionResult> ModerateAsync(Vega.Contracts.Players.PlayerSnapshot target, bool ban, CancellationToken token)
    {
        if (target.SessionId is null || target.WorldId != (worldId ?? WorldId.Primary))
            return ValueTask.FromResult(new OperationsActionResult(CommandExecutionStatus.Failed, "command.player.session_ended", [GetText("Player session ended.")]));
        string player = $"tsi:{target.Id.Slot}";
        string reason = GetText("Operator action");
        return DispatchAsync(new ParsedCommandText(ban ? "ban" : "kick", ban ? ["add", player, reason, "-n", "-ip"] : [player, reason], false),
            target.SessionId, token);
    }

    private async ValueTask<OperationsActionResult> DispatchAsync(ParsedCommandText command,
        Vega.Contracts.Players.PlayerSessionId? expectedTarget, CancellationToken cancellationToken)
    {
        var display = VegaText.CurrentCulture ?? cultures.ServerCulture;
        using var language = VegaText.Use(localization, cultures.ServerCulture, display);
        var output = new BufferedCommandOutput();
        var invocation = new CommandInvocation(
            command.Name,
            command.Arguments,
            OperationsPrincipal.Instance,
            output,
            command.Silent) { WorldId = worldId ?? WorldId.Primary, ExpectedTargetSession = expectedTarget };

        CommandExecutionResult result = await dispatcher
            .DispatchAsync(invocation, cancellationToken)
            .ConfigureAwait(false);

        var messages = output.Messages.ToList();
        if (result.Messages is not null)
        {
            messages.AddRange(result.Messages.Select(message =>
                localization.Format(message, display)));
        }

        if (messages.Count == 0 && result.Status != CommandExecutionStatus.Success && result.ErrorCode is { } code)
            messages.Add(localization.FormatError(code, display));

        return new OperationsActionResult(
            result.Status,
            result.ErrorCode,
            Array.AsReadOnly(messages.ToArray()));
    }

    private sealed class OperationsPrincipal : ICommandPrincipal
    {
        public static OperationsPrincipal Instance { get; } = new();

        public string Name => "Vega Operations";

        public bool IsServer => true;

        public bool HasPermission(string permission) => true;
    }

    private sealed class BufferedCommandOutput : ICommandOutput
    {
        private readonly List<string> messages = [];

        public IReadOnlyList<string> Messages => messages;

        public ValueTask InfoAsync(string message, CancellationToken cancellationToken = default) => Add(message);

        public ValueTask SuccessAsync(string message, CancellationToken cancellationToken = default) => Add(message);

        public ValueTask WarningAsync(string message, CancellationToken cancellationToken = default) => Add(message);

        public ValueTask ErrorAsync(string message, CancellationToken cancellationToken = default) => Add(message);

        private ValueTask Add(string message)
        {
            messages.Add(message);
            return ValueTask.CompletedTask;
        }
    }
}
