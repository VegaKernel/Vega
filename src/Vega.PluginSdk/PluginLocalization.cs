using Vega.Contracts.Messaging;
using Vega.Contracts.Players;

namespace Vega.PluginSdk;

/// <summary>Creates translatable messages and registers catalogs for this plugin.</summary>
public interface IPluginLocalization
{
    /// <summary>Register this plugin's templates for one language. Unloading the plugin retires its catalogs.</summary>
    IDisposable Register(string culture, IReadOnlyDictionary<string, string> messages);
    /// <summary>Bind a descriptor to this plugin's catalog. Command output formats it in the calling player's language.</summary>
    MessageDescriptor Message(MessageDescriptor descriptor);
    /// <summary>Look up an English source template in this module's catalog when the recipient is known.</summary>
    MessageDescriptor GetString(string text, params object?[] arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return Message(MessageDescriptor.Info(text, arguments).WithDefaultText(text));
    }

    /// <summary>Preserve placeholders in interpolated strings for lookup and translated argument order.</summary>
    [System.Runtime.CompilerServices.OverloadResolutionPriority(1)]
    MessageDescriptor GetString(FormattableString text) => GetString(text.Format, text.GetArguments());
    /// <summary>Format a notification for the current recipient session. Returns null when that session has ended.</summary>
    string? Format(PlayerSnapshot recipient, MessageDescriptor descriptor);
}
