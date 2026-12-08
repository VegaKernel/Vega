using Vega.Contracts.Commands;
using Vega.PluginSdk;

namespace Vega.PluginSamples;

// Read-only example: an authenticated player can query their own wallet.
internal static class SampleEconomyCommand
{
    public static Func<PluginCommandContext, CancellationToken, ValueTask<CommandExecutionResult>> RunAsync(IPluginEconomy economy) =>
        async (cmd, token) =>
        {
            if (cmd.Arguments.Count != 3) return cmd.Usage();
            if (cmd.Player?.Account is not { } account) return cmd.Error("An authenticated account is required.");
            var client = economy.Bind(new(cmd.Arguments[0]));
            var wallet = EconomyWalletRef.ForAccount(cmd.Arguments[1], cmd.Arguments[2], account.Id);
            var result = await client.GetBalanceAsync(wallet, token);
            if (!result.Succeeded) return cmd.Error($"Economy transport: {result.Status}.");
            if (result.Value is not { Status: EconomyStatus.Applied, Balance: { } balance })
                return cmd.Error($"Economy result: {result.Value?.Status}.");
            return cmd.Reply($"Balance: {balance.Balance}; reserved: {balance.Reserved}; available: {balance.Available}.");
        };
}
