using NUnit.Framework;
using Vega.PluginSdk;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class ChatTextTests
{
    [TestCase("[c/FF0000:one [c/00FF00:two] three]", "one two three")]
    [TestCase("[VIP] [c/ff0000:Hello [VIP]]", "[VIP] Hello [VIP]")]
    [TestCase("[c/FF00FF:[i/s5:8] World [g:1]]", " World ")]
    [TestCase("[unknown:hello] [c/FF0000:unfinished", "[unknown:hello] [c/FF0000:unfinished")]
    [TestCase(@"\[c/FF0000:literal\]", @"\[c/FF0000:literal\]")]
    public void StripPreservesTextAndOrdinaryBrackets(string input, string expected) =>
        Assert.That(ChatText.StripTags(input), Is.EqualTo(expected));

    [Test]
    public void IconsCanBeRetainedAndDeepNestingDoesNotRecurse()
    {
        Assert.That(ChatText.StripTags("[c/FFFFFF:Look [i/s5:8] [g:1]]", preserveItemIcons: true), Is.EqualTo("Look [i/s5:8] "));
        Assert.That(ChatText.StripTags("[g:1]", preserveGlyphIcons: true), Is.EqualTo("[g:1]"));
        string deep = string.Concat(Enumerable.Repeat("[c/FFFFFF:", 10000)) + "text" + new string(']', 10000);
        Assert.That(ChatText.StripTags(deep), Is.EqualTo("text"));
    }
}
