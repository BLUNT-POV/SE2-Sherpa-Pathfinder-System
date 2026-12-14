using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace SE2Drivetrain.Game;

/// <summary>Sherpa's own work, timed piece by piece for the Lagometer (contours join when the minimap topo is built).</summary>
internal enum LagPiece { Rays, Route, Search, Shape, Draw }

/// <summary>
/// LAGOMETER (user 2026-12-14: lag must be SEEN, as confirmation, and say WHERE it comes from - hazards, ray scanning,
/// contours, or the game / graphics outside the plugin; don't just blame the plugin). Top of the Num9 panel, last 30 s:
/// white = whole game frame, orange = slowest Pathfinder step, green = Sherpa's drawing, ms on one scale; dashed guide =
/// 16.7 ms (one frame at 60 fps). Headline names the source of the last 2 s; the full breakdown is in the LOAD log line.
/// An exception to the 12-12 "bars, no line charts" rule: load over time needs a line. Samples every 0.25 s.
/// </summary>
internal static partial class WheelControl
{
    private const int LagSamples = 120;                 // 30 s at 4 a second
    private const double LagW = 300, LagH = 56, LagFrameMs = 1000.0 / 60.0, LagSpikeMs = 25.0;
    private static readonly string[] LagNames = { "ray scanning", "route planning", "hazard search", "hazard shapes", "drawing" };
    private static readonly double[] _lagScan = new double[LagSamples], _lagDraw = new double[LagSamples], _lagFrame = new double[LagSamples];
    private static readonly double[] _lagWorstMs = new double[LagSamples];
    private static readonly int[] _lagWorst = new int[LagSamples];
    private static int _lagHead, _lagCount, _lagLines;
    private static double _lagScanMax, _lagDrawMax, _lagFrameMax;
    private static long _lagSampleMs, _lagFrameTs;
    private static readonly double[] _pieceWin = new double[5], _pieceLog = new double[5];   // slowest per piece: this sample / this log window
    private static double _frameLog;
    private static double _stripShapeMs;   // the strip's shape build inside FinishPath (server), taken out of "route planning"
    private static int _spikes, _spikesSherpa;

    private static Canvas? _lagCanvas;
    private static TextBlock? _lagTitle, _lagFrameText, _lagScanText, _lagDrawText, _lagSource;
    private static IBrush? _lagScanBrush, _lagDrawBrush, _lagFrameBrush, _lagGuideBrush, _lagBadBrush, _lagOkBrush;

    /// <summary>Server or client: one piece of Sherpa's work took ms.</summary>
    private static void NotePiece(LagPiece p, double ms)
    {
        int i = (int)p;
        if (ms > _pieceWin[i]) _pieceWin[i] = ms;
        if (ms > _pieceLog[i]) _pieceLog[i] = ms;
    }

    /// <summary>Server: every Pathfinder step (with NoteScanStep).</summary>
    private static void LagScan(double ms)
    {
        if (ms > _lagScanMax) _lagScanMax = ms;
    }

