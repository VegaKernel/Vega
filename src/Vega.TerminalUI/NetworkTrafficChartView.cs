using static Vega.Contracts.Localization.VegaText;
using System.Globalization;
using System.Text;
using XenoAtom.Terminal.UI;
using XenoAtom.Terminal.UI.Controls;
using XenoAtom.Terminal.UI.Styling;

namespace Vega.TerminalUI;

internal readonly record struct NetworkTrafficSample(
    double InboundPacketsPerSecond,
    double OutboundPacketsPerSecond);

/// <summary>
/// Overlayed inbound/outbound network packet-rate bars with independent vertical scales.
/// The left scale belongs to inbound traffic and the right scale belongs to outbound traffic, so a quiet direction
/// remains visible even when the opposite direction is orders of magnitude larger.
/// </summary>
internal sealed class NetworkTrafficChartView
{
    private const int AxisWidth = 8;
    private static readonly Style InboundAttribute = Style.None.WithForeground(Color.Rgb(87, 223, 226));
    private static readonly Style OutboundAttribute = Style.None.WithForeground(Color.Rgb(247, 223, 91));
    private static readonly Style OverlapAttribute = OutboundAttribute.WithBackground(Color.Rgb(44, 125, 140));
    private static readonly Style GridAttribute = Style.None.WithForeground(Color.Rgb(111, 167, 129));
    private readonly State<int> revision = new(0);
    internal Canvas View { get; }
    internal NetworkTrafficChartView() => View = new Canvas(Draw);
    private NetworkTrafficSample[] samples = [];
    private double inboundScaleMaximum = 1d;
    private double outboundScaleMaximum = 1d;

    internal double InboundScaleMaximumForSmoke => inboundScaleMaximum;
    internal double OutboundScaleMaximumForSmoke => outboundScaleMaximum;
    internal int PlotWidthForSmoke => Math.Max(0, View.Bounds.Width - AxisWidth * 2);

    internal void SetSamples(NetworkTrafficSample[] value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (samples.AsSpan().SequenceEqual(value))
            return;

        samples = value;
        inboundScaleMaximum = CalculateScaleMaximum(value, static sample => sample.InboundPacketsPerSecond);
        outboundScaleMaximum = CalculateScaleMaximum(value, static sample => sample.OutboundPacketsPerSecond);
        revision.Value++;
    }

    internal (int InboundHeight, int OutboundHeight) GetBarHeightsForSmoke(int sampleIndex, int plotHeight)
    {
        if ((uint)sampleIndex >= (uint)samples.Length)
            throw new ArgumentOutOfRangeException(nameof(sampleIndex));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(plotHeight);
        NetworkTrafficSample sample = samples[sampleIndex];
        return (
            ScaleHeight(sample.InboundPacketsPerSecond, inboundScaleMaximum, plotHeight),
            ScaleHeight(sample.OutboundPacketsPerSecond, outboundScaleMaximum, plotHeight));
    }

    private void Draw(CanvasContext context)
    {
        _ = revision.Value;

        int width = View.Bounds.Width;
        int height = View.Bounds.Height;
        if (width <= AxisWidth * 2 || height <= 0)
            return;

        int plotX = AxisWidth;
        int plotWidth = width - AxisWidth * 2;
        int rightAxisX = plotX + plotWidth;

        DrawAxisLabels(context, height, rightAxisX);
        if (samples.Length == 0 || plotWidth <= 0)
            return;

        for (int column = 0; column < plotWidth; column++)
        {
            int sampleIndex = MapSampleIndex(column, plotWidth, samples.Length);
            NetworkTrafficSample sample = samples[sampleIndex];
            int inboundHeight = ScaleHeight(sample.InboundPacketsPerSecond, inboundScaleMaximum, height);
            int outboundHeight = ScaleHeight(sample.OutboundPacketsPerSecond, outboundScaleMaximum, height);

            for (int row = 0; row < height; row++)
            {
                int level = height - row;
                bool inbound = inboundHeight >= level;
                bool outbound = outboundHeight >= level;
                if (!inbound && !outbound)
                    continue;

                if (inbound && outbound)
                {
                    context.SetPixel(plotX + column, row, new Rune('▒'), OverlapAttribute);
                }
                else if (inbound)
                {
                    context.SetPixel(plotX + column, row, new Rune('█'), InboundAttribute);
                }
                else
                {
                    context.SetPixel(plotX + column, row, new Rune('▓'), OutboundAttribute);
                }
            }
        }

        return;
    }

    private void DrawAxisLabels(CanvasContext context, int height, int rightAxisX)
    {
        int middleRow = (height - 1) / 2;
        int bottomRow = height - 1;

        DrawLeftAxisRow(context, 0, FormatScale(inboundScaleMaximum), GetText("IN"));
        if (middleRow > 0 && middleRow < bottomRow)
            DrawLeftAxisRow(context, middleRow, FormatScale(inboundScaleMaximum * 0.5d), null);
        if (bottomRow > 0)
            DrawLeftAxisRow(context, bottomRow, "0", null);

        DrawRightAxisRow(context, rightAxisX, 0, FormatScale(outboundScaleMaximum), GetText("OUT"));
        if (middleRow > 0 && middleRow < bottomRow)
            DrawRightAxisRow(context, rightAxisX, middleRow, FormatScale(outboundScaleMaximum * 0.5d), null);
        if (bottomRow > 0)
            DrawRightAxisRow(context, rightAxisX, bottomRow, "0", null);
    }

    private void DrawLeftAxisRow(CanvasContext context, int row, string value, string? title)
    {
        string label = title is null ? value : $"{title} {value}";
        if (label.Length > AxisWidth - 1)
            label = label[^Math.Min(label.Length, AxisWidth - 1)..];
        context.WriteText(0, row, label.PadLeft(AxisWidth - 1), InboundAttribute);
        context.SetPixel(AxisWidth - 1, row, new Rune('│'), GridAttribute);
    }

    private void DrawRightAxisRow(CanvasContext context, int x, int row, string value, string? title)
    {
        context.SetPixel(x, row, new Rune('│'), GridAttribute);
        string label = title is null ? value : $"{value} {title}";
        if (label.Length > AxisWidth - 1)
            label = label[..Math.Min(label.Length, AxisWidth - 1)];
        context.WriteText(x + 1, row, label.PadRight(AxisWidth - 1), OutboundAttribute);
    }

    private static int MapSampleIndex(int column, int plotWidth, int sampleCount)
    {
        if (sampleCount <= 1 || plotWidth <= 1)
            return 0;
        return Math.Clamp(
            (int)Math.Round(column * (sampleCount - 1d) / (plotWidth - 1d), MidpointRounding.AwayFromZero),
            0,
            sampleCount - 1);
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

    private static string FormatScale(double packetsPerSecond)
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
