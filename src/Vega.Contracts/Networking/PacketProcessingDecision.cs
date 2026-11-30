namespace Vega.Contracts.Networking;

public enum PacketDecisionKind
{
    Allow,
    Reject,
    Violation,
    Handled
}

public sealed record PacketProcessingDecision(PacketDecisionKind Kind, string? Reason = null)
{
    public string? DisconnectMessage { get; init; }
    public bool Disconnect { get; init; }

    public static PacketProcessingDecision Allow { get; } = new(PacketDecisionKind.Allow);

    public static PacketProcessingDecision Reject(string reason) =>
        new(PacketDecisionKind.Reject, reason);

    public static PacketProcessingDecision Violation(string reason) =>
        new(PacketDecisionKind.Violation, reason);
}
