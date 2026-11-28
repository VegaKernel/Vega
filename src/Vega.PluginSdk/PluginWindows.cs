using Vega.Contracts.Operations;

namespace Vega.PluginSdk;

public interface IPluginWindows
{
    /// <summary>Add a Details menu page for this activation. Buttons execute console commands on operator click.</summary>
    IPluginWindow Register(string id, string title, params OperatorPageCommand[] commands);
}

public interface IPluginWindow
{
    /// <summary>Replace the page's plain text from any thread. Newlines delimit filterable rows.</summary>
    void SetText(string text);
}
