using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Sherpa metrics = SHERPA DETECTED AND ACTIVATED (user 2026-12-12: no stock-comparison claims, just what Sherpa offers): grouped bars of things only Sherpa
/// does, counted this game session. No ON vs OFF bars (the old comparison was unfair: each mode was driven on
/// different terrain). Groups: Safety (skids caught, tip saves), Hills (descents held, climbs helped), Traction
/// (auto AWD on), Navigation (hazards avoided, stops reached, km on a Sherpa route). Then the per-mode listing
/// (CapabilityStats.BuildCapTable) without a Stock row.
/// Data is written on the server thread (numbers only); every brush / control is made on the UI thread.
/// </summary>
internal static partial class WheelControl
{
    // ---------------------------------------------------------------- what Sherpa did (counts, this game session)
    private static int _didSkids, _didDescents, _didTipSaves, _didReplans, _didClimbs, _didAwd, _didStops;
    private static double _routeM;   // driven with Sherpa ON while a Sherpa route was active
    internal static void CountSkidCaught() => Interlocked.Increment(ref _didSkids);
    internal static void CountDescentHeld() => Interlocked.Increment(ref _didDescents);
    internal static void CountTipSave() => Interlocked.Increment(ref _didTipSaves);
    internal static void CountReplan() => Interlocked.Increment(ref _didReplans);     // route re-planned around a hazard
    internal static void CountClimbHelped() => Interlocked.Increment(ref _didClimbs);  // climb made with Sherpa ON
    internal static void CountAwdOn() => Interlocked.Increment(ref _didAwd);           // automatic AWD engaged
    internal static void CountStopReached() => Interlocked.Increment(ref _didStops);   // GPS stop reached on a route

    private static long _cmpAtMs, _cmpLogMs;

    /// <summary>Server thread, each anti-roll step of the seated vehicle: km on a Sherpa route; the minute log line.</summary>
    private static void RecordCompare(bool sherpaOn, float speed, float lateralG, float leanDeg, float maxComp, float tipThreat, float slopeDeg)
    {
        long now = Environment.TickCount64;
        double dt = _cmpAtMs == 0 ? 0 : Math.Clamp((now - _cmpAtMs) / 1000.0, 0, 0.5);
        _cmpAtMs = now;
        if (dt > 0 && _pathOn && _target != null && _farRoute != null && float.IsFinite(speed))
            _routeM += Math.Abs(speed) * dt;
        if (now - _cmpLogMs > 60000)
        {
            _cmpLogMs = now;
            Log.Write($"Sherpa metrics: skids caught {_didSkids}, tip saves {_didTipSaves}, descents held {_didDescents}, climbs helped {_didClimbs}, "
                + $"auto AWD on {_didAwd}, hazards avoided {_didReplans}, stops reached {_didStops}, km on Sherpa route {_routeM / 1000:F1}.");
            Log.Write($"Capability by mode: {CapLog()}.");
        }
    }

    private static string Fmt(double x, string f) => double.IsNaN(x) ? "-" : x.ToString(f);

    /// <summary>Changes when what the panel shows changes (it only redraws then).</summary>
    private static string CompareKey() =>
        $"{_didSkids},{_didTipSaves},{_didDescents},{_didClimbs},{_didAwd},{_didReplans},{_didStops},{(int)(_routeM / 100)};" + CapKey();

    private static IBrush? _cmpLearning;   // made on first use, UI thread only (see ChartOnBrush)
    private static IBrush CmpLearning => _cmpLearning ??= new SolidColorBrush(Color.FromRgb(255, 190, 60));
    private const double VBarH = 48, VBarW = 22;

    /// <summary>UI thread: the whole metrics panel body (grouped bars + listing).</summary>
    private static Control BuildCompare()
    {
        var col = new StackPanel { Spacing = 2 };
        IBrush dim = _keyDim ?? Brushes.Gray, text = _keyText ?? Brushes.White;

        col.Children.Add(new TextBlock { Text = "SHERPA DETECTED AND ACTIVATED - this session", Foreground = text, FontSize = 10, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 2, 0, 0) });
        double km = _routeM / 1000.0;
        (string Group, (string Name, double N, string Text)[] Bars)[] groups =
        {
            ("SAFETY", new[] { ("Skids caught", (double)_didSkids, _didSkids.ToString()), ("Tip saves", _didTipSaves, _didTipSaves.ToString()) }),
            ("HILLS", new[] { ("Descents held", (double)_didDescents, _didDescents.ToString()), ("Climbs helped", _didClimbs, _didClimbs.ToString()) }),
            ("TRACTION", new[] { ("Auto AWD on", (double)_didAwd, _didAwd.ToString()) }),
            ("NAVIGATION", new[] { ("Hazards avoided", (double)_didReplans, _didReplans.ToString()), ("Stops reached", _didStops, _didStops.ToString()), ("km on route", km, km.ToString("0.0")) }),
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        foreach (var (group, bars) in groups)
        {
            var g = new StackPanel { Spacing = 1 };
            g.Children.Add(new TextBlock { Text = group, Foreground = dim, FontSize = 9, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center });
            var gr = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            foreach (var (name, n, txt) in bars)
                gr.Children.Add(Column(name, new[] { (n, Math.Max(5, n), ChartOnBrush, txt) }, dim, text, 52));   // own scale per bar: counts differ in kind
            g.Children.Add(gr);
            row.Children.Add(g);
        }
        col.Children.Add(row);

        col.Children.Add(BuildCapTable());
        col.Children.Add(new TextBlock { Text = $"{PluginKeys.Label("sherpaToggle", "Keyboard::Numpad7")} switches Sherpa ON / OFF.", Foreground = dim, FontSize = 9, Margin = new Thickness(0, 3, 0, 0) });
        return col;
    }

    /// <summary>One labelled column of vertical bars (bottom-aligned), each with its value on top.</summary>
    private static Control Column(string label, (double Value, double Max, IBrush Colour, string Text)[] bars, IBrush dim, IBrush text, double width)
    {
        var col = new StackPanel { Width = width, Spacing = 1 };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, HorizontalAlignment = HorizontalAlignment.Center };
        foreach (var (value, max, colour, txt) in bars)
        {
            var bar = new StackPanel { Width = VBarW, Spacing = 1 };
            bar.Children.Add(new TextBlock { Text = txt, Foreground = text, FontSize = 9, HorizontalAlignment = HorizontalAlignment.Center });
            double h = max <= 0 || value <= 0 ? 0 : Math.Max(2, VBarH * Math.Min(1, value / max));
            bar.Children.Add(new Border
            {
                Width = VBarW, Height = VBarH, Background = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
                Child = new Border { Height = h, Background = colour, VerticalAlignment = VerticalAlignment.Bottom },
            });
            row.Children.Add(bar);
        }
        col.Children.Add(row);
        col.Children.Add(new TextBlock { Text = label, Foreground = dim, FontSize = 9, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center });
        return col;
    }
}
