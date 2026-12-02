using static Vega.Contracts.Localization.VegaText;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vega.Contracts.Operations;
using Vega.Contracts.Players;
using Vega.Contracts.Runtime;
using Vega.Contracts.Sandboxes;
using Vega.Contracts.Worlds;

namespace Vega.Sandboxes;

public sealed record SandboxBackendLaunchOptions(
    bool IsBackend,
    WorldId WorldId,
    Guid InstanceId,
    string StatusPath,
    byte[] AuthenticationKey,
    IReadOnlySet<string> EnabledModules,
    SandboxSscMode SscMode,
    string SscStorePath,
    IReadOnlyList<string> ServerArguments)
{
    public int PrimaryPort { get; init; } = 7777;

    public static SandboxBackendLaunchOptions Parse(
        IEnumerable<string> arguments,
        Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var remaining = new List<string>();
        string? worldId = null;
        string? instance = null;
        string? status = null;
        int primaryPort = 7777;
        string? modules = null;
        string? sscMode = null;
        string? sscStore = null;
        foreach (string argument in arguments)
        {
            const string prefix = "--vega-backend-";
            int separator = argument.IndexOf('=');
            if (separator < prefix.Length || !argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                remaining.Add(argument);
                continue;
            }
            string value = argument[(separator + 1)..];
            switch (argument[prefix.Length..separator].ToLowerInvariant())
            {
                case "world-id": worldId = value; break;
                case "instance": instance = value; break;
                case "status": status = value; break;
                case "modules": modules = value; break;
                case "ssc-mode": sscMode = value; break;
                case "ssc-store": sscStore = value; break;
                case "primary-port": primaryPort = ParsePrimaryPort(value); break;
                default: remaining.Add(argument); break;
            }
        }

        bool requested = worldId is not null || instance is not null || status is not null;
        if (!requested)
        {
            return new SandboxBackendLaunchOptions(
                false, default, default, string.Empty, [], new HashSet<string>(), SandboxSscMode.Disabled, string.Empty, remaining);
        }

        SandboxSscMode parsedSscMode = SandboxSscMode.Disabled;
        if (sscMode is not null && !Enum.TryParse(sscMode, true, out parsedSscMode))
        {
            throw new ArgumentException(GetText("Vega sandbox backend SSC mode is invalid."));
        }

        if (string.IsNullOrWhiteSpace(worldId) || !Guid.TryParse(instance, out Guid instanceId) ||
            string.IsNullOrWhiteSpace(status) ||
            parsedSscMode != SandboxSscMode.Disabled && string.IsNullOrWhiteSpace(sscStore) ||
            environment("VEGA_BACKEND_TOKEN") is not { } token || string.IsNullOrWhiteSpace(token))
        {
            throw new ArgumentException(GetText("Incomplete authenticated Vega sandbox backend launch context."));
        }

        var id = new WorldId(worldId);
        SandboxMaterializer.ValidateWorldId(id);
        byte[] key = DecodeAuthenticationKey(token);

        return new SandboxBackendLaunchOptions(
            true,
            id,
            instanceId,
            Path.GetFullPath(status),
            key,
            new HashSet<string>(
                (modules ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase),
            parsedSscMode,
            string.IsNullOrWhiteSpace(sscStore) ? string.Empty : Path.GetFullPath(sscStore),
            Array.AsReadOnly(remaining.ToArray())) { PrimaryPort = primaryPort };
    }

    private static int ParsePrimaryPort(string value) =>
        int.TryParse(value, out int port) && port is >= 1 and <= 65535
            ? port : throw new ArgumentException(GetText("Invalid primary server port."));

    private static byte[] DecodeAuthenticationKey(string token)
    {
        byte[] key;
        try
        {
            key = Convert.FromBase64String(token);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException("VEGA_BACKEND_TOKEN is invalid.", ex);
        }
        if (key.Length < 32) throw new ArgumentException("VEGA_BACKEND_TOKEN must contain at least 256 bits.");
        return key;
    }
}

public sealed class SandboxBackendReporter : IDisposable
{
    private readonly SandboxBackendLaunchOptions launch;
    private readonly IRuntimeLifecycle lifecycle;
    private readonly IServerRuntimeStateReader server;
    private readonly IPlayerDirectory players;
    private readonly CancellationTokenSource stopping = new();
    private readonly Task worker;
    private readonly DateTimeOffset startedAt = DateTimeOffset.UtcNow;

    public SandboxBackendReporter(
        SandboxBackendLaunchOptions launch,
        IRuntimeLifecycle lifecycle,
        IServerRuntimeStateReader server,
        IPlayerDirectory players)
    {
        if (!launch.IsBackend)
        {
            throw new ArgumentException(GetText("A backend launch context is required."), nameof(launch));
        }

        this.launch = launch;
        this.lifecycle = lifecycle;
        this.server = server;
        this.players = players;
        Write(CurrentState());
        worker = RunAsync(stopping.Token);
    }

    public void Dispose()
    {
        stopping.Cancel();
        try
        {
            worker.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }

        Write(SandboxLifecycleState.Stopped);
        stopping.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            Write(CurrentState());
        }
    }

    private SandboxLifecycleState CurrentState() => lifecycle.CurrentStage switch
    {
        >= RuntimeLifecycleStage.Stopping => SandboxLifecycleState.Stopping,
        >= RuntimeLifecycleStage.NetworkReady => SandboxLifecycleState.Ready,
        _ => SandboxLifecycleState.Starting
    };

    public SandboxBackendHeartbeat Snapshot() => Snapshot(CurrentState());

    private SandboxBackendHeartbeat Snapshot(SandboxLifecycleState state)
    {
        ServerRuntimeStateSnapshot runtime = server.Read();
        using Process process = Process.GetCurrentProcess();
        var roster = players.SnapshotOnlinePlayers();
        var unsigned = new SandboxBackendHeartbeat(
            launch.WorldId,
            launch.InstanceId,
            state,
            Environment.ProcessId,
            DateTimeOffset.UtcNow,
            startedAt,
            roster.Count,
            runtime.TicksPerSecond,
            process.WorkingSet64,
            typeof(SandboxBackendReporter).Assembly.GetName().Version?.ToString() ?? GetText("unknown"),
            string.Empty)
        {
            Players = state == SandboxLifecycleState.Ready
                ? roster.Where(p => p.SessionId.HasValue && p.WorldId == launch.WorldId)
                    .Select(p => new SandboxPlayerPresence(p.WorldId, p.Id, p.SessionId!.Value, p.Name)).ToArray()
                : []
        };
        return unsigned with
        {
            Signature = SandboxHeartbeatCodec.Sign(unsigned, launch.AuthenticationKey)
        };
    }

    private void Write(SandboxLifecycleState state)
    {
        SandboxBackendHeartbeat heartbeat = Snapshot(state);
        string path = launch.StatusPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(heartbeat));
        File.Move(temporary, path, true);
    }
}

