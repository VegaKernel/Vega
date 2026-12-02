using System.Diagnostics;
using System.Reflection;
using System.Globalization;
using System.Security.Cryptography;
using Vega.Contracts.Players;
using Vega.Contracts.Commands;
using Vega.Contracts.Messaging;
using Vega.Contracts.Modules;
using Vega.Contracts.Runtime;
using Vega.Contracts.Worlds;
using static Vega.Contracts.Localization.VegaText;

namespace Vega.Modules.Wipe;

public sealed record WipeSettings(int? Size = null, int? Mode = null, int Evil = -1, string Seed = "")
{
    public static WipeSettings? Parse(IReadOnlyList<string> args)
    {
        if (args.Count > 3) return null;
        var settings = new WipeSettings();
        foreach (string argument in args)
        {
            string[] parts = argument.Split(':');
            if (parts.Length != 2 || parts[1].Any(char.IsControl)) return null;
            var value = parts[1].ToLowerInvariant();
            switch (parts[0].ToLowerInvariant())
            {
                case "size":
                    int size = Array.IndexOf(new[] { "small", "medium", "large" }, value) + 1;
                    if (size == 0 && (!int.TryParse(value, out size) || size is < 1 or > 3)) return null;
                    settings = settings with { Size = size };
                    break;
                case "mode":
                    int mode = Array.IndexOf(new[] { "classic", "expert", "master", "journey" }, value);
                    if (mode < 0 && (!int.TryParse(value, out mode) || mode is < 0 or > 3)) return null;
                    settings = settings with { Mode = mode };
                    break;
                case "evil":
                    // Wipe plugin numbers: 0=random, 1=crimson, 2=corruption.
                    int evil = value switch { "random" or "0" or "-1" => -1, "corruption" or "2" => 0, "crimson" or "1" => 1, _ => 2 };
                    if (evil == 2) return null;
                    settings = settings with { Evil = evil };
                    break;
                case "seed":
                    settings = settings with { Seed = parts[1] };
                    break;
                default: return null;
            }
        }
        return settings;
    }
}

