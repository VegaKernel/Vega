using System.Diagnostics;
using NUnit.Framework;
using Vega.Core.Commands;
using Vega.Core.Modules;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;
using Vega.Sandboxes;
using Vega.Sandboxes.Transport;
using Vega.Contracts.Cluster;
using Vega.Terraria.Networking;
using Multiplicity.Packets;
using TerraRuntime.Schematics;

namespace Vega.Runtime.Tests.Core;

[TestFixture]
public sealed class SandboxControlTests
{
    [Test]
    public async Task GenerationReservesJustItsWorldAndOneStartupSlot()
    {
        var root = Directory.CreateTempSubdirectory("vega-launch-isolation-");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var token = deadline.Token;
            using var control = new SandboxControlService(root.FullName, SandboxOptions.Default, new RecordingLogger(), FindTestBackend());
            var source = Path.Combine(root.FullName, "source.wld");
            await File.WriteAllBytesAsync(source, [1], token);
            foreach (string name in new[] { "heartbeat", "other", "hold-generation" })
            {
                bool generate = name == "hold-generation";
                var request = new SandboxCreateRequest(name, name, generate ? null : source, SandboxPersistenceMode.Persistent, 4,
                    new(SandboxAccessMode.Public), null, SandboxSscMode.Disabled, new HashSet<string>())
                    { Generation = generate ? new(1) : null };
                Assert.That((await control.CreateAsync(request, token)).IsSuccess, Is.True);
                if (!generate) Assert.That((await control.StartAsync(new(name), token)).IsSuccess, Is.True);
            }
            SandboxStatus Status(string name) => control.Snapshot().Single(s => s.Descriptor.WorldId.Value == name);
            var id = new WorldId("hold-generation");
            string path = Path.Combine(root.FullName, "data", "sandboxes", "instances", id.Value, "runtime");
            var starting = control.StartAsync(id, token).AsTask();
            while (!File.Exists(Path.Combine(path, "generating"))) await Task.Delay(50, token);
            var live = Status("heartbeat");
            Assert.That(Status(id.Value).Endpoint, Is.Null);
            Assert.That((await control.StopAsync(new("other"), token)).IsSuccess, Is.True);
            var next = control.StartAsync(new("other"), token).AsTask();
            using var cancelStop = CancellationTokenSource.CreateLinkedTokenSource(token);
            var queuedStop = control.StopAsync(id, cancelStop.Token).AsTask();
            while (Status("heartbeat").LastHeartbeatAt <= live.LastHeartbeatAt) await Task.Delay(50, token);
            Assert.That(Status("heartbeat").InstanceId, Is.EqualTo(live.InstanceId));
            Assert.That(queuedStop.IsCompleted || starting.IsCompleted || next.IsCompleted, Is.False);
            cancelStop.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await queuedStop);
            await File.WriteAllTextAsync(Path.Combine(path, "continue-generation"), "", token);
            Assert.That((await starting).IsSuccess, Is.True);
            Assert.That((await next).IsSuccess, Is.True);
            Assert.That(Status(id.Value).State, Is.EqualTo(SandboxLifecycleState.Ready));
        }
        finally { root.Delete(true); }
    }

    [Test]
    public async Task DisposingPrimaryCancelsAnInProgressGenerationWithoutWaitingForReadiness()
    {
        var root = Directory.CreateTempSubdirectory("vega-launch-close-");
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var control = new SandboxControlService(root.FullName, SandboxOptions.Default, new RecordingLogger(), FindTestBackend());
            var id = new WorldId("hold-generation");
            var request = new SandboxCreateRequest(id.Value, "Generating", null, SandboxPersistenceMode.Persistent, 4,
                new(SandboxAccessMode.Public), null, SandboxSscMode.Disabled, new HashSet<string>()) { Generation = new(1) };
            Assert.That((await control.CreateAsync(request)).IsSuccess, Is.True);
            var starting = control.StartAsync(id, deadline.Token).AsTask();
            string marker = Path.Combine(root.FullName, "data", "sandboxes", "instances", id.Value, "runtime", "generating");
            while (!File.Exists(marker)) await Task.Delay(50, deadline.Token);
            using var child = Process.GetProcessById(control.Snapshot().Single().ProcessId!.Value);
            await Task.Run(control.Dispose).WaitAsync(deadline.Token);
            await Assert.CatchAsync<OperationCanceledException>(async () => await starting);
            await child.WaitForExitAsync(deadline.Token);
            Assert.That(control.Snapshot().Single().Endpoint, Is.Null);
        }
        finally { root.Delete(true); }
    }

    [Test]
    public async Task ModulePlanSurvivesCatalogReloadAndTravelsOverTheParentPipe()
    {
        var root = Directory.CreateTempSubdirectory("vega-sandbox-plan-");
        try
        {
            string source = Path.Combine(root.FullName, "template.wld");
            await File.WriteAllBytesAsync(source, [1]);
            var plugins = new HashSet<string> { "Arena", "Metrics" };
            var request = new SandboxCreateRequest("room", "Arena", source, SandboxPersistenceMode.Persistent, 8,
                new(SandboxAccessMode.Public), null, SandboxSscMode.Disabled, new HashSet<string> { "Chests" })
                { ServerPlugins = plugins };
            using (var control = new SandboxControlService(root.FullName, SandboxOptions.Default, new RecordingLogger(), FindTestBackend()))
            {
                foreach (var invalid in new[] { "../Admin", "Wrong.dll", "a,b", "", new string('x', 101) })
                    Assert.That((await control.CreateAsync(request with { ServerPlugins = new HashSet<string> { invalid } })).ErrorCode,
                        Is.EqualTo("sandbox.invalid_modules"));
                Assert.That((await control.CreateAsync(request)).IsSuccess, Is.True);
                plugins.Clear();
                Assert.That((await control.CreateAsync(request)).IsSuccess, Is.False);
            }
            using var restored = new SandboxControlService(root.FullName, SandboxOptions.Default, new RecordingLogger(), FindTestBackend());
            Assert.That((await restored.StartAsync(new("room"))).IsSuccess, Is.True);
            string file = Path.Combine(root.FullName, "data", "sandboxes", "instances", "room", "runtime", "backend-modules.txt");
            Assert.That(await File.ReadAllLinesAsync(file), Is.EqualTo(new[] { "Chests", "plugin:Arena", "plugin:Metrics" }));
        }
        finally { root.Delete(true); }
    }

    [Test]
    public async Task TrpcDeliversTypedNotificationsBetweenRealSandboxProcesses()
    {
        var directory = Directory.CreateTempSubdirectory("vega-sandbox-trpc-");
        try
        {
            string source = Path.Combine(directory.FullName, "source.wld");
            await File.WriteAllBytesAsync(source, [1]);
            var logger = new RecordingLogger();
            using var control = new SandboxControlService(directory.FullName, SandboxOptions.Default, logger, FindTestBackend());
            foreach (string name in new[] { "one", "two" })
            {
                var request = new SandboxCreateRequest(name, name, source, SandboxPersistenceMode.Persistent, 8,
                    new(SandboxAccessMode.Public), null, SandboxSscMode.Disabled, new HashSet<string>());
                Assert.That((await control.CreateAsync(request)).IsSuccess, Is.True);
                Assert.That((await control.StartAsync(new(name))).IsSuccess, Is.True);
            }
            using var bus = new SandboxPipeTransport(directory.FullName, SandboxBackendLaunchOptions.Parse([]), control,
                new PluginClusterRegistry(), logger);
            var message = new PluginClusterNotification("fixture", "fixture-relay", 1, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes("two"));
            Assert.That((await bus.SendAsync(new("one"), message)).IsDelivered, Is.True);
            string runtime = Path.Combine(directory.FullName, "data", "sandboxes", "instances", "two", "runtime");
            Assert.That(await File.ReadAllTextAsync(Path.Combine(runtime, "backend-notification-source.txt")), Is.EqualTo("one"));
            Assert.That(await File.ReadAllTextAsync(Path.Combine(runtime, "backend-notification.json")), Is.EqualTo("\"two\""));
            var change = SandboxPersistenceChange.Authorization | SandboxPersistenceChange.Regions | SandboxPersistenceChange.Bans;
            await bus.BroadcastPersistenceChangeAsync(change, CancellationToken.None);
            foreach (string name in new[] { "one", "two" })
            {
                string hint = Path.Combine(directory.FullName, "data", "sandboxes", "instances", name, "runtime", "backend-persistence-hint.txt");
                Assert.That(File.Exists(hint), Is.True);
                Assert.That(await File.ReadAllTextAsync(hint), Is.EqualTo(((byte)change).ToString()));
            }
            Assert.That((await control.StopAsync(new("one"))).IsSuccess, Is.True);
            Assert.That((await control.StopAsync(new("two"))).IsSuccess, Is.True);
        }
        finally { directory.Delete(true); }
    }

    [Test]
    public async Task AbruptPrimaryExitTriggersBackendGracefulShutdown()
    {
        var root = Directory.CreateTempSubdirectory("vega-sandbox-parent-exit-");
        Process? child = null;
        using var parent = new Process { StartInfo = new("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        } };
        parent.StartInfo.ArgumentList.Add(FindTestBackend());
        parent.StartInfo.ArgumentList.Add("--fixture-orphan-parent");
        parent.StartInfo.ArgumentList.Add(root.FullName);
        try
        {
            Assert.That(parent.Start(), Is.True);
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            string? line = await parent.StandardOutput.ReadLineAsync(startup.Token);
            Assert.That(line, Does.StartWith("CHILD:"));
            child = Process.GetProcessById(int.Parse(line![6..], System.Globalization.CultureInfo.InvariantCulture));
            Assert.That(child.HasExited, Is.False);
            parent.Kill(entireProcessTree: false);
            await parent.WaitForExitAsync(startup.Token);
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await child.WaitForExitAsync(shutdown.Token);
            string marker = Path.Combine(root.FullName, "data", "sandboxes", "instances", "orphan", "runtime", "backend-graceful-stop.txt");
            Assert.That(await File.ReadAllTextAsync(marker), Does.Contain("Primary server disconnected"));
        }
        finally
        {
            if (!parent.HasExited) { parent.Kill(entireProcessTree: true); await parent.WaitForExitAsync(); }
            if (child is not null)
            {
                if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
                child.Dispose();
            }
            root.Delete(true);
        }
    }

    [Test]
    public async Task OperatorMoveUsesRemoteRosterAndKeepsBackendResponsive()
    {
        var root = Directory.CreateTempSubdirectory("vega-sandbox-operator-move-");
        try
        {
            string source = Path.Combine(root.FullName, "source.wld");
            await File.WriteAllBytesAsync(source, [1]);
            var logger = new RecordingLogger();
            using var control = new SandboxControlService(root.FullName, SandboxOptions.Default, logger, FindTestBackend());
            var id = new WorldId("move-source");
            var request = new SandboxCreateRequest(id.Value, id.Value, source, SandboxPersistenceMode.Persistent, 255,
                new(SandboxAccessMode.Public), null, SandboxSscMode.Disabled, new HashSet<string>());
            Assert.That((await control.CreateAsync(request)).IsSuccess, Is.True);
            Assert.That((await control.StartAsync(id)).IsSuccess, Is.True);
            var status = control.Snapshot().Single();
            Assert.That(status.Players, Has.Count.EqualTo(255));
            var presence = status.Players[254];
            Assert.That(presence.WorldId, Is.EqualTo(id));
            using var bus = new SandboxPipeTransport(root.FullName, SandboxBackendLaunchOptions.Parse([]), control,
                new PluginClusterRegistry(), logger);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var stale = presence with { SessionId = PlayerSessionId.New() };
            Assert.That((await bus.MovePlayerAsync(stale, WorldId.Primary, deadline.Token)).ErrorCode,
                Is.EqualTo("sandbox.transfer.player_not_found"));
            var slow = new PluginClusterNotification("fixture", "fixture-slow", 1, "true"u8.ToArray());
            var pending = Enumerable.Range(0, 3).Select(_ => bus.SendAsync(new(id.Value), slow, deadline.Token).AsTask()).ToArray();
            Assert.That((await bus.SendAsync(new(id.Value), slow, deadline.Token)).Error, Is.EqualTo("sandbox.message_busy"));
            var moved = bus.MovePlayerAsync(presence, WorldId.Primary, deadline.Token).AsTask();
            Assert.That((await Task.WhenAll(pending)).All(result => result.IsDelivered), Is.True);
            Assert.That((await moved).Applied, Is.True);
            Assert.That(control.Snapshot().Single().State, Is.EqualTo(SandboxLifecycleState.Ready));
            Assert.That(control.Snapshot().Single().LastHeartbeatAt, Is.GreaterThan(status.LastHeartbeatAt!.Value));
            string runtime = Path.Combine(root.FullName, "data", "sandboxes", "instances", id.Value, "runtime");
            Assert.That(await File.ReadAllTextAsync(Path.Combine(runtime, "backend-move.txt")),
                Is.EqualTo($"254:{presence.SessionId}:{WorldId.Primary}"));
            Assert.That((await control.StopAsync(id)).IsSuccess, Is.True);
            Assert.That(control.Snapshot().Single().Players, Is.Empty);
            Assert.That(logger.Entries.Any(entry => entry.Source.StartsWith("sandbox:", StringComparison.Ordinal) ||
                entry.Text.Contains("Fixture child stdout", StringComparison.Ordinal) || entry.Text.Contains("Fixture child stderr", StringComparison.Ordinal)), Is.False);
        }
        finally { root.Delete(true); }
    }

    [Test, NonParallelizable]
    public async Task SandboxMeterReportsSaturationAndSeparatesCallerCancellationFromTimeouts()
    {
        var root = Directory.CreateTempSubdirectory("vega-pipe-quota-");
        try
        {
            var readings = new Dictionary<string, long>();
            using var meter = new System.Diagnostics.Metrics.MeterListener();
            meter.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Vega.Sandboxes") listener.EnableMeasurementEvents(instrument);
            };
            meter.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                if (tags.Length == 1 && tags[0].Key == "operation" && tags[0].Value is "roster")
                    readings[instrument.Name] = value;
            });
            meter.Start();
            using var directory = new FakeControl();
            var launch = new SandboxBackendLaunchOptions(true, new("arena"), Guid.NewGuid(),
                Path.Combine(root.FullName, "status.json"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),
                new HashSet<string>(), SandboxSscMode.Disabled, "", []);
            using var backend = new SandboxPipeTransport(root.FullName, launch, directory, new PluginClusterRegistry(), new RecordingLogger());
            // No primary listener. Three requests can wait on its pipe, the fourth must return immediately.
            using var cancel = new CancellationTokenSource();
            var pending = Enumerable.Range(0, 3).Select(_ => backend.ReadRostersAsync(cancel.Token).AsTask()).ToArray();
            Assert.That(await backend.ReadRostersAsync(default), Is.Empty);
            meter.RecordObservableInstruments();
            Assert.That(readings["vega.sandbox.ipc.active"], Is.EqualTo(3));
            Assert.That(readings["vega.sandbox.ipc.busy"], Is.EqualTo(1));
            cancel.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => { await Task.WhenAll(pending); });
            meter.RecordObservableInstruments();
            Assert.That(readings["vega.sandbox.ipc.active"], Is.Zero);
            Assert.That(readings["vega.sandbox.ipc.timeouts"], Is.Zero);
            Assert.That(await backend.ReadRostersAsync(default), Is.Empty);
            meter.RecordObservableInstruments();
            Assert.That(readings["vega.sandbox.ipc.active"], Is.Zero);
            Assert.That(readings["vega.sandbox.ipc.timeouts"], Is.EqualTo(1));
            backend.Dispose();
            readings.Clear();
            meter.RecordObservableInstruments();
            Assert.That(readings, Is.Empty);
        }
        finally { root.Delete(true); }
    }

    [Test]
    public async Task CreationSettingsAndManualStartSurviveControlPlaneRestart()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-build-rules-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string source = Path.Combine(root, "template.wld");
            await File.WriteAllBytesAsync(source, [1]);
            var id = new WorldId("arena");
            var request = new SandboxCreateRequest(id.Value, "Arena", source, SandboxPersistenceMode.Persistent,
                8, new(SandboxAccessMode.Public), null, SandboxSscMode.Disabled, new HashSet<string>())
                { BuildProtection = new(true, true, 32) };
            using (var control = new SandboxControlService(root, SandboxOptions.Default, new RecordingLogger(), FindTestBackend()))
            {
                Assert.That((await control.CreateAsync(request)).IsSuccess, Is.True);
                Assert.That(control.Snapshot().Single().ProcessId, Is.Null);
                var backend = new SandboxSharedDirectory(root);
                Assert.That(backend.ReadBuildProtection(id), Is.EqualTo(request.BuildProtection));
                backend.WriteBuildProtection(id, new(false, true, 45));
                SandboxOperationResult started = await control.StartAsync(id);
                Assert.That(started.Sandbox?.ProcessId, Is.Not.Null, started.Message);
                SandboxOperationResult restarted = await control.RestartAsync(id);
                Assert.That(restarted.Sandbox?.State, Is.EqualTo(SandboxLifecycleState.Ready), restarted.Message);
                Assert.That(restarted.Sandbox!.RestartCount, Is.EqualTo(1));
                SandboxOperationResult reset = await control.ResetAsync(id);
                Assert.That(reset.IsSuccess, Is.True, reset.Message);
                Assert.That(reset.Sandbox!.ProcessId, Is.Null);
                Assert.That(reset.Sandbox.DesiredRunning, Is.False);
                Assert.That(backend.ReadBuildProtection(id).SpawnRadius, Is.EqualTo(45));
            }
            using var reopened = new SandboxControlService(root, SandboxOptions.Default, new RecordingLogger(), FindTestBackend());
            await Task.Delay(TimeSpan.FromSeconds(2.2));
            var status = reopened.Snapshot().Single();
            Assert.That(status.State, Is.EqualTo(SandboxLifecycleState.Stopped));
            Assert.That(status.DesiredRunning, Is.False);
            Assert.That(status.ProcessId, Is.Null);
            Assert.That(new SandboxSharedDirectory(root).ReadBuildProtection(id), Is.EqualTo(new BuildProtectionState(false, true, 45)));
        }
        finally { Directory.Delete(root, true); }
    }

    [Test]
    public void OfflineNativeTemplateRefusesDroppedItemsBeforeCopyingBase()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-schematic-ephemeral", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "base.wld"), schema = Path.Combine(root, "items.trschem"), output = Path.Combine(root, "generated");
        File.WriteAllBytes(source, [1, 2, 3]);
        SchematicFile.Save(schema, new SchematicDocument { ContentVersion = 279, Width = 1, Height = 1, Tiles = [default],
            WorldItems = [new(new(8, 1), 0, 0)] });
        try
        {
            Assert.That(global::Vega.Runtime.OfflineSchematicTemplateCommand.TryRun(["--vega-build-schematic-template",
                source, schema, output, "10", "10", "67108864"]), Is.EqualTo(1));
            Assert.That(Directory.Exists(output), Is.False);
            Assert.That(File.ReadAllBytes(source), Is.EqualTo(new byte[] { 1, 2, 3 }));
        }
        finally { Directory.Delete(root, true); }
    }

    [Test]
    public async Task SchematicCreationPublishesOnlyCompletedFreshTemplateAndResetUsesIt()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-schematic-create-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "base.wld"), schematic = Path.Combine(root, "fixture.trschem");
        string bad = Path.Combine(root, "fail.trschem");
        byte[] sourceBytes = [1, 2, 3], schemaBytes = [4, 5, 6], generated = [1, 2, 3, 4, 5, 6];
        await File.WriteAllBytesAsync(source, sourceBytes);
        await File.WriteAllBytesAsync(schematic, schemaBytes);
        await File.WriteAllBytesAsync(bad, schemaBytes);
        try
        {
            using var control = new SandboxControlService(root, SandboxOptions.Default, new RecordingLogger(), FindTestBackend());
            SandboxCreateRequest Request(string id, string input) => new SandboxCreateRequest(id, "Arena", source,
                SandboxPersistenceMode.Persistent, 8, new(SandboxAccessMode.Public), null, SandboxSscMode.Disabled,
                new HashSet<string>()) { Schematic = new(input, 10, 20) };
            var created = await control.CreateAsync(Request("arena", schematic));
            Assert.That(created.Status, Is.EqualTo(SandboxOperationStatus.Applied), created.Message);
            var descriptor = created.Sandbox!.Descriptor;
            Assert.That(descriptor.SourceWorldPath, Is.Not.EqualTo(source));
            Assert.That(await File.ReadAllBytesAsync(source), Is.EqualTo(sourceBytes));
            Assert.That(await File.ReadAllBytesAsync(schematic), Is.EqualTo(schemaBytes));
            Assert.That(await File.ReadAllBytesAsync(descriptor.SourceWorldPath), Is.EqualTo(generated));
            Assert.That(await File.ReadAllBytesAsync(descriptor.InstanceWorldPath), Is.EqualTo(generated));

            await File.WriteAllBytesAsync(descriptor.InstanceWorldPath, [9]);
            Assert.That((await control.CreateAsync(Request("arena", schematic))).Status, Is.EqualTo(SandboxOperationStatus.Conflict));
            Assert.That(await File.ReadAllBytesAsync(descriptor.InstanceWorldPath), Is.EqualTo(new byte[] { 9 }));
            Assert.That((await control.ResetAsync(descriptor.WorldId)).IsSuccess, Is.True);
            Assert.That(await File.ReadAllBytesAsync(descriptor.InstanceWorldPath), Is.EqualTo(generated));
            Assert.That(await File.ReadAllBytesAsync(descriptor.SourceWorldPath), Is.EqualTo(generated));

            Assert.That((await control.CreateAsync(Request("external", schematic) with { Persistence = SandboxPersistenceMode.External })).Status,
                Is.EqualTo(SandboxOperationStatus.Rejected));
            string orphan = Path.Combine(root, "data", "sandboxes", "instances", "orphan");
            Directory.CreateDirectory(orphan);
            string orphanWorld = Path.Combine(orphan, "world.wld");
            await File.WriteAllBytesAsync(orphanWorld, [7]);
            Assert.That((await control.CreateAsync(Request("orphan", schematic))).Status, Is.EqualTo(SandboxOperationStatus.Conflict));
            Assert.That(await File.ReadAllBytesAsync(orphanWorld), Is.EqualTo(new byte[] { 7 }));

            Assert.That((await control.CreateAsync(Request("failed", bad))).Status, Is.EqualTo(SandboxOperationStatus.Failed));
            Assert.That(control.Snapshot().Select(status => status.Descriptor.WorldId), Is.EqualTo(new[] { descriptor.WorldId }));
            Assert.That(Directory.Exists(Path.Combine(root, "data", "sandboxes", "instances", "failed")), Is.False);
            Assert.That(Directory.GetDirectories(Path.Combine(root, "data", "sandboxes", "templates")), Has.Length.EqualTo(1));

            // Fail catalog persistence after a completed child and instance copy, then verify
            // an exact retry is possible and no partial catalog/instance/template survives.
            string blockedCatalog = Path.Combine(root, "data", "sandboxes", "catalog.json.tmp");
            Directory.CreateDirectory(blockedCatalog);
            Assert.That((await control.CreateAsync(Request("catalog-fail", schematic))).Status, Is.EqualTo(SandboxOperationStatus.Failed));
            Directory.Delete(blockedCatalog);
            Assert.That(Directory.Exists(Path.Combine(root, "data", "sandboxes", "instances", "catalog-fail")), Is.False);
            Assert.That(Directory.GetDirectories(Path.Combine(root, "data", "sandboxes", "templates")), Has.Length.EqualTo(1));
            Assert.That((await control.CreateAsync(Request("catalog-fail", schematic))).IsSuccess, Is.True);
            Assert.That((await control.DestroyAsync(new WorldId("catalog-fail"))).IsSuccess, Is.True);
            Assert.That((await control.DestroyAsync(descriptor.WorldId)).IsSuccess, Is.True);
            Assert.That(File.Exists(descriptor.SourceWorldPath), Is.False, "Vega-owned generated templates are removed with their sandbox.");
            Assert.That(File.Exists(source), Is.True);
            Assert.That(File.Exists(schematic), Is.True);
        }
        finally { Directory.Delete(root, true); }
    }

    [Test]
    public async Task GeneratedSandboxIsStoppedUntilExplicitStartAndDestroyRemovesItsFiles()
    {
        var root = Directory.CreateTempSubdirectory("vega-generated-sandbox-");
        try
        {
            using var occupied = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            occupied.Start();
            int busyPort = ((System.Net.IPEndPoint)occupied.LocalEndpoint).Port;
            using var control = new SandboxControlService(root.FullName, SandboxOptions.Default with { BasePort = busyPort }, new RecordingLogger(), FindTestBackend());
            var request = new SandboxCreateRequest("generated", "Generated", null, SandboxPersistenceMode.Persistent, 4,
                new(SandboxAccessMode.Public), null, SandboxSscMode.Disabled, new HashSet<string>())
            { Generation = new(1, 2, 1, "seed fixture") };
            Assert.That((await control.CreateAsync(request with { IsolationLevel = SandboxIsolationLevel.Scene })).Status,
                Is.EqualTo(SandboxOperationStatus.Rejected));
            Assert.That((await control.CreateAsync(request with { Generation = new(4) })).IsSuccess, Is.False);
            var result = await control.CreateAsync(request);
            Assert.That(result.IsSuccess, Is.True, result.Message);
            var status = result.Sandbox!;
            Assert.That(status.State, Is.EqualTo(SandboxLifecycleState.Stopped));
            Assert.That(status.ProcessId, Is.Null);
            Assert.That(status.Descriptor.ListenerPort, Is.GreaterThan(busyPort));
            string world = status.Descriptor.InstanceWorldPath;
            WorldId id = status.Descriptor.WorldId;
            Assert.That(status.Descriptor.SourceWorldPath, Is.Empty);
            Assert.That(status.Descriptor.Generation, Is.EqualTo(request.Generation));
            Assert.That(status.Descriptor.OwnsSourceTemplate, Is.False);
            Assert.That(File.Exists(world), Is.False);
            Assert.That(Directory.Exists(Path.GetDirectoryName(world)), Is.False);
            Assert.That(Directory.Exists(Path.Combine(root.FullName, "data", "sandboxes", "templates")), Is.False);
            Assert.That((await control.ResetAsync(id)).IsSuccess, Is.True, "Reset before generation stays offline.");
            Assert.That(File.Exists(world), Is.False);
            control.Dispose();
            using var reopened = new SandboxControlService(root.FullName, SandboxOptions.Default, new RecordingLogger(), FindTestBackend());
            var restored = reopened.Snapshot().Single();
            Assert.That(restored.State, Is.EqualTo(SandboxLifecycleState.Stopped));
            Assert.That(restored.Descriptor.Generation, Is.EqualTo(request.Generation));
            Assert.That(restored.Descriptor.OwnsSourceTemplate, Is.False);
            var started = await reopened.StartAsync(id);
            Assert.That(started.IsSuccess, Is.True, started.Message);
            Assert.That(File.ReadAllText(world), Is.EqualTo("1:2:1:seed fixture:Generated"));
            string generatorPid = Path.Combine(Path.GetDirectoryName(world)!, "runtime", "generation-process.txt");
            Assert.That(File.ReadAllText(generatorPid), Is.EqualTo(started.Sandbox!.ProcessId!.Value.ToString()));
            await reopened.StopAsync(id);
            await File.AppendAllTextAsync(world, ":player-edit");
            var restarted = await reopened.StartAsync(id);
            Assert.That(restarted.IsSuccess, Is.True, restarted.Message);
            Assert.That(File.ReadAllText(world), Does.EndWith(":player-edit"));
            Assert.That(File.ReadAllText(generatorPid), Is.EqualTo(started.Sandbox.ProcessId!.Value.ToString()));
            var reset = await reopened.ResetAsync(id);
            Assert.That(reset.IsSuccess, Is.True, reset.Message);
            Assert.That(reset.Sandbox!.State, Is.EqualTo(SandboxLifecycleState.Stopped));
            Assert.That(File.Exists(world), Is.False);
            Assert.That(File.ReadAllText(world + ".previous"), Does.EndWith(":player-edit"));
            var regenerated = await reopened.StartAsync(id);
            Assert.That(regenerated.IsSuccess, Is.True, regenerated.Message);
            Assert.That(File.ReadAllText(world), Is.EqualTo("1:2:1:seed fixture:Generated"));
            Assert.That(File.ReadAllText(generatorPid), Is.EqualTo(regenerated.Sandbox!.ProcessId!.Value.ToString()));
            string replacement = Path.Combine(root.FullName, "source.wld");
            await File.WriteAllTextAsync(replacement, "replacement");
            var replaced = await reopened.ResetAsync(id, replacement);
            Assert.That(replaced.IsSuccess, Is.True, replaced.Message);
            Assert.That(replaced.Sandbox!.Descriptor.Generation, Is.Null);
            Assert.That(File.ReadAllText(world), Is.EqualTo("replacement"));
            Assert.That((await reopened.DestroyConfirmedAsync(id, replaced.Sandbox.Descriptor.Revision, replaced.Sandbox.Descriptor.CreatedAt)).IsSuccess, Is.True);
            Assert.That(reopened.Snapshot(), Is.Empty);
            Assert.That(File.Exists(world), Is.False);
            Assert.That(File.Exists(replacement), Is.True);
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task CreateResetAndDestroyPreserveImmutableSourceAndPersistentCatalog()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-sandbox-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "template.wld");
        string replacement = Path.Combine(root, "replacement.wld");
        await File.WriteAllBytesAsync(source, [1, 2, 3]);
        await File.WriteAllBytesAsync(replacement, [4, 5, 6]);
        try
        {
            SandboxOptions options = SandboxOptions.Default with { MaximumActiveWorlds = 2 };
            using (var control = new SandboxControlService(root, options, new RecordingLogger()))
            {
                SandboxOperationResult created = await control.CreateAsync(new SandboxCreateRequest(
                    "arena",
                    "Arena",
                    source,
                    SandboxPersistenceMode.Persistent,
                    8,
                    new SandboxAccessPolicy(SandboxAccessMode.Public),
                    null,
                    SandboxSscMode.Isolated,
                    new HashSet<string>()));
                Assert.That(created.IsSuccess, Is.True, created.Message);
                Assert.That(await File.ReadAllBytesAsync(created.Sandbox!.Descriptor.InstanceWorldPath), Is.EqualTo(new byte[] { 1, 2, 3 }));
                SandboxOperationResult retried = await control.CreateAsync(new SandboxCreateRequest(
                    "arena",
                    "Arena",
                    source,
                    SandboxPersistenceMode.Persistent,
                    8,
                    new SandboxAccessPolicy(SandboxAccessMode.Public),
                    null,
                    SandboxSscMode.Isolated,
                    new HashSet<string>()));
                Assert.That(retried.Status, Is.EqualTo(SandboxOperationStatus.AlreadyInDesiredState));

                SandboxOperationResult reset = await control.ResetAsync(new WorldId("arena"), replacement);
                Assert.That(reset.IsSuccess, Is.True, reset.Message);
                Assert.That(await File.ReadAllBytesAsync(reset.Sandbox!.Descriptor.InstanceWorldPath), Is.EqualTo(new byte[] { 4, 5, 6 }));
                Assert.That(await File.ReadAllBytesAsync(source), Is.EqualTo(new byte[] { 1, 2, 3 }));
            }

            using (var reopened = new SandboxControlService(root, options, new RecordingLogger()))
            {
                Assert.That(reopened.Snapshot().Single().Descriptor.WorldId, Is.EqualTo(new WorldId("arena")));
                SandboxOperationResult destroyed = await reopened.DestroyAsync(new WorldId("arena"));
                Assert.That(destroyed.IsSuccess, Is.True, destroyed.Message);
                Assert.That(File.Exists(source), Is.True);
                Assert.That(File.Exists(replacement), Is.True);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void BackendLaunchContextIsAuthenticatedAndRemovedFromTerrariaArguments()
    {
        byte[] key = Enumerable.Range(0, 32).Select(static value => (byte)value).ToArray();
        SandboxBackendLaunchOptions launch = SandboxBackendLaunchOptions.Parse(
            [
                "--vega-backend-world-id=first",
                "--VEGA-BACKEND-WORLD-ID=arena",
                $"--vega-backend-instance={Guid.NewGuid():D}",
                "--vega-backend-status=arena=status.json",
                "--vega-backend-primary-port=47131", "-port", "47137",
                "--vega-backend-generation={\"Size\":2,\"Difficulty\":3,\"Evil\":0,\"Seed\":\"a seed with spaces\"}",
                "--vega-backend-world-name=Generated World",
                "--vega-backend-ssc-mode=Isolated",
                $"--vega-backend-ssc-store={Path.Combine(Path.GetTempPath(), "ssc.json")}",
                "--vega-backend-future=x=y", "--vega-backend-instance", "-world",
                "arena.wld"
            ],
            name => name == "VEGA_BACKEND_TOKEN" ? Convert.ToBase64String(key) : null);

        Assert.Multiple(() =>
        {
            Assert.That(launch.IsBackend, Is.True);
            Assert.That(launch.WorldId, Is.EqualTo(new WorldId("arena")));
            Assert.That(launch.StatusPath, Is.EqualTo(Path.GetFullPath("arena=status.json")));
            Assert.That(launch.EnabledModules, Is.Empty);
            Assert.Throws<ArgumentException>(() => SandboxBackendLaunchOptions.Parse(["--vega-backend-modules=Wipe"]));
            Assert.That(launch.SscMode, Is.EqualTo(SandboxSscMode.Isolated));
            Assert.That(launch.SscStorePath, Is.Not.Empty);
            Assert.That(launch.PrimaryPort, Is.EqualTo(47131));
            Assert.That(launch.Generation, Is.EqualTo(new SandboxWorldGeneration(2, 3, 0, "a seed with spaces")));
            Assert.That(launch.GeneratedWorldName, Is.EqualTo("Generated World"));
            Assert.That(launch.ServerArguments, Is.EqualTo(new[] { "-port", "47137", "--vega-backend-future=x=y",
                "--vega-backend-instance", "-world", "arena.wld" }));
        });
    }

    [Test]
    public void BackendGenerationArgumentsRequireAuthenticatedValidPlan()
    {
        string[] identity = ["--vega-backend-world-id=arena", $"--vega-backend-instance={Guid.NewGuid():D}",
            "--vega-backend-status=status.json", "--vega-backend-world-name=Generated"];
        string Key(string _) => Convert.ToBase64String(new byte[32]);
        Assert.Throws<ArgumentException>(() => SandboxBackendLaunchOptions.Parse(["--vega-backend-generation={}"], Key));
        Assert.Throws<ArgumentException>(() => SandboxBackendLaunchOptions.Parse([.. identity, "--vega-backend-generation=not-json"], Key));
        Assert.Throws<ArgumentException>(() => SandboxBackendLaunchOptions.Parse([.. identity, "--vega-backend-generation={\"Size\":4}"], Key));
        Assert.Throws<ArgumentException>(() => SandboxBackendLaunchOptions.Parse([.. identity, "--vega-backend-generation={}"], _ => null));
    }

    [Test]
    public void TransferTicketIsTargetBoundAndSingleUse()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-sandbox-ticket-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var tickets = new SandboxTransferTicketService(Path.Combine(root, "routing.key"));
            SandboxTransferTicket ticket = tickets.Issue("account", WorldId.Primary, new WorldId("arena"));

            Assert.Multiple(() =>
            {
                Assert.That(tickets.ValidateAndConsume(ticket, new WorldId("other"), DateTimeOffset.UtcNow),
                    Is.EqualTo(SandboxTransferValidationStatus.WrongTarget));
                Assert.That(tickets.ValidateAndConsume(ticket, new WorldId("arena"), DateTimeOffset.UtcNow),
                    Is.EqualTo(SandboxTransferValidationStatus.Accepted));
                Assert.That(tickets.ValidateAndConsume(ticket, new WorldId("arena"), DateTimeOffset.UtcNow),
                    Is.EqualTo(SandboxTransferValidationStatus.Replayed));
            });
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }


    [Test]
    public void SscStorePersistsCopyOnEnterAndRejectsStaleWrites()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-sandbox-ssc-tests", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "ssc.json");
        try
        {
            var store = new SandboxSscStore(path);
            SandboxSscWriteResult primary = store.Save(
                "account", WorldId.Primary, SandboxSscMode.Inherit, "primary-v1", 0, DateTimeOffset.UtcNow);
            Assert.That(primary.IsSuccess, Is.True);

            SandboxSscTransferPreparation enter = store.PrepareTransfer(
                "account", WorldId.Primary, new WorldId("arena"),
                SandboxSscMode.Inherit, SandboxSscMode.CopyOnEnter,
                DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30));
            Assert.That(enter.Accepted, Is.True);
            Assert.That(enter.Lease, Is.Not.Null);
            Assert.That(store.StageTransferState(
                enter.Lease!.LeaseId, "account", "primary-v1", DateTimeOffset.UtcNow).Accepted, Is.True);
            Assert.That(store.Read("account", WorldId.Primary, SandboxSscMode.Inherit)!.Revision, Is.EqualTo(primary.State!.Revision));
            var checkpoint = store.SaveCheckpoint("account", WorldId.Primary, SandboxSscMode.Inherit,
                "after-abandoned-transfer", primary.State.Revision, DateTimeOffset.UtcNow);
            Assert.That(checkpoint.IsSuccess, Is.True);
            Assert.That(store.CommitTransfer(enter.Lease.LeaseId, "account", new WorldId("arena"),
                DateTimeOffset.UtcNow).Accepted, Is.False);
            enter = store.PrepareTransfer("account", WorldId.Primary, new WorldId("arena"),
                SandboxSscMode.Inherit, SandboxSscMode.CopyOnEnter, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30));
            Assert.That(store.StageTransferState(enter.Lease!.LeaseId, "account", "primary-v1", DateTimeOffset.UtcNow).Accepted, Is.True);
            Assert.That(store.Save("account", WorldId.Primary, SandboxSscMode.Inherit, "primary-v1",
                checkpoint.State!.Revision, DateTimeOffset.UtcNow).IsSuccess, Is.True);
            Assert.That(store.CommitTransfer(
                enter.Lease.LeaseId, "account", new WorldId("arena"), DateTimeOffset.UtcNow).Accepted, Is.True);

            SandboxSscStateSnapshot copied = store.Read(
                "account", new WorldId("arena"), SandboxSscMode.CopyOnEnter)!;
            Assert.That(copied.Payload, Is.EqualTo("primary-v1"));

            SandboxSscWriteResult sandbox = store.Save(
                "account", new WorldId("arena"), SandboxSscMode.CopyOnEnter,
                "arena-v2", copied.Revision, DateTimeOffset.UtcNow);
            Assert.That(sandbox.IsSuccess, Is.True);
            Assert.That(store.Save(
                "account", new WorldId("arena"), SandboxSscMode.CopyOnEnter,
                "stale", copied.Revision, DateTimeOffset.UtcNow).Status,
                Is.EqualTo(SandboxSscWriteStatus.Conflict));

            SandboxSscTransferPreparation leave = store.PrepareTransfer(
                "account", new WorldId("arena"), WorldId.Primary,
                SandboxSscMode.CopyOnEnter, SandboxSscMode.Inherit,
                DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30));
            Assert.That(store.StageTransferState(
                leave.Lease!.LeaseId, "account", "arena-v2", DateTimeOffset.UtcNow).Accepted, Is.True);
            Assert.That(store.CommitTransfer(
                leave.Lease.LeaseId, "account", WorldId.Primary, DateTimeOffset.UtcNow).Accepted, Is.True);

            var reopened = new SandboxSscStore(path);
            SandboxSscStateSnapshot restored = reopened.Read(
                "account", WorldId.Primary, SandboxSscMode.Inherit)!;
            Assert.That(restored.Payload, Is.EqualTo("primary-v1"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task DimensionsReservesTheLastSeatAcrossSourcesBeforeSendingTheSwitch()
    {
        var root = Directory.CreateTempSubdirectory("vega-seats-");
        try
        {
            var tickets = new SandboxTransferTicketService(Path.Combine(root.FullName, "control.key"));
            var status = Status(online: 3, capacity: 4);
            var world = status.Descriptor.WorldId;
            var instance = status.InstanceId!.Value;
            using var directory = new FakeControl(status);
            var path = Path.Combine(root.FullName, "admissions.json");
            var sources = new[] { WorldId.Primary, new WorldId("second") };
            var gates = sources.Select(_ => new SandboxTransferAdmissionService(path, tickets, directory: directory)).ToArray();
            var offers = sources.Select((source, i) => tickets.Issue($"user{i}", source, world, targetInstanceId: instance)).ToArray();
            SandboxTransferAdmissionResult Register(int i) =>
                gates[i].Register(offers[i], "127.0.0.1", $"client-{i}", DateTimeOffset.UtcNow);
            var results = await Task.WhenAll(Task.Run(() => Register(0)), Task.Run(() => Register(1)));
            Assert.That(results.Count(r => r.Accepted), Is.EqualTo(1));
            int winner = results[0].Accepted ? 0 : 1;
            int waiting = 1 - winner;
            Assert.That(results[waiting].ErrorCode, Is.EqualTo("sandbox.transfer.full"));
            Assert.That(Register(winner).Accepted, Is.True, "idempotent grant");
            gates[winner].Withdraw(offers[winner].TicketId);
            Assert.That(Register(waiting).Accepted, Is.True, "withdraw releases exactly that seat");
            var destination = new SandboxTransferAdmissionService(path, tickets, instanceId: instance, directory: directory);
            Assert.That(destination.Consume(world, "127.0.0.1", $"client-{waiting}", DateTimeOffset.UtcNow).Accepted, Is.True);
            offers[winner] = tickets.Issue("late", sources[winner], world, targetInstanceId: instance);
            Assert.That(Register(winner).ErrorCode, Is.EqualTo("sandbox.transfer.full"), "consuming a ticket is not leaving a seat");
            directory.Statuses = [status with { InstanceId = Guid.NewGuid() }];
            Assert.That(Register(winner).ErrorCode, Is.EqualTo("sandbox.transfer.not_ready"));
            offers[winner] = tickets.Issue("late", sources[winner], world, targetInstanceId: directory.Statuses[0].InstanceId!.Value);
            Assert.That(Register(winner).Accepted, Is.True, "a relaunch does not inherit old seats");
        }
        finally { root.Delete(true); }
    }

    [TestCase("755a3c87-6f2b-4ec9-aed4-b8eeaf855c81")]
    [TestCase("Persisted-Client-Token")]
    public void TransferAdmissionBindsTrustedIdentityAndIsSingleUse(string uuid)
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-sandbox-admission-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var tickets = new SandboxTransferTicketService(Path.Combine(root, "control.key"));
            var admissions = new SandboxTransferAdmissionService(Path.Combine(root, "admissions.json"), tickets);
            var target = new WorldId("arena");
            SandboxTransferTicket ticket = tickets.Issue("account", WorldId.Primary, target);

            Assert.That(admissions.Register(ticket, "203.0.113.9", uuid, DateTimeOffset.UtcNow).Accepted, Is.True);
            Assert.That(admissions.Consume(target, "203.0.113.10", uuid, DateTimeOffset.UtcNow).Accepted, Is.False);
            SandboxTransferAdmissionResult accepted = admissions.Consume(
                target, "203.0.113.9", uuid, DateTimeOffset.UtcNow);
            Assert.Multiple(() =>
            {
                Assert.That(accepted.Accepted, Is.True);
                Assert.That(accepted.Ticket?.AccountId, Is.EqualTo("account"));
            });
            SandboxTransferAdmissionResult replay = admissions.Consume(
                target, "203.0.113.9", uuid, DateTimeOffset.UtcNow);
            Assert.Multiple(() =>
            {
                Assert.That(replay.Accepted, Is.False);
                Assert.That(replay.ErrorCode, Is.EqualTo("sandbox.transfer.admission_required"));
            });
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Test]
    public void ReceiverObservesReplacementAdmissionFromAnotherProcess()
    {
        var root = Directory.CreateTempSubdirectory("vega-admission-replace-");
        try
        {
            var path = Path.Combine(root.FullName, "admissions.json");
            var tickets = new SandboxTransferTicketService(Path.Combine(root.FullName, "key"));
            var receiver = new SandboxTransferAdmissionService(path, tickets);
            var sender = new SandboxTransferAdmissionService(path, tickets);
            var world = new WorldId("arena");
            const string endpoint = "127.0.0.1", uuid = "same-session";
            var original = tickets.Issue("first", WorldId.Primary, world);
            var replacement = tickets.Issue("other", WorldId.Primary, world);
            var now = DateTimeOffset.UtcNow;
            Assert.That(receiver.Register(original, endpoint, uuid, now).Accepted, Is.True);
            Assert.That(sender.Register(replacement, endpoint, uuid, now).Accepted, Is.True);
            Assert.That(receiver.Consume(world, endpoint, uuid, now).Ticket, Is.EqualTo(replacement));
            Assert.That(sender.Register(original, endpoint, uuid, now).Accepted, Is.False);
            Assert.That(sender.Consume(world, endpoint, uuid, now).Accepted, Is.False);
        }
        finally { root.Delete(true); }
    }

    [Test]
    public void SscStoreCoordinatesConcurrentProcessesAndPreservesIsolatedTarget()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-sandbox-ssc-concurrency", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "ssc.json");
        try
        {
            var first = new SandboxSscStore(path);
            var second = new SandboxSscStore(path);
            SandboxSscWriteResult seeded = first.Save(
                "account", new WorldId("arena"), SandboxSscMode.Isolated, "isolated-v1", 0, DateTimeOffset.UtcNow);
            Assert.That(seeded.IsSuccess, Is.True);

            SandboxSscWriteResult stale = second.Save(
                "account", new WorldId("arena"), SandboxSscMode.Isolated, "stale", 0, DateTimeOffset.UtcNow);
            Assert.That(stale.Status, Is.EqualTo(SandboxSscWriteStatus.Conflict));

            SandboxSscTransferPreparation transfer = first.PrepareTransfer(
                "account", WorldId.Primary, new WorldId("arena"),
                SandboxSscMode.Disabled, SandboxSscMode.Isolated,
                DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30));
            Assert.That(transfer.Accepted, Is.True);
            Assert.That(first.StageTransferState(
                transfer.Lease!.LeaseId, "account", "client-current", DateTimeOffset.UtcNow).Accepted, Is.True);
            Assert.That(second.CommitTransfer(
                transfer.Lease.LeaseId, "account", new WorldId("arena"), DateTimeOffset.UtcNow).Accepted, Is.True);

            SandboxSscStateSnapshot preserved = first.Read(
                "account", new WorldId("arena"), SandboxSscMode.Isolated)!;
            Assert.That(preserved.Payload, Is.EqualTo("isolated-v1"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Test]
    public void ResetDeletesOnlyWorldScopedSscState()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-sandbox-ssc-reset", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "ssc.json");
        try
        {
            var store = new SandboxSscStore(path);
            Assert.That(store.Save(
                "account", WorldId.Primary, SandboxSscMode.Inherit, "shared", 0, DateTimeOffset.UtcNow).IsSuccess, Is.True);
            Assert.That(store.Save(
                "account", new WorldId("arena"), SandboxSscMode.Isolated, "isolated", 0, DateTimeOffset.UtcNow).IsSuccess, Is.True);

            Assert.That(store.DeleteWorldState(new WorldId("arena")), Is.EqualTo(1));
            Assert.That(store.Read("account", new WorldId("arena"), SandboxSscMode.Isolated), Is.Null);
            Assert.That(store.Read("account", WorldId.Primary, SandboxSscMode.Inherit)?.Payload, Is.EqualTo("shared"));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task SupervisorCompletesSignedReadinessAndGracefulShutdown()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-sandbox-supervisor-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "template.wld");
        await File.WriteAllBytesAsync(source, [1, 2, 3]);
        try
        {
            SandboxOptions options = SandboxOptions.Default with
            {
                StartTimeoutSeconds = 10,
                GracefulStopTimeoutSeconds = 5
            };
            using var control = new SandboxControlService(
                root,
                options,
                new RecordingLogger(),
                FindTestBackend(), primaryPort: 49271);
            Assert.That((await control.CreateAsync(new SandboxCreateRequest(
                "ready",
                "Ready",
                source,
                SandboxPersistenceMode.Temporary,
                8,
                new SandboxAccessPolicy(SandboxAccessMode.Public),
                TimeSpan.FromMinutes(30),
                SandboxSscMode.Isolated,
                new HashSet<string>()))).IsSuccess, Is.True);

            SandboxOperationResult started = await control.StartAsync(new WorldId("ready"));
            Assert.Multiple(() =>
            {
                Assert.That(started.IsSuccess, Is.True, started.Message);
                Assert.That(started.Sandbox?.State, Is.EqualTo(SandboxLifecycleState.Ready));
                Assert.That(started.Sandbox?.ProcessId, Is.Not.Null);
            });

            string sharedRoot = Path.Combine(root, "data", "sandboxes");
            control.PublishPrimaryPort(49271);
            static string Publish(int port, Action<int> write) { write(port); return port.ToString(); }
            Assert.Throws<InvalidOperationException>(() => control.ChangePrimaryPort(started.Sandbox!.Descriptor.ListenerPort, Publish));
            Assert.That(SandboxControlService.ReadPrimaryPort(sharedRoot, 7777), Is.EqualTo(49271));
            control.ChangePrimaryPort(49272, Publish);
            Assert.That(SandboxControlService.ReadPrimaryPort(sharedRoot, 7777), Is.EqualTo(49272));

            SandboxOperationResult stopped = await control.StopAsync(new WorldId("ready"));
            Assert.That(stopped.Sandbox?.State, Is.EqualTo(SandboxLifecycleState.Stopped));
            string isolatedRuntime = Path.Combine(root, "data", "sandboxes", "instances", "ready", "runtime");
            string[] backendArguments = File.ReadAllLines(Path.Combine(isolatedRuntime, "backend-arguments.txt"));
            Assert.That(File.ReadAllText(Path.Combine(isolatedRuntime, "primary-port.txt")), Is.EqualTo("49271"));
            Assert.That(backendArguments[Array.IndexOf(backendArguments, "-port") + 1], Is.Not.EqualTo("49271"));
            int bindIndex = Array.IndexOf(backendArguments, "-ip");
            Assert.That(bindIndex, Is.GreaterThanOrEqualTo(0));
            Assert.That(backendArguments[bindIndex + 1], Is.EqualTo("127.0.0.1"));
            Assert.That(backendArguments, Does.Contain("-noupnp"));
            Assert.That(File.ReadAllText(Path.Combine(isolatedRuntime, "backend-working-directory.txt")), Is.EqualTo(isolatedRuntime));
            Assert.That(File.ReadAllText(Path.Combine(isolatedRuntime, "backend-graceful-stop.txt")), Does.StartWith("off"));
            Assert.That(Directory.Exists(Path.Combine(isolatedRuntime, "saves")), Is.True);
            var secondStart = await control.StartAsync(new WorldId("ready"));
            Assert.That(secondStart.IsSuccess, Is.True, secondStart.Message);
            SandboxOperationResult restarted = await control.RestartAsync(new WorldId("ready"));
            Assert.That(restarted.Sandbox?.State, Is.EqualTo(SandboxLifecycleState.Ready), restarted.Message);
            Assert.That(restarted.Sandbox!.ProcessId, Is.Not.EqualTo(secondStart.Sandbox!.ProcessId));
            Assert.That(File.ReadAllText(Path.Combine(isolatedRuntime, "primary-port.txt")), Is.EqualTo("49272"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task LowDiskRejectsMaterializationWithoutDamagingSource()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-sandbox-low-disk", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "template.wld");
        await File.WriteAllBytesAsync(source, [1, 2, 3]);
        try
        {
            using var control = new SandboxControlService(
                root,
                SandboxOptions.Default,
                new RecordingLogger(),
                FindTestBackend(),
                availableFreeSpace: _ => 0);
            SandboxOperationResult created = await control.CreateAsync(new SandboxCreateRequest(
                "disk",
                "Disk",
                source,
                SandboxPersistenceMode.Temporary,
                8,
                new SandboxAccessPolicy(SandboxAccessMode.Public),
                TimeSpan.FromMinutes(30),
                SandboxSscMode.Disabled,
                new HashSet<string>()));

            byte[] preserved = await File.ReadAllBytesAsync(source);
            Assert.Multiple(() =>
            {
                Assert.That(created.IsSuccess, Is.False);
                Assert.That(created.ErrorCode, Is.EqualTo("sandbox.create_failed"));
                Assert.That(preserved, Is.EqualTo(new byte[] { 1, 2, 3 }));
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task SimultaneousStartsRespectGlobalActiveBudget()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-sandbox-simultaneous", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "template.wld");
        await File.WriteAllBytesAsync(source, [1, 2, 3]);
        try
        {
            SandboxOptions options = SandboxOptions.Default with
            {
                MaximumActiveWorlds = 1,
                StartTimeoutSeconds = 10,
                GracefulStopTimeoutSeconds = 5
            };
            using var control = new SandboxControlService(root, options, new RecordingLogger(), FindTestBackend());
            foreach (string id in new[] { "one", "two" })
            {
                Assert.That((await control.CreateAsync(new SandboxCreateRequest(
                    id, id, source, SandboxPersistenceMode.Temporary, 8,
                    new SandboxAccessPolicy(SandboxAccessMode.Public), TimeSpan.FromMinutes(30),
                    SandboxSscMode.Disabled, new HashSet<string>()))).IsSuccess, Is.True);
            }

            SandboxOperationResult[] results = await Task.WhenAll(
                control.StartAsync(new WorldId("one")).AsTask(),
                control.StartAsync(new WorldId("two")).AsTask());

            Assert.Multiple(() =>
            {
                Assert.That(results.Count(static result => result.IsSuccess), Is.EqualTo(1));
                Assert.That(results.Count(static result => result.ErrorCode == "sandbox.admission_budget"), Is.EqualTo(1));
                Assert.That(control.Snapshot().Count(static status => status.State == SandboxLifecycleState.Ready), Is.EqualTo(1));
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task ControlPlaneRestartStopsSignedRemainingBackendWithoutLaunchingAnother()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-sandbox-reconcile", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "template.wld");
        await File.WriteAllBytesAsync(source, [1, 2, 3]);
        SandboxControlService? first = null;
        SandboxControlService? second = null;
        try
        {
            SandboxOptions options = SandboxOptions.Default with
            {
                StartTimeoutSeconds = 10,
                GracefulStopTimeoutSeconds = 5
            };
            first = new SandboxControlService(root, options, new RecordingLogger(), FindTestBackend());
            Assert.That((await first.CreateAsync(new SandboxCreateRequest(
                "reconcile", "Reconcile", source, SandboxPersistenceMode.Temporary, 8,
                new SandboxAccessPolicy(SandboxAccessMode.Public), TimeSpan.FromMinutes(30),
                SandboxSscMode.Disabled, new HashSet<string>()))).IsSuccess, Is.True);
            SandboxOperationResult started = await first.StartAsync(new WorldId("reconcile"));
            Assert.That(started.IsSuccess, Is.True, started.Message);
            int processId = started.Sandbox!.ProcessId!.Value;

            second = new SandboxControlService(root, options, new RecordingLogger(), FindTestBackend());
            SandboxStatus reconciled = second.Snapshot().Single();
            Assert.Multiple(() =>
            {
                Assert.That(reconciled.State, Is.EqualTo(SandboxLifecycleState.Stopping));
                Assert.That(reconciled.ProcessId, Is.EqualTo(processId));
                Assert.That(reconciled.DesiredRunning, Is.False);
            });

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (second.Snapshot().Single().State != SandboxLifecycleState.Stopped && DateTime.UtcNow < deadline)
                await Task.Delay(100);
            Assert.That(second.Snapshot().Single().State, Is.EqualTo(SandboxLifecycleState.Stopped));
            Assert.That(second.Snapshot().Single().ProcessId, Is.Null);
        }
        finally
        {
            second?.Dispose();
            first?.Dispose();
            Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task BackendExitRemainsFailedUntilExplicitStart()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-sandbox-crash-loop", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "template.wld");
        await File.WriteAllBytesAsync(source, [1, 2, 3]);
        try
        {
            SandboxOptions options = SandboxOptions.Default with
            {
                StartTimeoutSeconds = 5
            };
            using var control = new SandboxControlService(root, options, new RecordingLogger(), FindTestBackend());
            Assert.That((await control.CreateAsync(new SandboxCreateRequest(
                "crash-loop", "Crash", source, SandboxPersistenceMode.Temporary, 8,
                new SandboxAccessPolicy(SandboxAccessMode.Public), TimeSpan.FromMinutes(30),
                SandboxSscMode.Disabled, new HashSet<string>()))).IsSuccess, Is.True);

            SandboxOperationResult firstStart = await control.StartAsync(new WorldId("crash-loop"));
            Assert.That(firstStart.IsSuccess, Is.True, firstStart.Message);
            await Task.Delay(TimeSpan.FromSeconds(6));
            SandboxStatus status = control.Snapshot().Single();
            Assert.Multiple(() =>
            {
                Assert.That(status.RestartCount, Is.Zero);
                Assert.That(status.State, Is.EqualTo(SandboxLifecycleState.Failed));
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task MissingBackendReturnsFailedStartAndLeavesSandboxManageable()
    {
        string root = Directory.CreateTempSubdirectory("vega-missing-backend-").FullName;
        try
        {
            string source = Path.Combine(root, "template.wld");
            await File.WriteAllBytesAsync(source, [1, 2, 3]);
            using var control = new SandboxControlService(root, SandboxOptions.Default, new RecordingLogger(), Path.Combine(root, "missing.exe"));
            var id = new WorldId("missing");
            var created = await control.CreateAsync(new SandboxCreateRequest(
                id.Value, "Missing", source, SandboxPersistenceMode.Temporary, 8,
                new SandboxAccessPolicy(SandboxAccessMode.Public), null, SandboxSscMode.Disabled, new HashSet<string>()));
            Assert.That(created.IsSuccess, Is.True, created.Message);
            var started = await control.StartAsync(id);
            Assert.That(started.ErrorCode, Is.EqualTo("sandbox.start_failed"));
            var status = control.Snapshot().Single();
            Assert.That(status.State, Is.EqualTo(SandboxLifecycleState.Failed));
            Assert.That(status.DesiredRunning, Is.False);
            Assert.That(status.ProcessId, Is.Null);
            Assert.That((await control.DestroyAsync(id)).IsSuccess, Is.True);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public async Task ManualStopDuringCrashBackoffCancelsScheduledRestart()
    {
        string root = Directory.CreateTempSubdirectory("vega-sandbox-backoff-").FullName;
        try
        {
            string source = Path.Combine(root, "template.wld");
            await File.WriteAllBytesAsync(source, [1, 2, 3]);
            var options = SandboxOptions.Default;
            using var control = new SandboxControlService(root, options, new RecordingLogger(), FindTestBackend());
            var id = new WorldId("manual-stop");
            var created = await control.CreateAsync(new SandboxCreateRequest(
                id.Value, "Manual stop", source, SandboxPersistenceMode.Temporary, 8,
                new SandboxAccessPolicy(SandboxAccessMode.Public), null, SandboxSscMode.Disabled, new HashSet<string>()));
            Assert.That(created.IsSuccess, Is.True, created.Message);
            var started = await control.StartAsync(id);
            Assert.That(started.IsSuccess, Is.True, started.Message);
            using var child = System.Diagnostics.Process.GetProcessById(started.Sandbox!.ProcessId!.Value);
            child.Kill();
            await child.WaitForExitAsync();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (control.Snapshot().Single().State != SandboxLifecycleState.Failed)
                await Task.Delay(50, timeout.Token);
            var stopped = await control.StopAsync(id);
            Assert.That(stopped.IsSuccess, Is.True, stopped.Message);
            await Task.Delay(TimeSpan.FromSeconds(3));
            var status = control.Snapshot().Single();
            Assert.Multiple(() =>
            {
                Assert.That(status.State, Is.EqualTo(SandboxLifecycleState.Stopped));
                Assert.That(status.ProcessId, Is.Null);
                Assert.That(status.DesiredRunning, Is.False);
            });
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Test]
    public void DimensionsManualTransferPacketMatchesProtocolTypeThree()
    {
        byte[] packet = DimensionsTransferPacket.Create(new SandboxEndpoint("127.0.0.1", 7780));
        using var reader = new BinaryReader(new MemoryStream(packet));

        Assert.Multiple(() =>
        {
            Assert.That(reader.ReadInt16(), Is.EqualTo(packet.Length));
            Assert.That(reader.ReadByte(), Is.EqualTo((byte)PacketTypes.Placeholder));
            Assert.That(reader.ReadInt16(), Is.EqualTo(3));
            Assert.That(reader.ReadString(), Is.EqualTo("127.0.0.1"));
            Assert.That(reader.ReadUInt16(), Is.EqualTo(7780));
        });
    }

    [Test]
    public void RestartedDestinationCannotClaimAnOlderProxyOrDirectTransfer()
    {
        var root = Directory.CreateTempSubdirectory("vega-ticket-instance-");
        try
        {
            var first = Status(0, 8);
            var second = first with { InstanceId = Guid.NewGuid() };
            var control = new FakeControl(first);
            var tickets = new SandboxTransferTicketService(Path.Combine(root.FullName, "routing.key"));
            var routing = new SandboxRoutingService(control, tickets, () => new("127.0.0.1", 7777));
            var world = first.Descriptor.WorldId;
            var path = Path.Combine(root.FullName, "admissions.json");
            var sender = new SandboxTransferAdmissionService(path, tickets);
            var receiver = new SandboxTransferAdmissionService(path, tickets, instanceId: second.InstanceId!.Value);
            SandboxTransferTicket Prepare() => routing.PrepareEnter("42", new HashSet<string>(), WorldId.Primary, world).Ticket!;
            var direct = Prepare();
            var proxy = Prepare();
            Assert.That(proxy.TargetInstanceId, Is.EqualTo(first.InstanceId));
            const string endpoint = "203.0.113.42", uuid = "Persisted-Client-Token";
            Assert.That(sender.Register(proxy, endpoint, uuid, DateTimeOffset.UtcNow).Accepted, Is.True);
            control.Statuses = [second];
            var now = DateTimeOffset.UtcNow;
            Assert.That(routing.AcceptTransfer(direct, world).ErrorCode, Is.EqualTo("sandbox.transfer.backend_lost"));
            Assert.That(receiver.ValidateDirect(direct, world, now), Is.False);
            Assert.That(receiver.ConsumeDirect(direct, world, now).Accepted, Is.False);
            Assert.That(receiver.Consume(world, endpoint, uuid, now).Accepted, Is.False);
            Assert.That(receiver.ValidateDirect(direct with { TargetInstanceId = second.InstanceId.Value }, world, now), Is.False);
            var fresh = Prepare();
            Assert.That(sender.Register(fresh, endpoint, uuid, DateTimeOffset.UtcNow).Accepted, Is.True);
            Assert.That(receiver.Consume(world, endpoint, uuid, DateTimeOffset.UtcNow).Ticket, Is.EqualTo(fresh));
            Assert.That(receiver.ConsumeDirect(Prepare(), world, DateTimeOffset.UtcNow).Accepted, Is.True);
            control.Statuses = [second with { InstanceId = null }];
            Assert.That(routing.PrepareEnter("42", new HashSet<string>(), WorldId.Primary, world).Accepted, Is.False);
        }
        finally { root.Delete(true); }
    }

    [Test]
    public void RoutingRejectsCapacityAndBackendLossWithOriginFallback()
    {
        string root = Path.Combine(Path.GetTempPath(), "vega-sandbox-routing-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var control = new FakeControl(Status(online: 8, capacity: 8));
            var tickets = new SandboxTransferTicketService(Path.Combine(root, "routing.key"));
            int returnPort = 7777;
            var routing = new SandboxRoutingService(control, tickets, () => new SandboxEndpoint("127.0.0.1", returnPort));
            Assert.That(routing.PrepareLeave("account", new WorldId("arena")).Endpoint?.Port, Is.EqualTo(7777));
            returnPort = 7779;
            Assert.That(routing.PrepareLeave("account", new WorldId("arena")).Endpoint?.Port, Is.EqualTo(7779));
            SandboxTransferResult full = routing.PrepareEnter(
                "account",
                new HashSet<string>(),
                WorldId.Primary,
                new WorldId("arena"));

            control.Statuses = [Status(online: 0, capacity: 8)];
            SandboxTransferResult prepared = routing.PrepareTransfer(
                "account",
                new HashSet<string>(),
                WorldId.Primary,
                new WorldId("arena"));
            control.Statuses = [];
            SandboxTransferResult lost = routing.AcceptTransfer(prepared.Ticket!, new WorldId("arena"));

            Assert.Multiple(() =>
            {
                Assert.That(full.ErrorCode, Is.EqualTo("sandbox.transfer.full"));
                Assert.That(full.EffectiveWorldId, Is.EqualTo(WorldId.Primary));
                Assert.That(lost.ErrorCode, Is.EqualTo("sandbox.transfer.backend_lost"));
                Assert.That(lost.EffectiveWorldId, Is.EqualTo(WorldId.Primary));
            });
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Test]
    public void DisabledPrimaryDoesNotCreateSscLeaseJustBecauseSharedStoreExists()
    {
        var root = Directory.CreateTempSubdirectory("vega-routing-client-character-");
        try
        {
            var directory = new FakeControl(Status(online: 0, capacity: 8));
            var tickets = new SandboxTransferTicketService(Path.Combine(root.FullName, "routing.key"));
            var store = new SandboxSscStore(Path.Combine(root.FullName, "characters.json"));
            var arena = new WorldId("arena");
            var routing = new SandboxRoutingService(directory, tickets,
                () => new SandboxEndpoint("127.0.0.1", 7777), store, SandboxSscMode.Disabled);
            var enter = routing.PrepareEnter("42", new HashSet<string>(), WorldId.Primary, arena);
            var leave = routing.PrepareLeave("42", arena);
            Assert.Multiple(() =>
            {
                Assert.That(enter.Accepted, Is.True);
                Assert.That(enter.Ticket!.SscLeaseId, Is.Null);
                Assert.That(leave.Accepted, Is.True);
                Assert.That(leave.Ticket!.SscLeaseId, Is.Null);
            });
            var managed = new SandboxRoutingService(directory, tickets,
                () => new SandboxEndpoint("127.0.0.1", 7777), store, SandboxSscMode.Inherit);
            Assert.That(managed.PrepareLeave("42", arena).Ticket!.SscLeaseId, Is.Not.Null);
        }
        finally { root.Delete(true); }
    }

    [Test]
    public void GuestRouteRequiresLoginWhenPrimaryDemandsIt()
    {
        var root = Directory.CreateTempSubdirectory("vega-routing-guest-character-");
        try
        {
            var directory = new FakeControl(Status(online: 0, capacity: 8));
            var tickets = new SandboxTransferTicketService(Path.Combine(root.FullName, "routing.key"));
            var store = new SandboxSscStore(Path.Combine(root.FullName, "characters.json"));
            var arena = new WorldId("arena");
            var route = new SandboxRoutingService(directory, tickets,
                () => new SandboxEndpoint("127.0.0.1", 7777), store);
            var entered = route.PrepareTransfer("guest:Alice", new HashSet<string>(), WorldId.Primary, arena);
            Assert.That(entered.Accepted, Is.True);
            Assert.That(entered.Ticket!.AccountId, Is.EqualTo("guest:Alice"));
            Assert.That(entered.Ticket.SscLeaseId, Is.Null);
            Assert.That(route.PrepareLeave("guest:Alice", arena).Ticket!.SscLeaseId, Is.Null);

            var required = new SandboxRoutingService(directory, tickets,
                () => new SandboxEndpoint("127.0.0.1", 7777), store, primaryRequiresLogin: true);
            Assert.That(required.PrepareTransfer("guest:Alice", new HashSet<string>(), WorldId.Primary, arena).ErrorCode,
                Is.EqualTo("sandbox.transfer.account_required"));
            Assert.That(required.PrepareLeave("guest:Alice", arena).ErrorCode, Is.EqualTo("sandbox.transfer.account_required"));
            Assert.That(required.PrepareLeave("42", arena).Accepted, Is.True);

            // Guest handoff does not confer any account-based world access.
            var status = Status(online: 0, capacity: 8);
            directory.Statuses = [status with { Descriptor = status.Descriptor with
                { Access = new(SandboxAccessMode.AllowList, AllowedAccounts: new HashSet<string> { "42" }) } }];
            Assert.That(route.PrepareTransfer("guest:Alice", new HashSet<string>(), WorldId.Primary, arena).ErrorCode,
                Is.EqualTo("sandbox.transfer.forbidden"));
            Assert.That(route.PrepareTransfer("42", new HashSet<string>(), WorldId.Primary, arena).Accepted, Is.True);
            directory.Statuses = [status with { Descriptor = status.Descriptor with
                { Access = new(SandboxAccessMode.Permission, "fixture.access") } }];
            Assert.That(route.PrepareTransfer("guest:Alice", new HashSet<string>(), WorldId.Primary, arena).ErrorCode,
                Is.EqualTo("sandbox.transfer.forbidden"));
            Assert.That(route.PrepareTransfer("guest:Alice", new HashSet<string> { "fixture.access" }, WorldId.Primary, arena).Accepted, Is.True);
        }
        finally { root.Delete(true); }
    }

    private static string FindTestBackend()
    {
        DirectoryInfo? current = new(TestContext.CurrentContext.TestDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "src", "Vega.sln"))) current = current.Parent;
        Assert.That(current, Is.Not.Null);
        string targetFramework = new DirectoryInfo(TestContext.CurrentContext.TestDirectory).Name;
        string configuration = new DirectoryInfo(TestContext.CurrentContext.TestDirectory).Parent!.Name;
        string path = Path.Combine(
            current!.FullName,
            "tests",
            "Vega.Sandbox.TestBackend",
            "bin",
            configuration,
            targetFramework,
            "Vega.Sandbox.TestBackend.dll");
        Assert.That(File.Exists(path), Is.True, $"Test backend was not built: {path}");
        return path;
    }

    private static SandboxStatus Status(int online, int capacity)
    {
        var descriptor = new SandboxDescriptor(
            new WorldId("arena"),
            "Arena",
            "template.wld",
            "world.wld",
            SandboxPersistenceMode.Temporary,
            capacity,
            new SandboxAccessPolicy(SandboxAccessMode.Public),
            TimeSpan.FromMinutes(30),
            SandboxSscMode.Disabled,
            new HashSet<string>(),
            7780,
            1,
            DateTimeOffset.UtcNow,
            "revision");
        return new SandboxStatus(
            descriptor,
            SandboxLifecycleState.Ready,
            new SandboxEndpoint("127.0.0.1", 7780),
            123,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            online,
            60,
            new SandboxResourceSnapshot(0, 0, 0),
            0,
            null,
            true) { InstanceId = Guid.NewGuid() };
    }

    [Test]
    public async Task SdkCreatesAnExplicitlyProtectedSandboxWithoutStartingIt()
    {
        using var control = new FakeControl();
        await using var scope = new HotModuleRegistrationScope(
            new(new CommandDispatcher([]), new RecordingLogger()) { SandboxControl = control },
            new("SandboxSdk", Path.GetTempPath()));
        var access = new SandboxAccessPolicy(SandboxAccessMode.Permission, "fixture.arena");
        var result = await scope.Sandboxes.CreateAsync(new WorldId("arena"), access, playerCapacity: 4);
        Assert.That(result.IsSuccess, Is.True);
        Assert.That(control.Created!.WorldId, Is.EqualTo("arena"));
        Assert.That(control.Created.Access, Is.EqualTo(access));
        Assert.That(control.Created.Persistence, Is.EqualTo(SandboxPersistenceMode.Temporary));
        Assert.That(control.Created.PlayerCapacity, Is.EqualTo(4));
        Assert.That(control.Created.SscMode, Is.EqualTo(SandboxSscMode.Inherit));
    }

    private sealed class FakeControl(params SandboxStatus[] statuses) : ISandboxControlService
    {
        public IReadOnlyList<SandboxStatus> Statuses { get; set; } = statuses;
        public IReadOnlyList<SandboxStatus> Snapshot() => Statuses;
        public SandboxCreateRequest? Created { get; private set; }
        public ValueTask<SandboxOperationResult> CreateAsync(SandboxCreateRequest request, CancellationToken cancellationToken = default)
        {
            Created = request;
            return ValueTask.FromResult(new SandboxOperationResult(SandboxOperationStatus.Applied));
        }
        public ValueTask<SandboxOperationResult> StartAsync(WorldId worldId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<SandboxOperationResult> StopAsync(WorldId worldId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<SandboxOperationResult> RestartAsync(WorldId worldId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<SandboxOperationResult> ResetAsync(WorldId worldId, string? replacementSource = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<SandboxOperationResult> DestroyAsync(WorldId worldId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class RecordingLogger : IOperationsLogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<(string Source, string Text)> Entries { get; } = new();
        public void Log(
            OperationsLogLevel level,
            string source,
            string text,
            Exception? exception = null,
            string? correlationId = null) => Entries.Enqueue((source, text));
    }
}
