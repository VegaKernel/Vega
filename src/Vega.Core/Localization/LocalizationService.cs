using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using Vega.Contracts.Localization;
using Vega.Contracts.Messaging;

namespace Vega.Core.Localization;

public sealed class LocalizationService : ILocalizationService, IPlayerCultureService
{
    private readonly object sync = new();
    private readonly Dictionary<(string Source, string Culture, bool Embedded), CatalogRegistration> catalogs = [];
    private readonly Dictionary<string, PlayerCulture> sessionCultures = new(StringComparer.Ordinal);
    private long nextRegistrationId;
    private readonly PlayerCulture[] configuredCultures;
    private IReadOnlyList<PlayerCulture> availableCultures;

    public LocalizationService(string serverCulture, IEnumerable<string>? supportedCultures = null)
    {
        ServerCulture = Normalize(serverCulture);
        configuredCultures = (supportedCultures ?? ["en-US", "ru-RU"])
            .Append(ServerCulture.Name)
            .Select(Normalize)
            .DistinctBy(static culture => culture.Name, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static culture => culture.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        availableCultures = Array.AsReadOnly(configuredCultures);
    }

    public PlayerCulture ServerCulture { get; }

    public IReadOnlyList<PlayerCulture> AvailableCultures => Volatile.Read(ref availableCultures);

    public PlayerCulture Resolve(
        string subjectId,
        string? accountCulture = null,
        string? clientCulture = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        lock (sync)
        {
            if (sessionCultures.TryGetValue(subjectId, out PlayerCulture? selected))
            {
                return selected;
            }
        }

        return TryAvailable(accountCulture, out PlayerCulture? account) ? account! :
            TryAvailable(clientCulture, out PlayerCulture? client) ? client! :
            ServerCulture;
    }

    public bool TrySetSession(string subjectId, string culture, out PlayerCulture? normalized)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        if (!TryAvailable(culture, out normalized))
        {
            return false;
        }

        lock (sync)
        {
            sessionCultures[subjectId] = normalized!;
        }

        return true;
    }

    public void ResetSession(string subjectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        lock (sync)
        {
            sessionCultures.Remove(subjectId);
        }
    }

    public void RemoveSession(string subjectId) => ResetSession(subjectId);

    public string? GetTemplate(string source, string key, PlayerCulture culture)
    {
        if (key.Contains('\r')) key = key.ReplaceLineEndings("\n");
        string? exact = FindTemplate(source, culture.Name, key);
        if (exact is not null) return exact;
        string neutral = Neutral(culture.Name);
        string? shared = neutral == culture.Name ? null : FindTemplate(source, neutral, key);
        if (shared is not null) return shared;
        string? regional = neutral switch { "ru" => "ru-RU", "es" => "es-ES", "fr" => "fr-FR", "de" => "de-DE", _ => null };
        return regional is not null && regional != culture.Name ? FindTemplate(source, regional, key) : null;
    }

    public string Format(MessageDescriptor message, PlayerCulture culture)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(culture);
        string neutral = Neutral(culture.Name);
        string? template = GetTemplate(message.Source, message.Key, culture);
        if (template is null && message.Source == "vega" && message.DefaultText is { } english)
            template = GetTemplate(VegaText.Domain, english, culture);
        if (template is null && neutral == "en")
            template = FindTemplate(message.Source, "en-US", message.Key) ?? message.DefaultText;
        template ??= FindTemplate(message.Source, ServerCulture.Name, message.Key) ??
            FindTemplate(message.Source, Neutral(ServerCulture.Name), message.Key) ??
            FindTemplate(message.Source, "en-US", message.Key) ?? FindTemplate(message.Source, "en", message.Key);
        if (template is null)
        {
            return MessageFallbackFormatter.Format(message);
        }

        try
        {
            return string.Format(
                CultureInfo.GetCultureInfo(culture.Name),
                template,
                message.Arguments.ToArray());
        }
        catch (FormatException)
        {
            return MessageFallbackFormatter.Format(message);
        }
    }

    public IDisposable RegisterCatalog(
        string source,
        string culture,
        IReadOnlyDictionary<string, string> messages) => RegisterCatalog(source, culture, messages, false);

    public IDisposable RegisterResourceCatalog(string source, string culture, IReadOnlyDictionary<string, string> messages) =>
        RegisterCatalog(source, culture, messages, true);

    private IDisposable RegisterCatalog(string source, string culture, IReadOnlyDictionary<string, string> messages, bool embedded)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(messages);
        PlayerCulture normalized = Normalize(culture);
        var copy = new Dictionary<string, string>(messages, StringComparer.Ordinal);
        if (copy.Any(static pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null))
        {
            throw new ArgumentException(GetText("Localization keys and templates must not be empty."), nameof(messages));
        }

        long id = Interlocked.Increment(ref nextRegistrationId);
        var key = (source.Trim().ToLowerInvariant(), normalized.Name.ToLowerInvariant(), embedded);
        lock (sync)
        {
            catalogs[key] = new CatalogRegistration(id, copy);
            RefreshAvailableCultures();
        }

        return new Registration(this, key, id);
    }

    private bool TryAvailable(string? value, out PlayerCulture? culture)
    {
        culture = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            PlayerCulture normalized = Normalize(value);
            var available = AvailableCultures;
            culture = available.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, normalized.Name, StringComparison.OrdinalIgnoreCase));
            if (culture is null && CultureInfo.GetCultureInfo(normalized.Name).IsNeutralCulture)
                culture = available.FirstOrDefault(candidate => Neutral(candidate.Name) == normalized.Name);
            return culture is not null;
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
    }

    private string? FindTemplate(string source, string culture, string key)
    {
        lock (sync)
        {
            var domain = source.Trim().ToLowerInvariant();
            var locale = culture.ToLowerInvariant();
            if (catalogs.TryGetValue((domain, locale, true), out var embedded) && embedded.Messages.TryGetValue(key, out var translation))
                return translation;
            return catalogs.TryGetValue((domain, locale, false), out var catalog) && catalog.Messages.TryGetValue(key, out translation)
                ? translation : null;
        }
    }

    private static PlayerCulture Normalize(string culture) =>
        new(CultureInfo.GetCultureInfo(culture.Trim()).Name);

    private static string Neutral(string culture) =>
        CultureInfo.GetCultureInfo(culture).TwoLetterISOLanguageName;

    private void Unregister((string Source, string Culture, bool Embedded) key, long id)
    {
        lock (sync)
        {
            if (catalogs.TryGetValue(key, out CatalogRegistration? current) && current.Id == id)
            {
                catalogs.Remove(key);
                RefreshAvailableCultures();
            }
        }
    }

    private sealed record CatalogRegistration(long Id, IReadOnlyDictionary<string, string> Messages);

    private void RefreshAvailableCultures() => Volatile.Write(ref availableCultures, Array.AsReadOnly(
        configuredCultures.Concat(catalogs.Keys.Select(key => Normalize(key.Culture)))
            .DistinctBy(c => c.Name, StringComparer.OrdinalIgnoreCase).OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToArray()));

    private sealed class Registration(
        LocalizationService owner,
        (string Source, string Culture, bool Embedded) key,
        long id) : IDisposable
    {
        private LocalizationService? owner = owner;

        public void Dispose() => Interlocked.Exchange(ref owner, null)?.Unregister(key, id);
    }
}
