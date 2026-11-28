using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using System.Reflection;
using System.Text;
using Karambolo.PO;

namespace Vega.Core.Localization;

public static class EmbeddedMessageCatalogs
{
    public static void Load(Assembly assembly, Action<string, IReadOnlyDictionary<string, string>> register, string prefix = "i18n/")
    {
        var cultures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string resource in assembly.GetManifestResourceNames())
        {
            if (!resource.StartsWith(prefix, StringComparison.Ordinal) || !resource.EndsWith(".po", StringComparison.OrdinalIgnoreCase))
                continue;
            string name = resource[prefix.Length..^3];
            if (name.Length == 0 || name.Contains('/')) throw new InvalidDataException(GetText($"Invalid catalog resource name '{resource}'."));
            string culture = CultureInfo.GetCultureInfo(name.Replace('_', '-')).Name;
            if (!cultures.Add(culture)) throw new InvalidDataException(GetText($"Duplicate catalog for {culture} in {assembly.GetName().Name}."));

            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
            var result = new POParser(new POParserSettings
            {
                StringDecodingOptions = new POStringDecodingOptions
                {
                    KeepKeyStringsPlatformIndependent = true,
                    KeepTranslationStringsPlatformIndependent = true
                }
            }).Parse(reader);
            if (!result.Success)
                throw new InvalidDataException(GetText($"Invalid {resource}: {string.Join(", ", result.Diagnostics)}"));

            var messages = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var entry in result.Catalog.OfType<POSingularEntry>())
            {
                if (entry.Key.ContextId is not null || string.IsNullOrEmpty(entry.Translation) ||
                    entry.Comments?.OfType<POFlagsComment>().Any(comment => comment.Flags.Contains("fuzzy")) == true)
                    continue;
                messages.Add(entry.Key.Id, entry.Translation);
            }
            if (messages.Count > 0) register(culture, messages);
        }
    }
}
