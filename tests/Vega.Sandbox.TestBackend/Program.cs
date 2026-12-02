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

if (args is ["--vega-generate-wipe", var generatedWorld, var size, var mode, var evil, var seed, var name])
{
    await File.WriteAllTextAsync(generatedWorld, $"{size}:{mode}:{evil}:{seed}:{name}");
    File.WriteAllText(generatedWorld + ".ready", "1");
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
    if (source?.InstanceId is not Guid generation || player is null) { Environment.ExitCode = 1; return; }
    byte[] key = Convert.FromBase64String(File.ReadAllText(Path.Combine(serverRoot, "data", "sandboxes", "control.key")).Trim());
    var response = await SandboxPipeProtocol.ExchangeAsync(WorldId.Primary, Guid.Empty, source.Descriptor.WorldId,
        generation, key, SandboxPipeOperation.MovePlayer, null, deadline.Token, new(player.Id, player.SessionId, new(targetWorld)));
    Console.WriteLine(response.Transfer?.Applied == true ? "OPERATOR MOVE OK" : response.Transfer?.ErrorCode ?? "OPERATOR MOVE FAILED");
    Environment.ExitCode = response.Transfer?.Applied == true ? 0 : 1;
    return;
}

SandboxBackendLaunchOptions launch = SandboxBackendLaunchOptions.Parse(args);
Console.InputEncoding = OperatingSystem.IsWindows() ? System.Text.Encoding.Unicode : System.Text.Encoding.UTF8;
File.WriteAllText(Path.Combine(Environment.CurrentDirectory, "backend-working-directory.txt"), Environment.CurrentDirectory);
File.WriteAllLines(Path.Combine(Environment.CurrentDirectory, "backend-arguments.txt"), launch.ServerArguments);
File.WriteAllText(Path.Combine(Environment.CurrentDirectory, "primary-port.txt"), launch.PrimaryPort.ToString());
var fixturePlayers = new FixturePlayers(launch);
using var reporter = new SandboxBackendReporter(
    launch,
    new ReadyLifecycle(),
    new ReadyServer(),
    fixturePlayers);
string baseDirectory = Directory.GetParent(launch.StatusPath)!.Parent!.Parent!.Parent!.Parent!.FullName;
var stop = new TestControl();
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
    });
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
    if (await input is not { } line) break;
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
