using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Runtime;
using Vega.Sandboxes;
using Vega.Sandboxes.Transport;
using Vega.Contracts.Cluster;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

// Simulate the typed one-shot native builder contract for supervisor tests. The
// native placement/save path itself is separately exercised in a server smoke.
if (args is ["--vega-build-schematic-template", var baseWorld, var schematic, var destination, _, _, _])
{
    Directory.CreateDirectory(destination);
    await File.WriteAllBytesAsync(Path.Combine(destination, "world.wld"),
        [.. (baseWorld.Length == 0 ? Array.Empty<byte>() : await File.ReadAllBytesAsync(baseWorld)), .. await File.ReadAllBytesAsync(schematic)]);
    if (Path.GetFileName(schematic) != "fail.trschem") File.WriteAllText(Path.Combine(destination, "complete"), "1");
    else Environment.ExitCode = 1;
    return;
}

// Disposable integration fixture: use the same authenticated typed operator IPC
// as the TUI, without driving a physical Windows terminal.
if (args is ["--fixture-operator-move", var serverRoot, var sourceWorld, var playerName, var targetWorld])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    var directory = new SandboxSharedDirectory(serverRoot);
    SandboxStatus? source = null;
    SandboxPlayerPresence? player = null;
    while (!deadline.IsCancellationRequested)
    {
        source = directory.Snapshot().SingleOrDefault(s => s.Descriptor.WorldId.Value == sourceWorld && s.State == SandboxLifecycleState.Ready);
        player = source?.Players.SingleOrDefault(p => p.Name == playerName);
        if (source?.InstanceId is not null && player is not null) break;
        await Task.Delay(150, deadline.Token);
    }
    if (source?.InstanceId is not Guid sourceGeneration || player is null) { Environment.ExitCode = 1; return; }
    byte[] key = Convert.FromBase64String(File.ReadAllText(Path.Combine(serverRoot, "data", "sandboxes", "control.key")).Trim());
    var response = await SandboxPipeProtocol.ExchangeAsync(WorldId.Primary, Guid.Empty, source.Descriptor.WorldId,
        sourceGeneration, key, SandboxPipeOperation.MovePlayer, null, deadline.Token, new(player.Id, player.SessionId, new(targetWorld)));
    Console.WriteLine(response.Transfer?.Applied == true ? "OPERATOR MOVE OK" : response.Transfer?.ErrorCode ?? "OPERATOR MOVE FAILED");
    Environment.ExitCode = response.Transfer?.Applied == true ? 0 : 1;
    return;
}

// The real-world smoke reads every built-in page using the same bounded IPC as the TUI.
if (args is ["--fixture-operator-inspect", var inspectionRoot, var inspectionWorld])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    var directory = new SandboxSharedDirectory(inspectionRoot);
    var id = new WorldId(inspectionWorld);
    SandboxStatus? status = null;
    while (status is null)
    {
        status = directory.Snapshot().SingleOrDefault(s => s.Descriptor.WorldId == id && s.State == SandboxLifecycleState.Ready);
        if (status is null) await Task.Delay(200, deadline.Token);
    }
    byte[] key = Convert.FromBase64String(File.ReadAllText(Path.Combine(inspectionRoot, "data", "sandboxes", "control.key")).Trim());
    foreach (var kind in Enum.GetValues<WorldInspectionKind>())
    {
        SandboxInspectionSnapshot? result;
        do
        {
            var response = await SandboxPipeProtocol.ExchangeAsync(WorldId.Primary, Guid.Empty, id,
                status.InstanceId!.Value, key, SandboxPipeOperation.Inspect, null, deadline.Token, inspection: new(kind));
            result = response.Inspection;
            if (result is not null && (kind == WorldInspectionKind.Console ? result.Logs is { Count: > 0 } :
                result.Text is { } text && !text.Contains("Waiting for the game thread", StringComparison.OrdinalIgnoreCase))) break;
            await Task.Delay(350, deadline.Token);
        } while (!deadline.IsCancellationRequested);
        if (result is null || result.WorldId != id || result.InstanceId != status.InstanceId || result.Kind != kind)
            throw new InvalidDataException("Unexpected inspection response.");
        if (kind == WorldInspectionKind.World && (result.Text is null || !result.Text.Contains(status.Descriptor.DisplayName, StringComparison.Ordinal)))
            throw new InvalidDataException("The remote world page did not identify the expected native world.");
        Console.WriteLine(kind == WorldInspectionKind.Console ? $"Console: {result.Logs!.Count} records" : $"{kind}: {result.Text}");
    }
    Console.WriteLine("REMOTE INSPECTION OK");
    return;
}

