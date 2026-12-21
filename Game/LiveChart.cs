using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Keen.VRage.Core.Input;
using Keen.VRage.Input;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Metrics panel (Numpad 9; opens with the gauge). User 2026-12-12: no line charts - bars that obviously show the
/// data. The body is built by SpecCompare.BuildCompare (what Sherpa did, incidents per km by slope ON vs OFF, the
/// per-mode listing) and rebuilt only when its numbers change. UI thread only.
/// </summary>
internal static partial class WheelControl
{
    private static readonly DigitalInput ChartKey = PluginKeys.Get("infoPanel", "Keyboard::Numpad9");
    private static bool _chartWasDown;
    private static volatile bool _chartOn;
    private const double ChartW = 436;   // user 2026-12-21: was 466; narrower so the left panel clears the SPD box at 100 % HUD

    private static Border? _chartPanel;
    // Made on first use (UI thread). A static Avalonia brush is built when the plugin loads, before the
    // game UI exists, and blacked out the main menu (2026-12-09).
    private static IBrush? _chartOnBrush, _chartOffBrush;
    private static IBrush ChartOnBrush => _chartOnBrush ??= new SolidColorBrush(Color.FromRgb(90, 210, 110));
    private static IBrush ChartOffBrush => _chartOffBrush ??= new SolidColorBrush(Color.FromRgb(255, 140, 0));

    /// <summary>Called from the input handler every frame (with the other gauge keys).</summary>
    private static void ChartKeyCheck(InputDeviceManager dm)
    {
        bool down = dm.Keyboard?.GetDigitalState(ChartKey) ?? false;
        if (down && !_chartWasDown && (_seatedVehicle != null || OverlayOn))   // on foot only with the Physics Overlay on (user 2026-12-21)
        {
            _chartOn = !_chartOn;
            Log.Write($"Metrics panel {(_chartOn ? "on" : "off")}.");
            Avalonia.Threading.Dispatcher.UIThread.Post(ApplyGaugeVisibility);
        }
        _chartWasDown = down;
    }

    private static Border BuildChart(IBrush text, IBrush plate)
    {
        // Info panel (user 2026-12-12): vehicle specs on top, Sherpa metrics below, one panel on Numpad9.
        var col = new StackPanel { MinWidth = ChartW };
        col.Children.Add(_chartLag = BuildLagMeter(text));   // user 2026-12-14: Lagometer on top, specs etc. below (LagMeter.cs)
        if (_specList != null)
        {
            _specList.Margin = new Thickness(0, SectionGap, 0, 0);
            col.Children.Add(_specList);
        }
        Control metrics = _chartMetricsHead = SectionHead("Sherpa Metrics");
        metrics.Margin = new Thickness(0, SectionGap, 0, 3);
        col.Children.Add(metrics);
        col.Children.Add(_cmpHost = new StackPanel());
        _cmpShown = "";
        return new Border
        {
            Child = col, Background = plate, CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 5),
            Opacity = 0.92, IsHitTestVisible = false, IsVisible = false,
        };
    }

    /// <summary>UI thread, 10 times a second: show / hide, and rebuild the bars when their numbers change.</summary>
    private static void UpdateChart(RollGauge? g)
    {
        if (_chartPanel == null)
            return;
        _chartPanel.IsVisible = _chartOn;
        if (!_chartOn || _cmpHost == null)
            return;
        ChartOnFoot(false);
        UpdateLagMeter();
        string key = CompareKey();
        if (key == _cmpShown)
            return;
        _cmpShown = key;
        _cmpHost.Children.Clear();
        _cmpHost.Children.Add(BuildCompare());
    }

    private static StackPanel? _cmpHost;
    private static string _cmpShown = "";
    private static Control? _chartLag, _chartMetricsHead;

    /// <summary>On foot (Physics Overlay): Vehicle Specs only - the Lagometer and Sherpa Metrics are about the driven vehicle.</summary>
    private static void ChartOnFoot(bool onFoot)
    {
        if (_chartLag != null) _chartLag.IsVisible = !onFoot;
        if (_chartMetricsHead != null) _chartMetricsHead.IsVisible = !onFoot;
        if (_cmpHost != null) _cmpHost.IsVisible = !onFoot;
        if (_specList != null) _specList.Margin = new Thickness(0, onFoot ? 0 : SectionGap, 0, 0);
    }
}
