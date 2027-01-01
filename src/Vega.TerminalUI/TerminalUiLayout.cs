using static Vega.Contracts.Localization.VegaText;
using System.Text.Json;
using Vega.Contracts.Operations;

namespace Vega.TerminalUI;

public sealed record TerminalUiPanelLayout(
    bool Visible,
    int XPercent,
    int YPercent,
    int WidthPercent,
    int HeightPercent,
    int? YRows = null,
    int? HeightRows = null);

public sealed record TerminalUiLayoutOptions(
    int RefreshIntervalMilliseconds,
    int HistorySamples,
    IReadOnlyDictionary<string, TerminalUiPanelLayout> Windows)
{
    public string? Language { get; init; }

    public const string Overview = "overview";
    public const string Performance = "performance";
    public const string Memory = "memory";
    public const string Network = "network";
    public const string Players = "players";
    public const string Modules = "modules";
    public const string Logs = "logs";
    public const string Chat = "chat";
    public const string Regions = "regions";
    public const string Moderation = "moderation";

    public static IReadOnlyList<string> WindowNames { get; } =
    [
        Overview,
        Performance,
        Memory,
        Network,
        Players,
        Modules,
        Logs,
        Chat,
        Regions,
        Moderation
    ];

    public static TerminalUiLayoutOptions Default { get; } = new(
        250,
        120,
        new Dictionary<string, TerminalUiPanelLayout>(StringComparer.OrdinalIgnoreCase)
        {
            [Logs] = new(true, 0, 0, 54, 100),
            [Network] = new(true, 54, 67, 46, 33),
            [Players] = new(true, 54, 0, 46, 67),
            [Overview] = new(false, 56, 0, 22, 24),
            [Performance] = new(false, 56, 24, 44, 22),
            [Memory] = new(false, 56, 46, 44, 18),
            [Modules] = new(false, 10, 8, 76, 70),
            [Chat] = new(false, 56, 82, 44, 18),
            [Regions] = new(false, 56, 0, 44, 46),
            [Moderation] = new(false, 56, 46, 44, 36)
        });

    public TerminalUiPanelLayout GetWindow(string name) => Windows[name];

    public static TerminalUiLayoutOptions Normalize(TerminalUiLayoutOptions? candidate)
    {
        TerminalUiLayoutOptions defaults = Default;
        int refresh = Math.Clamp(candidate?.RefreshIntervalMilliseconds ?? defaults.RefreshIntervalMilliseconds, 250, 5000);
        int history = Math.Clamp(candidate?.HistorySamples ?? defaults.HistorySamples, 20, 600);
        var windows = new Dictionary<string, TerminalUiPanelLayout>(StringComparer.OrdinalIgnoreCase);

        foreach (string name in WindowNames)
        {
            TerminalUiPanelLayout fallback = defaults.Windows[name];
            TerminalUiPanelLayout source = Find(candidate?.Windows, name) ?? fallback;
            windows[name] = new TerminalUiPanelLayout(
                source.Visible,
                Math.Clamp(source.XPercent, 0, 95),
                Math.Clamp(source.YPercent, 0, 95),
                Math.Clamp(source.WidthPercent, 15, 100),
                Math.Clamp(source.HeightPercent, 10, 100),
                source.YRows is { } y ? Math.Max(0, y) : null,
                source.HeightRows is { } h ? Math.Max(1, h) : null);
        }

        return new TerminalUiLayoutOptions(refresh, history, windows) { Language = TerminalUiLanguages.Normalize(candidate?.Language) };
    }

    private static TerminalUiPanelLayout? Find(
        IReadOnlyDictionary<string, TerminalUiPanelLayout>? windows,
        string name)
    {
        if (windows is null)
        {
            return null;
        }

        if (windows.TryGetValue(name, out TerminalUiPanelLayout? panel))
        {
            return panel;
        }

        return windows.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
    }
}

