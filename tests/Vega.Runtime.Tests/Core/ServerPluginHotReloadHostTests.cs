using NUnit.Framework;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Collections.Concurrent;
using System.Text;
using Vega.Contracts.Commands;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Core.Commands;
using Vega.Core.Modules;
using Vega.Core.Scenes;
using Vega.Contracts.Worlds;
using Vega.Contracts.Threading;
using Vega.PluginSdk;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class ServerPluginHotReloadHostTests
{
    private string directory = null!;

    [SetUp]
    public void SetUp()
    {
        directory = Path.Combine(Path.GetTempPath(), "vega-plugin-tests", Guid.NewGuid().ToString("N"));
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
    public async Task PluginOwnedFakeProvidersAndVisibilityAreDetachedOnRealReload()
    {
        var scenes = new SceneRuntime();
        var visibility = new SceneVisibilityRuntime();
        var nativeWorld = new VegaPluginRuntimeServices(WorldId.Primary, null, null, null, null, scenes, null, visibility);
        string pluginPath = FindTestPlugin();
        File.Copy(pluginPath, Path.Combine(directory, Path.GetFileName(pluginPath)));
        using var host = new ServerPluginHotReloadHost(directory, new ServerPluginHotReloadOptions(true, 100, 5000),
            new ServerPluginHostServices(new CommandDispatcher([]), new RecordingLogger()) { NativeWorld = nativeWorld });
        host.Start();
        var originalScene = scenes.SnapshotScenes().Single();
        var original = originalScene.Id;
        var originalOverlay = originalScene.Overlays.Single();
        var originalChest = originalOverlay.VirtualChests.Single().Id;
        var originalSign = originalOverlay.VirtualSigns.Single().Id;
        var opened = new PlayerSessionOpened(PlayerSessionId.New(), new(1), "viewer", DateTimeOffset.UtcNow);
        scenes.OpenSession(WorldId.Primary, opened);
        var player = new PlayerSnapshot(opened.PlayerId, opened.PlayerName, false, 100, 100, 20, 20, new(160, 160), false, 0)
            { WorldId = WorldId.Primary, SessionId = opened.SessionId };
        Assert.That(scenes.TryRequestVirtualChestOpen(player, 10, 10), Is.True);
        Assert.That(scenes.TryRequestVirtualSignRead(player, 12, 10), Is.True);
        Assert.That(visibility.SnapshotLayers(), Has.Count.EqualTo(1));
        var reload = await host.ReloadAsync("Vega.Test.HotPlugin");
        Assert.That(reload.Succeeded, Is.True, reload.Message);
        Assert.That(reload.RestartRequired, Is.False);
        Assert.That(scenes.SnapshotScenes().Single().Id, Is.Not.EqualTo(original));
        Assert.That(scenes.TryTakeVirtualChestOpen(original, originalOverlay.Id, originalChest, out _), Is.False);
        Assert.That(scenes.TryTakeVirtualSignRead(original, originalOverlay.Id, originalSign, out _), Is.False);
        Assert.That(scenes.TryResolveVirtualSign(WorldId.Primary, SceneSessionObserver.From(opened), 12, 10, out var replacementSign), Is.True);
        Assert.That(replacementSign!.Value.Definition.Id, Is.Not.EqualTo(originalSign));
        Assert.That(scenes.TryResolveVirtualChest(WorldId.Primary, SceneSessionObserver.From(opened), 10, 10, out var replacement), Is.True);
        Assert.That(replacement!.Value.Definition.Id, Is.Not.EqualTo(originalChest));
        Assert.That(visibility.SnapshotLayers(), Has.Count.EqualTo(1));
        var unload = await host.UnloadAsync("Vega.Test.HotPlugin");
        Assert.That(unload.Succeeded, Is.True, unload.Message);
        Assert.That(unload.RestartRequired, Is.False);
        Assert.That(File.ReadAllText(Path.Combine(directory, ".data", "Vega.Test.HotPlugin", "stop-state.json")), Is.EqualTo("\"stopped\""));
        Assert.That(scenes.SnapshotScenes(), Is.Empty);
        Assert.That(visibility.SnapshotLayers(), Is.Empty);
    }

    [Test]
    public async Task LoadsCommandAndRemovesItBeforeCollectibleContextIsReleased()
    {
        string pluginPath = FindTestPlugin();
        File.Copy(pluginPath, Path.Combine(directory, Path.GetFileName(pluginPath)));
        var dispatcher = new CommandDispatcher([]);
        var logger = new RecordingLogger();
        var routes = new PluginRestRegistry();
        using var host = new ServerPluginHotReloadHost(
            directory,
            new ServerPluginHotReloadOptions(true, 100, 5000),
            new ServerPluginHostServices(dispatcher, logger) { Extensions = new(Rest: routes) });

        host.Start();

        Assert.Multiple(() =>
        {
            Assert.That(host.HotReloadEnabled, Is.True);
            Assert.That(dispatcher.CanDispatch("hotprobe"), Is.True);
            Assert.That(host.SnapshotModules().Single().State, Is.EqualTo(ModuleLoadState.Loaded));
        });
        Assert.That((await dispatcher.DispatchAsync(new CommandInvocation("hotservice", [], new Principal(), new Output()))).Status,
            Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await routes.DispatchAsync("Vega.Test.HotPlugin", "probe", PluginRestMethod.Query, [])).Status, Is.EqualTo(PluginRestStatus.Success));

        var reloaded = await host.ReloadAsync("Vega.Test.HotPlugin");
        Assert.Multiple(() =>
        {
            Assert.That(reloaded.Succeeded, Is.True, reloaded.Message);
            Assert.That(reloaded.RestartRequired, Is.False);
            Assert.That(dispatcher.CanDispatch("hotprobe"), Is.True);
            Assert.That(host.SnapshotModules().Single().State, Is.EqualTo(ModuleLoadState.Loaded));
        });
        Assert.That((await dispatcher.DispatchAsync(new CommandInvocation("hotservice", [], new Principal(), new Output()))).Status,
            Is.EqualTo(CommandExecutionStatus.Success));
        Assert.That((await routes.DispatchAsync("Vega.Test.HotPlugin", "probe", PluginRestMethod.Query, [])).Status, Is.EqualTo(PluginRestStatus.Success));

        var result = await host.UnloadAsync("Vega.Test.HotPlugin");
        Assert.That((await routes.DispatchAsync("Vega.Test.HotPlugin", "probe", PluginRestMethod.Query, [])).Status, Is.EqualTo(PluginRestStatus.NotFound));

        Assert.Multiple(() =>
        {
            Assert.That(result.Succeeded, Is.True, result.Message);
            Assert.That(result.RestartRequired, Is.False);
            Assert.That(dispatcher.CanDispatch("hotprobe"), Is.False);
            Assert.That(dispatcher.CanDispatch("hotservice"), Is.False);
            Assert.That(host.SnapshotModules().Single().State, Is.EqualTo(ModuleLoadState.Disabled));
        });
    }

    [Test]
    public async Task RepeatedFaultsQuarantineOnlyTheOffenderAndRetireItsCollectibleContext()
    {
        string pluginPath = FindTestPlugin();
        File.Copy(pluginPath, Path.Combine(directory, Path.GetFileName(pluginPath)));
        var dispatcher = new CommandDispatcher([new HealthyCommand()]);
        using var host = new ServerPluginHotReloadHost(directory,
            new ServerPluginHotReloadOptions(true, 100, 5000) { FaultThreshold = 2 },
            new ServerPluginHostServices(dispatcher, new RecordingLogger()));
        host.Start();
        for (int index = 0; index < 2; index++)
        {
            var result = await dispatcher.DispatchAsync(new CommandInvocation("hotfault", [], new Principal(), new Output()));
            Assert.That(result.ErrorCode, Is.EqualTo("plugin.callback_failed"));
        }
        Assert.That((await dispatcher.DispatchAsync(new CommandInvocation("healthy", [], new Principal(), new Output()))).Status,
            Is.EqualTo(CommandExecutionStatus.Success));
        await WaitUntilAsync(() => host.SnapshotModules().Single().State == ModuleLoadState.Disabled);
        var snapshot = host.SnapshotModules().Single();
        Assert.Multiple(() =>
        {
            Assert.That(dispatcher.CanDispatch("hotfault"), Is.False);
            Assert.That(dispatcher.CanDispatch("hotprobe"), Is.False);
            Assert.That(dispatcher.CanDispatch("healthy"), Is.True);
            Assert.That(snapshot.FaultCount, Is.EqualTo(2));
            Assert.That(snapshot.LastFaultOperation, Does.Contain("hotfault"));
            Assert.That(snapshot.LastFaultSummary, Does.Contain("Test-only"));
            Assert.That(host.Read().IsRestartRequired, Is.False);
        });
    }

    [Test]
    public async Task IndependentPluginFaultSoakReclaimsEveryGeneration()
    {
        string? configured = Environment.GetEnvironmentVariable("VEGA_HOT_RELOAD_SOAK_CYCLES");
        int cycles = configured is null ? 32 : int.Parse(configured);
        Assert.That(cycles, Is.InRange(2, 10000));

        // Unique assembly paths let this fixture identify its own collectible contexts in a shared test process.
        string faultyAssembly = $"FaultSoak-{Guid.NewGuid():N}";
        string healthyAssembly = $"HealthySoak-{Guid.NewGuid():N}";
        File.Copy(FindTestPlugin(), Path.Combine(directory, faultyAssembly + ".dll"));
        File.Copy(FindTestPlugin("Vega.HotReload.HealthyTestPlugin"), Path.Combine(directory, healthyAssembly + ".dll"));
        foreach (string name in new[] { "Vega.Test.HotPlugin", "Vega.Test.HealthyPlugin" })
        {
            string data = Path.Combine(directory, ".data", name);
            Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(data, "soak-mode"), "1");
        }

        var dispatcher = new CommandDispatcher([]);
        var lifecycle = new LifecycleProbe();
        var gameThread = new ScheduledProbe();
        var log = new SoakLogger();
        using var host = new ServerPluginHotReloadHost(directory,
            new ServerPluginHotReloadOptions(true, 100, 5000) { FaultThreshold = 5 },
            new ServerPluginHostServices(dispatcher, log) { Players = new(Lifecycle: lifecycle, GameThread: gameThread) });
        host.Start();
        var healthyContext = ObserveContext(healthyAssembly);
        var watch = Stopwatch.StartNew();
        int faults = 0, quarantines = 0, reconnects = 0;
        var reloadMilliseconds = new List<double>();
        for (int cycle = 1; cycle <= cycles; cycle++)
        {
            const string name = "Vega.Test.HotPlugin";
            if (!dispatcher.CanDispatch("hotprobe"))
                Assert.That((await host.ReloadAsync(name)).Succeeded, Is.True);
            var oldContext = ObserveContext(faultyAssembly);
            Assert.That(lifecycle.Subscribers, Is.EqualTo((2, 2)));
            lifecycle.Reconnect();
            reconnects++;
            int previousTicks = gameThread.Count("faulty-periodic");
            await WaitUntilAsync(() => gameThread.Count("faulty-periodic") > previousTicks &&
                log.Count("soak I/O started") == cycle && log.Count("soak thread started") == cycle);
            Action retiredCallback = gameThread.TakeHeld();

            bool quarantine = cycle % 2 != 0;
            for (int fault = 0; fault < (quarantine ? 5 : 1); fault++)
            {
                Assert.That((await Dispatch(dispatcher, "hotfault")).ErrorCode, Is.EqualTo("plugin.callback_failed"));
                Assert.That((await Dispatch(dispatcher, "healthyprobe")).Status, Is.EqualTo(CommandExecutionStatus.Success));
                faults++;
            }

            if (quarantine)
            {
                await WaitUntilAsync(() => host.SnapshotModules().Single(m => m.Name == name).State == ModuleLoadState.Disabled);
                quarantines++;
                Assert.That(dispatcher.CanDispatch("hotfault"), Is.False);
                Assert.That(host.SnapshotModules().Single(m => m.Name == name).FaultCount, Is.EqualTo(5));
                Assert.That(lifecycle.Subscribers, Is.EqualTo((1, 1)));
                int retiredTicks = gameThread.Count("faulty-periodic");
                int healthyTicks = gameThread.Count("healthy-periodic");
                lifecycle.Reconnect();
                reconnects++;
                await WaitUntilAsync(() => gameThread.Count("healthy-periodic") > healthyTicks);
                Assert.That(gameThread.Count("faulty-periodic"), Is.EqualTo(retiredTicks));
            }
            else if (cycle < cycles)
            {
                long startedAt = Stopwatch.GetTimestamp();
                var replacement = await host.ReloadAsync(name);
                reloadMilliseconds.Add(Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
                Assert.That(replacement.Succeeded, Is.True, replacement.Message);
            }
            else Assert.That((await host.UnloadAsync(name)).Succeeded, Is.True);

            // Retaining and invoking a queued host delegate after unload must neither pin the ALC nor run vendor code.
            retiredCallback();
            Assert.Multiple(() =>
            {
                Assert.That(oldContext.IsAlive, Is.False, $"Unreclaimed generation {cycle}.");
                Assert.That(healthyContext.IsAlive, Is.True);
                Assert.That(log.Count("stale callback ran") + log.Count("canceled result applied"), Is.Zero);
                Assert.That(log.Count("soak I/O stopped"), Is.EqualTo(cycle));
                Assert.That(log.Count("soak thread exited"), Is.EqualTo(cycle));
                Assert.That(gameThread.Count("faulty-joined"), Is.EqualTo(cycle));
                Assert.That(gameThread.Count("faulty-left"), Is.EqualTo(cycle));
                Assert.That(gameThread.Count("healthy-joined"), Is.EqualTo(reconnects));
                Assert.That(gameThread.Count("healthy-left"), Is.EqualTo(reconnects));
                Assert.That(host.Read().IsRestartRequired, Is.False);
            });
        }
        Assert.That((await host.UnloadAsync("Vega.Test.HealthyPlugin")).Succeeded, Is.True);
        Assert.That(healthyContext.IsAlive, Is.False);
        Assert.That(lifecycle.Subscribers, Is.EqualTo((0, 0)));
        Assert.That(dispatcher.CanDispatch("healthyprobe") || dispatcher.CanDispatch("hotprobe"), Is.False);
        TestContext.Progress.WriteLine($"Plugin soak completed {cycles} generations, {quarantines} quarantines, " +
            $"{faults} faults and healthy replies, {reconnects} session reconnects, {cycles} joined threads and canceled workers, " +
            $"{cycles + 1} reclaimed ALCs in {watch.Elapsed.TotalSeconds:F2}s.");
        if (reloadMilliseconds.Count > 0)
        {
            reloadMilliseconds.Sort();
            double median = reloadMilliseconds[(reloadMilliseconds.Count - 1) / 2];
            double p95 = reloadMilliseconds[(int)Math.Ceiling(reloadMilliseconds.Count * .95) - 1];
            TestContext.Progress.WriteLine($"{reloadMilliseconds.Count} live replacements: median {median:F2}ms, p95 {p95:F2}ms.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ObserveContext(string assembly) =>
        new(AssemblyLoadContext.All.Single(context => context.IsCollectible && context.Name == "Vega.ServerPlugin:" + assembly));

    [Test, NonParallelizable]
    public async Task PinnedPluginBacksOffCollectionsAndCannotBeReplaced()
    {
        string assembly = $"Pinned-{Guid.NewGuid():N}";
        File.Copy(FindTestPlugin(), Path.Combine(directory, assembly + ".dll"));
        var dispatcher = new CommandDispatcher([]);
        using var host = new ServerPluginHotReloadHost(directory, new(true, 100, 500),
            new ServerPluginHostServices(dispatcher, new RecordingLogger()));
        host.Start();
        object pinned = ObserveContext(assembly).Target!;
        int before = GC.CollectionCount(GC.MaxGeneration);
        var result = await host.UnloadAsync("Vega.Test.HotPlugin").AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        int collections = GC.CollectionCount(GC.MaxGeneration) - before;
        GC.KeepAlive(pinned);

        Assert.That(result.RestartRequired, Is.True);
        Assert.That(dispatcher.CanDispatch("hotprobe"), Is.False);
        Assert.That((await host.ReloadAsync(assembly + ".dll")).Succeeded, Is.False);
        // Up to seven requests in 500 ms, with headroom for unrelated collections.
        Assert.That(collections, Is.LessThanOrEqualTo(10));
    }

    private sealed class SoakLogger : IOperationsLogger
    {
        private readonly ConcurrentDictionary<string, int> events = new();
        public int Count(string message) => events.GetValueOrDefault(message);
        public void Log(OperationsLogLevel level, string source, string text, Exception? exception = null, string? correlationId = null)
        {
            if (source == "plugin:Vega.Test.HotPlugin") events.AddOrUpdate(text, 1, static (_, count) => count + 1);
        }
    }

    [Test]
    public async Task PluginDefinedStopErrorPreservesDiagnosticsWithoutPinningItsAssembly()
    {
        string assembly = $"FaultedStop-{Guid.NewGuid():N}";
        File.Copy(FindTestPlugin(), Path.Combine(directory, assembly + ".dll"));
        string data = Path.Combine(directory, ".data", "Vega.Test.HotPlugin");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "hold-stop-throw"), "1");
        using var host = new ServerPluginHotReloadHost(directory, new ServerPluginHotReloadOptions(true, 100, 1000),
            new ServerPluginHostServices(new CommandDispatcher([]), new RecordingLogger()));
        host.Start();
        WeakReference context = ObserveContext(assembly);
        var result = await host.UnloadAsync("Vega.Test.HotPlugin");
        Assert.Multiple(() =>
        {
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.RestartRequired, Is.True);
            Assert.That(result.Message, Does.Contain("Test plugin stop failed."));
            Assert.That(context.IsAlive, Is.False);
            Assert.That(host.SnapshotModules().Single().State, Is.EqualTo(ModuleLoadState.Degraded));
        });
    }

    [Test]
    public async Task ClosedHostRejectsManualPluginOperations()
    {
        string file = Path.GetFileName(FindTestPlugin());
        File.Copy(FindTestPlugin(), Path.Combine(directory, file));
        var dispatcher = new CommandDispatcher([]);
        using var host = new ServerPluginHotReloadHost(directory, new ServerPluginHotReloadOptions(true, 100, 1000),
            new ServerPluginHostServices(dispatcher, new RecordingLogger()));
        host.Start();
        host.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await host.ReloadAsync(file));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await host.UnloadAsync(file));
        Assert.That(dispatcher.CanDispatch("hotprobe"), Is.False);
        Assert.That(host.Read().IsMonitored, Is.False);
    }

    // Start is synchronous in RuntimeHost. A pool worker waiting for Start plus the
    // deliberately blocked plugin would starve a two-worker pool until it grows.
    private static Task StartHostAsync(ServerPluginHotReloadHost host) =>
        Task.Factory.StartNew(host.Start, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    [TestCase("constructor", false)]
    [TestCase("descriptor", false)]
    [TestCase("constructor", true)]
    public async Task BlockedStagingReleasesCatalogAndDiscardsLateImage(string phase, bool initial)
    {
        string file = $"a-{Guid.NewGuid():N}.dll";
        File.Copy(FindTestPlugin(), Path.Combine(directory, file));
        File.Copy(FindTestPlugin("Vega.HotReload.HealthyTestPlugin"), Path.Combine(directory, "healthy.dll"));
        string probeKey = "Vega.ServerPlugin:" + Path.GetFileNameWithoutExtension(file);
        string gate = Path.Combine(directory, phase);
        var dispatcher = new CommandDispatcher([]);
        // Only staging is under test here. Reclaiming the unrelated plugin can require
        // several background collections, so give it the normal unload budget.
        using var host = new ServerPluginHotReloadHost(directory,
            ServerPluginHotReloadOptions.Default with { Enabled = true, StartupTimeoutMilliseconds = 500 },
            new ServerPluginHostServices(dispatcher, new RecordingLogger()));
        if (!initial) host.Start();
        File.WriteAllText(gate, "hold");
        AppContext.SetData(probeKey, directory);
        try
        {
            if (initial) await StartHostAsync(host).WaitAsync(TimeSpan.FromSeconds(5));
            else
            {
                var replacement = await Task.Run(async () => await host.ReloadAsync(file)).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(replacement.Succeeded, Is.False);
            }

            Assert.That(File.ReadAllText(gate + ".calls"), Is.EqualTo("1"));
            Assert.That(dispatcher.CanDispatch("hotprobe"), Is.EqualTo(!initial));
            Assert.That(dispatcher.CanDispatch("healthyprobe"), Is.True);
            Assert.That((await host.ReloadAsync(file)).Succeeded, Is.False);
            Assert.That(File.ReadAllText(Path.Combine(directory, "constructor.calls")), Is.EqualTo("1"));
            var healthy = await host.ReloadAsync("healthy.dll").AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(healthy.Succeeded, Is.True, healthy.Message);
            Assert.That((await Dispatch(dispatcher, "healthyprobe")).Status, Is.EqualTo(CommandExecutionStatus.Success));

            // The late worker keeps its reservation until rejected-image disposal has also finished.
            string disposalGate = Path.Combine(directory, "dispose");
            File.WriteAllText(disposalGate, "hold");
            File.Delete(gate);
            await WaitUntilAsync(() => File.Exists(disposalGate + ".calls"));
            Assert.That((await host.ReloadAsync(file)).Succeeded, Is.False);
            var unloaded = await host.UnloadAsync("healthy.dll").AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(unloaded.Succeeded, Is.True, unloaded.Message);
            Assert.That(dispatcher.CanDispatch("healthyprobe"), Is.False);
            Assert.That(dispatcher.CanDispatch("hotprobe"), Is.EqualTo(!initial));
        }
        finally
        {
            AppContext.SetData(probeKey, null);
            File.Delete(gate);
            File.Delete(Path.Combine(directory, "dispose"));
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!(await host.ReloadAsync(file, deadline.Token)).Succeeded) await Task.Delay(20, deadline.Token);
        Assert.That(File.ReadAllText(Path.Combine(directory, "dispose.calls")), Is.EqualTo("1"));
        Assert.That(dispatcher.CanDispatch("hotprobe"), Is.True);
    }

    [Test]
    public async Task DuplicateWithBlockedDisposeDoesNotHoldStartupOrRunTwice()
    {
        File.Copy(FindTestPlugin(), Path.Combine(directory, "a-active.dll"));
        string duplicate = $"b-{Guid.NewGuid():N}.dll";
        File.Copy(FindTestPlugin(), Path.Combine(directory, duplicate));
        File.Copy(FindTestPlugin("Vega.HotReload.HealthyTestPlugin"), Path.Combine(directory, "c-healthy.dll"));
        string probeKey = "Vega.ServerPlugin:" + Path.GetFileNameWithoutExtension(duplicate);
        string gate = Path.Combine(directory, "dispose");
        AppContext.SetData(probeKey, directory);
        File.WriteAllText(gate, "hold");
        var dispatcher = new CommandDispatcher([]);
        using var host = new ServerPluginHotReloadHost(directory, new(true, 100, 500),
            new ServerPluginHostServices(dispatcher, new RecordingLogger()));
        try
        {
            await StartHostAsync(host).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(File.ReadAllText(gate + ".calls"), Is.EqualTo("1"));
            Assert.That(File.ReadAllText(Path.Combine(directory, "descriptor.calls")), Is.EqualTo("1"));
            Assert.That((await host.ReloadAsync(duplicate)).Succeeded, Is.False);
            Assert.That(dispatcher.CanDispatch("hotprobe"), Is.True);
            Assert.That((await host.UnloadAsync("c-healthy.dll")).Succeeded, Is.True);
            await Task.Run(host.Dispose).WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { AppContext.SetData(probeKey, null); File.Delete(gate); }
    }

    [TestCase("hold-command")]
    [TestCase("hold-stop")]
    [TestCase("hold-stop-cancel")]
    public async Task NonCooperativePluginDoesNotBlockOtherPluginManagement(string gateName)
    {
        DeployTestPlugins();
        var dispatcher = new CommandDispatcher([]);
        // The same deadline covers both the deliberate stall and collection on retry.
        // Keep the five-second outer bound even on a two-core runner.
        using var host = new ServerPluginHotReloadHost(directory,
            new ServerPluginHotReloadOptions(true, 100, 1500),
            new ServerPluginHostServices(dispatcher, new RecordingLogger()));
        host.Start();
        string data = Path.Combine(directory, ".data", "Vega.Test.HotPlugin");
        Directory.CreateDirectory(data);
        string gate = Path.Combine(data, gateName);
        File.WriteAllText(gate, "1");
        Task<CommandExecutionResult>? blocked = null;
        try
        {
            if (gateName == "hold-command")
            {
                blocked = Dispatch(dispatcher, "hotstall").AsTask();
                await WaitUntilAsync(() => File.Exists(gate + ".entered"));
            }
            var watch = Stopwatch.StartNew();
            var unload = await host.UnloadAsync("Vega.Test.HotPlugin");
            Assert.Multiple(() =>
            {
                Assert.That(unload.Succeeded, Is.False);
                Assert.That(unload.RestartRequired, Is.True);
                Assert.That(unload.Message, Does.Contain("timeout"));
                Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
                Assert.That(host.SnapshotModules().Single(m => m.Name == "Vega.Test.HotPlugin").State, Is.EqualTo(ModuleLoadState.Degraded));
            });
            Assert.That((await Dispatch(dispatcher, "hotprobe")).Status, Is.Not.EqualTo(CommandExecutionStatus.Success));
            var reloadHealthy = await host.ReloadAsync("Vega.Test.HealthyPlugin");
            Assert.That(reloadHealthy.Succeeded, Is.True, reloadHealthy.Message);
            Assert.That((await Dispatch(dispatcher, "healthyprobe")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        }
        finally
        {
            File.Delete(gate);
            if (blocked is not null) await blocked;
            blocked = null;
        }
        var retry = await host.UnloadAsync("Vega.Test.HotPlugin");
        Assert.That(retry.Succeeded, Is.True, retry.Message);
        Assert.That(dispatcher.CanDispatch("hotprobe"), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task FailedActivationUsesBoundedRetirementEvenWithPendingIo(bool stallIo)
    {
        DeployTestPlugins();
        string data = Path.Combine(directory, ".data", "Vega.Test.HotPlugin");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "start-failure"), "1");
        string gate = Path.Combine(data, "hold-start-io");
        if (stallIo) File.WriteAllBytes(gate, []);
        var dispatcher = new CommandDispatcher([]);
        using var host = new ServerPluginHotReloadHost(directory,
            new ServerPluginHotReloadOptions(true, 100, 500),
            new ServerPluginHostServices(dispatcher, new RecordingLogger()));
        try
        {
            var watch = Stopwatch.StartNew();
            host.Start();
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
            Assert.That(host.SnapshotModules().Single(m => m.Name == "Vega.Test.HotPlugin").State,
                Is.EqualTo(stallIo ? ModuleLoadState.Degraded : ModuleLoadState.Failed));
            Assert.That(host.Read().IsRestartRequired, Is.EqualTo(stallIo));
            Assert.That((await Dispatch(dispatcher, "hotprobe")).Status, Is.Not.EqualTo(CommandExecutionStatus.Success));
            Assert.That((await Dispatch(dispatcher, "healthyprobe")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        }
        finally { File.Delete(gate); }
        if (stallIo)
        {
            var retry = await host.UnloadAsync("Vega.Test.HotPlugin");
            Assert.That(retry.Succeeded, Is.True, retry.Message);
        }
    }

    [Test]
    public async Task BlockedStartIsBoundedAndCannotRegisterAfterRetirement()
    {
        DeployTestPlugins();
        string data = Path.Combine(directory, ".data", "Vega.Test.HotPlugin");
        Directory.CreateDirectory(data);
        string gate = Path.Combine(data, "hold-start");
        File.WriteAllBytes(gate, []);
        var dispatcher = new CommandDispatcher([]);
        using var host = new ServerPluginHotReloadHost(directory,
            new ServerPluginHotReloadOptions(true, 100, 500) { StartupTimeoutMilliseconds = 500 },
            new ServerPluginHostServices(dispatcher, new RecordingLogger()));
        try
        {
            await StartHostAsync(host).WaitAsync(TimeSpan.FromSeconds(6));
            Assert.That(host.SnapshotModules().Single(m => m.Name == "Vega.Test.HotPlugin").State, Is.EqualTo(ModuleLoadState.Degraded));
            Assert.That(dispatcher.CanDispatch("healthyprobe"), Is.True);
        }
        finally { File.Delete(gate); }
        var retired = await host.UnloadAsync("Vega.Test.HotPlugin");
        Assert.That(retired.Succeeded, Is.True, retired.Message);
        Assert.That(dispatcher.CanDispatch("hotprobe"), Is.False);
    }

    private void DeployTestPlugins()
    {
        foreach (string name in new[] { "Vega.HotReload.TestPlugin", "Vega.HotReload.HealthyTestPlugin" })
        {
            string path = FindTestPlugin(name);
            File.Copy(path, Path.Combine(directory, Path.GetFileName(path)));
        }
    }

    [Test]
    public async Task DeclaredApiVersionMismatchIsRejectedBeforeConstructionAndKeepsExistingActivation()
    {
        string compatible = FindTestPlugin("Vega.HotReload.HealthyTestPlugin");
        string incompatible = FindTestPlugin("Vega.HotReload.IncompatibleTestPlugin");
        string deployed = Path.Combine(directory, Path.GetFileName(compatible));
        File.Copy(compatible, deployed);
        File.Copy(incompatible, Path.Combine(directory, Path.GetFileName(incompatible)));
        var dispatcher = new CommandDispatcher([]);
        using var host = new ServerPluginHotReloadHost(directory,
            new ServerPluginHotReloadOptions(true, 10000, 5000),
            new ServerPluginHostServices(dispatcher, new RecordingLogger()));
        host.Start();
        Assert.Multiple(() =>
        {
            Assert.That(host.Read().Failure, Does.Contain("requires API 1.1"));
            Assert.That(host.Read().Failure, Does.Not.Contain("constructor must not run"));
            Assert.That(host.SnapshotModules().Single().Name, Is.EqualTo("Vega.Test.HealthyPlugin"));
        });
        Assert.That((await Dispatch(dispatcher, "healthyprobe")).Status, Is.EqualTo(CommandExecutionStatus.Success));

        File.Copy(incompatible, deployed, overwrite: true);
        var replacement = await host.ReloadAsync("Vega.Test.HealthyPlugin");
        Assert.Multiple(() =>
        {
            Assert.That(replacement.Succeeded, Is.False);
            Assert.That(replacement.RestartRequired, Is.False);
            Assert.That(replacement.Message, Does.Contain($"supports API {ApiVersionAttribute.Current}"));
            Assert.That(host.SnapshotModules().Single().State, Is.EqualTo(ModuleLoadState.Loaded));
        });
        Assert.That((await Dispatch(dispatcher, "healthyprobe")).Status, Is.EqualTo(CommandExecutionStatus.Success));
        var unload = await host.UnloadAsync("Vega.Test.HealthyPlugin");
        Assert.That(unload.Succeeded, Is.True, unload.Message);
        Assert.That(dispatcher.CanDispatch("healthyprobe"), Is.False);
    }

    [Test]
    public async Task UndeclaredApiIsRejectedBeforeConstructor()
    {
        var file = Path.Combine(directory, "MissingVersion.dll");
        byte[] image = File.ReadAllBytes(FindTestPlugin("Vega.HotReload.IncompatibleTestPlugin"));
        int name = image.AsSpan().IndexOf("ApiVersionAttribute"u8);
        Assert.That(name, Is.GreaterThanOrEqualTo(0));
        image[name] = (byte)'X';
        File.WriteAllBytes(file, image);
        using var host = new ServerPluginHotReloadHost(directory, new ServerPluginHotReloadOptions(true, 10000, 5000),
            new ServerPluginHostServices(new CommandDispatcher([]), new RecordingLogger()));
        var result = await host.ReloadAsync("MissingVersion.dll");
        Assert.That(result.Message, Does.Contain("must declare"));
        Assert.That(host.SnapshotModules(), Is.Empty);
    }

    [Test]
    public async Task FailedReplacementCanBeRestoredFromTheCatalogWithoutDuplicateCommands()
    {
        DeployTestPlugins();
        var dispatcher = new CommandDispatcher([]);
        using var host = new ServerPluginHotReloadHost(directory, new ServerPluginHotReloadOptions(true, 10000, 5000),
            new ServerPluginHostServices(dispatcher, new RecordingLogger()));
        host.Start();
        Assert.That(dispatcher.CanDispatch("hotprobe"), Is.True);
        var data = Directory.CreateDirectory(Path.Combine(directory, ".data", "Vega.Test.HotPlugin"));
        string gate = Path.Combine(data.FullName, "configure-failure");
        File.WriteAllText(gate, "1");
        var failure = await host.ReloadAsync("Vega.Test.HotPlugin");
        Assert.That(failure.Succeeded, Is.False);
        Assert.That(failure.Message, Does.Contain("Restore the working DLL and configuration"));
        Assert.That(host.SnapshotModules().Single(m => m.Name == "Vega.Test.HotPlugin").Failure, Is.EqualTo(failure.Message));
        Assert.That(dispatcher.CanDispatch("hotprobe"), Is.False);
        File.Delete(gate);
        var retry = await host.ReloadAsync("Vega.Test.HotPlugin");
        Assert.That(retry.Succeeded, Is.True, retry.Message);
        Assert.That((await Dispatch(dispatcher, "hotprobe")).Status, Is.EqualTo(CommandExecutionStatus.Success));
    }

    private static ValueTask<CommandExecutionResult> Dispatch(CommandDispatcher dispatcher, string command) =>
        dispatcher.DispatchAsync(new CommandInvocation(command, [], new Principal(), new Output()));

    private sealed class LifecycleProbe : IPlayerSessionLifecycle
    {
        public event Action<PlayerSessionOpened>? Opened;
        public event Action<PlayerSessionClosed>? Closed;
        public (int, int) Subscribers => (Opened?.GetInvocationList().Length ?? 0, Closed?.GetInvocationList().Length ?? 0);
        public void Reconnect()
        {
            var session = PlayerSessionId.New();
            Opened?.Invoke(new(session, new(1), "soak player", DateTimeOffset.UtcNow));
            Closed?.Invoke(new(session, new(1), "soak player", DateTimeOffset.UtcNow));
        }
    }

    private sealed class ScheduledProbe : IGameThreadDispatcher
    {
        private readonly ConcurrentDictionary<string, int> calls = new();
        private readonly ConcurrentQueue<Action> held = new();
        public Action TakeHeld() => held.TryDequeue(out var action) ? action : throw new InvalidOperationException("Missing held callback.");
        public int Count(string name) => calls.GetValueOrDefault(name);
        public bool IsGameThreadKnown => true;
        public bool IsGameThread => true;
        public void AssertGameThread() { }
        public bool TryPost(string name, Action action)
        {
            if (name == "hold-until-retired") { held.Enqueue(action); return true; }
            calls.AddOrUpdate(name, 1, static (_, count) => count + 1);
            action();
            return true;
        }
        public bool TrySchedule(string name, Func<bool> step) => throw new NotSupportedException();
    }

    private sealed class HealthyCommand : ICommandHandler
    {
        public CommandDescriptor Descriptor { get; } = new("healthy", [], []);
        public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken) =>
            ValueTask.FromResult(CommandExecutionResult.Success);
    }

    private sealed class Principal : ICommandPrincipal
    {
        public string Name => "test";
        public bool IsServer => true;
        public bool HasPermission(string permission) => true;
    }

    private sealed class Output : ICommandOutput
    {
        public ValueTask InfoAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask SuccessAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask WarningAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ErrorAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    [Test]
    public async Task SandboxSelectionFiltersStartupManualReloadAndWatchedChanges()
    {
        File.Copy(FindTestPlugin(), Path.Combine(directory, "Allowed.dll"));
        File.Copy(FindTestPlugin(), Path.Combine(directory, "Excluded.dll"));
        var dispatcher = new CommandDispatcher([]);
        using var host = new ServerPluginHotReloadHost(directory, new(true, 100, 5000),
            new ServerPluginHostServices(dispatcher, new RecordingLogger()), selectedPlugins: new HashSet<string> { "allowed" });
        host.Start();
        Assert.That(dispatcher.CanDispatch("hotprobe"), Is.True);
        Assert.That((await host.ReloadAsync("Excluded.dll")).Succeeded, Is.False);
        File.Copy(FindTestPlugin(), Path.Combine(directory, "Unlisted.dll"));
        File.Delete(Path.Combine(directory, "Allowed.dll"));
        await WaitUntilAsync(() => !dispatcher.CanDispatch("hotprobe"));
        Assert.That(host.Read().ChangedFiles, Does.Not.Contain("Unlisted.dll"));
        Assert.That(host.Read().IsRestartRequired, Is.False);
    }

    [Test]
    public async Task EmptySandboxSelectionDisablesAllExternalPlugins()
    {
        File.Copy(FindTestPlugin(), Path.Combine(directory, "Present.dll"));
        var dispatcher = new CommandDispatcher([]);
        using var host = new ServerPluginHotReloadHost(directory, new(true, 100, 5000),
            new ServerPluginHostServices(dispatcher, new RecordingLogger()), selectedPlugins: new HashSet<string>());
        host.Start();
        Assert.That(dispatcher.CanDispatch("hotprobe"), Is.False);
        Assert.That(host.Read().IsMonitored, Is.False);
        Assert.That((await host.ReloadAsync("Present.dll")).Succeeded, Is.False);
    }

    [Test]
    public void ARequiredSandboxPluginMustBeInstalledAndActivatable()
    {
        using var host = new ServerPluginHotReloadHost(directory, new(true, 100, 5000),
            new ServerPluginHostServices(new CommandDispatcher([]), new RecordingLogger()),
            selectedPlugins: new HashSet<string> { "Missing" });
        Assert.Throws<InvalidOperationException>(host.Start);
    }

    [Test]
    public void ASelectedLibraryCannotSilentlyReplaceARequiredPlugin()
    {
        File.Copy(typeof(ServerPluginHotReloadHost).Assembly.Location, Path.Combine(directory, "OrdinaryLibrary.dll"));
        using var host = new ServerPluginHotReloadHost(directory, new(true, 100, 5000),
            new ServerPluginHostServices(new CommandDispatcher([]), new RecordingLogger()),
            selectedPlugins: new HashSet<string> { "OrdinaryLibrary" });
        Assert.Throws<InvalidOperationException>(host.Start);
    }

    [Test]
    public async Task DisabledModeRejectsAdministrativeReloadWhileMonitoringDirectory()
    {
        var dispatcher = new CommandDispatcher([]);
        using var host = new ServerPluginHotReloadHost(
            directory,
            ServerPluginHotReloadOptions.Default,
            new ServerPluginHostServices(dispatcher, new RecordingLogger()));
        host.Start();

        var result = await host.ReloadAsync("missing.dll");

        Assert.Multiple(() =>
        {
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.Message, Does.Contain("disabled"));
            Assert.That(host.Read().IsHotReloadEnabled, Is.False);
            Assert.That(host.Read().IsMonitored, Is.True);
        });

        string deployedPath = Path.Combine(directory, "Disabled.Plugin.dll");
        File.Copy(FindTestPlugin(), deployedPath);
        await WaitUntilAsync(() => host.Read().IsRestartRequired);

        Assert.Multiple(() =>
        {
            Assert.That(dispatcher.CanDispatch("hotprobe"), Is.False);
            Assert.That(host.Read().ChangedFiles, Does.Contain("Disabled.Plugin.dll"));
        });
    }

    [Test]
    public async Task RenamingAPluginRecordsBothDeploymentPaths()
    {
        string original = Path.Combine(directory, "Original.dll");
        File.Copy(FindTestPlugin(), original);
        using var host = new ServerPluginHotReloadHost(directory, new ServerPluginHotReloadOptions(false, 100, 5000),
            new ServerPluginHostServices(new CommandDispatcher([]), new RecordingLogger()));
        host.Start();

        File.Move(original, Path.Combine(directory, "Renamed.dll"));
        await WaitUntilAsync(() => host.Read().ChangedFiles.Count == 2);
        Assert.That(host.Read().ChangedFiles, Is.EquivalentTo(new[] { "Original.dll", "Renamed.dll" }));
    }

    [Test]
    public async Task WatcherTracksPluginLifecycle()
    {
        var dispatcher = new CommandDispatcher([]);
        using var host = new ServerPluginHotReloadHost(
            directory,
            new ServerPluginHotReloadOptions(true, 100, 5000),
            new ServerPluginHostServices(dispatcher, new RecordingLogger()));
        host.Start();
        string deployedPath = Path.Combine(directory, "Watched.Plugin.dll");

        File.Copy(FindTestPlugin(), deployedPath);
        await WaitUntilAsync(() => dispatcher.CanDispatch("hotprobe"));

        File.Delete(deployedPath);
        await WaitUntilAsync(() =>
            host.SnapshotModules().SingleOrDefault()?.State == ModuleLoadState.Disabled);

        Assert.Multiple(() =>
        {
            Assert.That(dispatcher.CanDispatch("hotprobe"), Is.False);
            Assert.That(host.Read().ChangedFiles, Does.Contain("Watched.Plugin.dll"));
            Assert.That(host.Read().IsRestartRequired, Is.False);
        });
    }

    [Test]
    public void RejectsPluginTargetingANewerRuntimeWithActionableDiagnostic()
    {
        byte[] image = File.ReadAllBytes(FindTestPlugin());
        byte[] currentTarget = Encoding.UTF8.GetBytes(".NETCoreApp,Version=v11.0");
        byte[] newerTarget = Encoding.UTF8.GetBytes(".NETCoreApp,Version=v12.0");
        int targetOffset = image.AsSpan().IndexOf(currentTarget);
        Assert.That(targetOffset, Is.GreaterThanOrEqualTo(0), "Test plugin target framework metadata was not found.");
        newerTarget.CopyTo(image, targetOffset);
        File.WriteAllBytes(Path.Combine(directory, "Future.Plugin.dll"), image);

        var dispatcher = new CommandDispatcher([]);
        using var host = new ServerPluginHotReloadHost(
            directory,
            new ServerPluginHotReloadOptions(true, 100, 5000),
            new ServerPluginHostServices(dispatcher, new RecordingLogger()));

        host.Start();

        Assert.Multiple(() =>
        {
            Assert.That(dispatcher.CanDispatch("hotprobe"), Is.False);
            Assert.That(host.Read().IsRestartRequired, Is.True);
            Assert.That(host.Read().Failure, Does.Contain(".NETCoreApp,Version=v12.0"));
            Assert.That(host.Read().Failure, Does.Contain("net11.0"));
        });
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(25, timeout.Token);
        }
    }

    private static string FindTestPlugin(string name = "Vega.HotReload.TestPlugin")
    {
        DirectoryInfo? current = new(TestContext.CurrentContext.TestDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "src", "Vega.sln")))
        {
            current = current.Parent;
        }

        Assert.That(current, Is.Not.Null, "Repository root was not found from the test output directory.");
        string targetFramework = new DirectoryInfo(TestContext.CurrentContext.TestDirectory).Name;
        string configuration = new DirectoryInfo(TestContext.CurrentContext.TestDirectory).Parent!.Name;
        string path = Path.Combine(
            current!.FullName,
            "tests",
            name,
            "bin",
            configuration,
            targetFramework,
            name + ".dll");
        Assert.That(File.Exists(path), Is.True, $"Test plugin was not built: {path}");
        return path;
    }

    private sealed class RecordingLogger : IOperationsLogger
    {
        public void Log(
            OperationsLogLevel level,
            string source,
            string text,
            Exception? exception = null,
            string? correlationId = null)
        {
        }
    }
}
