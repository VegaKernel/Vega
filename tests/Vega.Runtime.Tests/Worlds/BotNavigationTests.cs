using Microsoft.Xna.Framework;
using NUnit.Framework;
using Vega.Terraria.Players;

namespace Vega.Runtime.Tests.Worlds;

public sealed class BotNavigationTests
{
    private static bool Intersects(Vector2 p, int w, int h, int left, int top, int right, int bottom) =>
        p.X < right && p.X + w > left && p.Y < bottom && p.Y + h > top;

    [Test]
    public void FlatGroundUsesWalkingAndArrivalClearsControls()
    {
        var nav = new BotNavigation();
        bool Floor(Vector2 p, int w, int h, bool _) => Intersects(p, w, h, -200, 42, 400, 100);
        var step = nav.Step(Vector2.Zero, Vector2.Zero, 20, 42, new(100, 21), 12, true, 0, Floor);
        Assert.That(step, Is.EqualTo(new BotSteering(false, true, false)));
        var braking = nav.Step(new(85, 0), new(3, 0), 20, 42, new(100, 21), 12, true, 15, Floor);
        Assert.That(braking, Is.EqualTo(new BotSteering(false, false, false)), "Arrival waits for native deceleration.");
        var arrived = nav.Step(new(90, 0), Vector2.Zero, 20, 42, new(100, 21), 12, true, 20, Floor);
        Assert.That(arrived, Is.EqualTo(new BotSteering(false, false, false, Reached: true)));
    }

    [Test]
    public void LowObstacleTriggersAJumpAndReleasesOnLanding()
    {
        var nav = new BotNavigation();
        bool Terrain(Vector2 p, int w, int h, bool _) => Intersects(p, w, h, -200, 42, 400, 100) ||
            Intersects(p, w, h, 26, 26, 42, 42);
        Assert.That(nav.Step(Vector2.Zero, Vector2.Zero, 20, 42, new(130, 21), 12, true, 1, Terrain).Jump, Is.True);
        Assert.That(nav.Step(new(2, -8), new(2, -5), 20, 42, new(130, 21), 12, false, 2, Terrain).Jump, Is.True);
        var landed = nav.Step(new(56, 0), Vector2.Zero, 20, 42, new(130, 21), 12, false, 30, Terrain);
        Assert.That(landed.Jump, Is.False);
        Assert.That(landed.Right, Is.True);
    }

    [Test]
    public void DeepGapIsNotEnteredAndTerrainChangeAllowsBoundedRetry()
    {
        var nav = new BotNavigation();
        bool bridge = false;
        bool Terrain(Vector2 p, int w, int h, bool _) => Intersects(p, w, h, -200, 42, bridge ? 400 : 20, 100) ||
            Intersects(p, w, h, 140, 42, 400, 100);
        var pos = new Vector2(5, 0);
        Assert.That(nav.Step(pos, Vector2.Zero, 20, 42, new(180, 21), 12, true, 1, Terrain).Blocked, Is.True);
        bridge = true;
        Assert.That(nav.Step(pos, Vector2.Zero, 20, 42, new(180, 21), 12, true, 30, Terrain).Blocked, Is.True);
        Assert.That(nav.Step(pos, Vector2.Zero, 20, 42, new(180, 21), 12, true, 61, Terrain),
            Is.EqualTo(new BotSteering(false, true, false)));
    }

