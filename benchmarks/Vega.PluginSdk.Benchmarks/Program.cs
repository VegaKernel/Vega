using System.Diagnostics;
using System.Text.Json;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Worlds;
using Vega.Core.Events;
using Vega.Core.Messaging;
using Vega.Core.Modules;
using Vega.PluginSdk;

if (args.Contains("--chat", StringComparer.Ordinal))
{
    MeasurePublicChat();
    return;
}

if (args.Contains("--background-only", StringComparer.Ordinal))
{
    await PluginTaskPressure.MeasureBackgroundOnlyAsync();
    return;
}

if (args.Contains("--result-delivery", StringComparer.Ordinal))
{
    await PluginTaskPressure.MeasureDeliveryAsync();
    return;
}

if (args.Contains("--task-pressure", StringComparer.Ordinal))
{
    await PluginTaskPressure.RunAsync();
    return;
}

const int iterations = 5_000_000;
const int warmupIterations = 100_000;
var directRegistry = new RecordingRegistry();
var facadeRegistry = new RecordingRegistry();
var directLifecycle = new RecordingLifecycle();
var facadeLifecycle = new RecordingLifecycle();
var handler = new NoOpCommand();
var joinCount = 0;
var worldEvents = new WorldGameplayEventHub();
var scope = new HotModuleRegistrationScope(
    new(facadeRegistry, new NullLogger())
    {
        Players = new(Lifecycle: facadeLifecycle),
        World = new(Events: worldEvents)
    },
    new("Vega.Benchmarks.PluginSdk", Path.Combine(Path.GetTempPath(), "vega-plugin-sdk-benchmark")));
IVegaPluginContext plugin = scope;
using IDisposable directRegistration = directRegistry.Register(handler);
plugin.Commands.Register(handler);
Action<PlayerSessionOpened> joined = _ => joinCount++;
directLifecycle.Opened += joined;
plugin.Players.OnJoined(joined);

if (!ReferenceEquals(handler, directRegistry.Handler) ||
    !ReferenceEquals(joined, directLifecycle.Handler) ||
    facadeRegistry.Handler is null || facadeLifecycle.Handler is null ||
    ReferenceEquals(handler, facadeRegistry.Handler) || ReferenceEquals(joined, facadeLifecycle.Handler))
{
    throw new InvalidOperationException("The plugin facade must register guarded command and lifecycle callbacks.");
}

var invocation = new CommandInvocation("noop", [], new Principal(), new Output());
ICommandHandler directCommandHandler = directRegistry.Handler!;
ICommandHandler facadeCommandHandler = facadeRegistry.Handler!;
var directCommand = MeasureCommand(directCommandHandler);
var facadeCommand = MeasureCommand(facadeCommandHandler);
plugin.Commands.Register("delegate-noop", "", _ => CommandExecutionResult.Success);
var delegateCommand = MeasureCommand(facadeRegistry.Handler!);
var inventory = plugin.CustomItems;
var capabilityAccess = Measure(() =>
{
    if (plugin.World.Current != WorldId.Primary || !ReferenceEquals(inventory, plugin.CustomItems))
        throw new InvalidOperationException("World and inventory must stay bound to the activation.");
});
var opened = new PlayerSessionOpened(PlayerSessionId.New(), new PlayerId(1), "player", DateTimeOffset.UtcNow);
var directHook = MeasureHook(directLifecycle);
var facadeHook = MeasureHook(facadeLifecycle);
var killed = new NpcKilledEvent(new(WorldId.Primary, 7, 1, 22, new(100, 100), 0, false, false));
var worldEventProbe = Measure(() => { if (worldEvents.HasSubscribers<NpcKilledEvent>()) worldEvents.Publish(killed); });
int npcCount = 0;
plugin.World.Npcs.Events.OnNpcKilled(_ => npcCount++);
var worldEventDispatch = Measure(() => { if (worldEvents.HasSubscribers<NpcKilledEvent>()) worldEvents.Publish(killed); });
plugin.World.Npcs.Events.AllowNpcTransform(_ => true);
var transform = new NpcTransformingEvent(killed.Npc, 23);
var worldPolicyDispatch = Measure(() => { if (worldEvents.HasPolicies<NpcTransformingEvent>() && !worldEvents.Allows(transform)) throw new InvalidOperationException(); });

if (joinCount != 2 * (iterations + warmupIterations) || npcCount != iterations + warmupIterations || scope.Faults.Count != 0 ||
    facadeCommand.AllocatedBytes > 4096 || facadeHook.AllocatedBytes > 4096 || worldEventProbe.AllocatedBytes > 4096 ||
    worldEventDispatch.AllocatedBytes > 4096 || worldPolicyDispatch.AllocatedBytes > 4096)
    throw new InvalidOperationException($"Guarded success path verification failed: joins={joinCount}, npc={npcCount}, faults={scope.Faults.Count}, " +
        $"allocated bytes: command={facadeCommand.AllocatedBytes}, join={facadeHook.AllocatedBytes}, empty event={worldEventProbe.AllocatedBytes}, " +
        $"event={worldEventDispatch.AllocatedBytes}, policy={worldPolicyDispatch.AllocatedBytes}.");

await scope.DisposeAsync();
if (worldEvents.HasSubscribers<NpcKilledEvent>() || worldEvents.HasPolicies<NpcTransformingEvent>())
    throw new InvalidOperationException("World callbacks were retained after plugin disposal.");
