using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using System.Text;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Styling;

namespace Vega.TerminalUI;

internal readonly record struct NetworkTrafficSample(
    double InboundKiB, double OutboundKiB, double InboundPackets = 0, double OutboundPackets = 0);

/// <summary>
/// Two side-by-side throughput histories, with the same time window and independent labelled scales.
/// No series paints over the other series, including on monochrome terminals.
/// </summary>
internal sealed class NetworkTrafficChartView
{
    private static readonly Color InboundColor = Color.Rgb(87, 223, 226);
    private static readonly Color OutboundColor = Color.Rgb(247, 223, 91);
    private static readonly Style Divider = Style.None.WithForeground(Color.Rgb(111, 167, 129));
    private readonly State<int> revision = new(0);
    internal Canvas View { get; }
    internal NetworkTrafficChartView() => View = new Canvas(Draw);
    private NetworkTrafficSample[] samples = [];
    private double inboundScaleMaximum = 1d;
    private double outboundScaleMaximum = 1d;

    internal double InboundScaleMaximumForSmoke => inboundScaleMaximum;
    internal double OutboundScaleMaximumForSmoke => outboundScaleMaximum;

    internal void SetSamples(NetworkTrafficSample[] value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (samples.AsSpan().SequenceEqual(value))
            return;

        samples = value;
        inboundScaleMaximum = CalculateScaleMaximum(value, static sample => sample.InboundKiB);
        outboundScaleMaximum = CalculateScaleMaximum(value, static sample => sample.OutboundKiB);
        revision.Value++;
    }

    internal (int InboundHeight, int OutboundHeight) GetBarHeightsForSmoke(int sampleIndex, int plotHeight)
    {
        if ((uint)sampleIndex >= (uint)samples.Length)
            throw new ArgumentOutOfRangeException(nameof(sampleIndex));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(plotHeight);
        NetworkTrafficSample sample = samples[sampleIndex];
        return (
            ScaleHeight(sample.InboundKiB, inboundScaleMaximum, plotHeight),
            ScaleHeight(sample.OutboundKiB, outboundScaleMaximum, plotHeight));
    }

    private void Draw(CanvasContext context)
    {
        _ = revision.Value;
        int width = (View.Bounds.Width - 1) / 2;
        int height = View.Bounds.Height;
        if (width < 2 || height <= 0) return;

        DrawSeries(context, 0, width, height, "↓ " + GetText("IN"), inboundScaleMaximum, InboundColor, true,
            static sample => sample.InboundKiB);
        for (int row = 0; row < height; row++)
            context.SetPixel(width, row, new Rune('│'), Divider);
        DrawSeries(context, width + 1, width, height, "↑ " + GetText("OUT"), outboundScaleMaximum, OutboundColor, false,
            static sample => sample.OutboundKiB);
    }

    private void DrawSeries(CanvasContext context, int x, int width, int height, string title,
        double scale, Color color, bool incoming, Func<NetworkTrafficSample, double> selector)
    {
        var current = samples.Length > 0 ? samples[^1] : default;
        string rate = FormatScale(selector(current)) + " " + GetText("KiB/s");
        if (rate.Length + title.Length + 1 > width) title = title[..1];
        Legend(title, rate, 0, Style.None.WithForeground(color) | TextStyle.Bold);
        int plotHeight = height - 1;
        if (height >= 4)
        {
            string packets = FormatScale(incoming ? current.InboundPackets : current.OutboundPackets) + " " + GetText("pkt/s");
            string ceiling = "≤ " + FormatScale(scale) + " " + GetText("KiB/s");
            plotHeight--;
            Legend(packets, ceiling, height - 1, Style.None.WithForeground(OperatorTheme.Subtle));
        }
        void Legend(string left, string right, int row, Style style)
        {
            context.WriteText(x, row, left.AsSpan(0, Math.Min(width, left.Length)), style);
            if (width > left.Length + right.Length)
                context.WriteText(x + width - right.Length, row, right, style);
        }
        if (plotHeight <= 0 || samples.Length == 0) return;
        var fill = Style.None.WithForeground(color).WithBackground(color);
        int columns = Math.Min(width, samples.Length);
        for (int column = 0; column < columns; column++)
        {
            // Both plots share the exact same time bins. Peak aggregation
            // preserves bursts when history is wider than the terminal.
            int first = column * samples.Length / columns;
            int end = (column + 1) * samples.Length / columns;
            double peak = 0;
            for (int i = first; i < end; i++)
            {
                double value = selector(samples[i]);
                if (double.IsFinite(value)) peak = Math.Max(peak, value);
            }
            int rows = ScaleHeight(peak, scale, plotHeight);
            if (rows > 0)
                context.FillRect(x + width - columns + column, plotHeight + 1 - rows, 1, rows, new Rune('#'), fill);
        }
    }

    private static int ScaleHeight(double value, double maximum, int height)
    {
        if (!double.IsFinite(value) || value <= 0d || height <= 0)
            return 0;
        double normalized = Math.Clamp(value / maximum, 0d, 1d);
        return Math.Clamp((int)Math.Ceiling(normalized * height), 1, height);
    }

    private static double CalculateScaleMaximum(
        IReadOnlyList<NetworkTrafficSample> values,
        Func<NetworkTrafficSample, double> selector)
    {
        double maximum = 0d;
        for (int i = 0; i < values.Count; i++)
        {
            double value = selector(values[i]);
            if (double.IsFinite(value) && value > maximum)
                maximum = value;
        }

        if (maximum <= 0d)
            return 1d;

        double raw = maximum * 1.10d;
        double power = Math.Pow(10d, Math.Floor(Math.Log10(raw)));
        double normalized = raw / power;
        double nice = normalized <= 1d ? 1d : normalized <= 2d ? 2d : normalized <= 5d ? 5d : 10d;
        return Math.Max(1d, nice * power);
    }

    internal static string FormatScale(double packetsPerSecond)
    {
        if (!double.IsFinite(packetsPerSecond) || packetsPerSecond <= 0d)
            return "0";
        if (packetsPerSecond >= 1_000_000d)
            return string.Create(CultureInfo.InvariantCulture, $"{packetsPerSecond / 1_000_000d:0.#}M");
        if (packetsPerSecond >= 1_000d)
            return string.Create(CultureInfo.InvariantCulture, $"{packetsPerSecond / 1_000d:0.#}k");
        if (packetsPerSecond >= 100d)
            return string.Create(CultureInfo.InvariantCulture, $"{packetsPerSecond:0}");
        if (packetsPerSecond >= 10d)
            return string.Create(CultureInfo.InvariantCulture, $"{packetsPerSecond:0.#}");
        return string.Create(CultureInfo.InvariantCulture, $"{packetsPerSecond:0.##}");
    }
}