internal static class SandboxHeartbeatCodec
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static bool TryRead(string path, byte[] key, out SandboxBackendHeartbeat? heartbeat)
    {
        heartbeat = null;
        try
        {
            SandboxBackendHeartbeat? parsed = JsonSerializer.Deserialize<SandboxBackendHeartbeat>(
                File.ReadAllText(path), JsonOptions);
            if (parsed is null)
            {
                return false;
            }

            string expected = Sign(parsed with { Signature = string.Empty }, key);
            byte[] expectedBytes = Encoding.UTF8.GetBytes(expected);
            byte[] suppliedBytes = Encoding.UTF8.GetBytes(parsed.Signature);
            if (expectedBytes.Length != suppliedBytes.Length ||
                !CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes))
            {
                return false;
            }

            heartbeat = parsed;
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static string Sign(SandboxBackendHeartbeat heartbeat, byte[] key)
    {
        string canonical = string.Join('|',
            heartbeat.WorldId.Value,
            heartbeat.InstanceId.ToString("N"),
            (int)heartbeat.State,
            heartbeat.ProcessId,
            heartbeat.Timestamp.UtcTicks.ToString(CultureInfo.InvariantCulture),
            heartbeat.StartedAt.UtcTicks.ToString(CultureInfo.InvariantCulture),
            heartbeat.OnlinePlayers,
            heartbeat.TicksPerSecond.ToString("R", CultureInfo.InvariantCulture),
            heartbeat.WorkingSetBytes,
            heartbeat.RuntimeVersion,
            JsonSerializer.Serialize(heartbeat.Players));
        return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}