// The supervisor lives in a disposable fixture process so its abrupt exit
// can be tested without ever terminating the NUnit runner.
if (args is ["--fixture-orphan-parent", var root])
{
    string world = Path.Combine(root, "source.wld");
    await File.WriteAllBytesAsync(world, [1]);
    using var supervisor = new SandboxControlService(root, SandboxOptions.Default, new QuietLogger(),
        typeof(TestControl).Assembly.Location);
    var id = new WorldId("orphan");
    var created = await supervisor.CreateAsync(new(id.Value, id.Value, world, SandboxPersistenceMode.Persistent,
        8, new(SandboxAccessMode.Public), null, SandboxSscMode.Disabled, new HashSet<string>()));
    if (!created.IsSuccess) { Console.WriteLine(created.Message); Environment.ExitCode = 1; return; }
    var started = await supervisor.StartAsync(id);
    if (!started.IsSuccess || started.Sandbox?.ProcessId is not int pid)
    { Console.WriteLine(started.Message); Environment.ExitCode = 1; return; }
    Console.WriteLine($"CHILD:{pid}");
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return;
}

SandboxBackendLaunchOptions launch = SandboxBackendLaunchOptions.Parse(args);
using var parentLifetime = await SandboxParentLifetime.ConnectAsync(launch);
launch = parentLifetime.Launch;
File.WriteAllLines("backend-modules.txt", launch.EnabledModules.Order().Concat(
    launch.ServerPlugins?.Order().Select(name => "plugin:" + name) ?? ["inherit"]));
if (launch.Generation is { } generationPlan)
{
    if (launch.WorldId.Value == "hold-generation")
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        File.WriteAllText("generating", Environment.ProcessId.ToString());
        while (!File.Exists("continue-generation")) await Task.Delay(50, deadline.Token);
    }
    int worldIndex = Array.IndexOf(launch.ServerArguments.ToArray(), "-world");
    string generatedWorld = launch.ServerArguments[worldIndex + 1];
    if (File.Exists(generatedWorld)) throw new InvalidOperationException("A generation launch must not overwrite an existing world.");
    await File.WriteAllTextAsync(generatedWorld, $"{generationPlan.Size}:{generationPlan.Difficulty}:{generationPlan.Evil}:{generationPlan.Seed}:{launch.GeneratedWorldName}");
    File.WriteAllText(Path.Combine(Environment.CurrentDirectory, "generation-process.txt"), Environment.ProcessId.ToString());
}
Console.InputEncoding = OperatingSystem.IsWindows() ? System.Text.Encoding.Unicode : System.Text.Encoding.UTF8;
File.WriteAllText(Path.Combine(Environment.CurrentDirectory, "backend-working-directory.txt"), Environment.CurrentDirectory);
File.WriteAllLines(Path.Combine(Environment.CurrentDirectory, "backend-arguments.txt"), launch.ServerArguments);
File.WriteAllText(Path.Combine(Environment.CurrentDirectory, "primary-port.txt"), launch.PrimaryPort.ToString());
if (launch.WorldId.Value == "move-source")
{
    Console.WriteLine("Fixture child stdout should stay in its own log.");
    Console.Error.WriteLine("Fixture child stderr should stay in its own log.");
}
var fixturePlayers = new FixturePlayers(launch);
using var reporter = new SandboxBackendReporter(
    launch,
    new ReadyLifecycle(),
    new ReadyServer(),
    fixturePlayers);
string baseDirectory = Directory.GetParent(launch.StatusPath)!.Parent!.Parent!.Parent!.Parent!.FullName;
var stop = new TestControl();
parentLifetime.Bind(stop);
var notifications = new TestNotifications();
using var transport = new SandboxPipeTransport(baseDirectory, launch, new SandboxSharedDirectory(baseDirectory),
    notifications, new QuietLogger(), reporter.Snapshot, stop, async (source, target, token) =>
    {
        if (!fixturePlayers.TryGet(source.Id, out var player) || player is null || !source.Matches(player))
            return new(false, "sandbox.transfer.player_not_found");
        await File.WriteAllTextAsync(Path.Combine(Environment.CurrentDirectory, "backend-move.txt"),
            $"{source.Id.Slot}:{source.SessionId}:{target}", token);
        await Task.Delay(TimeSpan.FromSeconds(3), token);
        return new(true);
    }, persistenceChanged: change => File.WriteAllText(Path.Combine(Environment.CurrentDirectory, "backend-persistence-hint.txt"), ((byte)change).ToString()));
