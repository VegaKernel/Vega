using Vega.Contracts.Messaging;

namespace Vega.Contracts.Localization;

public interface ILocalizationService
{
    /// <summary>Find an unformatted template in the requested culture or its neutral language.</summary>
    string? GetTemplate(string source, string key, PlayerCulture culture);

    string FormatError(string code, PlayerCulture culture) =>
        GetTemplate("vega.errors", code, culture) ?? code;

    string Format(MessageDescriptor message, PlayerCulture culture);

    IDisposable RegisterCatalog(
        string source,
        string culture,
        IReadOnlyDictionary<string, string> messages);

    /// <summary>Install the module's embedded translations, independent of programmatic registrations.</summary>
    IDisposable RegisterResourceCatalog(string source, string culture, IReadOnlyDictionary<string, string> messages) =>
        RegisterCatalog(source, culture, messages);
}
