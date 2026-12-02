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
    public SandboxWorldGeneration? Generation { get; init; }
    public string? GeneratedWorldName { get; init; }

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
        string? generation = null;
        string? generatedWorldName = null;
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
                case "generation": generation = value; break;
                case "world-name": generatedWorldName = value; break;
                default: remaining.Add(argument); break;
            }
        }

        bool requested = worldId is not null || instance is not null || status is not null || generation is not null || generatedWorldName is not null;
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

        SandboxWorldGeneration? nativeGeneration = null;
        if (generation is not null || generatedWorldName is not null)
        {
            try { nativeGeneration = generation is null ? null : JsonSerializer.Deserialize<SandboxWorldGeneration>(generation); }
            catch (JsonException ex) { throw new ArgumentException(GetText("Invalid native world generation settings."), ex); }
            if (nativeGeneration is null || !nativeGeneration.IsValid() || string.IsNullOrWhiteSpace(generatedWorldName) ||
                generatedWorldName.Length > 128 || generatedWorldName.Any(char.IsControl))
                throw new ArgumentException(GetText("Invalid native world generation settings."));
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
            Array.AsReadOnly(remaining.ToArray())) { PrimaryPort = primaryPort, Generation = nativeGeneration, GeneratedWorldName = generatedWorldName };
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
    private readonly IOperationsLogStore? logs;
    private readonly IReadOnlyList<OperatorPage> pages;
    private readonly CancellationTokenSource stopping = new();
    private readonly Task worker;
    private readonly DateTimeOffset startedAt = DateTimeOffset.UtcNow;

    public SandboxBackendReporter(
        SandboxBackendLaunchOptions launch,
        IRuntimeLifecycle lifecycle,
        IServerRuntimeStateReader server,
        IPlayerDirectory players,
        IOperationsLogStore? logs = null,
        IReadOnlyList<OperatorPage>? inspectionPages = null)
    {
        if (!launch.IsBackend)
        {
            throw new ArgumentException(GetText("A backend launch context is required."), nameof(launch));
        }

        this.launch = launch;
        this.lifecycle = lifecycle;
        this.server = server;
        this.players = players;
        this.logs = logs;
        pages = inspectionPages ?? [];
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

    public SandboxInspectionSnapshot? Inspect(SandboxInspectionRequest request)
    {
        if (!request.IsValid) return null;
        if (request.Kind == WorldInspectionKind.Console)
            return logs is null ? null : new(launch.WorldId, launch.InstanceId, request.Kind,
                Logs: BoundedLogs(logs.Query(request.Filter ?? new OperationsLogFilter(Limit: 2_000))));
        if (CurrentState() != SandboxLifecycleState.Ready) return null;
        var page = pages.FirstOrDefault(p => p.InspectionKind == request.Kind);
        return page is null ? null : new(launch.WorldId, launch.InstanceId, request.Kind,
            Text: Limit(page.ReadText(), 28_000));
    }

    private static IReadOnlyList<OperationsLogRecord> BoundedLogs(IReadOnlyList<OperationsLogRecord> records)
    {
        // A JSON character may occupy six bytes when escaped. Bounding total
        // characters (including per-record metadata allowance) keeps the signed
        // response well within the inspection frame cap even for Unicode logs.
        int remaining = 28_000;
        var result = new List<OperationsLogRecord>(Math.Min(256, records.Count));
        for (int i = records.Count - 1; i >= 0 && result.Count < 256; i--)
        {
            var record = records[i] with
            {
                Source = Limit(records[i].Source, 128)!,
                Text = Limit(records[i].Text, 2_048)!,
                Exception = Limit(records[i].Exception, 4_096),
                CorrelationId = Limit(records[i].CorrelationId, 128)
            };
            int size = 128 + record.Source.Length + record.Text.Length +
                (record.Exception?.Length ?? 0) + (record.CorrelationId?.Length ?? 0);
            if (size > remaining) break;
            remaining -= size;
            result.Add(record);
        }
        result.Reverse();
        return result.AsReadOnly();
    }

    private static string? Limit(string? text, int limit)
    {
        if (text is null || text.Length <= limit) return text;
        int end = limit - 1;
        if (char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end] + "…";
    }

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