directLifecycle.Opened -= joined;
Console.WriteLine(JsonSerializer.Serialize(new
{
    Runtime = Environment.Version.ToString(),
    Iterations = iterations,
    WarmupIterations = warmupIterations,
    Command = new { Direct = directCommand, Facade = facadeCommand, Delegate = delegateCommand },
    PlayerJoinHook = new { Direct = directHook, Facade = facadeHook },
    WorldEvent = new { EmptyProbe = worldEventProbe, GuardedDispatch = worldEventDispatch, GuardedPolicy = worldPolicyDispatch },
    CapabilityAccess = capabilityAccess,
    DispatchWrapperInserted = true,
    GuardedSuccessPathsVerified = true,
    ManualLifetimeCallsRequired = 0,
    JoinCallbacksObserved = joinCount
}, new JsonSerializerOptions { WriteIndented = true }));

static void MeasurePublicChat()
{
    const int count = 50_000;
    var audience = Enumerable.Range(0, 255).Select(i =>
        new PlayerSnapshot(new(i), $"P{i:D3}", false, 100, 100, 20, 20, new(0, 0), false, 0)
        { SessionId = PlayerSessionId.New() }).ToArray();
    var context = new ChatMessageContext(WorldId.Primary, audience[0], "hello", audience);
    var chat = new ChatPipeline();
    chat.BeforePublicChat += _ => ChatTextPolicyDecision.Allow;
    chat.BeforeChatMessage += _ => ChatTextPolicyDecision.Allow;
    var presentation = new Vega.Contracts.Authorization.GroupChatPresentation("[VIP]", "", "4499CC");
    chat.ResolveChatPresentation += _ => ChatPresentationDecision.Replace(presentation);
    int observed = 0;
    chat.Accepted += value => observed += value.Recipients.Count;

    void Send()
    {
        var result = chat.Process(context);
        if (!result.Allowed || result.Deliveries.Count != audience.Length ||
            result.Deliveries[0].Content != "[VIP]P000: hello" ||
            result.Deliveries[^1].RecipientId != audience[^1].Id ||
            result.Deliveries[^1].Color != new ChatColor(68, 153, 204))
            throw new InvalidOperationException("Chat presentation or recipients changed.");
        chat.ObserveAccepted(context, result);
    }
    for (int i = 0; i < 15_000; i++) Send();
    observed = 0;
    long allocated = GC.GetAllocatedBytesForCurrentThread();
    long start = Stopwatch.GetTimestamp();
    for (int i = 0; i < count; i++) Send();
    double ns = Stopwatch.GetElapsedTime(start).TotalNanoseconds / count;
    long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
    if (observed != count * audience.Length) throw new InvalidOperationException("Missing chat observations.");
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        Messages = count, Recipients = observed, NanosecondsPerMessage = ns, BytesPerMessage = (double)bytes / count
    }));
}

Measurement Measure(Action action)
{
    // All measured paths, including lifecycle/event/policy dispatch, must be warm
    // before steady-state allocation probes. Warmup callbacks are still counted.
    for (var index = 0; index < warmupIterations; index++) action();
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    long allocated = GC.GetAllocatedBytesForCurrentThread();
    long started = Stopwatch.GetTimestamp();
    for (var index = 0; index < iterations; index++)
    {
        action();
    }

    return new Measurement(
        Stopwatch.GetElapsedTime(started).TotalNanoseconds / iterations,
        GC.GetAllocatedBytesForCurrentThread() - allocated);
}

Measurement MeasureCommand(ICommandHandler target) => Measure(() =>
    target.ExecuteAsync(invocation, CancellationToken.None).GetAwaiter().GetResult());

Measurement MeasureHook(RecordingLifecycle target) => Measure(() => target.Raise(opened));

readonly record struct Measurement(double NanosecondsPerCall, long AllocatedBytes);

sealed class RecordingRegistry : ICommandRegistry
{
    public ICommandHandler? Handler { get; private set; }

    public IDisposable Register(ICommandHandler handler)
    {
        Handler = handler;
        return new Registration(this);
    }

    private sealed class Registration(RecordingRegistry owner) : IDisposable
    {
        public void Dispose() => owner.Handler = null;
    }
}

sealed class RecordingLifecycle : IPlayerSessionLifecycle
{
    public event Action<PlayerSessionOpened>? Opened;
    public event Action<PlayerSessionClosed>? Closed
    {
        add { }
        remove { }
    }

    public Action<PlayerSessionOpened>? Handler => Opened;
    public void Raise(PlayerSessionOpened opened) => Opened?.Invoke(opened);
}

sealed class NoOpCommand : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("noop", [], []);

    public ValueTask<CommandExecutionResult> ExecuteAsync(
        CommandInvocation invocation,
        CancellationToken cancellationToken) => ValueTask.FromResult(CommandExecutionResult.Success);
}

sealed class Principal : ICommandPrincipal
{
    public string Name => "benchmark";
    public bool IsServer => true;
    public bool HasPermission(string permission) => true;
}

sealed class Output : ICommandOutput
{
    public ValueTask InfoAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    public ValueTask SuccessAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    public ValueTask WarningAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    public ValueTask ErrorAsync(string message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}

sealed class NullLogger : IOperationsLogger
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
