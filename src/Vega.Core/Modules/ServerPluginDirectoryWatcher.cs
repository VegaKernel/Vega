namespace Vega.Core.Modules;

internal sealed class ServerPluginDirectoryWatcher : IDisposable
{
    private readonly FileSystemWatcher watcher;
    private readonly Dictionary<string, long> pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly int debounceMilliseconds;
    private readonly CancellationToken stopping;
    private readonly Func<string, CancellationToken, Task> apply;
    private readonly string root;
    private long nextVersion;

    internal ServerPluginDirectoryWatcher(string directory, int debounceMilliseconds, CancellationToken stopping,
        Func<string, CancellationToken, Task> apply, Action<Exception> reportWatcherFailure)
    {
        this.debounceMilliseconds = debounceMilliseconds;
        this.stopping = stopping;
        this.apply = apply;
        root = directory;
        // Plugin folders (ServerPlugins/Name/) and their dependencies are watched too; see ServerPluginLayout.
        watcher = new FileSystemWatcher(directory)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite |
                NotifyFilters.Size | NotifyFilters.CreationTime
        };
        watcher.Created += FileChanged;
        watcher.Changed += FileChanged;
        watcher.Deleted += FileChanged;
        watcher.Renamed += (_, e) =>
        {
            Schedule(e.OldFullPath);
            Schedule(e.FullPath);
        };
        watcher.Error += (_, e) =>
        {
            if (!stopping.IsCancellationRequested) reportWatcherFailure(e.GetException());
        };
        try { watcher.EnableRaisingEvents = true; }
        catch { watcher.Dispose(); throw; }
    }

    private void FileChanged(object sender, FileSystemEventArgs e) => Schedule(e.FullPath);

    private void Schedule(string changed)
    {
        if (ServerPluginLayout.PluginForChange(root, changed) is not { } path) return;
        long version;
        lock (pending)
        {
            if (stopping.IsCancellationRequested) return;
            version = ++nextVersion;
            pending[path] = version;
        }
        _ = ApplyWhenQuietAsync(path, version);
    }

    private async Task ApplyWhenQuietAsync(string path, long version)
    {
        try
        {
            await Task.Delay(debounceMilliseconds, stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return; }

        lock (pending)
        {
            if (stopping.IsCancellationRequested || !pending.TryGetValue(path, out long latest) || version != latest) return;
            pending.Remove(path);
        }
        await apply(path, stopping).ConfigureAwait(false);
    }

    public void Dispose() => watcher.Dispose();
}
