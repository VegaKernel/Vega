using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.NoEmit;
using Vega.Contracts.Networking;
using Vega.Contracts.Worlds;
using Vega.Core.Events;

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args,
    ManualConfig.Create(DefaultConfig.Instance).AddJob(Job.ShortRun
        .WithToolchain(InProcessNoEmitToolchain.Instance)));

[MemoryDiagnoser]
public class InboundDispatch
{
    private const int Connections = 255;
    private const int PacketsPerConnection = 16;
    private const int BatchSize = Connections * PacketsPerConnection;
    private readonly InboundPacketRate[] rates = Enumerable.Range(0, BatchSize)
        .Select(i => new InboundPacketRate(new(i % Connections), (byte)(i % 4 == 0 ? 13 : 4), 1, 1))
        .ToArray();
    private WorldGameplayEventHub hub = null!;
    private IDisposable? general;
    private IDisposable? specific;

    [Params("Empty", "Global", "Specific", "Both")]
    public string Policies { get; set; } = "Empty";

    [GlobalSetup]
    public void Setup()
    {
        hub = new WorldGameplayEventHub();
        if (Policies is "Global" or "Both")
            general = hub.SubscribePolicy<InboundPacketRate>(rate => rate.TotalCount > 0);
        if (Policies is "Specific" or "Both")
            specific = hub.SubscribeInboundPolicy(13, frame => frame.PayloadLength == 16);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        general?.Dispose();
        specific?.Dispose();
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public int Evaluate()
    {
        int accepted = 0;
        foreach (var rate in rates)
            if (hub.AllowsInbound(new(rate, 16))) accepted++;
        return accepted;
    }
}

/// <summary>Models the no-subscriber gate executed by the native committed tile observer.</summary>
[MemoryDiagnoser]
public class TileObservationGate
{
    private readonly IWorldGameplayEvents hub = new WorldGameplayEventHub();

    [Benchmark]
    public bool HasTileObserver() => hub.HasNativeTileObservers();
}
