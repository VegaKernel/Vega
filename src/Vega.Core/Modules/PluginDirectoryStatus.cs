using Vega.Contracts.Operations;

namespace Vega.Core.Modules;

internal sealed class PluginDirectoryStatus
{
    private const int MaximumChangedFiles = 32;
    private readonly object sync = new();
    private readonly HashSet<string> changedFiles = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? changedAt;
    private string? failure;
    private bool watcherFailed;
    private bool restartRequired;

    public ModuleDirectoryStatusSnapshot Read(bool enabled, bool watching)
    {
        lock (sync)
            return new ModuleDirectoryStatusSnapshot(watching && !watcherFailed, enabled, restartRequired,
                changedAt, Array.AsReadOnly(changedFiles.Order(StringComparer.OrdinalIgnoreCase).ToArray()), failure);
    }

    public void WatcherFailed(string message, string? directory = null)
    {
        lock (sync)
        {
            watcherFailed = true;
            restartRequired = true;
            failure = message;
            if (directory is not null)
            {
                changedAt ??= DateTimeOffset.UtcNow;
                AddChangedFile(directory);
            }
        }
    }

    public void RecordChangedFile(string path)
    {
        lock (sync)
        {
            changedAt = DateTimeOffset.UtcNow;
            AddChangedFile(path);
        }
    }

    public void MarkRestartRequired(string path, string? reason)
    {
        lock (sync)
        {
            restartRequired = true;
            changedAt ??= DateTimeOffset.UtcNow;
            AddChangedFile(path);

            if (!string.IsNullOrWhiteSpace(reason))
            {
                failure = reason;
            }
        }
    }

    private void AddChangedFile(string path)
    {
        if (changedFiles.Count < MaximumChangedFiles)
            changedFiles.Add(Path.GetFileName(path));
    }
}
