using static Vega.Contracts.Localization.VegaText;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using Vega.Contracts.Operations;

namespace Vega.TerminalUI;

internal sealed class LogFilterWindow : OperatorWindow
{
    internal LogFilterWindow(OperationsDashboardViewModel model) : base(GetText("Log filter"))
    {
        var filter = model.LogFilter;
        var levels = Enum.GetValues<OperationsLogLevel>();
        var level = new Select<string>(levels.Select(l => l.ToString()).Prepend(GetText("All")), filter.MinimumLevel is { } l ? Array.IndexOf(levels, l) + 1 : 0);
        var source = new TextBox(filter.Source ?? "");
        var text = new TextBox(filter.Text ?? "");
        Field(GetText("Minimum level"), level);
        Field(GetText("Source"), source);
        Field(GetText("Contains"), text);
        ActionButton(GetText("Apply"), () =>
        {
            model.SetLogFilter(level.SelectedIndex > 0 ? levels[level.SelectedIndex - 1] : null, source.Text, text.Text);
            Dialog.Close();
        });
        ActionButton(GetText("Reset"), () => { model.ClearLogFilters(); Dialog.Close(); });
    }
}
