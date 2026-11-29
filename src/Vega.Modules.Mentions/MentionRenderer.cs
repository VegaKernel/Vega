using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Vega.Contracts.Messaging;
using Vega.Contracts.Modules;
using Vega.Contracts.Players;

namespace Vega.Modules.Mentions;

public sealed partial class MentionRenderer(
    Func<PlayerSnapshot, string, bool> permitted,
    Func<PlayerSnapshot, string?> group,
    Action<PlayerSnapshot> notify) : IVegaModule, IChatContentTransform
{
    public VegaModuleDescriptor Descriptor { get; } = new("Vega.Modules.Mentions",
        typeof(MentionRenderer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown",
        ["Vega.Contracts"]);

    private readonly Dictionary<PlayerId, (PlayerSessionId Session, long At)> cooldown = [];
    [GeneratedRegex("""@(?<group>!)?(?<target>"[^"]+"|\S+)""", RegexOptions.CultureInvariant)]
    private static partial Regex Token();
    private static readonly char[] Punctuation = [',', '.', ';', ':', '!', '?'];

    public void Start() { }
    public void Dispose() { }

    public ChatContentTransformResult Transform(ChatMessageContext context, string content)
    {
        if (context.IsCommandMessage || !content.Contains('@')) return new(content);
        StringBuilder? output = null;
        HashSet<PlayerSnapshot>? notified = null;
        int consumed = 0;
        foreach (Match match in Token().Matches(content))
        {
            string raw = match.Groups["target"].Value;
            bool quoted = raw.Length > 1 && raw[0] == '"' && raw[^1] == '"';
            string target = quoted ? raw[1..^1] : raw.TrimEnd(Punctuation);
            bool groups = match.Groups["group"].Success;
            bool everyone = groups && target.Equals("everyone", StringComparison.OrdinalIgnoreCase);
            if (target.Length == 0 || !permitted(context.Sender, everyone ? "mentions.everyone" : groups ? "mentions.group" : "mentions.player")) continue;
            IEnumerable<PlayerSnapshot> audience = context.Recipients.Where(p => p.WorldId == context.WorldId);
            var targets = groups
                ? audience.Where(p => everyone || string.Equals(group(p), target, StringComparison.OrdinalIgnoreCase)).ToArray()
                : ResolvePlayer(audience, target);
            if (targets.Length == 0) continue;
            string label = groups ? target : targets[0].Name;
            if (label.IndexOfAny(['[', ']']) >= 0) continue;
            output ??= new(content.Length + 32);
            output.Append(content, consumed, match.Index - consumed).Append("[c/")
                .Append(everyone ? "e52b3b" : groups ? "0071ce" : "ff822e").Append(":@").Append(label).Append(']');
            if (!quoted) output.Append(raw.AsSpan(target.Length));
            consumed = match.Index + match.Length;
            (notified ??= []).UnionWith(targets);
        }
        if (output is null) return new(content);
        foreach (var player in notified!)
        {
            if (player.IsHostile || player.IsDead || player.SessionId is not { } session) continue;
            lock (cooldown)
            {
                long now = Environment.TickCount64;
                if (cooldown.TryGetValue(player.Id, out var last) && last.Session == session && now - last.At < 5000) continue;
                cooldown[player.Id] = (session, now);
            }
            notify(player);
        }
        return new(output.Append(content.AsSpan(consumed)).ToString(), true);
    }

    private static PlayerSnapshot[] ResolvePlayer(IEnumerable<PlayerSnapshot> audience, string target)
    {
        bool slotOnly = target.StartsWith("tsi:", StringComparison.Ordinal);
        bool nameOnly = target.StartsWith("tsn:", StringComparison.Ordinal);
        if (slotOnly || nameOnly) target = target[4..];
        if (target.Length == 0) return [];
        bool numeric = byte.TryParse(target, out byte slot);
        var matches = audience.Where(p => nameOnly ? p.Name == target :
            numeric && p.Id.Slot == slot || !slotOnly && p.Name.StartsWith(target, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches : [];
    }
}
