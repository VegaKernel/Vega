using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Operations;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

public sealed class PluginWindowRegistry(params OperatorPage[] builtInPages) : IOperatorPageSource
{
    private readonly Dictionary<(string Plugin, string Id), OperatorPage> entries = [];
    private IReadOnlyList<OperatorPage> pages = Array.AsReadOnly(builtInPages.ToArray());
    public IReadOnlyList<OperatorPage> Pages => Volatile.Read(ref pages);

    internal sealed class Window(Action remove) : IPluginWindow, IDisposable
    {
        private Action? release = remove;
        private string text = "";
        internal string ReadText() => Volatile.Read(ref text);
        public void SetText(string value) => Volatile.Write(ref text, value ?? throw new ArgumentNullException(nameof(value)));
        public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
    }

    internal Window Register(string plugin, string id, string title, OperatorPageCommand[] commands)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(commands);
        if (commands.Any(c => c is null || string.IsNullOrWhiteSpace(c.Label) || string.IsNullOrWhiteSpace(c.Command)))
            throw new ArgumentException(GetText("Window buttons require a label and command."), nameof(commands));
        var key = (plugin.ToUpperInvariant(), id.ToUpperInvariant());
        lock (entries)
        {
            if (entries.ContainsKey(key)) throw new InvalidOperationException(GetText($"Window '{id}' is already registered by {plugin}."));
            var window = new Window(() => { lock (entries) { entries.Remove(key); Publish(); } });
            entries.Add(key, new($"{plugin} / {title}", window.ReadText, Array.AsReadOnly(commands.ToArray())));
            Publish();
            return window;
        }
    }

    private void Publish() => Volatile.Write(ref pages, Array.AsReadOnly<OperatorPage>(
        [.. builtInPages, .. entries.Values.OrderBy(p => p.Title, StringComparer.OrdinalIgnoreCase)]));
}
