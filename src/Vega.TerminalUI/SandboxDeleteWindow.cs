using static Vega.Contracts.Localization.VegaText;
using XenoAtom.Terminal.UI.Controls;
using Vega.Contracts.Sandboxes;

namespace Vega.TerminalUI;

internal sealed class SandboxDeleteWindow : OperatorWindow
{
    internal SandboxDeleteWindow(SandboxStatus sandbox, ISandboxControlService control, CancellationToken stopping)
        : base(GetText("Delete sandbox"))
    {
        var descriptor = sandbox.Descriptor;
        Body.Children.Add(new TextBlock(GetText($"Stop and delete sandbox '{descriptor.DisplayName}' ({descriptor.WorldId})?")).Wrap(true));
        Body.Children.Add(new TextBlock(GetText("Sandbox instance data and character state will be removed. External source world files are preserved.")).Wrap(true));
        ActionButton(GetText("Delete"), () => Submit(async () =>
        {
            var result = await control.DestroyConfirmedAsync(descriptor.WorldId, descriptor.Revision, descriptor.CreatedAt, stopping);
            return result.Message ?? result.ErrorCode ?? result.Status.ToString();
        }));
    }
}
