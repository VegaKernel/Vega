using static Vega.Contracts.Localization.VegaText;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal sealed class PluginActivationResources(object sync, PluginExecutionGuard guard) : IPluginResources
{
    private List<IDisposable>? owned = [];

    private List<IDisposable> Accepting()
    {
        ObjectDisposedException.ThrowIf(owned is null, this);
        if (!guard.AcceptsCallbacks) throw new InvalidOperationException(GetText("Plugin activation is retiring."));
        return owned;
    }

    internal IDisposable Register(Func<IDisposable> register)
    {
        lock (sync)
        {
            var resources = Accepting();
            var handle = register();
            resources.Add(handle);
            return handle;
        }
    }

    internal IDisposable Subscribe(Action attach, Action detach) => Register(() =>
    {
        attach();
        return new CleanupRegistration(detach);
    });

    internal T Track<T>(T resource) where T : IDisposable
    {
        ArgumentNullException.ThrowIfNull(resource);
        lock (sync) Accepting().Add(resource);
        return resource;
    }

    public T Own<T>(T resource) where T : class, IDisposable => Track(resource);
    public T OwnAsync<T>(T resource) where T : class, IAsyncDisposable
    {
        ArgumentNullException.ThrowIfNull(resource);
        Track(new AsyncResourceRegistration(resource));
        return resource;
    }
    public void OnCleanup(Action cleanup) => RegisterCleanup(cleanup);
    internal IDisposable RegisterCleanup(Action cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        return Track(new CleanupRegistration(cleanup));
    }

    internal List<IDisposable> TakeLocked()
    {
        var result = owned!;
        owned = null;
        return result;
    }

    internal static async ValueTask<List<Exception>?> ReleaseAsync(List<IDisposable> owned, List<Exception>? failures)
    {
        for (int i = owned.Count - 1; i >= 0; i--)
        {
            try
            {
                if (owned[i] is AsyncResourceRegistration asyncResource)
                    await asyncResource.DisposeAsync().ConfigureAwait(false);
                else owned[i].Dispose();
            }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }
        return failures;
    }

    private sealed class AsyncResourceRegistration(IAsyncDisposable resource) : IDisposable, IAsyncDisposable
    {
        private IAsyncDisposable? owned = resource;
        public ValueTask DisposeAsync() => Interlocked.Exchange(ref owned, null)?.DisposeAsync() ?? ValueTask.CompletedTask;
        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private sealed class CleanupRegistration(Action cleanup) : IDisposable
    {
        private Action? cleanup = cleanup;

        public void Dispose() => Interlocked.Exchange(ref cleanup, null)?.Invoke();
    }
}
