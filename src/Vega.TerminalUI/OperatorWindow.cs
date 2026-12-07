using static Vega.Contracts.Localization.VegaText;
using XenoAtom.Terminal;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using Vega.Contracts.Operations;

namespace Vega.TerminalUI;

internal class OperatorWindow
{
    protected readonly Dialog Dialog = new() { IsModal = true, Padding = 1 };
    protected readonly VStack Body = new();
    protected readonly HStack Actions = new();
    protected readonly TextBlock Feedback = new();
    protected bool Busy { get; private set; }
    internal bool IsOpen => Dialog.App is not null;

    internal OperatorWindow(string title, int width = 74)
    {
        Dialog.Style(OperatorTheme.DialogSurface);
        Dialog.Title = new TextBlock(title);
        Dialog.Width = width;
        Dialog.Content = new VStack(new ScrollViewer(Body) { HorizontalScrollEnabled = false }, Feedback, Actions);
        Actions.Children.Add(new Button(GetText("Close")).Click(Dialog.Close));
        Dialog.KeyDown((_, e) =>
        {
            if (e.Key == TerminalKey.Escape && !e.Handled)
            {
                Dialog.Close();
                e.Handled = true;
            }
        });
    }

    internal void Show() => Dialog.Show();
    internal virtual void Update(OperationsSnapshot snapshot) { }

    protected Grid Field(string label, Visual field)
    {
        var row = new Grid()
            .Columns(new ColumnDefinition { Width = GridLength.Fixed(17) }, new ColumnDefinition { Width = GridLength.Star(1) })
            .Cell(new TextBlock(label), 0, 0)
            .Cell(field.HorizontalAlignment(Align.Stretch), 0, 1);
        Body.Children.Add(row);
        return row;
    }

    protected Button ActionButton(string label, Action action)
    {
        var button = new Button(label).Click(() => { if (!Busy) action(); });
        Actions.Children.Insert(Actions.Children.Count - 1, button);
        return button;
    }

    protected void Submit(Func<Task<string>> operation)
    {
        if (Busy || Dialog.App is not { } app) return;
        Busy = true;
        Feedback.Text = GetText("Working…");
        _ = Task.Run(async () =>
        {
            string text;
            try { text = await operation().ConfigureAwait(false); }
            catch (OperationCanceledException) { text = GetText("Cancelled."); }
            catch (Exception ex) { text = ex.Message; }
            app.Post(() =>
            {
                Busy = false;
                if (IsOpen) ShowResult(text);
            });
        });
    }

    protected virtual void ShowResult(string text) => Feedback.Text = text;

    internal static void Message(string title, string message)
    {
        var window = new OperatorWindow(title);
        window.Body.Children.Add(new TextBlock(message).Wrap(true));
        window.Show();
    }
}
