using Vega.Contracts.Messaging;

namespace Vega.Contracts.Localization;

public interface ILocalizationService
{
    string Format(MessageDescriptor message, PlayerCulture culture);

    IDisposable RegisterCatalog(
        string source,
        string culture,
        IReadOnlyDictionary<string, string> messages);

    /// <summary>Install the module's embedded translations, independent of programmatic registrations.</summary>
    IDisposable RegisterResourceCatalog(string source, string culture, IReadOnlyDictionary<string, string> messages) =>
        RegisterCatalog(source, culture, messages);
}
