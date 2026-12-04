using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Vega.Contracts.Localization;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Core.Localization;
using Vega.Modules.Administration;
using Vega.Runtime;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class BuiltInLocalizationTests
{
    [Test]
    public void UsageCatalogsPreserveDetailedCommandHints()
    {
        Dictionary<string, IReadOnlyDictionary<string, string>> catalogs = [];
        EmbeddedMessageCatalogs.Load(typeof(RuntimeHost).Assembly, catalogs.Add, "i18n/vega.errors/");
        foreach (var (culture, messages) in catalogs)
        {
            Assert.That(string.Format(messages["worldevent.valid_events"], "meteor, rain"), Does.Contain("meteor, rain"), culture);
            Assert.That(string.Format(messages["item.usage"], "/item <name>"), Does.Contain("/item <name>"), culture);
            Assert.That(messages["command.time.usage"], Does.Contain("day|noon|night|midnight|HH:mm"), culture);
            Assert.That(messages["command.help.description.worldevent"], Is.Not.Empty, culture);
            Assert.That(messages["ssc.native_authority_required"], Does.Not.Contain("primary-character-persistence.json"), culture);
        }
    }

    [Test]
    public void EveryBuiltInCatalogHasTheSameKeysAndCompositeFieldsInEveryLanguage()
    {
        (Assembly Assembly, string Domain)[] domains =
        [
            (typeof(RuntimeHost).Assembly, "vega"),
            (typeof(RuntimeHost).Assembly, VegaText.Domain),
            (typeof(RuntimeHost).Assembly, "vega.errors"),
            (typeof(PlatformCommand).Assembly, "vega.platform"),
            (typeof(UserInfoCommand).Assembly, "vega.userinfo"),
            (typeof(LocalizationService).Assembly, "vega.playtime")
        ];
        foreach (var (assembly, domain) in domains)
        {
            Dictionary<string, IReadOnlyDictionary<string, string>> catalogs = [];
            EmbeddedMessageCatalogs.Load(assembly, catalogs.Add, $"i18n/{domain}/");
            var reference = catalogs["ru-RU"];
            string[] cultures = domain == "vega.errors"
                ? ["en-US", "ru-RU", "de-DE", "es-ES", "fr-FR"]
                : ["ru-RU", "de-DE", "es-ES", "fr-FR"];
            foreach (var culture in cultures)
            {
                var translations = catalogs[culture];
                Assert.That(translations.Keys, Is.EquivalentTo(reference.Keys), $"{domain}/{culture}");
                foreach (var (id, value) in translations)
                {
                    string template = domain == VegaText.Domain ? id : reference[id];
                    var expected = Fields(template);
                    var actual = Fields(value);
                    if (!expected.SequenceEqual(actual))
                        Assert.Fail($"{domain}/{culture}/{id}: {template} -> {value}");
                    if (expected.Length > 0) _ = System.Text.CompositeFormat.Parse(value);
                }
            }
        }
    }

    private static string[] Fields(string value) =>
        Regex.Matches(value, @"(?<!\{)\{\d+(?:,-?\d+)?(?::[^}]+)?\}(?!\})")
            .Select(m => m.Value).Order(StringComparer.Ordinal).ToArray();

    [Test]
    public async Task ChatRecipientsAndOperatorKeepIndependentLanguages()
    {
        var service = new LocalizationService("de-DE");
        using var resources = new RuntimeResourceScope();
        RuntimeCompositionSupport.RegisterBuiltInCatalogs(service, resources);
        Assert.That(service.TrySetSession("player:4", "es", out var spanish), Is.True);
        Assert.That(service.TrySetSession("player:2", "fr", out var french), Is.True);
        using var language = VegaText.Use(service, service.ServerCulture, french);
        await Task.Yield();
        Assert.Multiple(() =>
        {
            Assert.That(VegaText.GetText("Apply port now"), Is.EqualTo("Changer le port"));
            Assert.That(VegaText.ServerText("Apply port now"), Is.EqualTo("Port jetzt ändern"));
            Assert.That(VegaText.ForPlayer(new PlayerId(4), "Apply port now"), Is.EqualTo("Cambiar puerto"));
            var format = "/{0} | syntax: /{1} | aliases: {2} | permissions: {3}";
            var help = MessageDescriptor.Info("command.help.command", "region", "region set", "r", "vega.regions")
                .WithDefaultText(format);
            Assert.That(service.Format(help, spanish!), Is.EqualTo("/region | sintaxis: /region set | alias: r | permisos: vega.regions"));
            Assert.That(service.Format(help.WithSource("another.plugin"), spanish!), Does.Contain("syntax:"));
        });
        using (VegaText.UseDisplayLanguage("es-ES"))
        {
            Assert.That(VegaText.GetText("Apply port now"), Is.EqualTo("Cambiar puerto"));
            Assert.That(VegaText.ForPlayer(new PlayerId(2), "Apply port now"), Is.EqualTo("Changer le port"));
            Assert.That(VegaText.ServerText("Apply port now"), Is.EqualTo("Port jetzt ändern"));
        }
        Assert.That(VegaText.GetText("Apply port now"), Is.EqualTo("Changer le port"));
    }
}
