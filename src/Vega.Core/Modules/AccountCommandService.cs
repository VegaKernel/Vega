using System.Text;
using System.Text.Json;
using Vega.Contracts.Accounts;
using Vega.Contracts.Authorization;
using Vega.Contracts.Commands;
using Vega.Contracts.Localization;
using Vega.Contracts.Operations;
using Vega.Contracts.Worlds;
using Vega.Core.Commands;
using Vega.PluginSdk;
using Response = Vega.Core.Modules.PluginServiceRegistry.Response;

namespace Vega.Core.Modules;

/// <summary>Account-authenticated command transport for explicitly configured bridges.</summary>
internal static class AccountCommandService
{
    private sealed record Request(int AccountId, string Name, string GroupName, string Command);
    internal static readonly PluginServiceAddress Address = new("Vega.Host", "account-command", 1);

    internal static void Register(PluginServiceRegistry registry, ServerPluginHostServices host,
        Dictionary<string, string[]> grants, CancellationToken shutdown)
    {
        if (host.World.Id != WorldId.Primary || host.Identity.Accounts is not { } accounts ||
            host.Identity.Groups is not IPlayerPermissionSnapshotSource permissions ||
            host.Commands is not CommandDispatcher dispatcher || host.Localization is not { } localization) return;

        // This endpoint and its registry belong to the same host, across individual plugin reloads.
        registry.Register(Address, () => !shutdown.IsCancellationRequested, InvokeAsync, grants.Keys);

        async ValueTask<Response> InvokeAsync(PluginServiceCaller caller, byte[] payload, CancellationToken token)
        {
            var denied = new Response(PluginServiceStatus.AccessDenied);
            if (caller.World != WorldId.Primary.Value || caller.ActivationId == Guid.Empty ||
                !grants.TryGetValue(caller.Plugin, out var allowed) || allowed.Length == 0) return denied;
            try
            {
                var input = JsonSerializer.Deserialize<Request>(payload, JsonSerializerOptions.Web);
                if (input is not { AccountId: not 0, GroupName.Length: > 0, Command.Length: > 0 and <= 2048 } ||
                    input.Command.Any(char.IsControl) || !CommandTextParser.TryParse(input.Command, out var parsed) ||
                    parsed.Name.Length > 96 || parsed.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
                    return denied;
                var account = await accounts.FindByIdAsync(new AccountId(input.AccountId), token).ConfigureAwait(false);
                if (account is null || account.Name != input.Name || account.GroupName != input.GroupName) return denied;
                var snapshot = permissions.ReadAdmissionSnapshot(account.Id);
                if (snapshot is not { Available: true } ||
                    snapshot.ResolveGroup(account.Id, account.GroupName, false, DateTimeOffset.UtcNow) != account.GroupName)
                    return denied;

                var server = (localization as IPlayerCultureService)?.ServerCulture ?? new PlayerCulture("en-US");
                var language = account.Culture is { Length: > 0 } culture ? new PlayerCulture(culture) : server;
                using var scope = VegaText.Use(localization, server, language);
                var output = new Output();
                var principal = new AccountCommandPrincipal(account.Name, account.GroupName, snapshot, allowed);
                token.ThrowIfCancellationRequested();
                shutdown.ThrowIfCancellationRequested();
                var result = await dispatcher.DispatchAsync(new(parsed.Name, parsed.Arguments, principal, output, parsed.Silent)
                    { WorldId = WorldId.Primary }, token).ConfigureAwait(false);
                host.Logger.Log(OperationsLogLevel.Information, "account-command",
                    $"{caller.Plugin} account={account.Id.Value} command={parsed.Name} status={result.Status}");
                if (result.Status == CommandExecutionStatus.Forbidden) return denied;
                if (result.Messages is not null)
                    foreach (var message in result.Messages) await output.Append(localization.Format(message, language));
                if (output.Empty && result.Status != CommandExecutionStatus.Success)
                    await output.Append(localization.FormatError(result.ErrorCode ?? "command.failed", language));
                return new(PluginServiceStatus.Success, JsonSerializer.SerializeToUtf8Bytes(output.Text));
            }
            catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
            {
                host.Logger.Log(OperationsLogLevel.Warning, "account-command",
                    $"Account command unavailable ({e.GetType().Name}).");
                return new(PluginServiceStatus.Failed);
            }
        }
    }

    private sealed class Output : ICommandOutput
    {
        private readonly StringBuilder buffer = new();
        internal bool Empty => buffer.Length == 0;
        internal string Text => buffer.ToString();

        internal ValueTask Append(string text)
        {
            int remaining = 3900 - buffer.Length;
            if (remaining <= 1 || string.IsNullOrEmpty(text)) return ValueTask.CompletedTask;
            if (buffer.Length != 0) { buffer.Append('\n'); remaining--; }
            int length = Math.Min(remaining, text.Length);
            if (char.IsHighSurrogate(text[length - 1])) length--;
            buffer.Append(text.AsSpan(0, length));
            return ValueTask.CompletedTask;
        }

        public ValueTask InfoAsync(string message, CancellationToken cancellationToken) => Append(message);
        public ValueTask SuccessAsync(string message, CancellationToken cancellationToken) => Append(message);
        public ValueTask WarningAsync(string message, CancellationToken cancellationToken) => Append(message);
        public ValueTask ErrorAsync(string message, CancellationToken cancellationToken) => Append(message);
    }
}
