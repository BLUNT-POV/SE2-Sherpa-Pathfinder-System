using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace SE2Drivetrain.Game;

/// <summary>
/// LAGOMETER (user 2026-12-14: lag must be SEEN, as confirmation - a text line did not stand out): a line graph at the
/// top of the Num9 panel, last 30 s. Orange = slowest Pathfinder step (strip survey or 200 m circle), green = time to
/// draw route + hazards, both in ms on one scale; dashed guide = 16.7 ms (one frame at 60 fps). An exception to the
/// 12-12 "bars, no line charts" rule for this panel: load over time needs a line. Samples every 0.25 s from NoteDraw.
/// </summary>
internal static partial class WheelControl
{
    private const int LagSamples = 120;                 // 30 s at 4 a second
    private const double LagW = 300, LagH = 56, LagFrameMs = 1000.0 / 60.0;
    private static readonly double[] _lagScan = new double[LagSamples], _lagDraw = new double[LagSamples];
    private static int _lagHead, _lagCount, _lagLines;
    private static double _lagScanMax, _lagDrawMax;
    private static long _lagSampleMs;

    private static Canvas? _lagCanvas;
    private static TextBlock? _lagTitle, _lagScanText, _lagDrawText;
    private static IBrush? _lagScanBrush, _lagDrawBrush, _lagGuideBrush;

    /// <summary>Server: every Pathfinder step (with NoteScanStep).</summary>
    private static void LagScan(double ms)
    {
        if (ms > _lagScanMax) _lagScanMax = ms;
    }

    /// <summary>Client, every drawn frame (from NoteDraw): one sample per 0.25 s = the worst of that quarter second.</summary>
    private static void LagDraw(double ms, int lines, long now)
    {
        if (ms > _lagDrawMax) _lagDrawMax = ms;
        _lagLines = lines;
        if (now - _lagSampleMs < 250)
            return;
        _lagSampleMs = now;
        _lagScan[_lagHead] = _lagScanMax;
        _lagDraw[_lagHead] = _lagDrawMax;
        _lagHead = (_lagHead + 1) % LagSamples;
        if (_lagCount < LagSamples) _lagCount++;
        _lagScanMax = _lagDrawMax = 0;
    }

    /// <summary>UI thread, with the panel: heading, legend, graph.</summary>
    private static Control BuildLagMeter(IBrush text, IBrush dim)
    {
        _lagScanBrush = new SolidColorBrush(Color.FromRgb(255, 140, 0));
        _lagDrawBrush = new SolidColorBrush(Color.FromRgb(90, 210, 110));
        _lagGuideBrush = new SolidColorBrush(Color.FromArgb(150, 200, 200, 200));
        var box = new StackPanel { Spacing = 1, Margin = new Thickness(0, 0, 0, 6) };
        box.Children.Add(_lagTitle = new TextBlock { Text = "LAGOMETER", Foreground = text, FontSize = 12, FontWeight = FontWeight.Bold });
        var legend = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 10 };
        legend.Children.Add(_lagScanText = new TextBlock { Text = "scan", Foreground = _lagScanBrush, FontSize = 10 });
        legend.Children.Add(_lagDrawText = new TextBlock { Text = "draw", Foreground = _lagDrawBrush, FontSize = 10 });
        legend.Children.Add(new TextBlock { Text = "- - one frame (60 fps)", Foreground = dim, FontSize = 10 });
        box.Children.Add(legend);
        box.Children.Add(_lagCanvas = new Canvas
        {
            Width = LagW, Height = LagH, ClipToBounds = true,
            Background = new SolidColorBrush(Color.FromArgb(60, 0, 0, 0)),
        });
        return box;
    }

    /// <summary>UI thread, 10 times a second while the panel is open.</summary>
    private static void UpdateLagMeter()
    {
        if (_lagCanvas == null || _lagTitle == null || _lagScanText == null || _lagDrawText == null)
            return;
        bool live = Environment.TickCount64 - _loadLineMs <= 2000;
        int n = _lagCount, head = _lagHead;
        int last = (head - 1 + LagSamples) % LagSamples;
        _lagTitle.Text = live ? $"LAGOMETER   {_lagLines} lines" : "LAGOMETER   Pathfinder not drawing";
        _lagScanText.Text = n > 0 ? $"scan {_lagScan[last]:F1} ms" : "scan";
        _lagDrawText.Text = n > 0 ? $"draw {_lagDraw[last]:F2} ms" : "draw";
        double top = LagFrameMs * 1.2;
        for (int k = 0; k < n; k++)
        {
            int i = (head - n + k + LagSamples) % LagSamples;
            top = Math.Max(top, Math.Max(_lagScan[i], _lagDraw[i]) * 1.1);
        }
        double Y(double ms) => LagH - 1 - ms / top * (LagH - 2);
        _lagCanvas.Children.Clear();
        double gy = Y(LagFrameMs);
        _lagCanvas.Children.Add(new Line
        {
            StartPoint = new Point(0, gy), EndPoint = new Point(LagW, gy), Stroke = _lagGuideBrush, StrokeThickness = 1,
            StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 4, 3 },
        });
        if (n < 2)
            return;
        var scan = new List<Point>(n);
        var draw = new List<Point>(n);
        for (int k = 0; k < n; k++)
        {
            int i = (head - n + k + LagSamples) % LagSamples;
            double x = LagW - (n - 1 - k) * (LagW / (LagSamples - 1));   // newest at the right edge
            scan.Add(new Point(x, Y(_lagScan[i])));
            draw.Add(new Point(x, Y(_lagDraw[i])));
        }
        _lagCanvas.Children.Add(new Polyline { Points = draw, Stroke = _lagDrawBrush, StrokeThickness = 1.5 });
        _lagCanvas.Children.Add(new Polyline { Points = scan, Stroke = _lagScanBrush, StrokeThickness = 1.5 });
    }
}
