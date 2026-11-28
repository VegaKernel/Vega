namespace Vega.Contracts.Operations;

/// <summary>An operator-initiated command shown as a button on a dashboard page.</summary>
public sealed record OperatorPageCommand(string Label, string Command);

/// <summary>The terminal reads a page only while it is visible. Readers return detached text.</summary>
public sealed record OperatorPage(string Title, Func<string> ReadText, IReadOnlyList<OperatorPageCommand> Commands);

public interface IOperatorPageSource
{
    IReadOnlyList<OperatorPage> Pages { get; }
}
