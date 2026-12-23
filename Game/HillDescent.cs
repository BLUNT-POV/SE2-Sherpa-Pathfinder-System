using System.Collections.Concurrent;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Hill descent control (user 2026-12-09): "We need to limit the speed and cap it to maintain a safe speed while
/// descending hills" - spin-outs from speed with All-wheel steering, and a flip at 10:07:40 where speed built from
/// 3 to 18 m/s in 4 s down a 50-60 deg slope before anything braked. Going downhill over the cap (lower when
/// steeper, lower while steering), the vehicle is braked like the soft brake (Space) is held: no drive, a gentle
/// ramped brake split by wheel load, its own dive easing. Space still brakes harder; Sherpa OFF = none (fair
/// comparison). Decided on the server step; the control hook reads it and turns the game's braking on.
/// </summary>
internal static partial class WheelControl
{
    /// <summary>Per vehicle NAME: the speed cap being held (m/s) while hill descent is braking.</summary>
    private static readonly ConcurrentDictionary<string, float> _hdCap = new();
    /// <summary>Per vehicle NAME: steering input 0..1 from the control hook (client).</summary>
    private static readonly ConcurrentDictionary<string, float> _steerInput = new();
    private static readonly ConcurrentDictionary<string, long> _hdUnderSince = new(), _hdLogMs = new();
    private static long _hdToastMs;
    private const float HdBackCap = 4f;   // rolling backwards downhill: you can't see behind

    private static bool HillDescentOn(string name) => _hdCap.ContainsKey(name);

    /// <summary>The cap for this slope and steering, before the tip-risk cut.</summary>
    private static float HdCapFor(float downhillDeg, float steer, bool back)
    {
        WheelSettings s = WheelRules.Settings;
        float t = Math.Clamp((downhillDeg - s.HdGentleDeg) / Math.Max(1f, s.HdSteepDeg - s.HdGentleDeg), 0f, 1f);
        float cap = s.HdCapGentle + (s.HdCapSteep - s.HdCapGentle) * t;
        cap *= 1f - Math.Clamp(s.HdSteerLoss, 0f, 0.8f) * Math.Clamp(steer, 0f, 1f);
        if (back)
            cap = Math.Min(cap, HdBackCap);
        return Math.Max(SoftSafeMin, cap);
    }

    // "Descents held" counts SLOPES (user 2026-12-12: "why aren't you counting by slopes navigated"), not hill descent
    // switch-ons - each Space tap restarted hill descent and counted again (177 in one session). A slope starts at
    // SlopeStartDeg downhill and ends after SlopeEndFlatM driven under SlopeFlatDeg; it counts 1 if hill descent held
    // the speed down anywhere on it.
    private const float SlopeStartDeg = 8f, SlopeFlatDeg = 3f, SlopeEndFlatM = 20f;
    private static readonly ConcurrentDictionary<string, float> _slopeFlatM = new();
    private static readonly ConcurrentDictionary<string, bool> _slopeHeld = new();
    private static readonly ConcurrentDictionary<string, long> _slopeAtMs = new();

    private static void MarkSlopeHeld(string name)
    {
        _slopeFlatM[name] = 0f;   // on a slope for sure
        _slopeHeld[name] = true;
    }

    private static void TrackSlope(string name, float downhill, float speed, bool on, long now)
    {
        float dt = _slopeAtMs.TryGetValue(name, out long at) ? Math.Clamp((now - at) / 1000f, 0f, 0.5f) : 0f;
        _slopeAtMs[name] = now;
        bool onSlope = _slopeFlatM.TryGetValue(name, out float flat);
        if (on && downhill >= SlopeStartDeg)
        {
            _slopeFlatM[name] = 0f;
            return;
        }
        if (!onSlope)
            return;
        if (on && downhill >= SlopeFlatDeg)
            return;   // easing but still downhill: same slope
        flat += speed * dt;
        if (on && flat < SlopeEndFlatM)
        {
            _slopeFlatM[name] = flat;
            return;
        }
        _slopeFlatM.TryRemove(name, out _);
        if (_slopeHeld.TryRemove(name, out bool held) && held)
        {
            CountDescentHeld();
            Log.Write($"Descent held: slope done on '{name}' (counted 1).");
        }
    }

