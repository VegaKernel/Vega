using NUnit.Framework;
using Vega.Contracts.Operations;

namespace Vega.Runtime.Tests.Operations;

[TestFixture]
public sealed class ServerConsoleTitleTests
{
    [Test]
    public void FollowsOnlineLimitAndLivePortWithoutRewritingTheSameTitle()
    {
        (string?, int, int, int) last = default;
        var state = new ServerRuntimeStateSnapshot("Test", 235, 1001, true, 60, DateTimeOffset.UtcNow);
        Assert.That(ServerConsoleTitle.NextTitle(state with { IsWorldReady = false }, 0, ref last), Is.Null);
        Assert.That(ServerConsoleTitle.NextTitle(state with { ListenerPort = 0 }, 0, ref last), Is.Null);
        Assert.That(ServerConsoleTitle.NextTitle(state, 0, ref last), Is.EqualTo("Vega | Test | 0/235 | Port 1001"));
        Assert.That(ServerConsoleTitle.NextTitle(state with { TicksPerSecond = 43 }, 0, ref last), Is.Null);
        Assert.That(ServerConsoleTitle.NextTitle(state, 1, ref last), Is.EqualTo("Vega | Test | 1/235 | Port 1001"));
        state = state with { ListenerPort = 1002 };
        Assert.That(ServerConsoleTitle.NextTitle(state, 1, ref last), Is.EqualTo("Vega | Test | 1/235 | Port 1002"));
        state = state with { MaximumPlayers = 255 };
        Assert.That(ServerConsoleTitle.NextTitle(state, 1, ref last), Is.EqualTo("Vega | Test | 1/255 | Port 1002"));
        Assert.That(ServerConsoleTitle.NextTitle(state, 0, ref last), Is.EqualTo("Vega | Test | 0/255 | Port 1002"));
        state = state with { WorldName = "Карта" };
        Assert.That(ServerConsoleTitle.NextTitle(state, 0, ref last), Is.EqualTo("Vega | Карта | 0/255 | Port 1002"));
        Assert.That(ServerConsoleTitle.NextTitle(state, 0, ref last, "Build"), Is.EqualTo("Vega | Build | 0/255 | Port 1002"));
        Assert.That(ServerConsoleTitle.NextTitle(state with { WorldName = "Other" }, 0, ref last, "Build"), Is.Null);
        Assert.That(ServerConsoleTitle.NextTitle(state with { WorldName = "\u001b]2;unsafe\a" }, 0, ref last),
            Is.EqualTo("Vega | 0/255 | Port 1002"));
    }
}
