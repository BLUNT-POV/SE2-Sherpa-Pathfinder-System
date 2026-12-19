using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.Game2.Client.UI.MapScreen;
using Keen.Game2.Simulation.GameSystems.GPS;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Pathfinder stage 4 (user 2026-12-06): the destination is picked EXPLICITLY - never guessed from the
/// heading. Selecting one of your OWN GPS points (not mission / NPC / backpack markers) on the map
/// while seated in a set-up vehicle asks "Set Pathfinder route to X (2.4 km)?" with Yes / No.
/// Selecting the current destination again asks to stop the route. Client UI thread.
/// </summary>
internal static partial class WheelControl
{
    /// <summary>Private GPSViewModel._markersConfiguration (set by Hooks).</summary>
    public static FieldInfo? MarkersConfigField;

    private static Border? _askPanel;
    private static TextBlock? _askText;
    private static Action? _askYes, _askAlt;
    private static Button? _askYesBtn, _askAltBtn, _askNoBtn;
    private static DispatcherTimer? _askTimer, _askWatch;
    private static bool _askMapSeen;
    private static GPSMarker? _askedMarker;
    private static long _askedMs;
    private static int _selectLogs;
    private static bool _clearingSelection;
    private static GPSViewModel? _lastGpsView;

    /// <summary>
    /// After a question is answered, clear the list selection so clicking the same point again is a new
    /// selection (a click on the already-selected entry changes nothing and never reaches the hook).
    /// </summary>
    private static void ClearGpsSelection()
    {
        GPSViewModel? view = _lastGpsView;
        if (view == null)
            return;
        try
        {
            _clearingSelection = true;
            view.SelectedMarker = null;
        }
        catch (Exception ex)
        {
            FirstFire("gps-clear", $"Pathfinder: could not clear the GPS selection: {ex.Message}");
        }
        finally
        {
            _clearingSelection = false;
        }
    }

    /// <summary>Harmony postfix on GPSViewModel.SelectedMarker (setter).</summary>
    public static void GpsSelectedPostfix(GPSViewModel __instance)
    {
        if (_clearingSelection)
            return;
        GPSMarker? marker = __instance.SelectedMarker?.GPSMarker;
        if (_selectLogs < 30)
        {   // 6th test: the first pick on the map asked nothing - see what the first selection looks like
            _selectLogs++;
            Log.Write($"Pathfinder: GPS list selection -> {(__instance.SelectedMarker == null ? "none" : marker == null ? "an entry without a marker" : $"'{marker.Name}'")}.");
        }
        if (marker == null)
            return;
        _lastGpsView = __instance;
        Vehicle? seated = _seatedVehicle;
        bool recently = seated == null && _leftSetUpSeatMs != 0 && Environment.TickCount64 - _leftSetUpSeatMs < 5 * 60_000;
        if (!recently && (seated == null || !seated.SetUp))
        {   // only from the seat of a set-up vehicle: browsing the map on foot asks nothing
            Log.Write($"Pathfinder: GPS '{marker.Name}' selected, but not seated in a set-up vehicle{(seated == null ? " (no seat known)" : "")} - no question.");
            return;
        }
        long now = Environment.TickCount64;
        if (ReferenceEquals(marker, _askedMarker) && now - _askedMs < 3000)
            return;   // the same pick reported twice
        var config = MarkersConfigField?.GetValue(__instance) as GPSMarkersConfiguration;
        if (config == null || !Equals(marker.GPSMarkerType, config.PlayerMadeMarkerType))
        {
            Log.Write($"Pathfinder: GPS '{marker.Name}' is not one of your own markers - not offered as a destination.");
            return;
        }
        _askedMarker = marker;
        _askedMs = now;
        string name = marker.Name ?? "GPS";
        PathTarget? current = _target;
        Keen.VRage.Library.Mathematics.Vector3D pos = marker.Position;
        if (current != null && (current.Position - pos).LengthSquared() < 1.0)
            Ask(_nextStops.Length > 0 ? $"Stop the whole Pathfinder route ({1 + _nextStops.Length} stops)?" : $"Stop Pathfinder route to {name}?",
                () => ClearRouteList($"route to '{name}' stopped"));
        else if (Array.FindIndex(_nextStops, s => (s.Position - pos).LengthSquared() < 1.0) is int si and >= 0)
            Ask($"Remove stop {name} from the route?", () => RemoveStop(si));
        else
        {
            float km = __instance.SelectedMarker?.Distance ?? 0f;
            string dist = km >= 1f ? $"{km:F1} km" : $"{km * 1000f:F0} m";
            var picked = new PathTarget(name, pos);
            if (current == null)
                Ask($"Set Pathfinder route to {name} ({dist})?", () => SetRoute(picked, dist));
            else
                // GPS stops (user 2026-12-09): with a route running, a new point can replace it or join it.
                Ask($"Route to {current.Name} is running. {name} ({dist}):", () => SetRoute(picked, dist),
                    "Go There Instead", "Cancel", () => AddStop(picked), "Add as Stop");
        }
    }

