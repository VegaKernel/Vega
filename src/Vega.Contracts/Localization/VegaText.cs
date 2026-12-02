using System.Globalization;
using System.Runtime.CompilerServices;
using Vega.Contracts.Players;

namespace Vega.Contracts.Localization;

/// <summary>Localizes Vega-owned text in the current server or player operation. Plugin catalogs are independent.</summary>
public static class VegaText
{
    public const string Domain = "vega.text";
    private static readonly AsyncLocal<Scope?> current = new();

    public static IDisposable Use(ILocalizationService service, PlayerCulture server, PlayerCulture? recipient = null)
    {
        var scope = new Scope(current.Value, service, server, recipient ?? server);
        current.Value = scope;
        return scope;
    }

    public static PlayerCulture? CurrentCulture => current.Value?.Recipient;

    /// <summary>Change only the presentation language on this execution context.</summary>
    public static IDisposable? UseDisplayLanguage(string? name) => current.Value is { } scope
        ? Use(scope.Service, scope.Server, name is null ? scope.Server : new PlayerCulture(name)) : null;

    public static string FormatError(string code) => current.Value is { } scope
        ? scope.Service.FormatError(code, scope.Recipient) : code;

    public static string GetText(string source) => Template(source, server: false);
    public static string ServerText(string source) => Template(source, server: true);

    [OverloadResolutionPriority(1)]
    public static string GetText(FormattableString source) => Render(source, server: false);

    [OverloadResolutionPriority(1)]
    public static string ServerText(FormattableString source) => Render(source, server: true);

    public static string ForPlayer(PlayerId player, string source) => current.Value is { } scope
        ? scope.Service.GetTemplate(Domain, source, PlayerLanguage(scope, player)) ?? source : source;

    [OverloadResolutionPriority(1)]
    public static string ForPlayer(PlayerId player, FormattableString source) => current.Value is { } scope
        ? Render(source, scope, PlayerLanguage(scope, player)) : source.ToString(CultureInfo.CurrentCulture);

    private static PlayerCulture PlayerLanguage(Scope scope, PlayerId player) =>
        scope.Service is IPlayerCultureService cultures ? cultures.Resolve($"player:{player.Slot}") : scope.Recipient;

    private static string Render(FormattableString source, bool server) =>
        current.Value is { } scope ? Render(source, scope, server ? scope.Server : scope.Recipient) : source.ToString(CultureInfo.CurrentCulture);

    private static string Render(FormattableString source, Scope scope, PlayerCulture culture)
    {
        if (IsEnglish(culture)) return source.ToString(CultureInfo.GetCultureInfo(culture.Name));
        var template = scope.Service.GetTemplate(Domain, source.Format, culture) ?? source.Format;
        return string.Format(CultureInfo.GetCultureInfo(culture.Name), template, source.GetArguments());
    }

    private static string Template(string source, bool server)
    {
        if (current.Value is not { } scope) return source;
        var culture = server ? scope.Server : scope.Recipient;
        return IsEnglish(culture) ? source : scope.Service.GetTemplate(Domain, source, culture) ?? source;
    }

    private static bool IsEnglish(PlayerCulture culture) =>
        culture.Name == "en" || culture.Name.StartsWith("en-", StringComparison.OrdinalIgnoreCase);

    private sealed record Scope(Scope? Parent, ILocalizationService Service, PlayerCulture Server, PlayerCulture Recipient) : IDisposable
    {
        public void Dispose() => current.Value = Parent;
    }
}
