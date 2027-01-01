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
        Dialog.Title = new TextBlock(title).Style(OperatorTheme.Caption);
        Actions.HorizontalAlignment = Align.End;
        Actions.Spacing = 1;
        Feedback.Wrap(true);
        Dialog.TopRightText = new Button("Esc ×") { IsTabStop = false }.Click(Dialog.Close);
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

    internal void Show()
    {
        Dialog.Show();
        if (InitialFocus != null) Dialog.App?.Focus(InitialFocus);
    }

    protected Visual? InitialFocus { get; init; }
    internal virtual void Update(OperationsSnapshot snapshot) { }

    protected Grid Field(string label, Visual field)
    {
        var row = FieldRow(label, field);
        Body.Children.Add(row);
        return row;
    }

    protected static Grid FieldRow(string label, Visual field) => new Grid()
            .Columns(new ColumnDefinition { Width = GridLength.Fixed(25) }, new ColumnDefinition { Width = GridLength.Star(1) })
            .Cell(new TextBlock(label).Wrap(true), 0, 0)
            .Cell(field.HorizontalAlignment(Align.Stretch), 0, 1);

    protected Button ActionButton(string label, Action action)
    {
        var button = new Button(label).Click(() => { if (!Busy) action(); });
        Actions.Children.Insert(Actions.Children.Count - 1, button);
        return button;
    }

    protected static Grid FileField(TextBox box, string directory, bool schematic) => new Grid()
        .Columns(new ColumnDefinition { Width = GridLength.Star(1) }, new ColumnDefinition { Width = GridLength.Auto })
        .Cell(box.HorizontalAlignment(Align.Stretch), 0, 0)
        .Cell(new Button(GetText("Browse")).Click(() => new WorldFilePicker(directory, box.Text, selected =>
        {
            box.Text = selected;
            box.CaretIndex = selected.Length;
        }, schematic).Show()), 0, 1);

    protected void PrimaryAction(string label, Action action)
    {
        Actions.Children.Clear();
        Actions.Children.Add(new Button(GetText("Cancel")).Click(Dialog.Close));
        Actions.Children.Add(new Button(label).Style(OperatorTheme.PrimaryButton).Click(() => { if (!Busy) action(); }));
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