    /// <summary>Server step (pitch control): start, hold or end hill descent for the vehicle.</summary>
    private static void StepHillDescent(Vehicle v, RollGauge g, float fwdSpeed, bool on, long now)
    {
        bool active = _hdCap.ContainsKey(v.Name);
        float speed = Math.Abs(fwdSpeed);
        bool back = fwdSpeed < 0f;
        float pitch = float.IsNaN(g.Pitch) ? 0f : g.Pitch;
        float downhill = Math.Max(0f, -pitch * (back ? -1f : 1f));
        TrackSlope(v.Name, downhill, speed, on, now);
        // User 2026-12-09: hill descent lives ON SPACE - holding Space downhill holds the downhill cap; released =
        // no braking at all ("so I can release it and bomb if I want to"). Not automatic any more.
        if (!on || !WheelRules.Settings.HillDescent || !SoftBraking(v.Name) || speed < 1f)
        {
            if (active)
                EndHillDescent(v.Name, speed, !SoftBraking(v.Name) ? "Space released" : !on ? "Sherpa off" : "stopped");
            return;
        }
        float steer = _steerInput.TryGetValue(v.Name, out float st) ? st : 0f;
        float cap = HdCapFor(downhill, steer, back);
        // Near a tip limit: lower still (same rule as the soft brake's safe speed).
        float risk = Math.Max(back ? g.NoseUpRisk : g.NoseDownRisk, Math.Max(g.LeftThreat, g.RightThreat));
        if (!float.IsNaN(risk) && risk > 0.3f)
            cap = Math.Max(SoftSafeMin, cap * Math.Clamp(1.3f - risk, 0.4f, 1f));

        if (!active)
        {
            if (downhill < WheelRules.Settings.HdGentleDeg)
                return;   // flat: the plain soft brake
            _hdCap[v.Name] = cap;
            _hdUnderSince.TryRemove(v.Name, out _);
            if (speed > cap + 0.5f)
                MarkSlopeHeld(v.Name);   // metrics: only when it actually had to hold the speed down
            Log.Write($"Hill descent '{v.Name}': ON at {speed:F1} m/s {(back ? "backwards" : "forward")}, cap {cap:F1} m/s "
                + $"(downhill {downhill:F0} deg, steering {steer:P0}, risk {(float.IsNaN(risk) ? "-" : risk.ToString("P0"))}), trailing-axle braking.");
            // No flash: it duplicated the see-through line (user 12-09). The line stays until Space is released.
            _hdLatched = v.Name;
            return;
        }
        _hdCap[v.Name] = cap;
        if (speed > cap + 0.5f)
            MarkSlopeHeld(v.Name);
        // End: off the hill (back to the plain soft brake while Space stays held).
        if (downhill < WheelRules.Settings.HdGentleDeg - 2f)
            EndHillDescent(v.Name, speed, $"slope eased to {downhill:F0} deg");
    }

    // On-screen banner (user 2026-12-09: "keep the flash and make it semi transparent while active. Watching the
    // gauge isn't what I am doing either"): after the flash, a see-through line below it stays up while hill
    // descent holds, with the live cap in km/h. Client frame (GaugeKeyCheck); UI posted only on change.
    private static Avalonia.Controls.TextBlock? _hdBanner;
    private static string? _hdBannerText = "";
    private static volatile string? _noWayFor;   // vehicle whose scan finds no way ahead (FinishPath)
    private static long _noWaySeenMs;
    private static volatile bool _screenOpen;    // map / control panel open (set by UpdateGauge)
    private static volatile string? _hdLatched;   // vehicle whose line stays up (HILL DESCENT / SOFT BRAKE) until Space is released

