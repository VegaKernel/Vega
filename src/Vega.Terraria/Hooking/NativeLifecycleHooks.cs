using TerrariaRuntime;
using Vega.Contracts.Runtime;
using Vega.Contracts.Operations;
using Vega.Terraria.Worlds;
using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Worlds;
using HookWorldFile = HookEvents.Terraria.IO.WorldFile;
using HookWorldGen = HookEvents.Terraria.WorldGen;

namespace Vega.Terraria.Hooking;

/// <summary>
/// Vega-owned TerrariaRuntime lifecycle hooks. These hooks observe Terraria directly and do not
/// depend on an external server API or a legacy hook manager.
/// </summary>
internal sealed class NativeLifecycleHooks : IDisposable
{
    private readonly IRuntimeLifecycleController lifecycle;
    private readonly WorldSpawnDefaults spawn;
    private readonly IOperationsLogger logger;
    private readonly Action<string>? beforeLocalWorldLoad;
    private bool attached;

    public NativeLifecycleHooks(IRuntimeLifecycleController lifecycle, WorldSpawnDefaults spawn, IOperationsLogger logger, Action<string>? beforeLocalWorldLoad = null)
    {
        this.lifecycle = lifecycle;
        this.spawn = spawn;
        this.logger = logger;
        this.beforeLocalWorldLoad = beforeLocalWorldLoad;
    }

    public void Attach()
    {
        if (attached)
        {
            return;
        }

        HookWorldFile.LoadWorld += OnWorldLoadStarted;
        HookWorldGen.GenerateWorld += OnWorldGenerationStarted;
        Hooks.Main.DedicatedWorldReady += OnDedicatedWorldReady;
        Hooks.Main.DedicatedWorldStopping += OnDedicatedWorldStopping;
        attached = true;
    }

    public void Dispose()
    {
        if (!attached)
        {
            return;
        }

        HookWorldFile.LoadWorld -= OnWorldLoadStarted;
        HookWorldGen.GenerateWorld -= OnWorldGenerationStarted;
        Hooks.Main.DedicatedWorldReady -= OnDedicatedWorldReady;
        Hooks.Main.DedicatedWorldStopping -= OnDedicatedWorldStopping;
        attached = false;
    }

    private void OnWorldLoadStarted(object? sender, HookWorldFile.LoadWorldEventArgs args)
    {
        if (global::Terraria.Main.ActiveWorldFileData is { IsCloudSave: false } world) beforeLocalWorldLoad?.Invoke(world.Path);
        AdvanceToWorldLoading();
    }

    private void OnWorldGenerationStarted(object? sender, HookWorldGen.GenerateWorldEventArgs args) =>
        AdvanceToWorldLoading();

    private void AdvanceToWorldLoading()
    {
        if (lifecycle.CurrentStage == RuntimeLifecycleStage.ModulesRegistered)
        {
            lifecycle.Advance(RuntimeLifecycleStage.WorldLoading);
        }
    }

    private void OnDedicatedWorldReady()
    {
        global::Terraria.NPC.defaultSpawnRate = spawn.DefaultSpawnRate;
        global::Terraria.NPC.defaultMaxSpawns = spawn.DefaultMaximumSpawns;
        if (lifecycle.CurrentStage != RuntimeLifecycleStage.WorldLoading)
        {
            return;
        }

        int signs = TerrariaWorldTileService.RestoreLegacySignsOnLoad();
        if (signs > 0)
            logger.Log(OperationsLogLevel.Warning, "world", ServerText($"Restored {signs} legacy announcement box registrations."));
        var repair = TerrariaWorldTileService.RestoreMissingContainersOnLoad();
        if (repair.ErrorCode is not null)
            logger.Log(OperationsLogLevel.Error, "world", ServerText($"Container registration failed ({repair.ErrorCode})."));
        else if (repair.Changed > 0)
            logger.Log(OperationsLogLevel.Warning, "world",
                ServerText($"Created empty storage for {repair.Changed} containers missing records in the loaded world."));

        lifecycle.Advance(RuntimeLifecycleStage.WorldReady);
        lifecycle.Advance(RuntimeLifecycleStage.NetworkReady);

        // Vega has no native warmup tasks yet. These transitions become asynchronous
        // once the module startup pipeline introduced by ADR 0017 is implemented.
        lifecycle.Advance(RuntimeLifecycleStage.BackgroundWarmup);
        lifecycle.Advance(RuntimeLifecycleStage.FullyWarmed);
    }

    private void OnDedicatedWorldStopping()
    {
        if (lifecycle.CurrentStage >= RuntimeLifecycleStage.WorldLoading)
            lifecycle.Advance(RuntimeLifecycleStage.Stopping);
    }
}