public sealed class TerminalUiLayoutStore(string path, IOperationsLogger logger)
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public string Path { get; } = System.IO.Path.GetFullPath(path);
    private bool loaded;
    private string? loadedText;

    public TerminalUiLayoutOptions Load()
    {
        loaded = true;
        loadedText = null;
        try
        {
            if (!File.Exists(Path))
            {
                return TerminalUiLayoutOptions.Default;
            }

            loadedText = File.ReadAllText(Path);
            return TerminalUiLayoutOptions.Normalize(JsonSerializer.Deserialize<TerminalUiLayoutOptions>(loadedText, SerializerOptions));
        }
        catch (Exception ex)
        {
            logger.Log(
                OperationsLogLevel.Warning,
                "terminal-ui",
                ServerText($"Terminal UI layout '{Path}' is invalid; using the default layout."),
                ex);
            return TerminalUiLayoutOptions.Default;
        }
    }

    public bool TrySave(TerminalUiLayoutOptions layout)
    {
        string? directory = System.IO.Path.GetDirectoryName(Path);
        string temporaryPath = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (loaded && (File.Exists(Path) ? File.ReadAllText(Path) : null) != loadedText)
            {
                logger.Log(OperationsLogLevel.Warning, "terminal-ui", ServerText("Layout changed on disk; keeping the edited configuration."));
                return false;
            }
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonSerializer.Serialize(TerminalUiLayoutOptions.Normalize(layout), SerializerOptions) + Environment.NewLine;
            File.WriteAllText(temporaryPath, json);
            File.Move(temporaryPath, Path, true);
            loadedText = json;
            loaded = true;
            return true;
        }
        catch (Exception ex)
        {
            logger.Log(
                OperationsLogLevel.Warning,
                "terminal-ui",
                ServerText($"Terminal UI layout '{Path}' could not be saved."),
                ex);
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
            catch (Exception)
            {
                // A stale temporary layout is harmless and must not interrupt server shutdown.
            }
        }
    }
}

public sealed record OperationsMetricSample(
    double? TicksPerSecond,
    double CpuPercent,
    double WorkingSetMiB,
    double GcHeapMiB,
    double InboundKiBPerSecond,
    double OutboundKiBPerSecond,
    double InboundPacketsPerSecond,
    double OutboundPacketsPerSecond)
{
    internal DateTimeOffset SampledAt { get; init; }
}

public sealed class OperationsMetricHistory
{
    private readonly int capacity;
    private readonly Queue<OperationsMetricSample> samples;
    private OperationsSnapshot? previous;
    private OperationsMetricSample? latest;
    internal TimeSpan Duration => samples.Count < 2 ? default : latest!.SampledAt - samples.Peek().SampledAt;

    public OperationsMetricHistory(int capacity)
    {
        this.capacity = Math.Clamp(capacity, 20, 600);
        samples = new Queue<OperationsMetricSample>(this.capacity);
    }

    public IReadOnlyList<OperationsMetricSample> Samples => samples.ToArray();

    public OperationsMetricSample Add(OperationsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        double? tps = snapshot.Server.OnlinePlayers == 0 ? null : snapshot.Server.TicksPerSecond;
        if (previous is not null && previous.Network.SampledAt == snapshot.Network.SampledAt &&
            previous.Runtime.SampledAt == snapshot.Runtime.SampledAt && latest is { } last)
        {
            return last.TicksPerSecond.HasValue == tps.HasValue
                ? last : Append(snapshot, last with { TicksPerSecond = tps });
        }
        double elapsedSeconds = previous is null
            ? 0
            : (snapshot.Runtime.SampledAt - previous.Runtime.SampledAt).TotalSeconds;
        double cpuPercent = elapsedSeconds <= 0 || previous is null
            ? 0
            : Math.Clamp(
                (snapshot.Runtime.Host.TotalProcessorTime - previous.Runtime.Host.TotalProcessorTime).TotalSeconds
                / elapsedSeconds
                / Math.Max(1, snapshot.Runtime.Host.ProcessorCount)
                * 100,
                0,
                100);
        double networkSeconds = previous is null ? 0 : (snapshot.Network.SampledAt - previous.Network.SampledAt).TotalSeconds;
        double inboundRate = Rate(
            snapshot.Network.InboundBytes,
            previous?.Network.InboundBytes,
            networkSeconds) / 1024d;
        double outboundRate = Rate(
            snapshot.Network.OutboundBytes,
            previous?.Network.OutboundBytes,
            networkSeconds) / 1024d;
        return Append(snapshot, new OperationsMetricSample(
            tps,
            cpuPercent,
            snapshot.Runtime.Host.WorkingSetBytes / 1024d / 1024d,
            snapshot.Runtime.GcHeapBytes / 1024d / 1024d,
            inboundRate,
            outboundRate,
            Rate(snapshot.Network.InboundPackets, previous?.Network.InboundPackets, networkSeconds),
            Rate(snapshot.Network.OutboundPackets, previous?.Network.OutboundPackets, networkSeconds)));
    }

    private OperationsMetricSample Append(OperationsSnapshot snapshot, OperationsMetricSample sample)
    {
        if (samples.Count == capacity)
        {
            samples.Dequeue();
        }

        sample = sample with { SampledAt = snapshot.Network.SampledAt };
        samples.Enqueue(sample);
        previous = snapshot;
        return latest = sample;
    }

    private static double Rate(long current, long? previous, double elapsedSeconds) =>
        previous is null || elapsedSeconds <= 0 || current < previous
            ? 0
            : (current - previous.Value) / elapsedSeconds;
}
