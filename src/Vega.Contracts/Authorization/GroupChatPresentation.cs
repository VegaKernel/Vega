namespace Vega.Contracts.Authorization;

/// <summary>Optional display-only metadata; it never participates in authorization.</summary>
public sealed record GroupChatPresentation(string Prefix = "", string Suffix = "", string? Color = null)
{
    public static GroupChatPresentation Default { get; } = new();

    public bool IsValid => ValidAffix(Prefix) && ValidAffix(Suffix) && ValidColor(Color);

    internal static bool ValidColor(string? value) => value is null || value.Length == 6 && value.All(Uri.IsHexDigit);

    internal static bool ValidAffix(string? value) =>
        value is not null && value.Length <= 64 && !value.Any(char.IsControl);
}