notifications.Transport = transport;
if (launch.WorldId.Value.StartsWith("crash", StringComparison.OrdinalIgnoreCase))
{
    await Task.Delay(750);
    return;
}

while (!stop.Stopped.Task.IsCompleted)
{
    var input = Task.Run(() => Console.In.ReadLine());
    if (await Task.WhenAny(input, stop.Stopped.Task) != input) break;
    if (await input is not { } line)
    {
        // A real headless Terraria game loop can outlive stdin EOF. Exercise
        // the parent lease independently of redirected console input.
        if (launch.WorldId.Value == "orphan") await stop.Stopped.Task;
        break;
    }
    if (line.StartsWith("off", StringComparison.OrdinalIgnoreCase))
    {
        File.WriteAllText(Path.Combine(Environment.CurrentDirectory, "backend-graceful-stop.txt"), line);
        break;
    }
}

internal sealed class TestControl : IServerControl
{
    public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ValueTask SaveAsync(CancellationToken token = default) => ValueTask.CompletedTask;
    public ValueTask ShutdownAsync(string reason, CancellationToken token = default)
    {
        File.WriteAllText(Path.Combine(Environment.CurrentDirectory, "backend-graceful-stop.txt"), "off " + reason);
        Stopped.TrySetResult();
        return ValueTask.CompletedTask;
    }
}

internal sealed class QuietLogger : IOperationsLogger
{
    public void Log(OperationsLogLevel level, string source, string message, Exception? exception = null, string? correlationId = null) { }
}

internal sealed class TestNotifications : IClusterEventHandler<PluginClusterNotification>
{
    public SandboxPipeTransport? Transport { get; set; }
    public async ValueTask HandleAsync(ClusterEnvelope<PluginClusterNotification> envelope, CancellationToken cancellationToken)
    {
        if (envelope.Message.Topic == "fixture-slow")
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            return;
        }
        File.WriteAllBytes(Path.Combine(Environment.CurrentDirectory, "backend-notification.json"), envelope.Message.Payload);
        File.WriteAllText(Path.Combine(Environment.CurrentDirectory, "backend-notification-source.txt"), envelope.Metadata.SenderServerId.Value);
        if (envelope.Message.Topic == "fixture-relay")
        {
            var destination = System.Text.Json.JsonSerializer.Deserialize<string>(envelope.Message.Payload)!;
            var result = await Transport!.SendAsync(new(destination), envelope.Message with { Topic = "fixture-delivered" }, cancellationToken);
            if (!result.IsDelivered) throw new InvalidOperationException("Fixture relay failed.");
        }
    }
}

internal sealed class ReadyLifecycle : IRuntimeLifecycle
{
    public RuntimeLifecycleStage CurrentStage => RuntimeLifecycleStage.FullyWarmed;
    public TimeSpan Elapsed => TimeSpan.FromSeconds(1);
    public event Action<RuntimeLifecycleTransition>? Transitioned { add { } remove { } }
}

internal sealed class ReadyServer : IServerRuntimeStateReader
{
    public ServerRuntimeStateSnapshot Read() => new("test", 8, 7780, true, 60, DateTimeOffset.UtcNow);
}

internal sealed class FixturePlayers(SandboxBackendLaunchOptions launch) : IPlayerDirectory
{
    private readonly PlayerSnapshot[] players = launch.WorldId.Value == "move-source"
        ? Enumerable.Range(0, 255).Select(i => new PlayerSnapshot(new(i), new string('\u0416', 15) + i,
            false, 100, 100, 20, 20, new(0, 0), false, 0)
            { WorldId = launch.WorldId, SessionId = PlayerSessionId.New() }).ToArray()
        : [];
    public IReadOnlyList<PlayerSnapshot> SnapshotOnlinePlayers() => players;
    public bool TryGet(PlayerId playerId, out PlayerSnapshot? player)
    { player = players.FirstOrDefault(p => p.Id == playerId); return player is not null; }
    public bool TryFindExact(string name, out PlayerSnapshot? player)
    { player = players.FirstOrDefault(p => p.Name == name); return player is not null; }
}
