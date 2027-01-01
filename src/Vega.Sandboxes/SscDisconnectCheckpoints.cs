namespace Vega.Sandboxes;

/// <summary>Orders final writes for each account across native disconnect and subsequent login.</summary>
internal sealed class SscDisconnectCheckpoints(Action completed)
{
    private readonly object sync = new();
    private readonly Dictionary<string, Task> writes = new(StringComparer.OrdinalIgnoreCase);

    public Task Pending(string account)
    {
        lock (sync) return writes.GetValueOrDefault(account, Task.CompletedTask);
    }

    public Task DrainAsync()
    {
        lock (sync) return Task.WhenAll(writes.Values);
    }

    public TaskCompletionSource<Func<Task>?> Reserve(string account)
    {
        var capture = new TaskCompletionSource<Func<Task>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (sync)
        {
            var previous = writes.GetValueOrDefault(account, Task.CompletedTask);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            writes[account] = finished.Task;
            _ = PersistAsync(account, previous, capture.Task, finished);
        }
        return capture;
    }

    private async Task PersistAsync(string account, Task previous, Task<Func<Task>?> capture, TaskCompletionSource finished)
    {
        try
        {
            await previous.ConfigureAwait(false);
            if (await capture.ConfigureAwait(false) is { } persist)
                await persist().ConfigureAwait(false);
        }
        finally
        {
            lock (sync)
            {
                if (writes.TryGetValue(account, out var last) && last == finished.Task) writes.Remove(account);
                finished.SetResult();
            }
            completed();
        }
    }
}
