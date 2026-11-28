using System.Collections.ObjectModel;
using Terminal.Gui.App;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Vega.Contracts.Operations;

namespace Vega.TerminalUI;

internal abstract class OperatorWindow : Dialog
{
    private Task<string>? pending;
    protected readonly Label Feedback = new() { X = 1, Y = Pos.AnchorEnd(4), Width = Dim.Fill(1), Height = 2 };
    protected bool Busy => pending is not null;

    protected OperatorWindow(string title, int width = 74, int height = 18)
    {
        Title = title;
        Width = Dim.Func(_ => Math.Min(width, App?.Screen.Width ?? width));
        Height = Dim.Func(_ => Math.Min(height, App?.Screen.Height ?? height));
        X = Pos.Center();
        Y = Pos.Center();
        SchemeName = "Base";
        Add(Feedback);
        var close = new Button { Text = "_Close" };
        close.Accepting += (_, e) => { e.Handled = true; App?.RequestStop(this); };
        Buttons = [close];
    }

    protected Button ActionButton(int x, int y, string text, Action action)
    {
        var button = new Button { X = x, Y = y, Text = text };
        button.Accepting += (_, e) => { e.Handled = true; if (!Busy) action(); };
        Add(button);
        return button;
    }

    protected void Submit(Func<Task<string>> operation)
    {
        if (Busy) return;
        Feedback.Text = "Working…";
        pending = Task.Run(async () =>
        {
            try { return await operation().ConfigureAwait(false); }
            catch (OperationCanceledException) { return "Cancelled."; }
            catch (Exception ex) { return ex.Message; }
        });
    }

    internal void Show(IApplication app, Func<OperationsSnapshot?> latest, CancellationToken stopping)
    {
        bool Refresh()
        {
            if (stopping.IsCancellationRequested) { app.RequestStop(this); return false; }
            if (pending is { IsCompletedSuccessfully: true } done)
            {
                pending = null;
                ShowResult(done.Result);
            }
            if (latest() is { } snapshot) UpdateState(snapshot);
            return true;
        }

        if (latest() is { } first) UpdateState(first);
        object? timer = app.AddTimeout(TimeSpan.FromMilliseconds(200), Refresh);
        try { app.Run(this); }
        finally { if (timer is not null) app.RemoveTimeout(timer); }
    }

    protected virtual void ShowResult(string text) => Feedback.Text = text;
    protected virtual void UpdateState(OperationsSnapshot snapshot) { }

    protected static CyclingDropDownList Choices(int y, params string[] values) => new()
    {
        X = 19, Y = y, Width = 25, ReadOnly = true,
        Source = new ListWrapper<string>(new ObservableCollection<string>(values)), Text = values[0]
    };

    protected static Label LabelAt(int y, string text = "") => new() { X = 1, Y = y, Width = Dim.Fill(1), Text = text };
}
