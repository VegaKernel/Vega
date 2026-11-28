using Vega.Contracts.Operations;

namespace Vega.PluginSdk;

/// <summary>Registers plugin-owned pages in the server operator's terminal interface.</summary>
public interface IPluginWindows
{
    /// <summary>Add a Details menu page for this activation. Buttons execute console commands on operator click.</summary>
    IPluginWindow Register(string id, string title, params OperatorPageCommand[] commands);
}

/// <summary>Represents a plugin-owned operator page registration.</summary>
public interface IPluginWindow
{
    /// <summary>Replace the page's plain text from any thread. Newlines delimit filterable rows.</summary>
    void SetText(string text);
}
