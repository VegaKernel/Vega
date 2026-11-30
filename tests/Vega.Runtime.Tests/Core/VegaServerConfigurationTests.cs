using NUnit.Framework;
using Vega.Core.Configuration;
using Vega.Core.Messaging;
using Vega.Contracts.Authorization;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class VegaServerConfigurationTests
{
    private string directory = null!;

    [SetUp]
    public void SetUp()
    {
        directory = Path.Combine(Path.GetTempPath(), "vega-config-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public void ConfiguredFormatRendersPublicChatOnceWithTheEffectiveGroup()
    {
        var settings = VegaServerConfigurationStore.Compose(Write("""{"chatFormat":"[{{{0}}}] {1}{2}{3} > {4}"}"""), [], _ => null);
        var group = new GroupSnapshot("admin", null, new HashSet<string>()) { Presentation = new("+", "!") };
        var pipeline = new ChatPipeline(group: _ => group, chatFormat: settings.ChatFormat);
        var sender = new PlayerSnapshot(new(1), "Alice", false, 100, 100, 20, 20, new(0, 0), false, 0);
        var context = new ChatMessageContext(WorldId.Primary, sender, "hello {2}", [sender, sender with { Id = new(2) }]);
        var result = pipeline.Process(context);
        Assert.That(result.RequiresCustomDelivery, Is.True);
        Assert.That(result.Deliveries[0].Content, Is.EqualTo("[{admin}] +Alice! > hello {2}"));
        Assert.That(result.Deliveries[1].Content, Is.SameAs(result.Deliveries[0].Content));
        Assert.That(result.PublicContent, Is.EqualTo(context.Content));
        Assert.That(pipeline.Process(context with { IsCommandMessage = true }).Deliveries[0].Content,
            Is.EqualTo("+Alice!: hello {2}"));
        var plain = new ChatPipeline(chatFormat: settings.ChatFormat).Process(context);
        Assert.That(plain.RequiresCustomDelivery, Is.True);
    }

    [TestCase("{5}")]
    [TestCase("{2")]
    [TestCase("{4,999999999}")]
    [TestCase("a\nb")]
    public void InvalidChatFormatIsRejectedAtStartup(string format)
    {
        string path = Write(System.Text.Json.JsonSerializer.Serialize(new { chatFormat = format }));
        Assert.Throws<InvalidDataException>(() => VegaServerConfigurationStore.Compose(path, [], _ => null));
    }

    [Test]
    public void MentionsAndReconnectHaveIndependentSwitches()
    {
        var defaults = VegaServerConfigurationStore.Compose(Write("{}"), [], _ => null);
        Assert.That(defaults.MentionsEnabled && defaults.UuidLoginEnabled, Is.True);
        Assert.That(defaults.Values["defaultCulture"].DisplayValue, Is.EqualTo("ru-RU"));
        var config = VegaServerConfigurationStore.Compose(Write("""{"mentionsEnabled": false, "uuidLoginEnabled": true}"""), [], _ => null);
        Assert.That(config.MentionsEnabled, Is.False);
        Assert.That(config.UuidLoginEnabled, Is.True);
    }

    [Test]
    public void ListenerDefaultsSurviveRestartAndPreserveOverridesAndUnrelatedSettings()
    {
        string path = Write("""{"PORT":7000,"maximumPlayers":8,"custom":{"name":"keep"},"password":"private"}""");
        var state = new VegaServerConfigurationState(path, ["-port", "7002"], _ => null);
        Assert.That(state.SaveListenerDefaults(8888, 32), Does.Contain("7002"));
        var reopened = new VegaServerConfigurationState(path, [], _ => null);
        Assert.That(reopened.Current.Values["port"].DisplayValue, Is.EqualTo("8888"));
        Assert.That(reopened.Current.Values["maxPlayers"].DisplayValue, Is.EqualTo("32"));
        string saved = File.ReadAllText(path);
        Assert.That(saved, Does.Contain("keep").And.Contain("private"));
        Assert.Throws<ArgumentOutOfRangeException>(() => state.SaveListenerDefaults(8888, 256));
        Assert.That(File.ReadAllText(path), Is.EqualTo(saved));
    }

    [Test]
    public void CommandLineOverridesEnvironmentWhichOverridesServerFile()
    {
        string path = Write(
            """
            {
              "worldPath": "file.wld",
              "port": 7000,
              "maximumPlayers": 8,
              "password": "file-secret",
              "defaultCulture": "en-US",
              "uiMode": "plain",
              "worldImageEnabled": false
            }
            """);
        var environment = new Dictionary<string, string>
        {
            ["VEGA_WORLD"] = "environment.wld",
            ["VEGA_PORT"] = "7001",
            ["VEGA_PASSWORD"] = "environment-secret",
            ["VEGA_WORLD_IMAGE"] = "on"
        };

        EffectiveVegaServerConfiguration effective = VegaServerConfigurationStore.Compose(
            path,
            ["-port", "7002", "--vega-ui=tui"],
            name => environment.GetValueOrDefault(name));

        Assert.Multiple(() =>
        {
            Assert.That(effective.Values["port"],
                Is.EqualTo(new EffectiveConfigurationValue("7002", "command-line")));
            Assert.That(effective.Values["world"].Source, Is.EqualTo("environment:VEGA_WORLD"));
            Assert.That(effective.Values["password"].DisplayValue, Is.EqualTo("<set>"));
            Assert.That(effective.Values["ui"].Source, Is.EqualTo("command-line"));
            Assert.That(effective.Values["worldImage"].DisplayValue, Is.EqualTo("on"));
            Assert.That(effective.Arguments, Does.Contain("environment.wld"));
            Assert.That(effective.Arguments.Count(argument => argument == "-port"), Is.EqualTo(1));
        });
    }

    [Test]
    public void MissingWorldLeavesInteractiveSelectionAvailable()
    {
        string path = Write("{}");

        EffectiveVegaServerConfiguration effective = VegaServerConfigurationStore.Compose(
            path,
            Array.Empty<string>(),
            _ => null);

        Assert.Multiple(() =>
        {
            Assert.That(effective.Arguments, Does.Not.Contain("-world"));
            Assert.That(effective.Values["world"].DisplayValue, Is.EqualTo("<default>"));
            Assert.That(effective.Values["worldImage"], Is.EqualTo(new EffectiveConfigurationValue("on", "Vega/default")));
            Assert.That(effective.Values["pagedTileStorage"], Is.EqualTo(new EffectiveConfigurationValue("on", "Vega/default")));
        });
    }

    [Test]
    public void PagedTileStorageCanBeEnabledInFileAndOverriddenByEnvironmentOrCommandLine()
    {
        string path = Write("""{"pagedTileStorageEnabled":true}""");
        Assert.That(VegaServerConfigurationStore.Compose(path, [], _ => null).Arguments,
            Does.Contain("--vega-paged-tiles=on"));
        var environment = new Dictionary<string, string> { ["VEGA_PAGED_TILES"] = "off" };
        Assert.That(VegaServerConfigurationStore.Compose(path, [], name => environment.GetValueOrDefault(name)).Arguments,
            Does.Contain("--vega-paged-tiles=off"));
        var effective = VegaServerConfigurationStore.Compose(path, ["--vega-paged-tiles=on"], name => environment.GetValueOrDefault(name));
        Assert.That(effective.Values["pagedTileStorage"], Is.EqualTo(new EffectiveConfigurationValue("on", "command-line")));
        Assert.That(effective.Arguments.Count(value => value.StartsWith("--vega-paged-tiles", StringComparison.Ordinal)), Is.EqualTo(1));
    }

    [TestCase("{ \"port\": 0 }")]
    [TestCase("{ \"maximumPlayers\": 999 }")]
    [TestCase("{ \"defaultCulture\": \"definitely-not-a-culture\" }")]
    public void InvalidValueReportsTheRejectedProperty(string json)
    {
        string path = Write(json);

        Assert.That(
            () => VegaServerConfigurationStore.Compose(path, Array.Empty<string>(), _ => null),
            Throws.TypeOf<InvalidDataException>());
    }

    private string Write(string json)
    {
        string path = Path.Combine(directory, "server.json");
        File.WriteAllText(path, json);
        return path;
    }
}
