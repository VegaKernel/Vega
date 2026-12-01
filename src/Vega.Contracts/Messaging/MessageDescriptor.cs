namespace Vega.Contracts.Messaging;

/// <summary>
/// Semantic severity of a message before a concrete output adapter renders it.
/// </summary>
public enum MessageSeverity
{
    Info,
    Success,
    Warning,
    Error
}

/// <summary>
/// Describes a message without deciding recipient, culture, rendering backend, or delivery mechanism.
/// </summary>
/// <param name="Key">Stable localization key owned by the producing module/domain.</param>
/// <param name="Arguments">Formatting arguments interpreted by the localization layer.</param>
/// <param name="Severity">Semantic output severity.</param>
/// <param name="Source">Stable module/domain localization namespace. Core messages use <c>vega</c>.</param>
/// <param name="DefaultText">Optional source/default text used when no localization catalog can resolve <paramref name="Key"/>.</param>
public sealed record MessageDescriptor(
    string Key,
    IReadOnlyList<object?> Arguments,
    MessageSeverity Severity = MessageSeverity.Info,
    string Source = "vega",
    string? DefaultText = null)
{
    /// <summary>Creates an informational message using the specified localization key and formatting arguments.</summary>
    public static MessageDescriptor Info(string key, params object?[] arguments) =>
        new(key, arguments, MessageSeverity.Info);

    /// <summary>Creates a message representing a successful operation.</summary>
    public static MessageDescriptor Success(string key, params object?[] arguments) =>
        new(key, arguments, MessageSeverity.Success);

    /// <summary>Creates a warning message without changing the localization domain.</summary>
    public static MessageDescriptor Warning(string key, params object?[] arguments) =>
        new(key, arguments, MessageSeverity.Warning);

    /// <summary>Creates a message representing a failed operation.</summary>
    public static MessageDescriptor Error(string key, params object?[] arguments) =>
        new(key, arguments, MessageSeverity.Error);

    /// <summary>Returns a copy associated with the specified module's translation catalog.</summary>
    public MessageDescriptor WithSource(string source) => this with { Source = source };

    /// <summary>Returns a copy with the text used if no matching translation is registered.</summary>
    public MessageDescriptor WithDefaultText(string defaultText) => this with { DefaultText = defaultText };
}