    /// <summary>A small Yes / No panel on the overlay (clickable while the map is open).</summary>
    private static void Ask(string question, Action yes, string yesLabel = "Yes", string noLabel = "No", Action? alt = null, string? altLabel = null)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (_askPanel == null)
                {
                    var top = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
                    var layer = top == null ? null : OverlayLayer.GetOverlayLayer(top);
                    if (layer == null)
                        return;
                    _askText = new TextBlock { FontSize = 18, Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap, MaxWidth = 420 };
                    Button MakeButton(string text, Color colour, Action click)
                    {
                        var b = new Button
                        {
                            Content = new TextBlock { Text = text, FontSize = 16, FontWeight = FontWeight.Bold, Foreground = Brushes.Black, Tag = "label" },
                            Background = new SolidColorBrush(colour), Padding = new Thickness(22, 6), Margin = new Thickness(6, 0),
                            // Never take keyboard focus from the map (3rd test: after YES the map "stuck").
                            Focusable = false,
                        };
                        b.Click += (_, _) => click();
                        return b;
                    }
                    var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
                    _askYesBtn = MakeButton("Yes", Color.FromRgb(90, 210, 110), () => { var a = _askYes; HideAsk(); a?.Invoke(); });
                    _askAltBtn = MakeButton("", Color.FromRgb(110, 190, 240), () => { var a = _askAlt; HideAsk(); a?.Invoke(); });
                    _askNoBtn = MakeButton("No", Color.FromRgb(200, 200, 200), HideAsk);
                    buttons.Children.Add(_askYesBtn);
                    buttons.Children.Add(_askAltBtn);
                    buttons.Children.Add(_askNoBtn);
                    var stack = new StackPanel();
                    stack.Children.Add(new TextBlock { Text = "Pathfinder", FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(170, 170, 170)) });
                    stack.Children.Add(_askText);
                    stack.Children.Add(buttons);
                    _askPanel = new Border
                    {
                        Child = stack, Padding = new Thickness(18, 12),
                        Background = new SolidColorBrush(Color.FromArgb(220, 20, 22, 26)),
                        BorderBrush = new SolidColorBrush(Color.FromRgb(255, 190, 40)), BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                    };
                    layer.Children.Add(_askPanel);
                    _askTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
                    _askTimer.Tick += (_, _) => HideAsk();
                    _askWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                    _askWatch.Tick += (_, _) => WatchAskMap();
                }
                _askText!.Text = question;
                _askYes = yes;
                _askAlt = alt;
                ((TextBlock)_askYesBtn!.Content!).Text = yesLabel;
                ((TextBlock)_askNoBtn!.Content!).Text = noLabel;
                ((TextBlock)_askAltBtn!.Content!).Text = altLabel ?? "";
                _askAltBtn.IsVisible = alt != null;
                _askPanel.IsVisible = true;
                // Centred, in the lower third.
                _askPanel.Measure(Size.Infinity);
                double w = (_askPanel.Parent as Visual)?.Bounds.Width ?? 0, h = (_askPanel.Parent as Visual)?.Bounds.Height ?? 0;
                Canvas.SetLeft(_askPanel, Math.Max(0, (w - _askPanel.DesiredSize.Width) / 2));
                Canvas.SetTop(_askPanel, Math.Max(0, h * 0.66));
                _askTimer!.Stop();
                _askTimer.Start();
                _askMapSeen = TerminalOpen();
                _askWatch!.Start();
            }
            catch (Exception ex)
            {
                FirstFire("path-ask", $"Pathfinder question failed: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Ten times a second while a question is open: the map / terminal has closed (Esc or its key), so the question closes
    /// too and counts as cancelled, the route stays as it was (user 2026-12-18). Uses the same check that hides the Gauge on
    /// the map; a hook on the game's OnTerminalClosed did not close it in game (2026-12-18).
    /// </summary>
    private static void WatchAskMap()
    {
        if (TerminalOpen())
        {
            _askMapSeen = true;
            return;
        }
        if (!_askMapSeen)
            return;   // never seen open: the check doesn't work here, leave it to the buttons and the 20 s timer
        HideAsk();
        _askedMarker = null;   // the same point may be picked again right away
        Log.Write("Pathfinder: the map closed with a question open - cancelled, route unchanged.");
    }

    private static void HideAsk()
    {
        if (_askPanel is { IsVisible: true })
            ClearGpsSelection();
        _askTimer?.Stop();
        _askWatch?.Stop();
        _askYes = null;
        _askAlt = null;
        if (_askPanel != null)
            _askPanel.IsVisible = false;
    }
}