    /// <summary>Client, every frame: show / update / hide the hill descent banner for the seated vehicle.</summary>
    private static void UpdateHdBanner()
    {
        string? text = null;
        if (_seatedVehicle is { } sv && _hdLatched == sv.Name)
        {
            if (!SoftBraking(sv.Name))
                _hdLatched = null;   // Space released: line gone
            else
                text = _hdCap.TryGetValue(sv.Name, out float cap) ? $"Hill Descent   {cap * 3.6f:F0} km/h" : "Soft Brake";
        }
        // Skid, throttle released downhill (user 12-12): same see-through line for the rolling brake.
        if (text == null && _seatedVehicle is { } rv && _rollCap.TryGetValue(rv.Name, out float rcap))
            text = $"Rolling Brake   {rcap * 3.6f:F0} km/h";
        // Same line for a destination without a safe route (user 12-17). A brake line shows over it while it is active.
        if (text == null && _pathOn && !_routeHidden && _seatedVehicle != null && !_screenOpen && _noSafeFor is { } noSafe && _target?.Name == noSafe
            && Environment.TickCount64 >= Interlocked.Read(ref _noSafeFromMs))
            text = "No Safe Route - Use Caution";
        // No way ahead on the scanned ground: same line. Gone with the first way found, or 10 s after the last scan.
        if (text == null && _pathOn && !_routeHidden && !_screenOpen && _seatedVehicle is { } nv && _noWayFor == nv.Name
            && Environment.TickCount64 - Interlocked.Read(ref _noWaySeenMs) < 10000)
            text = "No Safe Route - Use Caution";
        if (text == _hdBannerText)
            return;
        _hdBannerText = text;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (_hdBanner == null)
                {
                    if (text == null)
                        return;
                    var top = (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
                    var layer = top == null ? null : Avalonia.Controls.Primitives.OverlayLayer.GetOverlayLayer(top);
                    if (layer == null)
                        return;
                    _hdBanner = new Avalonia.Controls.TextBlock
                    {
                        FontSize = 22,
                        FontWeight = Avalonia.Media.FontWeight.Bold,
                        Foreground = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromRgb(255, 210, 80)),
                        Background = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromArgb(120, 0, 0, 0)),
                        Padding = new Avalonia.Thickness(16, 6),
                        Opacity = 0.55,
                        IsHitTestVisible = false,
                    };
                    layer.Children.Add(_hdBanner);
                }
                _hdBanner.IsVisible = text != null;
                if (text == null)
                    return;
                _hdBanner.Text = text;
                void Centre()
                {
                    if (_hdBanner == null)
                        return;
                    _hdBanner.Measure(Avalonia.Size.Infinity);
                    double w = (_hdBanner.Parent as Avalonia.Visual)?.Bounds.Width ?? 0;
                    Avalonia.Controls.Canvas.SetLeft(_hdBanner, Math.Max(0, (w - _hdBanner.DesiredSize.Width) / 2));
                    Avalonia.Controls.Canvas.SetTop(_hdBanner, 205);   // just under the flash notices (top 140)
                }
                Centre();
                Avalonia.Threading.Dispatcher.UIThread.Post(Centre, Avalonia.Threading.DispatcherPriority.Background);
            }
            catch (Exception ex)
            {
                FirstFire("hd-banner", $"Hill descent banner failed: {ex.Message}");
            }
        });
    }

    private static void EndHillDescent(string name, float speed, string why)
    {
        _hdCap.TryRemove(name, out _);
        _hdUnderSince.TryRemove(name, out _);
        Log.Write($"Hill descent '{name}': off at {speed:F1} m/s ({why}).");
    }

    private static void ClearHillDescent()
    {
        _hdCap.Clear();
        _steerInput.Clear();
        _hdUnderSince.Clear();
        _hdLogMs.Clear();
    }
}
