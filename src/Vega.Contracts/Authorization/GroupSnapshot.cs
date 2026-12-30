namespace Vega.Contracts.Authorization;

public sealed record GroupSnapshot(
    string Name,
    string? ParentName,
    IReadOnlySet<string> Permissions)
{
    public IReadOnlySet<string> DeniedPermissions { get; init; } = new HashSet<string>();

    public long Revision { get; init; }
    // Only set on the chat projection for this session. Never stored in group definitions.
    internal int PresentationPriority { get; init; }
    internal string? PresentationSource { get; init; }
    public GroupChatPresentation Presentation { get; init; } = GroupChatPresentation.Default;
}
