using System.Collections.Concurrent;
using NUnit.Framework;
using Vega.Contracts.Operations;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.TerminalUI;

namespace Vega.Runtime.Tests.Operations;

[TestFixture]
public sealed class WorldInspectionSamplerTests
{
    [Test]
    public async Task HiddenOrChangedViewDoesNotPublishStaleResultsOrStartConcurrentReads()
    {
        var a = new WorldInspectionTarget(new("arena"), Guid.NewGuid(), new(WorldInspectionKind.Npcs));
        var b = new WorldInspectionTarget(new("dungeon"), Guid.NewGuid(), new(WorldInspectionKind.World));
        var queued = new ConcurrentQueue<Action>();
        var started = new ConcurrentQueue<WorldInspectionTarget>();
        using var workReady = new SemaphoreSlim(0);
        using var uiReady = new SemaphoreSlim(0);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = new TaskCompletionSource<SandboxInspectionSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<SandboxInspectionSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sampler = new WorldInspectionSampler((world, generation, request, token) =>
        {
            var target = new WorldInspectionTarget(world, generation, request);
            started.Enqueue(target);
            workReady.Release();
            return new ValueTask<SandboxInspectionSnapshot?>((target == a ? first.Task : second.Task).WaitAsync(token));
        }, callback => { queued.Enqueue(callback); uiReady.Release(); }, deadline.Token);

        Assert.That(sampler.Poll(null), Is.Null);
        Assert.That(started, Is.Empty);
        Assert.That(sampler.Poll(a), Is.Null);
        await workReady.WaitAsync(deadline.Token);
        Assert.That(started.TryDequeue(out var opened), Is.True);
        Assert.That(opened, Is.EqualTo(a));
        Assert.That(sampler.Poll(b), Is.Null);
        Assert.That(started, Is.Empty);

        first.SetResult(new(a.WorldId, a.InstanceId, a.Request.Kind, Text: "Old NPCs"));
        await uiReady.WaitAsync(deadline.Token);
        Assert.That(queued.TryDequeue(out var publish), Is.True);
        publish!();
        Assert.That(sampler.Completed, Is.False);
        Assert.That(sampler.Poll(b), Is.Null);
        await workReady.WaitAsync(deadline.Token);
        Assert.That(started.TryDequeue(out opened), Is.True);
        Assert.That(opened, Is.EqualTo(b));

        var result = new SandboxInspectionSnapshot(b.WorldId, b.InstanceId, b.Request.Kind, Text: "Dungeon");
        second.SetResult(result);
        await uiReady.WaitAsync(deadline.Token);
        Assert.That(queued.TryDequeue(out publish), Is.True);
        publish!();
        Assert.That(sampler.Completed, Is.True);
        Assert.That(sampler.Poll(b), Is.EqualTo(result));
        Assert.That(sampler.Poll(null), Is.Null);
        Assert.That(sampler.Completed, Is.False);
        Assert.That(started, Is.Empty);
    }
}