    [Test]
    public void NoProgressStopsInsteadOfHoldingMovementForever()
    {
        var nav = new BotNavigation();
        bool Floor(Vector2 p, int w, int h, bool _) => Intersects(p, w, h, -200, 42, 400, 100);
        Assert.That(nav.Step(Vector2.Zero, Vector2.Zero, 20, 42, new(180, 21), 12, true, 0, Floor).Right, Is.True);
        Assert.That(nav.Step(Vector2.Zero, Vector2.Zero, 20, 42, new(180, 21), 12, true, 180, Floor).Blocked, Is.True);
    }
    [Test]
    public void NativeWingFuelAllowsAscentButNotThroughCeiling()
    {
        var nav = new BotNavigation();
        bool ceiling = false;
        bool Terrain(Vector2 p, int w, int h, bool _) => ceiling && Intersects(p, w, h, -50, -20, 50, 0);
        Assert.That(nav.Step(Vector2.Zero, new(0, -2), 20, 42, new(10, -100), 12, false, 0, Terrain, 30).Jump, Is.True);
        ceiling = true;
        Assert.That(nav.Step(Vector2.Zero, new(0, -2), 20, 42, new(10, -100), 12, false, 1, Terrain, 30).Jump, Is.False);
        ceiling = false;
        Assert.That(nav.Step(Vector2.Zero, new(0, -2), 20, 42, new(10, -100), 12, false, 2, Terrain, 0).Jump, Is.False);
    }

    [Test]
    public void BoundedRouteFindsSupportedStairsAndRejectsVoid()
    {
        bool Stairs(Vector2 p, int w, int h, bool _) =>
            Intersects(p, w, h, -100, 42, 48, 100) ||
            Intersects(p, w, h, 48, 26, 96, 100) ||
            Intersects(p, w, h, 96, 10, 160, 100);
        var route = BotRoutePlanner.Find(Vector2.Zero, 20, 42, new(130, -11), Stairs);
        Assert.That(route, Is.Not.Empty);
        Assert.That(Vector2.DistanceSquared(route[^1], new(130, -11)), Is.LessThan(32 * 32));
        bool Void(Vector2 p, int w, int h, bool _) => Intersects(p, w, h, -20, 42, 20, 100);
        Assert.That(BotRoutePlanner.Find(Vector2.Zero, 20, 42, new(200, 21), Void), Is.Empty);
    }
    [Test]
    public void RecallNeedsMeaningfulProgressTowardGoal()
    {
        Assert.That(BotRecall.ImprovesRoute(new(1000, 0), new(100, 0), Vector2.Zero), Is.True);
        Assert.That(BotRecall.ImprovesRoute(new(1000, 0), new(900, 0), Vector2.Zero), Is.False);
        Assert.That(BotRecall.ImprovesRoute(new(100, 0), new(1000, 0), Vector2.Zero), Is.False);
    }
    [Test]
    public void RouteSearchHasAHardCollisionBudget()
    {
        int calls = 0;
        bool Floor(Vector2 p, int w, int h, bool _)
        {
            calls++;
            return Intersects(p, w, h, -10000, 42, 10000, 100);
        }
        _ = BotRoutePlanner.Find(Vector2.Zero, 20, 42, new(10000, 21), Floor);
        Assert.That(calls, Is.LessThanOrEqualTo(1024));
    }
    [Test]
    public void AirborneBotWithoutFlightBrakesBeforeUnsupportedLanding()
    {
        var nav = new BotNavigation();
        bool NoLanding(Vector2 p, int w, int h, bool _) => false;
        var step = nav.Step(Vector2.Zero, new(3, 2), 20, 42, new(180, 21), 12, true, 1, NoLanding);
        Assert.That(step.Left, Is.True);
        Assert.That(step.Right, Is.False);
        Assert.That(step.Jump, Is.False);
    }
    [Test]
    public void LongRouteSearchAdvancesAcrossTicksWithoutScanningTheWorldAtOnce()
    {
        int checks = 0;
        bool Corridor(Vector2 p, int w, int h, bool _)
        {
            checks++;
            return Intersects(p, w, h, -100, 42, 3000, 100);
        }
        var search = new BotLongRouteSearch(Vector2.Zero, 20, 42, new(1610, 21), Corridor);
        int slices = 0;
        bool complete;
        do
        {
            checks = 0;
            complete = search.Advance();
            Assert.That(checks, Is.LessThanOrEqualTo(512));
        } while (!complete && ++slices < 200);
        Assert.That(complete, Is.True);
        Assert.That(slices, Is.GreaterThan(0), "Long searches must be spread over native ticks.");
        var path = search.Path();
        Assert.That(path, Is.Not.Empty);
        Assert.That(path[^1].X, Is.GreaterThan(1500));
    }
}
