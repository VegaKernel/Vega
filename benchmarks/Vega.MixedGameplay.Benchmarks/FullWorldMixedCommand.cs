using System.Diagnostics;
using System.Diagnostics.Tracing;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Chat;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.Localization;
using Terraria.Net;
using Terraria.Net.Sockets;
using Terraria.Utilities;
using TerrariaRuntime;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;
using Vega.Core.Messaging;
using Vega.Modules.Mentions;
using Vega.PluginSdk;

namespace Vega.MixedGameplay.Benchmarks;

// Disposable test-only world fixture. Unlike mixedbench, this never calls a
// re-entrant Main.Update or manually advances NPC AI: native dedicated ticks
// run normally between each scheduled injection. No client sends ingress.
internal sealed class FullWorldMixedCommand(IVegaPluginContext plugin) : ICommandHandler
{
    private int active;
    public CommandDescriptor Descriptor { get; } = new("fullworldbench", [], [], Syntax: "fullworldbench <ticks> <recording|ordered|native>");

    public ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (!invocation.Principal.IsServer || invocation.Arguments.Count != 2 ||
            !int.TryParse(invocation.Arguments[0], out int ticks) || ticks is < 120 or > 3600 ||
            invocation.Arguments[1] is not ("recording" or "ordered" or "native") || Interlocked.Exchange(ref active, 1) != 0)
            return ValueTask.FromResult(CommandExecutionResult.Failed("benchmark.invalid_arguments_or_active"));
        string transport = invocation.Arguments[1];
        int playerCount = 255;
        if (Environment.GetEnvironmentVariable("VEGA_BENCH_PLAYER_COUNT") is { } count &&
            (!int.TryParse(count, out playerCount) || playerCount is < 1 or > 255))
        {
            Volatile.Write(ref active, 0);
            return ValueTask.FromResult(CommandExecutionResult.Failed("benchmark.invalid_player_count"));
        }
        int botCount = 0;
        if (Environment.GetEnvironmentVariable("VEGA_BENCH_BOT_COUNT") is { } bots &&
            (!int.TryParse(bots, out botCount) || botCount is < 0 or > 32 || playerCount + botCount > 255))
        {
            Volatile.Write(ref active, 0);
            return ValueTask.FromResult(CommandExecutionResult.Failed("benchmark.invalid_bot_count"));
        }
        bool posted = plugin.Tasks.Post(() =>
        {
            Trial? trial = null;
            try
            {
                trial = new(ticks, transport, playerCount, botCount, plugin, () => Volatile.Write(ref active, 0));
                trial.Start();
            }
            catch (Exception ex)
            {
                trial?.Dispose();
                Volatile.Write(ref active, 0);
                Write(new { Error = ex.ToString() });
            }
        });
        if (!posted) Volatile.Write(ref active, 0);
        return ValueTask.FromResult(posted ? CommandExecutionResult.Success : CommandExecutionResult.Failed("benchmark.dispatcher_unavailable"));
    }

    private static void Write(object result) => BenchmarkReport.Write("fullworld-optimized.json", result);

    private sealed class DrainProbe : EventListener
    {
        public int Steps;
        public long Elapsed;
        public int ObservedDrains;
        public int ActorUpdates, IntentUpdates;
        public long Controls, PlayerUpdate, ProjectileCache, Replication, Intent;
        public void ResetBotTick() => (ActorUpdates, IntentUpdates, Controls, PlayerUpdate, ProjectileCache, Replication, Intent) =
            (0, 0, 0, 0, 0, 0, 0);
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Vega-GameThread" ||
                Environment.GetEnvironmentVariable("VEGA_BENCH_PROFILE_BOTS") == "1" &&
                source.Name is "TerrariaRuntime-ServerActors" or "Vega-Bots")
                EnableEvents(source, EventLevel.Verbose);
        }
        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventId != 1) return;
            switch (e.EventSource.Name)
            {
                case "Vega-GameThread":
                    ObservedDrains++;
                    Steps += (int)e.Payload![0]!;
                    Elapsed += (long)e.Payload[1]!;
                    break;
                case "TerrariaRuntime-ServerActors":
                    ActorUpdates++;
                    Controls += (long)e.Payload![0]!;
                    PlayerUpdate += (long)e.Payload[1]!;
                    ProjectileCache += (long)e.Payload[2]!;
                    Replication += (long)e.Payload[3]!;
                    break;
                case "Vega-Bots":
                    IntentUpdates += (int)e.Payload![0]!;
                    Intent += (long)e.Payload[1]!;
                    break;
            }
        }
    }

    private sealed class Trial(int ticks, string transport, int playerCount, int botCount, IVegaPluginContext plugin, Action finished) : IDisposable
    {
        private const int Warmup = 300;
        private const int RandomSeed = 20261209;
        private UnifiedRandom? originalRandom;
        private int Players => playerCount;
        private readonly List<(IPluginBot Bot, ServerPlayerActor Actor)> bots = [];
        private readonly bool idleBots = Environment.GetEnvironmentVariable("VEGA_BENCH_IDLE_BOTS") == "1";
        private readonly bool profileBots = Environment.GetEnvironmentVariable("VEGA_BENCH_PROFILE_BOTS") == "1";
        private readonly double[] botControlsMs = new double[ticks], botPlayerMs = new double[ticks],
            botProjectileCacheMs = new double[ticks], botReplicationMs = new double[ticks], botIntentMs = new double[ticks];
        private long measuredActorUpdates, measuredIntentUpdates;
        private static T Completed<T>(ValueTask<T> operation) => operation.IsCompletedSuccessfully
            ? operation.Result : throw new InvalidOperationException("Expected synchronous game-thread SDK operation in fixture.");
        private readonly Player[] originalPlayers = (Player[])Main.player.Clone();
        private readonly RemoteClient[] originalClients = (RemoteClient[])Netplay.Clients.Clone();
        private readonly bool[] originalBroadcast = NetMessage.buffer.Take(playerCount).Select(b => b.broadcast).ToArray();
        private readonly bool day = Main.dayTime;
        private readonly double time = Main.time;
        private readonly PlayerSnapshot[] snapshots = new PlayerSnapshot[playerCount];
        private readonly PassiveSocket[] sockets = new PassiveSocket[playerCount];
        private readonly ChatPipeline chat = new(decorateAccepted: new MentionRenderer((_, _) => true, _ => "default", _ => { }));
        private readonly double[] nativeMs = new double[ticks], injectMs = new double[ticks], busyMs = new double[ticks], wallPeriods = new double[ticks], pumpMs = new double[ticks], flushMs = new double[ticks];
        private readonly double[] movementMs = new double[ticks], combatMs = new double[ticks], chatMs = new double[ticks], syncMs = new double[ticks];
        private readonly DrainProbe dispatcher = new();
        private readonly int[] dispatched = new int[ticks];
        private readonly long[] completionStamps = new long[ticks];
        private const int WindowSize = 60;
        private readonly TimeSpan[] windowCpu = new TimeSpan[(ticks + WindowSize - 1) / WindowSize];
        private readonly double[] dispatchMs = new double[ticks];
        private readonly double[] movementSendMs = new double[ticks], chatSendMs = new double[ticks];
        private readonly Process process = Process.GetCurrentProcess();
        private PacedLoopbackTransport? loopback;
        private int bossSlot = -1, tick = -Warmup, completed;
        private long startedAt, lastInjection, allocated, movements, attacks, damage, messages;
        private DateTimeOffset measurementStartedUtc;
        private uint lastWorldUpdate;
        private long verifiedWorldUpdates;
        private double previousInject, previousPump, previousFlush;
        private TimeSpan cpu, pause, previousPause;
        private int gen0, gen1, gen2;
        private readonly double[] tickGcPauseMs = new double[ticks];
        private float x, y;
        private bool attached, initialized, disposed;
        private IPluginVisibilityLayer? privateLayer;
        private readonly bool privatePlayers = Environment.GetEnvironmentVariable("VEGA_BENCH_PRIVATE_PLAYERS") == "1";
        private readonly MovementProbe? probe = Environment.GetEnvironmentVariable("VEGA_BENCH_SEND_STAGES") == "1" ? new() : null;

        public void Start()
        {
            if (!Main.dedServ || Main.netMode != 2 || Netplay.Clients.Any(c => c?.IsActive == true))
                throw new InvalidOperationException("A fresh disposable server without real clients is required.");
            initialized = true;
            originalRandom = Main.rand;
            Main.rand = new UnifiedRandom(RandomSeed);
            if (Environment.GetEnvironmentVariable("VEGA_BENCH_PRIVATE_LAYER") == "1")
            {
                privateLayer = plugin.World.FakeProvider.CreateVisibilityLayer("benchmark", []);
                privateLayer.AssignNpc(Main.maxNPCs - 1);
            }
            if (transport != "recording") loopback = new(transport, Players);
            x = Main.spawnTileX * 16; y = Main.spawnTileY * 16 - 250;
            for (int i = 0; i < Players; i++)
            {
                string name = $"P{i:D3}";
                Main.player[i] = new Player { whoAmI = i, active = true, name = name, statLife = 400, statLifeMax = 400, position = new(x, y) };
                var peer = loopback?.GetPeer(i);
                sockets[i] = probe is null ? new PassiveSocket(peer) : new TimedSocket(peer, probe, i);
                var client = new RemoteClient { Id = i };
                client.Activate(sockets[i]); client.State = 10;
                Netplay.Clients[i] = client; NetMessage.buffer[i].broadcast = true;
                snapshots[i] = new(new PlayerId(i), name, false, 400, 400, 200, 200, new PlayerPosition(x,y), false, 0);
            }
            Main.dayTime = false; Main.time = 0;
            bossSlot = NPC.NewNPC(new EntitySource_DebugCommand(), (int)x, (int)y - 90, NPCID.EyeofCthulhu);
            if ((uint)bossSlot >= Main.npc.Length) throw new InvalidOperationException("Boss spawn failed.");
            Main.npc[bossSlot].life = Main.npc[bossSlot].lifeMax = 1_000_000;
            Hooks.Main.DedicatedTickCompleted += OnTick;
            Hooks.Main.DedicatedWorldStopping += Dispose;
            attached = true;
        }

        private void CreateGuard()
        {
            int i = bots.Count;
            var bot = Completed(plugin.World.Bots.CreateAsync($"BenchBot{i:D2}", new(x + (i % 8) * 32, y)));
            if (bot is null || Completed(bot.CaptureAsync()) is not { } captured ||
                !ServerPlayerActors.TryGetActor(Main.player[captured.Slot], out var actor))
                throw new InvalidOperationException("Native bot activation failed.");
            bots.Add((bot, actor));
            if (!Completed(bot.SetGodModeAsync(true)) || !idleBots && !Completed(bot.GuardAsync(weapon: BotWeaponPolicy.Melee)))
                throw new InvalidOperationException("Native bot guard setup failed.");
        }

        private void OnTick(TimeSpan nativeDuration)
        {
            try
            {
                long now = Stopwatch.GetTimestamp();
                // Spread initial profile replication over the warm-up; no setup work
                // is included in the measured interval.
                if (tick < 0 && tick % 4 == 0 && bots.Count < botCount) CreateGuard();
                if (privatePlayers && tick == -Warmup / 2)
                {
                    var online = plugin.Players.Snapshots.Select(SceneSessionObserver.From).ToArray();
                    if (online.Length != Players) throw new InvalidOperationException("Incomplete player directory.");
                    privateLayer = plugin.World.FakeProvider.CreateVisibilityLayer("private-players", online.Where(p => p.Player.Slot % 8 == 0));
                    foreach (var player in online)
                        if (!privateLayer.AssignPlayer(player)) throw new InvalidOperationException("Retired player session.");
                }
                if (tick > 0)
                {
                    int index = tick - 1;
                    uint current = Main.GameUpdateCount;
                    uint updates = unchecked(current - lastWorldUpdate);
                    if (updates != 1 || !Netplay.HasFullyConnectedClients)
                        throw new InvalidOperationException($"Dedicated loop did not run exactly one full native world update (observed {updates}).");
                    lastWorldUpdate = current;
                    verifiedWorldUpdates += updates;
                    var currentPause = GC.GetTotalPauseDuration();
                    tickGcPauseMs[index] = (currentPause - previousPause).TotalMilliseconds;
                    previousPause = currentPause;
                    dispatched[index] = dispatcher.Steps;
                    dispatchMs[index] = Stopwatch.GetElapsedTime(0, dispatcher.Elapsed).TotalMilliseconds;
                    completionStamps[index] = now;
                    nativeMs[index] = nativeDuration.TotalMilliseconds;
                    injectMs[index] = previousInject;
                    pumpMs[index] = previousPump;
                    flushMs[index] = previousFlush;
                    busyMs[index] = nativeMs[index] + previousInject;
                    wallPeriods[index] = Stopwatch.GetElapsedTime(lastInjection, now).TotalMilliseconds;
                    if (profileBots)
                    {
                        measuredActorUpdates += dispatcher.ActorUpdates;
                        measuredIntentUpdates += dispatcher.IntentUpdates;
                        botControlsMs[index] = Stopwatch.GetElapsedTime(0, dispatcher.Controls).TotalMilliseconds;
                        botPlayerMs[index] = Stopwatch.GetElapsedTime(0, dispatcher.PlayerUpdate).TotalMilliseconds;
                        botProjectileCacheMs[index] = Stopwatch.GetElapsedTime(0, dispatcher.ProjectileCache).TotalMilliseconds;
                        botReplicationMs[index] = Stopwatch.GetElapsedTime(0, dispatcher.Replication).TotalMilliseconds;
                        botIntentMs[index] = Stopwatch.GetElapsedTime(0, dispatcher.Intent).TotalMilliseconds;
                    }
                    completed++;
                    if (completed % WindowSize == 0 && completed < ticks)
                        windowCpu[completed / WindowSize - 1] = process.TotalProcessorTime - cpu;
                }
                dispatcher.Steps = 0; dispatcher.Elapsed = 0; dispatcher.ResetBotTick();
                if (tick == ticks) { Finish(now); return; }
                if (tick == 0)
                {
                    if (bots.Count != botCount) throw new InvalidOperationException("Incomplete bot warm-up.");
                    if (privateLayer is not null && plugin.Players.Online.Count != Players)
                        throw new InvalidOperationException("Scene broadcast fixture requires all fixture players in the directory.");
                    loopback?.ResetMeasurement();
                    foreach (var socket in sockets) socket.Reset();
                    allocated = GC.GetTotalAllocatedBytes(true); cpu = process.TotalProcessorTime; previousPause = pause = GC.GetTotalPauseDuration();
                    gen0 = GC.CollectionCount(0); gen1 = GC.CollectionCount(1); gen2 = GC.CollectionCount(2);
                    lastWorldUpdate = Main.GameUpdateCount;
                    startedAt = Stopwatch.GetTimestamp();
                    measurementStartedUtc = DateTimeOffset.UtcNow;
                }
                lastInjection = Stopwatch.GetTimestamp();
                loopback?.Pump();
                previousPump = Stopwatch.GetElapsedTime(lastInjection).TotalMilliseconds;
                long movement = 0, movementSend = 0, combat = 0, chatTime = 0, chatSend = 0;
                NPC boss = Main.npc[bossSlot];
                if (!boss.active) throw new InvalidOperationException("Boss despawned during full-world trial.");
                for (int i = 0; i < Players; i++)
                {
                    var player = Main.player[i];
                    var client = Netplay.Clients[i];
                    if (!client.IsActive || client.State != 10 || !ReferenceEquals(client.Socket, sockets[i]))
                        throw new InvalidOperationException($"Synthetic slot {i} left during full-world trial.");
                    // A passive fixture has no inbound keepalive. Maintain its
                    // synthetic avatar and exercise native world simulation/output.
                    client.TimeOutTimer = 0;
                    player.active = true; player.dead = false; player.statLife = 400; player.immune = true; player.immuneTime = 2;
                    if ((tick + i) % 6 == 0)
                    {
                        long start = Stopwatch.GetTimestamp();
                        float angle = i * .17f + tick * .025f;
                        player.position = new(x + MathF.Cos(angle) * 180, y + MathF.Sin(angle) * 100);
                        player.velocity = Vector2.Zero;
                        long sendStart = Stopwatch.GetTimestamp();
                        bool sample = probe is not null && tick >= 0 && movements % 64 == 0;
                        if (sample) probe!.Begin(sendStart);
                        NetMessage.SendData(MessageID.PlayerControls, -1, i, null, i);
                        long end = Stopwatch.GetTimestamp();
                        if (sample) probe!.End(end, i, privatePlayers);
                        movement += end - start;
                        movementSend += end - sendStart;
                        if (tick >= 0) movements++;
                    }
                    if ((tick + i) % 30 == 0)
                    {
                        long start = Stopwatch.GetTimestamp();
                        int hit = boss.StrikeNPC(20, 0, 1, false, false, i, player);
                        combat += Stopwatch.GetTimestamp() - start;
                        if (tick >= 0) { attacks++; damage += hit; }
                    }
                    if ((tick + i) % 120 == 0)
                    {
                        long start = Stopwatch.GetTimestamp();
                        string content = (i + tick / 120) % 5 == 0 ? $"attack now @P{(i + 1) % Players:D3}!" : "keep moving around the boss";
                        var result = chat.Process(new(WorldId.Primary, snapshots[i], content, snapshots));
                        long sendStart = Stopwatch.GetTimestamp();
                        if (result.RequiresCustomDelivery)
                        {
                            foreach (var item in result.Deliveries)
                                ChatHelper.SendChatMessageToClient(NetworkText.FromLiteral(item.Content), Color.White, item.RecipientId.Slot);
                        }
                        else ChatHelper.BroadcastChatMessage(NetworkText.FromLiteral(result.Deliveries[0].Content), Color.White);
                        long end = Stopwatch.GetTimestamp();
                        chatTime += end - start;
                        chatSend += end - sendStart;
                        if (tick >= 0) messages++;
                    }
                }
                long syncStarted = Stopwatch.GetTimestamp();
                if (tick % 6 == 0) NetMessage.SendData(MessageID.SyncNPC, -1, -1, null, bossSlot);
                long flushStarted = Stopwatch.GetTimestamp();
                loopback?.FlushTick();
                previousFlush = Stopwatch.GetElapsedTime(flushStarted).TotalMilliseconds;
                previousInject = Stopwatch.GetElapsedTime(lastInjection).TotalMilliseconds;
                if (tick >= 0)
                {
                    movementMs[tick] = Stopwatch.GetElapsedTime(0, movement).TotalMilliseconds;
                    combatMs[tick] = Stopwatch.GetElapsedTime(0, combat).TotalMilliseconds;
                    chatMs[tick] = Stopwatch.GetElapsedTime(0, chatTime).TotalMilliseconds;
                    movementSendMs[tick] = Stopwatch.GetElapsedTime(0, movementSend).TotalMilliseconds;
                    chatSendMs[tick] = Stopwatch.GetElapsedTime(0, chatSend).TotalMilliseconds;
                    syncMs[tick] = Stopwatch.GetElapsedTime(syncStarted, flushStarted).TotalMilliseconds;
                }
                tick++;
            }
            catch (Exception ex) { Dispose(); Write(new { Error = ex.ToString(), CompletedNativeTicks = completed }); }
        }

        private void Finish(long now)
        {
            DateTimeOffset measurementFinishedUtc = DateTimeOffset.UtcNow;
            // Stop all counters at the last world update. Draining sockets, checking
            // payloads and constructing the report are outside the measured interval.
            long measuredAllocated = GC.GetTotalAllocatedBytes(true) - allocated;
            double measuredPauseMs = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds;
            int collections0 = GC.CollectionCount(0) - gen0, collections1 = GC.CollectionCount(1) - gen1,
                collections2 = GC.CollectionCount(2) - gen2;
            var measuredCpu = process.TotalProcessorTime - cpu;
            long privateBytes = process.PrivateMemorySize64, workingSetBytes = process.WorkingSet64;
            if (dispatcher.ObservedDrains == 0) throw new InvalidOperationException("Dispatcher instrumentation is unavailable.");
            var result = loopback?.Finish();
            long sends = sockets.Sum(s => s.Sends), bytes = sockets.Sum(s => s.Bytes);
            if (completed != ticks || verifiedWorldUpdates != ticks || movements != (long)ticks * Players / 6 || attacks != (long)ticks * Players / 30 || damage <= 0 ||
                result is not null && (result.CompletedCallbacks != sends || result.ReceivedBytes != bytes))
                throw new InvalidOperationException("Full-world fixture did not complete its expected native workload/output.");
            // Capture correlated phases before Stats sorts individual samples.
            const double tickBudgetMs = 1000d / 60;
            windowCpu[^1] = measuredCpu;
            var windows = SummarizeWindows(tickBudgetMs);
            int[] slow = Enumerable.Range(0, completed).Where(i => busyMs[i] > tickBudgetMs).ToArray();
            double? Mean(double[] values) => slow.Length == 0 ? null : slow.Average(i => values[i]);
            var slowTicks = new { Count = slow.Length, BudgetMs = tickBudgetMs, BusyMeanMs = Mean(busyMs), NativeMeanMs = Mean(nativeMs),
                Worst60Ticks = WorstWindow(slow, completed),
                WithGcPause = slow.Count(i => tickGcPauseMs[i] > 0), IntervalGcPauseMs = slow.Sum(i => tickGcPauseMs[i]),
                DispatcherSteps = slow.Sum(i => dispatched[i]), DispatcherMeanMs = Mean(dispatchMs),
                MovementMeanMs = Mean(movementMs), CombatMeanMs = Mean(combatMs), ChatMeanMs = Mean(chatMs),
                MovementSendMeanMs = Mean(movementSendMs), ChatSendMeanMs = Mean(chatSendMs),
                NpcSyncMeanMs = Mean(syncMs), PumpMeanMs = Mean(pumpMs), FlushMeanMs = Mean(flushMs),
                FixtureOtherMeanMs = Mean(injectMs) - Mean(movementMs) - Mean(combatMs) - Mean(chatMs) - Mean(syncMs) - Mean(pumpMs) - Mean(flushMs) };
            var worstTicks = Enumerable.Range(0, completed).OrderByDescending(i => busyMs[i]).Take(10)
                .Select(i => new { Tick = i + 1, EndUtc = measurementStartedUtc + Stopwatch.GetElapsedTime(startedAt, completionStamps[i]), BusyMs = busyMs[i], NativeMs = nativeMs[i], InjectionMs = injectMs[i],
                    CadenceMs = wallPeriods[i], GcPauseMs = tickGcPauseMs[i], DispatcherMs = dispatchMs[i],
                    MovementSendMs = movementSendMs[i], CombatMs = combatMs[i], ChatMs = chatMs[i],
                    CompletionPumpMs = pumpMs[i], WriterFlushMs = flushMs[i] }).ToArray();
            if (bots.Count != botCount || bots.Any(b => !b.Actor.IsCurrent || b.Actor.Player.dead))
                throw new InvalidOperationException("Native bot lifetime was not preserved during the fixture.");
            if (profileBots && (measuredActorUpdates != (long)botCount * ticks || measuredIntentUpdates != (long)botCount * ticks))
                throw new InvalidOperationException($"Incomplete bot profile: native={measuredActorUpdates}, intent={measuredIntentUpdates}.");
            object? botProfile = profileBots ? new { ActorUpdates = measuredActorUpdates, IntentUpdates = measuredIntentUpdates,
                Controls = Stats(botControlsMs), PlayerUpdate = Stats(botPlayerMs), ProjectileCache = Stats(botProjectileCacheMs),
                Replication = Stats(botReplicationMs), Intent = Stats(botIntentMs) } : null;
            object report = new { BotProfile = botProfile, BotCount = botCount, IdleBots = idleBots, FullNativeWorldTicks = true, VerifiedWorldUpdates = verifiedWorldUpdates, Transport = transport, Players, WarmupTicks = Warmup, Ticks = ticks, RandomSeed,
                NativeVersion = Main.versionNumber, JitWarmup = ReadJitWarmup(),
                MeasurementStartedUtc = measurementStartedUtc, MeasurementFinishedUtc = measurementFinishedUtc, Windows = windows,
                WallMs = Stopwatch.GetElapsedTime(startedAt, now).TotalMilliseconds, CpuMs = measuredCpu.TotalMilliseconds,
                AllocatedBytes = measuredAllocated, GcPauseMs = measuredPauseMs,
                Gen0Collections = collections0, Gen1Collections = collections1, Gen2Collections = collections2,
                ServerGc = System.Runtime.GCSettings.IsServerGC,
                GcLatency = System.Runtime.GCSettings.LatencyMode.ToString(),
                PrivateBytes = privateBytes, WorkingSetBytes = workingSetBytes,
                MovementUpdates = movements, Hits = attacks, Damage = damage, Messages = messages,
                PrivateLayer = privateLayer is not null, PrivatePlayers = privatePlayers, MovementStages = probe?.Report(), MovementSend = Stats(movementSendMs),
                Sends = sends, OutputBytes = bytes, BorrowedSends = sockets.Sum(s => s.Borrowed), Loopback = result,
                DispatcherSteps = dispatched.Sum(), DispatcherTotalMs = dispatchMs.Sum(), SlowTicks = slowTicks, WorstTicks = worstTicks, BusyOverruns = slow.Length, CadenceOverruns = wallPeriods.Count(ms => ms > tickBudgetMs), Native = Stats(nativeMs), Injection = Stats(injectMs), CompletionPump = Stats(pumpMs), WriterFlush = Stats(flushMs), Busy = Stats(busyMs), Cadence = Stats(wallPeriods) };
            if (Environment.GetEnvironmentVariable("VEGA_BENCH_TILE_CODECS") == "1")
                BenchmarkReport.Write("tile-codecs.json", MeasureTileCodecs());
            Dispose(); Write(report);
        }

        // Keep the original tick order and exact elapsed time. A slow group of 60
        // updates can span much longer than a second when the host is saturated.
        private object[] SummarizeWindows(double budgetMs)
        {
            var windows = new object[windowCpu.Length];
            for (int i = 0; i < windows.Length; i++)
            {
                int start = i * WindowSize, count = Math.Min(WindowSize, completed - start);
                long from = start == 0 ? startedAt : completionStamps[start - 1];
                long to = completionStamps[start + count - 1];
                var range = Enumerable.Range(start, count);
                windows[i] = new
                {
                    FirstTick = start + 1, Ticks = count,
                    WallMs = Stopwatch.GetElapsedTime(from, to).TotalMilliseconds,
                    CpuMs = (windowCpu[i] - (i == 0 ? TimeSpan.Zero : windowCpu[i - 1])).TotalMilliseconds,
                    BusyMeanMs = range.Average(j => busyMs[j]), BusyMaxMs = range.Max(j => busyMs[j]),
                    BusyOverruns = range.Count(j => busyMs[j] > budgetMs),
                    NativeMeanMs = range.Average(j => nativeMs[j]),
                    MovementSendMeanMs = range.Average(j => movementSendMs[j]),
                    CompletionPumpMeanMs = range.Average(j => pumpMs[j]),
                    GcPauseMs = range.Sum(j => tickGcPauseMs[j])
                };
            }
            return windows;
        }

        public void Dispose()
        {
            if (disposed) return; disposed = true;
            if (attached) { Hooks.Main.DedicatedTickCompleted -= OnTick; Hooks.Main.DedicatedWorldStopping -= Dispose; }
            try { loopback?.Dispose(); }
            finally
            {
                if (initialized)
                {
                    if ((uint)bossSlot < Main.npc.Length) Main.npc[bossSlot].active = false;
                    foreach (var entry in bots)
                    {
                        entry.Bot.Dispose();
                        entry.Actor.Remove();
                    }
                    bots.Clear();
                    MixedGameplayBenchmark.DetachFixtureClients(sockets);
                    Array.Copy(originalPlayers, Main.player, originalPlayers.Length);
                    Array.Copy(originalClients, Netplay.Clients, originalClients.Length);
                    for (int i = 0; i < Players; i++) NetMessage.buffer[i].broadcast = originalBroadcast[i];
                    Main.dayTime = day; Main.time = time;
                    if (originalRandom is not null) Main.rand = originalRandom;
                }
                privateLayer?.Dispose(); dispatcher.Dispose(); process.Dispose(); finished();
            }
        }
    }

    private static object? ReadJitWarmup()
    {
        var type = typeof(Main).Assembly.GetType("TerrariaRuntime.DedicatedJitWarmup");
        if (type is null) return null;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        return new
        {
            Prepared = type.GetProperty("PreparedMethods", flags)?.GetValue(null),
            Skipped = type.GetProperty("SkippedMethods", flags)?.GetValue(null),
            ElapsedMs = type.GetProperty("ElapsedMilliseconds", flags)?.GetValue(null)
        };
    }

    // Run after taking all gameplay measurements. The native codecs write into memory,
    // isolating tile serialization from filesystem latency and socket delivery.
    private static object MeasureTileCodecs()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        long start = Stopwatch.GetTimestamp();
        global::Terraria.IO.WorldFile.SaveWorldTiles(writer);
        writer.Flush();
        double saveTileSectionMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long worldTileBytes = stream.Length;
        const int width = 200, height = 150, sections = 32;
        long sectionBytes = 0;
        start = Stopwatch.GetTimestamp();
        for (int i = 0; i < sections; i++)
        {
            int x = i * (Main.maxTilesX - width) / (sections - 1);
            int y = (i * 17 % sections) * (Main.maxTilesY - height) / (sections - 1);
            stream.SetLength(0);
            NetMessage.CompressTileBlock_Inner(writer, x, y, width, height);
            writer.Flush();
            sectionBytes += stream.Length;
        }
        return new { SaveTileSectionMs = saveTileSectionMs, WorldTileBytes = worldTileBytes, Sections = sections,
            NetworkSectionsMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds, NetworkSectionBytes = sectionBytes };
    }

    // A group of consecutive slow updates can be visible even with a good overall p99.
    // Input is the ordered list of zero-based overrun indices. Report one-based ticks.
    private static object? WorstWindow(int[] slow, int completed)
    {
        if (slow.Length == 0) return null;
        int first = 0, start = 0, peak = 0;
        for (int last = 0; last < slow.Length; last++)
        {
            while (slow[last] - slow[first] >= 60) first++;
            int count = last - first + 1;
            if (count <= peak) continue;
            peak = count;
            start = Math.Max(0, slow[last] - 59);
        }
        return new { FirstTick = start + 1, LastTick = Math.Min(start + 60, completed), Overruns = peak };
    }

    private static object Stats(double[] values)
    {
        Array.Sort(values);
        double P(double p) => values[(int)Math.Ceiling(values.Length * p) - 1];
        return new { MeanMs = values.Average(), P50Ms = P(.5), P95Ms = P(.95), P99Ms = P(.99), P999Ms = P(.999), MaxMs = values[^1] };
    }

    // The benchmark samples synchronous work on the injecting game thread only.
    private sealed class MovementProbe
    {
        private readonly int[] seen = new int[255];
        private int thread, recipients, samples;
        private long start, first, handoff, totalTicks, firstTicks, handoffTicks, socketTicks;
        public void Begin(long timestamp)
        {
            start = timestamp;
            first = handoff = recipients = 0;
            thread = Environment.CurrentManagedThreadId;
        }
        public long Enter(int slot)
        {
            if (thread != Environment.CurrentManagedThreadId) return 0;
            long now = Stopwatch.GetTimestamp();
            seen[slot] = samples + 1;
            if (recipients++ == 0) first = now;
            return now;
        }
        public void Leave(long before, long socketStart)
        {
            long end = Stopwatch.GetTimestamp();
            handoff += end - before;
            if (socketStart != 0) socketTicks += end - socketStart;
        }
        public void End(long end, int sender, bool privatePlayers)
        {
            thread = 0;
            int expected = 0;
            for (int slot = 0; slot < seen.Length; slot++)
            {
                bool allowed = slot != sender && (!privatePlayers || slot % 8 == 0);
                if ((seen[slot] == samples + 1) != allowed) throw new InvalidOperationException($"Unexpected movement delivery for {sender} to {slot}.");
                if (allowed) expected++;
            }
            if (recipients != expected) throw new InvalidOperationException($"Movement reached {recipients} sockets, expected {expected}.");
            samples++;
            totalTicks += end - start;
            firstTicks += first - start;
            handoffTicks += handoff;
        }
        public object Report()
        {
            double Us(long ticks) => Stopwatch.GetElapsedTime(0, ticks).TotalMicroseconds / samples;
            return new { samples, BeforeFirstSocketUs = Us(firstTicks), SocketCallUs = Us(socketTicks), FixtureHandoffUs = Us(handoffTicks - socketTicks),
                RemainingDispatchUs = Us(totalTicks - firstTicks - handoffTicks) };
        }
    }

    private sealed class TimedSocket(PacedLoopbackTransport.Peer? peer, MovementProbe probe, int slot) : PassiveSocket(peer)
    {
        public override void AsyncSend(byte[] data, int offset, int size, SocketSendCallback callback, object? state = null)
        {
            long start = probe.Enter(slot);
            if (start == 0 || Peer is null)
            {
                base.AsyncSend(data, offset, size, callback, state);
                if (start != 0) probe.Leave(start, 0);
                return;
            }
            Sends++;
            Bytes += size;
            var wrapped = Peer.PrepareSend(data.AsSpan(offset, size), callback);
            long queued = Stopwatch.GetTimestamp();
            Peer.Socket.AsyncSend(data, offset, size, wrapped, state);
            probe.Leave(start, queued);
        }
        public override void SendBorrowed(ReadOnlySpan<byte> packet, SocketSendCallback callback, object? state)
        {
            long start = probe.Enter(slot);
            if (start == 0 || Peer is null)
            {
                base.SendBorrowed(packet, callback, state);
                if (start != 0) probe.Leave(start, 0);
                return;
            }
            Borrowed++;
            Sends++;
            Bytes += packet.Length;
            var wrapped = Peer.PrepareSend(packet, callback);
            long queued = Stopwatch.GetTimestamp();
            if (Peer.Socket is IBorrowedPacketSocket socket) socket.SendBorrowed(packet, wrapped, state);
            else Peer.Socket.AsyncSend(packet.ToArray(), 0, packet.Length, wrapped, state);
            probe.Leave(start, queued);
        }
    }

    private class PassiveSocket(PacedLoopbackTransport.Peer? peer) : ISocket, IBorrowedPacketSocket
    {
        protected PacedLoopbackTransport.Peer? Peer { get; } = peer;
        public long Sends, Bytes, Borrowed;
        public void Reset() => Sends = Bytes = Borrowed = 0;
        public void Close() => Peer?.Socket.Close();
        public bool IsConnected() => Peer?.Socket.IsConnected() ?? true;
        public bool IsDataAvailable() => false;
        public RemoteAddress GetRemoteAddress() => Peer?.Socket.GetRemoteAddress() ?? new TcpAddress(System.Net.IPAddress.Loopback, 0);
        public void Connect(RemoteAddress remoteAddress) => throw new NotSupportedException();
        public bool StartListening(SocketConnectionAccepted callback) => throw new NotSupportedException();
        public void StopListening() => throw new NotSupportedException();
        // Native may post one read; passive local receivers never provide input.
        public void AsyncReceive(byte[] data, int offset, int size, SocketReceiveCallback callback, object? state = null) { }
        public virtual void AsyncSend(byte[] data, int offset, int size, SocketSendCallback callback, object? state = null)
        { Sends++; Bytes += size; if (Peer is null) callback(state); else Peer.Send(data, offset, size, callback, state); }
        public virtual void SendBorrowed(ReadOnlySpan<byte> packet, SocketSendCallback callback, object? state)
        { Borrowed++; Sends++; Bytes += packet.Length; if (Peer is null) callback(state); else Peer.SendBorrowed(packet, callback, state); }
    }
}