public sealed class WipeModule(IWorldResetOrchestrator resets, IServerControl server,
    Func<WorldId, CancellationToken, ValueTask<(string Path, WorldEnvironmentSnapshot World)?>> captureWorld,
    WorldId hostWorld, IPlayerDirectory players, TimeProvider? timeProvider = null) : IVegaModule
{
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;
    private readonly object sync = new();
    private Pending? pending;
    private CancellationTokenSource? running;
    private sealed record Pending(WipeSettings Settings, WorldId World, object Owner, DateTimeOffset Until);

    public VegaModuleDescriptor Descriptor { get; } = new("Vega.Modules.Wipe",
        typeof(WipeModule).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown", ["Vega.Contracts"]);
    public void Start() { }
    public void Dispose() => Cancel();

    private static object? Owner(ICommandPrincipal principal) => principal.IsServer ? "console" :
        (principal as IPlayerCommandPrincipal)?.SessionId;

    internal bool CanOperate(CommandInvocation invocation) => invocation.WorldId == hostWorld &&
        (invocation.Principal.IsServer || invocation.Principal is IPlayerCommandPrincipal { SessionId: { } session } actor &&
            players.TryGet(actor.PlayerId, out var player) && player?.SessionId == session && player.WorldId == hostWorld) &&
        invocation.Principal.HasPermission("vega.world.reset");

    internal static string ResolveSeed(string seed, int? previousSeed)
    {
        if (!string.IsNullOrWhiteSpace(seed)) return seed;
        int value;
        do { value = RandomNumberGenerator.GetInt32(int.MaxValue); } while (value == previousSeed);
        return value.ToString(CultureInfo.InvariantCulture);
    }

    internal bool Prepare(CommandInvocation invocation, WipeSettings settings)
    {
        if (!CanOperate(invocation) || Owner(invocation.Principal) is not { } owner) return false;
        lock (sync)
        {
            if (running is not null) return false;
            pending = new(settings, invocation.WorldId, owner, time.GetUtcNow().AddMinutes(1));
            return true;
        }
    }

    internal bool Cancel()
    {
        lock (sync)
        {
            bool found = pending is not null || running is not null;
            pending = null;
            running?.Cancel();
            return found;
        }
    }

    internal async ValueTask<bool> ConfirmAsync(CommandInvocation invocation, CancellationToken token)
    {
        Pending request;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        lock (sync)
        {
            if (!CanOperate(invocation) || running is not null || pending is not { } candidate || candidate.Until <= time.GetUtcNow() ||
                candidate.World != invocation.WorldId || !Equals(candidate.Owner, Owner(invocation.Principal))) return false;
            request = candidate;
            pending = null;
            running = cancellation;
        }
        DirectoryInfo? staging = null;
        try
        {
            if (await captureWorld(invocation.WorldId, cancellation.Token).ConfigureAwait(false) is not { } active || !File.Exists(active.Path))
                return false;
            var (path, world) = active;
            int size = request.Settings.Size ?? (world.WidthTiles switch { 4200 => 1, 6400 => 2, 8400 => 3, _ => 0 });
            if (size == 0) return false;
            await invocation.Output.InfoAsync(GetText("World reset confirmed. Use /wipe cancel within 60 seconds to cancel."), cancellation.Token);
            await Task.Delay(TimeSpan.FromMinutes(1), time, cancellation.Token).ConfigureAwait(false);
            if (!CanOperate(invocation)) return false;
            staging = Directory.CreateTempSubdirectory("vega-wipe-");
            string output = Path.Combine(staging.FullName, "world.wld");
            var entry = Assembly.GetEntryAssembly()?.Location;
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, WorkingDirectory = staging.FullName };
            if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) start.ArgumentList.Add(entry!);
            string seed = ResolveSeed(request.Settings.Seed, world.Seed);
            foreach (string arg in new[] { "--vega-generate-wipe", output, size.ToString(CultureInfo.InvariantCulture), (request.Settings.Mode ?? world.GameMode ?? 0).ToString(CultureInfo.InvariantCulture),
                request.Settings.Evil.ToString(CultureInfo.InvariantCulture), seed, world.Name ?? Path.GetFileNameWithoutExtension(path) }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new IOException("World generator failed to start.");
            var drain = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                timeout.CancelAfter(TimeSpan.FromMinutes(20));
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync().ConfigureAwait(false); }
                await drain.ConfigureAwait(false);
            }
            if (process.ExitCode != 0 || !File.Exists(output) || !File.Exists(output + ".ready") || !CanOperate(invocation)) return false;
            // A reset prepared for one native file must never be committed to a
            // different world if the host or player changed during generation.
            if (await captureWorld(hostWorld, cancellation.Token).ConfigureAwait(false) is not { } current ||
                !string.Equals(Path.GetFullPath(current.Path), Path.GetFullPath(path), StringComparison.Ordinal) ||
                current.World.FileIdentity != world.FileIdentity || !CanOperate(invocation)) return false;
            var plan = new WorldResetPlan(Guid.NewGuid(), invocation.WorldId, path, output, invocation.Principal.Name, time.GetUtcNow());
            var result = await resets.ExecuteAsync(plan, cancellation.Token).ConfigureAwait(false);
            if (!result.Succeeded) return false;
            await server.ShutdownAsync(GetText("World reset prepared."), CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        finally
        {
            lock (sync) running = null;
            staging?.Delete(recursive: true);
        }
    }
}

public sealed class WipeCommand(WipeModule module) : ICommandHandler
{
    public CommandDescriptor Descriptor { get; } = new("wipe", ["worldreset"], ["vega.world.reset"],
        Syntax: "wipe [size:value] [mode:value] [evil:value] [seed:value] | wipe confirm | wipe cancel");

    public async ValueTask<CommandExecutionResult> ExecuteAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        if (!module.CanOperate(invocation)) return new(CommandExecutionStatus.Forbidden, "command.permission_denied");
        if (invocation.Arguments.Count == 1 && invocation.Arguments[0].Equals("cancel", StringComparison.OrdinalIgnoreCase))
            return Info(module.Cancel() ? GetText("World reset cancelled.") : GetText("No world reset is pending."));
        if (invocation.Arguments.Count == 1 && invocation.Arguments[0].Equals("confirm", StringComparison.OrdinalIgnoreCase))
            return await module.ConfirmAsync(invocation, cancellationToken).ConfigureAwait(false) ? Info(GetText("World reset prepared.")) :
                CommandExecutionResult.Failed("world-reset.failed", MessageDescriptor.Error("world-reset.failed").WithDefaultText("World reset failed."));
        if (WipeSettings.Parse(invocation.Arguments) is not { } settings)
            return new(CommandExecutionStatus.InvalidUsage, "command.wipe.usage", [MessageDescriptor.Error("command.syntax", Descriptor.Syntax).WithDefaultText("Usage: {0}.")]);
        return module.Prepare(invocation, settings) ? Info(GetText("Run /wipe confirm within 60 seconds.")) : CommandExecutionResult.Failed("world-reset.busy");
    }

    private static CommandExecutionResult Info(string text) => CommandExecutionResult.WithMessages(MessageDescriptor.Info("command.wipe.info").WithDefaultText(text));
}
