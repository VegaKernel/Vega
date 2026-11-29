using Vega.Contracts.Worlds;

namespace Vega.Contracts.Sandboxes;

/// <summary>Collects concurrent checkpoints behind one durable commit without delaying an idle writer.</summary>
internal sealed class SandboxSscCheckpointBatch
{
    private const int MaximumBatch = 32;
    private readonly Queue<Request> waiting = new();
    private bool writing;

    internal sealed record Request(string Account, WorldId Scope, string Payload, long Revision, DateTimeOffset Now)
    {
        internal readonly TaskCompletionSource<SandboxSscWriteResult> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal SandboxSscWriteResult Result { get; set; } = null!;
    }

    internal SandboxSscWriteResult Submit(Request request, Action<List<Request>> commit)
    {
        lock (waiting)
        {
            waiting.Enqueue(request);
            while (!request.Completion.Task.IsCompleted && (writing || !ReferenceEquals(waiting.Peek(), request)))
                Monitor.Wait(waiting);
            if (request.Completion.Task.IsCompleted) return request.Completion.Task.GetAwaiter().GetResult();
            writing = true;
            waiting.Dequeue();
        }

        var batch = new List<Request>(MaximumBatch) { request };
        try
        {
            commit(batch);
            foreach (var item in batch) item.Completion.SetResult(item.Result);
        }
        catch (Exception ex)
        {
            foreach (var item in batch) item.Completion.SetException(ex);
        }
        finally
        {
            lock (waiting)
            {
                writing = false;
                Monitor.PulseAll(waiting);
            }
        }
        return request.Completion.Task.GetAwaiter().GetResult();
    }

    // Drain after obtaining the underlying file or transaction lock so peers arriving during that wait can share the commit.
    internal void Gather(List<Request> batch)
    {
        lock (waiting)
        {
            while (batch.Count < MaximumBatch && waiting.TryDequeue(out var next)) batch.Add(next);
        }
    }
}
