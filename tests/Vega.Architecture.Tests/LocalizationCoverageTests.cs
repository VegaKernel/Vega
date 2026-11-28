using System.Text.RegularExpressions;
using Karambolo.PO;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;

namespace Vega.Architecture.Tests;

[TestFixture]
public sealed class LocalizationCoverageTests
{
    [Test]
    public void EveryLiteralPresentationTemplateIsInTheEmbeddedSourceCatalog()
    {
        var root = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "src", "Vega.sln"))) root = root.Parent;
        Assert.That(root, Is.Not.Null);
        var src = Path.Combine(root!.FullName, "src");
        using var reader = File.OpenText(Path.Combine(src, "Vega.Runtime", "i18n", "vega.text", "ru-RU.po"));
        var catalog = new POParser(new POParserSettings { StringDecodingOptions = new POStringDecodingOptions { KeepKeyStringsPlatformIndependent = true } }).Parse(reader).Catalog.OfType<POSingularEntry>()
            .Select(entry => entry.Key.Id).ToHashSet(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var project in Directory.EnumerateDirectories(src, "Vega.*"))
        foreach (var path in Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories))
        {
            if (Path.GetRelativePath(project, path).Split(Path.DirectorySeparatorChar).Any(p => p is "obj" or "bin")) continue;
            var syntax = CSharpSyntaxTree.ParseText(File.ReadAllText(path));
            foreach (var call in syntax.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                string? name = call.Expression switch
                {
                    MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    _ => null
                };
                if (name is not ("GetText" or "ServerText" or "ForPlayer" or "WithDefaultText")) continue;
                var arg = call.ArgumentList.Arguments.LastOrDefault()?.Expression;
                string? template = arg switch
                {
                    LiteralExpressionSyntax literal when literal.Token.Value is string text => text,
                    InterpolatedStringExpressionSyntax expression => Template(expression),
                    _ => null
                };
                if (template is null || !Regex.IsMatch(template, "[A-Za-z]") || catalog.Contains(template)) continue;
                missing.Add($"{Path.GetRelativePath(src, path)}:{syntax.GetLineSpan(call.Span).StartLinePosition.Line + 1} {template}");
            }
        }
        Assert.That(missing, Is.Empty, string.Join(Environment.NewLine, missing));
    }

    private static string Template(InterpolatedStringExpressionSyntax expression)
    {
        int index = 0;
        return string.Concat(expression.Contents.Select(part => part is InterpolationSyntax field
            ? "{" + index++ + field.AlignmentClause?.ToString() +
              (field.FormatClause is { } format ? ":" + format.FormatStringToken.ValueText : "") + "}"
            : ((InterpolatedStringTextSyntax)part).TextToken.ValueText));
    }
}