    /// <summary>
    /// Client, every drawn frame (from NoteDraw; the draw hook runs once a frame - the LOAD log counts ~60 a second):
    /// the time since the last frame = the whole game's frame. One sample per 0.25 s = the worst of that quarter second.
    /// </summary>
    private static void LagDraw(double ms, int lines, long now)
    {
        NotePiece(LagPiece.Draw, ms);
        long ts = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_lagFrameTs != 0)
        {
            double frame = System.Diagnostics.Stopwatch.GetElapsedTime(_lagFrameTs, ts).TotalMilliseconds;
            if (frame < 1000)   // longer = paused / menu, not a frame
            {
                if (frame > _lagFrameMax) _lagFrameMax = frame;
                if (frame > _frameLog) _frameLog = frame;
            }
        }
        _lagFrameTs = ts;
        if (ms > _lagDrawMax) _lagDrawMax = ms;
        _lagLines = lines;
        if (now - _lagSampleMs < 250)
            return;
        _lagSampleMs = now;
        int worst = 0;
        for (int i = 1; i < _pieceWin.Length; i++)
            if (_pieceWin[i] > _pieceWin[worst]) worst = i;
        _lagScan[_lagHead] = _lagScanMax;
        _lagDraw[_lagHead] = _lagDrawMax;
        _lagFrame[_lagHead] = _lagFrameMax;
        _lagWorst[_lagHead] = worst;
        _lagWorstMs[_lagHead] = _pieceWin[worst];
        if (_lagFrameMax > LagSpikeMs)
        {
            _spikes++;
            if (SherpaToBlame(_lagFrameMax, _pieceWin[worst])) _spikesSherpa++;
        }
        _lagHead = (_lagHead + 1) % LagSamples;
        if (_lagCount < LagSamples) _lagCount++;
        _lagScanMax = _lagDrawMax = _lagFrameMax = 0;
        Array.Clear(_pieceWin);
    }

    /// <summary>
    /// A slow frame is put on Sherpa only when one piece of Sherpa's work took at least a quarter of it; otherwise the
    /// time went elsewhere (the game, graphics, terrain loading) - Sherpa can't see which.
    /// </summary>
    private static bool SherpaToBlame(double frameMs, double pieceMs) => pieceMs >= 0.25 * frameMs;

    /// <summary>For the LOAD log line (client, every 5 s): frame, spikes and every piece's slowest; then reset.</summary>
    private static string LagLogText()
    {
        string s = $"frame max {_frameLog:F1} ms, spikes over {LagSpikeMs:F0} ms: {_spikes} ({_spikesSherpa} Sherpa, {_spikes - _spikesSherpa} outside); slowest pieces: "
            + string.Join(", ", LagNames.Select((n, i) => $"{n} {_pieceLog[i]:F1}")) + " ms";
        Array.Clear(_pieceLog);
        _frameLog = 0;
        _spikes = _spikesSherpa = 0;
        return s;
    }

    /// <summary>UI thread, with the panel: heading, source headline, legend, graph.</summary>
    private static Control BuildLagMeter(IBrush text, IBrush dim)
    {
        _lagScanBrush = new SolidColorBrush(Color.FromRgb(255, 140, 0));
        _lagDrawBrush = new SolidColorBrush(Color.FromRgb(90, 210, 110));
        _lagFrameBrush = new SolidColorBrush(Color.FromRgb(235, 235, 235));
        _lagGuideBrush = new SolidColorBrush(Color.FromArgb(150, 200, 200, 200));
        _lagBadBrush = new SolidColorBrush(Color.FromRgb(255, 90, 70));
        _lagOkBrush = text;
        var box = new StackPanel { Spacing = 1, Margin = new Thickness(0, 0, 0, 6) };
        box.Children.Add(_lagTitle = new TextBlock { Text = "LAGOMETER", Foreground = text, FontSize = 12, FontWeight = FontWeight.Bold });
        box.Children.Add(_lagSource = new TextBlock { Text = "", Foreground = text, FontSize = 11, FontWeight = FontWeight.Bold });
        var legend = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 10 };
        legend.Children.Add(_lagFrameText = new TextBlock { Text = "frame", Foreground = _lagFrameBrush, FontSize = 10 });
        legend.Children.Add(_lagScanText = new TextBlock { Text = "scan", Foreground = _lagScanBrush, FontSize = 10 });
        legend.Children.Add(_lagDrawText = new TextBlock { Text = "draw", Foreground = _lagDrawBrush, FontSize = 10 });
        legend.Children.Add(new TextBlock { Text = "- - 60 fps", Foreground = dim, FontSize = 10 });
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
        if (_lagCanvas == null || _lagTitle == null || _lagSource == null || _lagFrameText == null || _lagScanText == null || _lagDrawText == null)
            return;
        bool live = Environment.TickCount64 - _loadLineMs <= 2000;
        int n = _lagCount, head = _lagHead;
        int last = (head - 1 + LagSamples) % LagSamples;
        _lagTitle.Text = live ? $"LAGOMETER   {_lagLines} lines" : "LAGOMETER   Pathfinder not drawing";
        _lagFrameText.Text = n > 0 ? $"frame {_lagFrame[last]:F0} ms" : "frame";
        _lagScanText.Text = n > 0 ? $"scan {_lagScan[last]:F1} ms" : "scan";
        _lagDrawText.Text = n > 0 ? $"draw {_lagDraw[last]:F2} ms" : "draw";
        // Headline: the last 2 s (8 samples) - the worst frame, and Sherpa's slowest piece then.
        double worstFrame = 0, pieceMs = 0;
        int piece = 0;
        for (int k = 0; k < Math.Min(8, n); k++)
        {
            int i = (head - 1 - k + 2 * LagSamples) % LagSamples;
            if (_lagFrame[i] > worstFrame) worstFrame = _lagFrame[i];
            if (_lagWorstMs[i] > pieceMs) { pieceMs = _lagWorstMs[i]; piece = _lagWorst[i]; }
        }
        if (!live || n == 0)
        { _lagSource.Text = ""; }
        else if (worstFrame <= LagSpikeMs)
        { _lagSource.Text = $"Smooth - Sherpa's slowest: {LagNames[piece]} {pieceMs:F1} ms"; _lagSource.Foreground = _lagOkBrush; }
        else if (SherpaToBlame(worstFrame, pieceMs))
        { _lagSource.Text = $"LAG {worstFrame:F0} ms - Sherpa: {LagNames[piece]} {pieceMs:F1} ms"; _lagSource.Foreground = _lagBadBrush; }
        else
        { _lagSource.Text = $"LAG {worstFrame:F0} ms - outside Sherpa (game / graphics); Sherpa max {pieceMs:F1} ms"; _lagSource.Foreground = _lagBadBrush; }

        double top = LagFrameMs * 1.5;
        for (int k = 0; k < n; k++)
        {
            int i = (head - n + k + LagSamples) % LagSamples;
            top = Math.Max(top, Math.Max(_lagFrame[i], Math.Max(_lagScan[i], _lagDraw[i])) * 1.1);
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
        var frame = new List<Point>(n);
        var scan = new List<Point>(n);
        var draw = new List<Point>(n);
        for (int k = 0; k < n; k++)
        {
            int i = (head - n + k + LagSamples) % LagSamples;
            double x = LagW - (n - 1 - k) * (LagW / (LagSamples - 1));   // newest at the right edge
            frame.Add(new Point(x, Y(_lagFrame[i])));
            scan.Add(new Point(x, Y(_lagScan[i])));
            draw.Add(new Point(x, Y(_lagDraw[i])));
        }
        _lagCanvas.Children.Add(new Polyline { Points = frame, Stroke = _lagFrameBrush, StrokeThickness = 1.2 });
        _lagCanvas.Children.Add(new Polyline { Points = draw, Stroke = _lagDrawBrush, StrokeThickness = 1.5 });
        _lagCanvas.Children.Add(new Polyline { Points = scan, Stroke = _lagScanBrush, StrokeThickness = 1.5 });
    }
}
