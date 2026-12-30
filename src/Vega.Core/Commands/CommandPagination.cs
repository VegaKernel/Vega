using System.Text;

namespace Vega.Core.Commands;

internal static class CommandPagination
{
    private const int MaxLineLength = 80;
    internal const int LinesPerPage = 4;

    internal static IReadOnlyList<string> BuildLines(IEnumerable<string> terms, int prefixLength = 0)
    {
        var lines = new List<string>();
        var line = new StringBuilder();

        foreach (string term in terms)
        {
            if (line.Length == 0)
            {
                line.Append(term);
            }
            else if (line.Length + 2 + term.Length <= MaxLineLength - prefixLength)
            {
                line.Append(", ").Append(term);
            }
            else
            {
                lines.Add(line.ToString());
                line.Clear().Append(term);
            }
        }

        if (line.Length > 0)
        {
            lines.Add(line.ToString());
        }

        return lines;
    }
}
