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
    private const double ChartW = 300;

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
        if (down && !_chartWasDown && _seatedVehicle != null)
        {
            _chartOn = !_chartOn;
            Log.Write($"Metrics panel {(_chartOn ? "on" : "off")}.");
            Avalonia.Threading.Dispatcher.UIThread.Post(ApplyGaugeVisibility);
        }
        _chartWasDown = down;
    }

    private static Border BuildChart(IBrush text, IBrush dim, IBrush plate)
    {
        // Info panel (user 2026-12-12): vehicle specs on top, Sherpa metrics below, one panel on Numpad9.
        var col = new StackPanel { Spacing = 2, MinWidth = ChartW };
        if (_specList != null)
            col.Children.Add(_specList);
        col.Children.Add(new TextBlock { Text = "SHERPA METRICS", Foreground = text, FontSize = 11, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 6, 0, 0) });
        col.Children.Add(_loadText = new TextBlock { Text = "", Foreground = dim, FontSize = 10 });   // user 2026-12-14: LAG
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
        if (_loadText != null)
            _loadText.Text = LoadLine();
        string key = CompareKey();
        if (key == _cmpShown)
            return;
        _cmpShown = key;
        _cmpHost.Children.Clear();
        _cmpHost.Children.Add(BuildCompare());
    }

    private static StackPanel? _cmpHost;
    private static TextBlock? _loadText;
    private static string _cmpShown = "";
}
