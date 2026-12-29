using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using Vega.Contracts.Commands;
using Vega.Contracts.Items;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;

namespace Vega.Modules.Administration;

public sealed class ItemCommand(IPlayerDirectory players, IPlayerItemDelivery delivery, bool giveOthers = false,
    Func<string, int?>? resolvePrefix = null) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = giveOthers
        ? new("give", ["g"], ["vega.items.give", "vega.item.give"], Syntax: "give <item> <player> [stack] [prefix-id|name]") { HelpText = "Gives another player an item." }
        : new("item", ["i"], ["vega.items.self", "vega.item.spawn"], AllowServer: false, Syntax: "item <item> [stack] [prefix-id|name]") { HelpText = "Gives yourself an item." };

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken token)
    {
        var args = invocation.Arguments;
        int required = giveOthers ? 2 : 1;
        int stack = 0, prefix = 0;
        int amountIndex = required;
        if (!giveOthers)
        {
            amountIndex = 1;
            while (amountIndex < args.Count && !int.TryParse(args[amountIndex], NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) amountIndex++;
        }
        if (args.Count < required || args.Count > amountIndex + 2 ||
            args.Count > amountIndex && (!int.TryParse(args[amountIndex], NumberStyles.None, CultureInfo.InvariantCulture, out stack) || stack < 0))
            return new(CommandExecutionStatus.InvalidUsage, "item.usage", [MessageDescriptor.Error("item.usage", Descriptor.Syntax).WithDefaultText("Usage: {0}.")]);
        if (args.Count > amountIndex + 1 && !int.TryParse(args[amountIndex + 1], NumberStyles.None, CultureInfo.InvariantCulture, out prefix))
        {
            if (resolvePrefix?.Invoke(args[amountIndex + 1]) is not int resolved || resolved <= 0)
                return new(CommandExecutionStatus.InvalidUsage, "item.prefix_not_unique");
            prefix = resolved;
        }

        PlayerSnapshot? target = giveOthers ? VitalTargets.Find(players, invocation, args[1]) : VitalTargets.Self(players, invocation);
        if (target is null)
            return CommandExecutionResult.Failed("item.player_unavailable");

        string item = giveOthers ? args[0] : string.Join(" ", args.Take(amountIndex));
        var result = await delivery.GiveCommandAsync(target!, item, stack, prefix, token).ConfigureAwait(false);
        return await ReportDeliveryAsync(invocation, target, item, stack, result, token).ConfigureAwait(false);
    }

    private async ValueTask<CommandExecutionResult> ReportDeliveryAsync(CommandInvocation invocation, PlayerSnapshot target,
        string item, int stack, PlayerOperationResult result, CancellationToken token)
    {
        int delivered = result.DeliveredItemStack ?? (stack == 0 ? 1 : stack);
        string label = result.DeliveredItemName ?? item;
        if (!result.IsSuccess)
        {
            if (result.MatchingItems is { Count: > 1 } matches) return ReportMatches(matches);
            if (result.ErrorCode == "item.invalid_type")
                return CommandExecutionResult.Failed(result.ErrorCode, MessageDescriptor.Error(result.ErrorCode).WithDefaultText("Invalid item type!"));
            if (giveOthers && result.ErrorCode == "restriction.item_give")
                return CommandExecutionResult.Failed(result.ErrorCode, MessageDescriptor.Error("item.recipient_banned", target.Name)
                    .WithSource("vega.errors").WithDefaultText("{0} is not allowed to receive this banned item."));
            string? message = result.ErrorCode switch
            {
                "item.pickups_disabled" => giveOthers ? GetText("The player needs to disable the stone.") : GetText("Turn off the stone."),
                "item.inventory_full" => giveOthers ? GetText("Player does not have free slots!") : GetText("Your inventory seems full."),
                "restriction.item_give" => GetText("You cannot spawn banned items."),
                _ => null
            };
            return CommandExecutionResult.Failed(result.ErrorCode ?? "item.failed", MessageDescriptor.Error("item.failed", result.ErrorCode).WithDefaultText(message ?? "Item delivery failed ({0})."));
        }
        if (!giveOthers)
            return CommandExecutionResult.WithMessages(MessageDescriptor.Success("item.given", delivered, label, delivered > 1 ? "s" : "").WithDefaultText("Gave {0} {1}{2}."));
        if (delivery is IPlayerMessenger { SupportsSessionBoundMessages: true } messenger)
            await messenger.SendChatMessageAsync(target, ForPlayer(target.Id, $"{invocation.Principal.Name} gave you {delivered} {label}{(delivered > 1 ? "s" : "")}."), ChatColor.ForSeverity(MessageSeverity.Success), token).ConfigureAwait(false);
        return CommandExecutionResult.WithMessages(MessageDescriptor.Success("item.given", delivered, target.Name, label, delivered > 1 ? "s" : "").WithDefaultText("Gave {0} {1} {2}{3}."));
    }

    private static CommandExecutionResult ReportMatches(IReadOnlyList<(int Id, string Name)> matches)
    {
        // Never emit thousands of chat lines for a one-letter search. Exact IDs and
        // narrower names can select every item outside the bounded preview as well.
        const int maxMatches = 40;
        var messages = new List<MessageDescriptor>
        {
            MessageDescriptor.Error("item.matches_heading").WithDefaultText("More than one match found -- unable to decide which is correct:")
        };
        string line = "";
        foreach (var match in matches.Take(maxMatches))
        {
            string term = $"{match.Name}({match.Id})";
            if (line.Length > 0 && line.Length + 2 + term.Length > 80)
            {
                messages.Add(MessageDescriptor.Info("item.matches_line", line).WithDefaultText("{0}"));
                line = "";
            }
            line = line.Length == 0 ? term : line + ", " + term;
        }
        if (line.Length > 0) messages.Add(MessageDescriptor.Info("item.matches_line", line).WithDefaultText("{0}"));
        if (matches.Count > maxMatches)
            messages.Add(MessageDescriptor.Info("item.matches_more", matches.Count - maxMatches).WithDefaultText("... and {0} more matches. Narrow your search."));
        messages.Add(MessageDescriptor.Error("item.matches_hint").WithDefaultText("Use the exact item name in quotes or the numeric item ID."));
        return new(CommandExecutionStatus.Failed, "item.not_unique", messages);
    }
}
