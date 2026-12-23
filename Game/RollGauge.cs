using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Keen.VRage.Core.Input;
using Keen.VRage.Input;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// This vehicle's tipping angles (degrees of tilt), each way, from the live centre of mass. Shape = the
/// fixed build shape: atan(track / (2 x centre-of-mass height)), the static stability factor as an angle;
/// it ignores where the load leans, so it only moves when the ride height really changes.
/// </summary>
internal sealed record VehicleLimits(float Left, float Right, float NoseUp, float NoseDown, float Shape);

/// <summary>
/// Roll state of one vehicle, published by the server step (immutable snapshot). Threats are shares
/// of the vehicle's own limit (1 = tips): tilt towards that side, or that side's wheels lifting.
/// Roll + = leaning right, pitch + = nose up; NaN = no gravity.
/// </summary>
internal sealed record RollGauge(float Roll, float Pitch, float LeftThreat, float RightThreat, float PitchThreat,
    VehicleLimits? Limits, int Wheels, float LeftStiff, float RightStiff, float OwnStiff, long AtMs,
    // Pitch control: PREDICTED shares of the nose-up / nose-down tip limits (angle + speed-change lean + pitch
    // rate x lead time), and those two added parts in degrees. NaN = no gravity or no limits.
    float NoseUpRisk = float.NaN, float NoseDownRisk = float.NaN, float PitchRateDeg = 0f, float AccelDeg = 0f,
    // Live chart: body lean (degrees), sideways force (g) and the outside wheels' stiffness boost (x own value).
    float LeanDeg = 0f, float LateralG = 0f, float OutsideBoost = 1f);


/// <summary>
/// On-screen ANTI-ROLL dial (Numpad8; design session 2026-12-06): one round dial, roll on the top arc
/// with a rear-view icon, pitch on the bottom arc with a side-view icon, green / amber / red zones from
/// the vehicle's own limits. A warning word above it appears only from CAUTION (70 % of the limit) - the
/// driver watches the road, not gauges. Key reminders on the right edge; the vehicle's own limits on a
/// spec card (Numpad7). Shown only while seated; ~10 updates a second on the UI thread. Scales with the
/// screen height.
/// </summary>
internal static partial class WheelControl
{
    private static readonly ConcurrentDictionary<string, RollGauge> _gauges = new();
    private static readonly DigitalInput GaugeKey = PluginKeys.Get("rollGauge", "Keyboard::Numpad8");
    private static readonly DigitalInput HelpKey = PluginKeys.Get("pathHelp", "Keyboard::Numpad3");
    private static readonly DigitalInput DialKey = PluginKeys.Get("dial", "Keyboard::NumpadDivide");   // user 2026-12-17: own key for the Gauge
    private static bool _dialWasDown;
    private static volatile bool _dialOn = true;   // the Gauge; _gaugeOn = the Key Panel
    private static bool _gaugeWasDown, _specWasDown, _helpWasDown, _sherpaWasDown;
    private static readonly DigitalInput SherpaKey = PluginKeys.Get("sherpaToggle", "Keyboard::Numpad7");
    /// <summary>User 2026-12-08: Numpad9 turns all Sherpa assists off / on (to compare with the stock vehicle).</summary>
    internal static volatile bool SherpaOff;
    private static volatile bool _gaugeOn, _specOn, _helpOn;

    /// <summary>Warning thresholds, as a share of the vehicle's own tipping limit.</summary>
    private const float CautionAt = 0.7f, DangerAt = 0.9f;

    private static Border? _gaugePanel;
    private static Viewbox? _gaugeScale;
    private static StackPanel? _gaugeContent;
    private static RollDial? _dial;
    private static TextBlock? _warnWord, _statusLine, _rollValue, _pitchValue;
    private static Border? _warnPlate, _statusPlate;
    private static IBrush? _safeBrush, _cautionBrush, _tippingBrush;
    private static DispatcherTimer? _gaugeTimer;
    // Key reminder column and spec card (right edge).
    private static StackPanel? _keyList, _specList;
    private static Border? _keysPanel;
    private static Border? _offPanel;     // Sherpa OFF: the one line left on screen (user 2026-12-12)
    private static StackPanel? _offStack;
    private static string _offShown = "";
    private static IBrush? _keyText, _keyDim;
    private static string _keyListShown = "", _specShown = "";

    /// <summary>UI thread: the key reminders for the seated vehicle (rebuilt only when they change).</summary>
    private static void UpdateKeyList(Vehicle v)
    {
        if (_keyList == null)
            return;
        // Grouped by what the rows do (user 2026-12-21, replaces the numpad-row order of 12-07): Systems, Display,
        // Driving, Route. Key = null marks a heading.
        // Sherpa and Pathfinder are two independent systems (user 2026-12-12): both states on top, then only the
        // keys of the system(s) that are ON.
        var rows = new List<(string? Key, string What)>();
        bool sherpa = v.SetUp && !SherpaOff;
        // Unpowered (any vehicle, user 2026-12-12): only the two state rows, both OFF - nothing works without power.
        // Power back on shows the vehicle as it was left. A new vehicle reads OFF until Numpad7 sets it up.
        bool unpowered = _tagWasOn == false;
        if (!unpowered)
            rows.Add((null, "Systems"));
        rows.Add((PluginKeys.Label("sherpaToggle", "Keyboard::Numpad7"),
            unpowered ? "Sherpa: Off (No Power)"
            : !v.SetUp ? "Sherpa: Off - Press to Set Up" : sherpa ? "Sherpa: On" : "Sherpa: Off"));
        rows.Add((PluginKeys.Label("pathfinder", "Keyboard::Numpad1"),
            unpowered ? "Pathfinder: Off (No Power)" : !v.SetUp ? "Pathfinder: Off - Press to Set Up" : _pathOn ? "Pathfinder: On" : "Pathfinder: Off"));
        if (unpowered)
            goto Show;
        rows.Add((null, "Display"));
        rows.Add((PluginKeys.Label("rollGauge", "Keyboard::Numpad8"), "Key Panel: Hide"));
        if (sherpa)
            rows.Add((PluginKeys.Label("dial", "Keyboard::NumpadDivide"), _dialOn ? "Gauge: On" : "Gauge: Off"));
        if (sherpa)
            rows.Add((PluginKeys.Label("infoPanel", "Keyboard::Numpad9"), _chartOn ? "Specs & Metrics: On" : "Specs & Metrics: Off"));
        rows.Add((PluginKeys.Label("physicsOverlay", "Keyboard::Numpad6"), OverlayOn ? "Physics Overlay: On" : "Physics Overlay: Off"));   // any vehicle (user 2026-12-21)
        if (sherpa)
        {
            if (v.ModesOn || WheelRules.Settings.SpaceBrake)
                rows.Add((null, "Driving"));
            if (v.ModesOn)
                rows.Add((PluginKeys.Label("cycleSteering", "Keyboard::Numpad5"), $"Steering: {ModeOf(v)}"));
            if (WheelRules.Settings.SpaceBrake)
                rows.Add(("Space", v.ModesOn && ModeOf(v) == SteerMode.Skid ? "Skid: No Brake (Rolling Brake)" : "Soft Brake (Hold)"));
        }
        else if (v.SetUp && WheelRules.Settings.SpaceBrake)
        {
            rows.Add((null, "Driving"));
            rows.Add(("Space", "Brake (Hold)"));
        }
        if (_pathOn)
        {
            rows.Add((null, "Route"));
            rows.Add((PluginKeys.Label("showRoute", "Keyboard::NumpadDecimal"), _routeHidden ? "Show Route: Off" : "Show Route: On"));
            if (!_routeHidden)
            {   // these keys do nothing while the route is off
                rows.Add((PluginKeys.Label("routeContinue", "Keyboard::Numpad2"), "Continue to Next Stop"));
                rows.Add((PluginKeys.Label("routeSkip", "Keyboard::Numpad0"), "Skip Stop / Cancel Leaving"));
            }
            rows.Add((PluginKeys.Label("pathHelp", "Keyboard::Numpad3"), _helpOn ? "Route Info: On" : "Route Info: Off"));
            rows.Add((PluginKeys.Label("miniMap", "Keyboard::Numpad4"), _mapOn ? "Minimap: On" : "Minimap: Off"));
            rows.Add((PluginKeys.Label("guardPosts", "Keyboard::NumpadMultiply"), WheelRules.Settings.GuardPosts ? "White Posts: On" : "White Posts: Off"));
            if (_mapOn)
                rows.Add(($"{PluginKeys.Label("mapZoomIn", "Keyboard::NumpadAdd")}/{PluginKeys.Label("mapZoomOut", "Keyboard::NumpadSubtract")}", $"Map Zoom: {ZoomLabel()}"));
        }
    Show:
        ShowKeyRows(rows);
    }

    /// <summary>On foot with the Physics Overlay on (user 2026-12-21): its own short Key Panel.</summary>
    private static void UpdateFootKeyList()
    {
        // Always on screen on foot (user 2026-12-21: no fade - it shows the key and that the plugin is installed).
        var rows = new List<(string? Key, string What)>
        {
            (null, "On Foot"),
            (PluginKeys.Label("physicsOverlay", "Keyboard::Numpad6"), OverlayOn ? "Physics Overlay: On" : "Physics Overlay: Off"),
        };
        if (OverlayOn)   // Num9 on foot works only with the overlay on
            rows.Add((PluginKeys.Label("infoPanel", "Keyboard::Numpad9"), _chartOn ? "Specs & Metrics: On" : "Specs & Metrics: Off"));
        ShowKeyRows(rows);
    }

    /// <summary>Rebuild the Key Panel rows (only when they changed). Key = null marks a heading.</summary>
    private static void ShowKeyRows(List<(string? Key, string What)> rows)
    {
        if (_keyList == null)
            return;
        string shown = string.Join("|", rows.Select(r => r.Key + r.What));
        if (shown == _keyListShown)
            return;
        _keyListShown = shown;
        _keyList.Children.Clear();
        bool first = true;
        foreach (var (key, what) in rows)
        {
            if (key == null)
            {
                _keyList.Children.Add(new TextBlock { Text = what, Foreground = _keyDim, FontSize = 9, Margin = new Thickness(0, first ? 0 : 4, 0, 0) });
                first = false;
                continue;
            }
            _keyList.Children.Add(KeyRow(key, what));
        }
    }

    /// <summary>One key-cap row: what it does, then the key in a rounded box at the right edge, so the keys of all rows
    /// line up in one column (user 2026-12-21; Key Panel and the OFF lines).</summary>
    private static Control KeyRow(string key, string what)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var cap = new Border
        {
            Child = new TextBlock { Text = key, Foreground = _keyText, FontSize = 10, FontWeight = FontWeight.Bold },
            BorderBrush = _keyDim, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
            Padding = new Thickness(4, 0), MinWidth = 22, Margin = new Thickness(14, 0, 0, 0),
        };
        Grid.SetColumn(cap, 1);
        row.Children.Add(new TextBlock { Text = what, Foreground = _keyText, FontSize = 10, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(cap);
        return row;
    }

    /// <summary>Info panel styles (user 2026-12-18: headings larger than what is under them, labels not so faint). One set for the whole panel.</summary>
    private static Control SectionHead(string title) => SectionHead(new TextBlock { Text = title });

    private static Control SectionHead(TextBlock title)
    {
        title.Foreground = _keyText;
        title.FontSize = 13;
        title.FontWeight = FontWeight.Bold;
        return Underlined(title, 2, 3);
    }

    /// <summary>A thin strip under it. Not a one-sided border: the game fills the whole area with that (user's picture 2026-12-18).</summary>
    private static StackPanel Underlined(Control what, double gap, double below)
    {
        var both = new StackPanel { Margin = new Thickness(0, 0, 0, below) };
        both.Children.Add(what);
        both.Children.Add(new Border { Height = 1, Background = _keyRule, Margin = new Thickness(0, gap, 0, 0) });
        return both;
    }

    /// <summary>Space between two sections of the info panel.</summary>
    private const double SectionGap = 11;
    private static IBrush? _keyLabel, _keyRule;   // labels: clearly lighter than _keyDim; the thin line under a heading

    /// <summary>UI thread: the vehicle spec card - this vehicle's own limits, for reference.</summary>
    private static void UpdateSpecCard(Vehicle v, RollGauge? g)
    {
        if (_specList == null)
            return;
        var rows = new List<(string Label, string Value)>();
        VehicleLimits? l = g?.Limits;
        if (l == null)
            rows.Add(("", v.SetUp ? "Reading Vehicle..." : "Vehicle Not Set Up"));
        if (FreshSnap(v.Name) is { } ps)
            AddWeightRows(rows, ps);   // user 2026-12-21 (Physics Overlay): any vehicle
        if (l != null)
        {
            // Only what Sherpa changes (user 2026-12-08: "no comparison of on/off, what is the point of half the panel").
            // Tipping over sideways is the vehicle's own and the same either way: one line.
            // (user 2026-12-08) Rollover left/right and front/back, stock vs Sherpa; no turning / route / stopping rows.
        }
        // 2026-12-09 (user): the specs panel = this vehicle's own facts only. Everything stock-vs-Sherpa
        // (stiffness in a turn, measured ON vs OFF) lives in the metrics panel (Numpad 9, LiveChart.cs).
        if (g != null && g.OwnStiff > 0.001f)
            rows.Add(("Suspension Stiffness (Own)", $"{g.OwnStiff:0.00} of 1"));
        if (l != null)
        {
            rows.Add(("Tip Limits", $"{l.Left:0}° / {l.Right:0}° sideways, {l.NoseUp:0}° nose up, {l.NoseDown:0}° nose down"));
            rows.Add(("Warning and Assist Angles", $"CAUTION {l.Left * CautionAt:0}° side, {l.NoseUp * CautionAt:0}° up, {l.NoseDown * CautionAt:0}° down; motors cut {l.NoseUp * CutAt:0}°, brakes ease {l.NoseDown * BrakeEaseFrom:0}°"));
        }
        if (_baseClimbDeg.TryGetValue(v.Name, out float climbDeg))
            rows.Add(("Pathfinder Plans Climbs Up To", $"{climbDeg:0}° (planned from the stock vehicle)"));
        string shown = v.Name + (v.ModesOn ? "|on|" : "|off|") + string.Join("|", rows.Select(r => r.Label + r.Value)) + "|" + CompareKey();
        ShowSpecRows(v.Name, rows, shown);
    }

    /// <summary>Weight and centre-of-mass height (Physics Overlay, user 2026-12-21; speed not added).</summary>
    private static void AddWeightRows(List<(string Label, string Value)> rows, PhysicsSnap s)
    {
        rows.Add(("Weight", $"{s.MassKg:N0} kg"));
        rows.Add(("Centre of Mass Height", float.IsNaN(s.Height) ? "No Ground Below" : $"{s.Height:0.00} m above the ground"));
    }

    /// <summary>On foot with the Physics Overlay: the specs of the vehicle you look at, updating as you build.</summary>
    private static void UpdateFootSpecCard()
    {
        if (_specList == null)
            return;
        var rows = new List<(string Label, string Value)>();
        PhysicsSnap? s = FreshSnap(null);
        if (s == null)
            rows.Add(("", "Look at a Vehicle"));
        else
        {
            AddWeightRows(rows, s);
            if (s.Limits is { } l)
                rows.Add(("Tip Limits", $"{l.Left:0}° / {l.Right:0}° sideways, {l.NoseUp:0}° nose up, {l.NoseDown:0}° nose down"));
            else
                rows.Add(("Tip Limits", "Needs Wheels on Both Sides, Front and Back"));
            if (!float.IsNaN(s.ClimbDeg))
                rows.Add(("Pathfinder Plans Climbs Up To", $"{s.ClimbDeg:0}° (from the wheels' torque)"));
        }
        string name = s?.Name ?? "";
        ShowSpecRows(name, rows, "foot|" + name + "|" + string.Join("|", rows.Select(r => r.Label + r.Value)));
    }

    /// <summary>Rebuild the spec card (only when what it shows changed).</summary>
    private static void ShowSpecRows(string name, List<(string Label, string Value)> rows, string shown)
    {
        if (_specList == null || shown == _specShown)
            return;
        _specShown = shown;
        _specList.Children.Clear();
        _specList.Children.Add(SectionHead("Vehicle Specs"));
        if (name.Length > 0)
            _specList.Children.Add(new TextBlock { Text = name, Foreground = _keyText, FontSize = 11, FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 2) });
        // User 2026-12-21: the left panel is no wider than the Lagometer chart / Metrics table (ChartW), so at 100 % HUD it
        // clears the SPD box; long values (Warning and Assist Angles) wrap onto a second line instead of widening it.
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,10,*"), Width = ChartW, HorizontalAlignment = HorizontalAlignment.Left };
        int r = 0;
        foreach (var (label, value) in rows)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var lt = new TextBlock { Text = label, Foreground = _keyLabel, FontSize = 10, Margin = new Thickness(0, 1.5) };
            Grid.SetRow(lt, r); Grid.SetColumn(lt, 0);
            grid.Children.Add(lt);
            var vt = new TextBlock { Text = value, Foreground = _keyText, FontSize = 10, Margin = new Thickness(0, 1.5), TextWrapping = TextWrapping.Wrap };
            Grid.SetRow(vt, r); Grid.SetColumn(vt, 2);
            grid.Children.Add(vt);
            r++;
        }
        _specList.Children.Add(grid);
    }

    /// <summary>Called from the input handler every frame.</summary>
    private static void GaugeKeyCheck(InputDeviceManager dm)
    {
        SpectatorCheck();
        UpdateHdBanner();
        // Auto setup tagged the server copy of the cockpit; the client copy does not get that name
        // (2026-12-09 test: Pathfinder still saw "stock"), so tag it here too, on the client thread.
        string? pend = _clientTagPending;
        if (pend != null)
        {
            _clientTagPending = null;
            // 12-12: the client copy's name is a synced property and can't be set here ("client tag failed",
            // every setup since 12-10, never once succeeded) - the server's rename syncs down by itself and
            // setup passed every time. So only re-read the vehicle.
            if (_seatedVehicle is { } sv)
                sv.Loaded = false;
        }
        bool spNow = dm.Keyboard?.GetDigitalState(SpaceKey) ?? false;   // soft brake reads the real key (SoftBrake.cs)
        if (spNow && !_spaceKeyDown)
            Interlocked.Exchange(ref _spacePressedMs, Environment.TickCount64);
        _spaceKeyDown = spNow;
        Interlocked.Exchange(ref _spaceKeyAtMs, Environment.TickCount64);
        long retry = Interlocked.Read(ref _screenRetryMs);
        if (retry != 0 && Environment.TickCount64 >= retry)
        {
            Interlocked.Exchange(ref _screenRetryMs, 0);
            Dispatcher.UIThread.Post(ApplyGaugeVisibility);
        }
        bool down = dm.Keyboard?.GetDigitalState(GaugeKey) ?? false;
        if (down && !_gaugeWasDown)
        {
            Interlocked.Exchange(ref _keysButtonMs, Environment.TickCount64);
            _gaugeOn = !_gaugeOn;
            Log.Write($"Key Panel {(_gaugeOn ? "on" : "off")}.");
            Dispatcher.UIThread.Post(ApplyGaugeVisibility);
        }
        _gaugeWasDown = down;
        bool dialDown = dm.Keyboard?.GetDigitalState(DialKey) ?? false;
        if (dialDown && !_dialWasDown)
        {
            _dialOn = !_dialOn;
            Log.Write($"Gauge {(_dialOn ? "on" : "off")}.");
            Dispatcher.UIThread.Post(ApplyGaugeVisibility);
        }
        _dialWasDown = dialDown;
        Hooks.PhysicsOverlay.Run(() => OverlayKeyCheck(dm));   // Num6, seated and on foot
        ChartKeyCheck(dm);
        MapKeyCheck(dm);   // route minimap (MiniMap.cs)
        bool sh = dm.Keyboard?.GetDigitalState(SherpaKey) ?? false;
        if (sh && !_sherpaWasDown && _seatedVehicle is { } fresh && _seatBlock?.Grid is Keen.Game2.Simulation.WorldObjects.CubeGrids.CubeGridComponent seatGrid)
        {   // 16:21 run: [SPS] removed from the old driver seat, Num7 still said "driver seat is ... [SPS]" - the seated
            // vehicle's block names were read only when sitting down. Re-read them now so a renamed seat counts at once.
            fresh.Loaded = false;
            _seatedVehicle = VehicleOf(seatGrid);
        }
        if (sh && !_sherpaWasDown && _seatedVehicle is { SetUp: false })
        {   // Sherpa On in a stock vehicle sets it up (user 2026-12-09); the server thread tags the cockpit.
            SherpaOff = false;
            // Pathfinder waits for its own key (user 2026-12-17: it came on with Num7; the switch is On at game start and the
            // turn-off when sitting down in a new vehicle never ran).
            _pathOn = false;
            ClearPath();
            _tagHow = "Sherpa On pressed";
            _tagRequested = true;
            Log.Write($"Sherpa ON pressed in stock '{_seatedVehicle.Name}' - setting it up, Pathfinder OFF until Num1.");
        }
        else if (sh && !_sherpaWasDown && _seatedVehicle != null && !InDriverSeat(_seatedVehicle))
        {   // One driver seat per vehicle (user 2026-12-09): a passenger seat can't take it while another is set.
            Log.Write($"Sherpa key in a passenger seat of '{_seatedVehicle.Name}': driver seat is '{_seatedVehicle.DriverSeat}'.");
            Toast($"Driver Seat Is '{_seatedVehicle.DriverSeat}' - Remove Its {WheelRules.Settings.ModesTag.Trim()} Tag to Move It", 5);
        }
        else if (sh && !_sherpaWasDown && _seatedVehicle != null)
        {
            SherpaOff = !SherpaOff;
            _rescanSeated = !SherpaOff;   // back on = new picture (a repaint alone starts no scan)
            foreach (var vh in _vehicles.Values)
                vh.Loaded = false;   // re-read now
            // 12-14: the screen's copy was re-read above BEFORE the switch, so it kept "modes off" (no Num5 Steering
            // row) until re-seated. Read it again now that SherpaOff has changed.
            if (_seatBlock?.Grid is Keen.Game2.Simulation.WorldObjects.CubeGrids.CubeGridComponent nowGrid)
                _seatedVehicle = VehicleOf(nowGrid);
            Log.Write($"Sherpa {(SherpaOff ? "OFF (stock vehicle)" : "ON")}.");
            Toast(SherpaOff ? "Sherpa Off" : "Sherpa On");
            Dispatcher.UIThread.Post(ApplyGaugeVisibility);
        }
        _sherpaWasDown = sh;
        bool help = dm.Keyboard?.GetDigitalState(HelpKey) ?? false;
        if (help && !_helpWasDown && _seatedVehicle != null)
        {
            _helpOn = !_helpOn;
            Log.Write($"Pathfinder help {(_helpOn ? "on" : "off")}.");
            Dispatcher.UIThread.Post(ApplyGaugeVisibility);
        }
        _helpWasDown = help;
    }

    /// <summary>User 2026-12-08: the gauge and keys panel open by themselves when you sit in an [SPS] vehicle (Numpad8 still toggles).</summary>
    private static void AutoOpenGauge()
    {
        if (_gaugeOn)
            return;
        _gaugeOn = true;
        Log.Write("Anti-roll gauge on (opened on seating).");
        Dispatcher.UIThread.Post(ApplyGaugeVisibility);
    }

    /// <summary>Sitting in a vehicle that was never set up: panel closed, its Num8 button on screen (user 2026-12-15).</summary>
    private static void ShowKeysButton()
    {
        _gaugeOn = false;
        Interlocked.Exchange(ref _keysButtonMs, Environment.TickCount64);
        Dispatcher.UIThread.Post(ApplyGaugeVisibility);
    }

    private static long _keysButtonMs;    // when the Num8 button was last fresh: bright for 5 s, then it fades
    private static long _screenRetryMs;   // 0 = nothing waiting for the game screen

    private static void ApplyGaugeVisibility()
    {
        try
        {
            bool onFoot = _seatedVehicle == null && InWorld();   // the on-foot panel is always shown in a world
            if ((_gaugeOn || _specOn || _helpOn || _chartOn || _mapOn || _seatedVehicle != null || OverlayOn || onFoot) && _gaugePanel == null && !BuildGauge())
            {
                if (_seatedVehicle != null || onFoot)
                {   // seated: keep what was asked for and try again (GaugeKeyCheck), or the button would never appear
                    Interlocked.Exchange(ref _screenRetryMs, Environment.TickCount64 + 500);
                    return;
                }
                _gaugeOn = _specOn = _helpOn = _chartOn = _mapOn = false;   // screen not ready: the next press tries again
                OverlayOn = false;
                Log.Write("Anti-roll gauge: game screen not ready, press the key again.");
                return;
            }
            // Seated, the timer keeps running with every panel hidden: the "Key Panel: Show" hint needs it (user 2026-12-14).
            if (_gaugeOn || _specOn || _helpOn || _chartOn || _mapOn || OverlayOn || onFoot || (_gaugePanel != null && _seatedVehicle != null))
                _gaugeTimer!.Start();
            else
                _gaugeTimer?.Stop();
            UpdateGauge();
        }
        catch (Exception ex)
        {
            FirstFire("gauge", $"Anti-roll gauge failed: {ex.Message}");
        }
    }


    // Sherpa follows the game's own HUD (user 2026-12-21, "Better fix"). Game2's ScreenManager hides its HUD screens
    // (IsVisible = false) under the Esc menu, dialogs and the loading/unloading screen (VRage.UI ScreenManager:
    // SuspendScreens / CanHideScreen, layers Bottom..Top), and when the player hides the HUD (UIVisible).
    private static readonly string[] GameHudTypes =
    {
        "Keen.Game2.Client.UI.HUD.Cockpit.CockpitHUDScreen",
        "Keen.Game2.Client.UI.HUD.Character.CharacterHUDScreen",
    };
    private static readonly List<Control> _gameHuds = new();
    private static bool _gameHudEverFound, _gameHudWasShown = true;
    private static long _gameHudSearchMs;

    /// <summary>UI thread: true while one of the game's own HUD screens is shown. If the game's HUD was never found
    /// (e.g. renamed by a game update) it returns true, so Sherpa works as before.</summary>
    private static bool GameHudShown()
    {
        _gameHuds.RemoveAll(c => c.Parent == null);   // a closed screen is taken off its layer panel
        long now = Environment.TickCount64;
        if (_gameHuds.Count < GameHudTypes.Length && now - _gameHudSearchMs > 1000)
        {
            _gameHudSearchMs = now;
            FindGameHuds();
        }
        if (!_gameHudEverFound)
            return true;
        bool shown = false;
        foreach (Control c in _gameHuds)
            if (c.IsVisible && c.Opacity > 0)
            {
                shown = true;
                break;
            }
        if (shown != _gameHudWasShown)
        {
            _gameHudWasShown = shown;
            Log.Write(shown ? "HUD: game HUD shown - Sherpa panels back." : "HUD: game HUD hidden (menu, dialog or loading) - Sherpa panels hidden.");
        }
        return shown;
    }

    /// <summary>Looks for the game's HUD screens on the main window's screen layers. Stops at any screen, so it stays shallow.</summary>
    private static void FindGameHuds()
    {
        var top = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (top == null)
            return;
        var queue = new Queue<(Avalonia.Visual v, int depth)>();
        queue.Enqueue((top, 0));
        while (queue.Count > 0)
        {
            var (v, depth) = queue.Dequeue();
            string name = v.GetType().FullName ?? "";
            if (v is Control c && Array.IndexOf(GameHudTypes, name) >= 0)
            {
                if (!_gameHuds.Contains(c))
                    _gameHuds.Add(c);
                if (!_gameHudEverFound)
                {
                    _gameHudEverFound = true;
                    Log.Write($"HUD: found the game's HUD ({v.GetType().Name}) - Sherpa panels follow it.");
                }
                continue;
            }
            if (depth >= 14 || v is OverlayLayer || (depth > 0 && name.EndsWith("Screen", StringComparison.Ordinal)))
                continue;
            foreach (Avalonia.Visual child in Avalonia.VisualTree.VisualExtensions.GetVisualChildren(v))
                queue.Enqueue((child, depth + 1));
        }
    }

    private static bool BuildGauge()
    {
        var top = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var layer = top == null ? null : OverlayLayer.GetOverlayLayer(top);
        if (layer == null)
            return false;
        var text = new SolidColorBrush(Color.FromRgb(235, 235, 235));
        var dim = new SolidColorBrush(Color.FromRgb(170, 170, 170));
        _safeBrush = new SolidColorBrush(Color.FromRgb(90, 210, 110));
        _cautionBrush = new SolidColorBrush(Color.FromRgb(255, 190, 40));
        _tippingBrush = new SolidColorBrush(Color.FromRgb(255, 80, 70));
        // Readable on any ground (user 2026-12-06: white text vanishes on snow): every text group sits on
        // a tight dark plate, the same shade as the dial disc - like the game's own SPD / ALT boxes.
        // 12-21 (user): darker, to match the game's own health / energy panel (dark slate, ground barely showing through).
        var plate = new SolidColorBrush(Color.FromArgb(235, 20, 26, 30));
        Border Plate(Control inner) => new()
        {
            Child = inner, Background = plate, CornerRadius = new CornerRadius(3), Padding = new Thickness(5, 1),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        // A fixed-height row so the Viewbox scale never jumps when a plate appears or hides.
        Panel Row(double height, Control child, VerticalAlignment align = VerticalAlignment.Center)
        {
            child.VerticalAlignment = align;
            var p = new Panel { Height = height };
            p.Children.Add(child);
            return p;
        }
        // One dial (design\dial2.html): title, a warning word that only appears in trouble, the dial,
        // ROLL / PITCH numbers, a status line.
        _dial = new RollDial();
        var content = new StackPanel { Width = RollDial.Size };
        content.Children.Add(Row(16, Plate(new TextBlock { Text = "Anti-Roll", Foreground = dim, FontSize = 10 })));
        _warnWord = new TextBlock { FontSize = 17, FontWeight = FontWeight.Bold };
        content.Children.Add(Row(27, _warnPlate = Plate(_warnWord)));
        content.Children.Add(_dial.Root);
        var numbers = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Height = 24, Margin = new Thickness(0, 2, 0, 0) };
        TextBlock Number(string label, int col, out TextBlock value)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            row.Children.Add(new TextBlock { Text = label, Foreground = dim, FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(value = new TextBlock { Foreground = text, FontSize = 15, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center });
            Border b = Plate(row);
            Grid.SetColumn(b, col);
            numbers.Children.Add(b);
            return value;
        }
        Number("Roll", 0, out _rollValue);
        Number("Pitch", 1, out _pitchValue);
        content.Children.Add(numbers);
        _statusLine = new TextBlock { FontSize = 12, FontWeight = FontWeight.Bold, Foreground = _cautionBrush, MaxWidth = 200, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
        content.Children.Add(Row(38, _statusPlate = Plate(_statusLine), VerticalAlignment.Top));
        _statusPlate.Margin = new Thickness(0, 3, 0, 0);
        _warnPlate.IsVisible = _statusPlate.IsVisible = false;   // shown only with text
        _gaugeContent = content;
        _gaugeScale = new Viewbox { Child = content, Stretch = Stretch.Uniform };
        _gaugePanel = new Border
        {
            Child = _gaugeScale,
            Background = Brushes.Transparent,
            Opacity = 0.92,
            IsHitTestVisible = false,
            IsVisible = false,
        };
        // Key reminders and spec card: right edge, on the same tight dark plate.
        Border Plain(StackPanel inner) => new()
        {
            Child = inner,
            Background = plate,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 5),
            Opacity = 0.92,
            IsHitTestVisible = false,
            IsVisible = false,
        };
        _keysPanel = Plain(_keyList = new StackPanel { Spacing = 3 });
        _specList = new StackPanel { Spacing = 1 };   // shown inside the info panel (Numpad9, LiveChart.cs) with the metrics
        _helpPanel = Plain(BuildHelp(text, dim));
        _keyText = text;   // before the info panel: its headings use them
        _keyDim = dim;
        _keyLabel = new SolidColorBrush(Color.FromRgb(205, 205, 205));
        _keyRule = new SolidColorBrush(Color.FromArgb(130, 235, 235, 235));
        _chartPanel = BuildChart(text, plate);
        _offPanel = Plain(_offStack = new StackPanel { Spacing = 3 });
        // Physics Overlay on foot: the CoM symbol as a flat screen picture, a little see-through (user 2026-12-21).
        _comSymbol = RollDial.ComDotShape();
        _comSymbol.Opacity = 0.85;
        _comSymbol.IsHitTestVisible = false;
        layer.Children.Add(_comSymbol);
        layer.Children.Add(_offPanel);
        layer.Children.Add(_chartPanel);
        layer.Children.Add(_gaugePanel);
        layer.Children.Add(_keysPanel);
        layer.Children.Add(_helpPanel);
        layer.Children.Add(_mapPanel = BuildMiniMap(plate, dim));
        _gaugeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _gaugeTimer.Tick += (_, _) => UpdateGauge();
        return true;
    }

    /// <summary>UI thread: show the seated vehicle's latest snapshot, or hide if there is none.</summary>
    private static void UpdateGauge()
    {
        try
        {
            UpdateComSymbol();   // hides the on-foot CoM symbol once the overlay is off or you sit down
            if (_gaugePanel == null)
                return;
            Vehicle? seated = _seatedVehicle;
            _screenOpen = TerminalOpen();
            string? name = seated?.Name;
            // Hidden while the map / control panel is open (3rd Pathfinder test: the dial sat on the map).
            // Sherpa and Pathfinder independent (user 2026-12-12): both OFF = one line only; Sherpa OFF + Pathfinder ON =
            // the key panel (route keys) without dial, specs or metrics.
            bool sherpaOff = seated != null && seated.SetUp && SherpaOff;
            bool bothOff = sherpaOff && !_pathOn;
            if (!InWorld() || !GameHudShown())
            {   // User 2026-12-21: panels stayed on the Esc menu, exit dialog and Unloading screen - follow the game's HUD
                SetPanelsVisible(false, false, false);
                if (_chartPanel != null)
                    _chartPanel.IsVisible = false;
                if (_mapPanel != null)
                    _mapPanel.IsVisible = false;
                ShowOffLine(false);
                return;
            }
            if (seated == null && InWorld() && !TerminalOpen())
            {
                ShowFootPanels();   // Physics Overlay on foot (user 2026-12-21)
                return;
            }
            if (seated == null || name == null || TerminalOpen() || bothOff)
            {
                SetPanelsVisible(false, false, false);
                if (_chartPanel != null)
                    _chartPanel.IsVisible = false;
                if (_mapPanel != null)
                    _mapPanel.IsVisible = false;
                ShowOffLine(bothOff && !TerminalOpen());
                return;
            }
            ShowOffLine(false, keysHint: !_gaugeOn);
            // The Gauge has its own key (user 2026-12-17). Only on a vehicle that is set up (user 2026-12-23: Num8 brought it back after a reset to stock).
            bool dial = _dialOn && !sherpaOff && seated.SetUp;
            SetPanelsVisible(dial, false, _helpOn);
            if (_keysPanel != null)
                _keysPanel.IsVisible = _gaugeOn;
            RollGauge? g = _gauges.TryGetValue(name, out RollGauge? got) && Environment.TickCount64 - got.AtMs <= 1000 ? got : null;
            if (sherpaOff)
            {
                if (_chartPanel != null)
                    _chartPanel.IsVisible = false;
            }
            else
                UpdateChart(g);
            UpdateMiniMap();   // Pathfinder's minimap: shown with Sherpa ON or OFF
            if (_chartOn && !sherpaOff)
                UpdateSpecCard(seated, g);   // the specs half of the info panel
            if (_gaugeOn)
            {
                UpdateKeyList(seated);
            }
            if (dial)
            {
                UpdateCluster(seated, g);
                _dial!.ShowCom(OverlayOn ? FreshSnap(seated.Name)?.Dot : null);   // Physics Overlay: CoM in both pictures
                _warnPlate!.IsVisible = !string.IsNullOrEmpty(_warnWord!.Text);
            }
            PositionGauge();
        }
        catch (Exception ex)
        {
            FirstFire("gauge-update", $"Anti-roll gauge update failed: {ex.Message}");
        }
    }


    private static void UpdateCluster(Vehicle seated, RollGauge? g)
    {
        if (g == null)
        {
            // No readings: a stock vehicle isn't measured; a set-up one is picked up within ~1 s of
            // sitting down (server registration), or with the first driving input.
            ShowStatus(seated.SetUp ? "Reading Vehicle..." : $"Not Set Up - Press {PluginKeys.Label("sherpaToggle", "Keyboard::Numpad7")} or Cycle Power (Y)");
            SetWarn(0f);
            _dial!.Show(seated.Name, float.NaN, float.NaN, null, null, null, false, null);
            _rollValue!.Text = _pitchValue!.Text = "-";
            return;
        }
        bool hasTilt = !float.IsNaN(g.Roll) && !float.IsNaN(g.Pitch);
        ShowStatus(hasTilt ? null : "No Gravity");
        bool rolledOver = hasTilt && Math.Abs(g.Roll) > 90f;
        float rollThreat = Math.Max(g.LeftThreat, g.RightThreat);
        if (rolledOver)
        {
            _warnWord!.Text = "CRASH DETECTED";
            _warnWord.Foreground = _tippingBrush;
        }
        else
            SetWarn(Math.Max(rollThreat, g.PitchThreat));
        _dial!.Show(seated.Name, g.Roll, g.Pitch, g.Limits,
            rolledOver ? _tippingBrush : ThreatBrush(rollThreat),
            rolledOver ? _tippingBrush : ThreatBrush(g.PitchThreat),
            rolledOver, _tippingBrush);
        _rollValue!.Text = hasTilt ? $"{Math.Abs(g.Roll):0}°{(g.Roll > 0.5f ? " R" : g.Roll < -0.5f ? " L" : "")}" : "-";
        _pitchValue!.Text = hasTilt ? $"{Math.Abs(g.Pitch):0}°{(g.Pitch > 0.5f ? " Up" : g.Pitch < -0.5f ? " Dn" : "")}" : "-";
    }

    private static void ShowStatus(string? text)
    {
        _statusLine!.Text = text ?? "";
        _statusPlate!.IsVisible = text != null;
    }

    /// <summary>Hidden below CAUTION; CAUTION shades from amber to red; DANGER in red.</summary>
    private static void SetWarn(float threat)
    {
        if (threat < CautionAt)
        {
            _warnWord!.Text = "";
            return;
        }
        _warnWord!.Text = threat >= DangerAt ? "DANGER" : "CAUTION";
        _warnWord.Foreground = ThreatBrush(threat);
    }


    /// <summary>Green while safe; from CAUTION a blend from amber to red; red from DANGER.</summary>
    private static IBrush? ThreatBrush(float threat)
    {
        if (threat < CautionAt)
            return _safeBrush;
        if (threat >= DangerAt)
            return _tippingBrush;
        float t = (threat - CautionAt) / (DangerAt - CautionAt);
        static byte Mix(byte a, byte b, float t) => (byte)(a + (b - a) * t);
        return new SolidColorBrush(Color.FromRgb(Mix(255, 255, t), Mix(190, 80, t), Mix(40, 70, t)));
    }

    /// <summary>Centre, low: just above the game's toolbar (GaugeBottomMargin px from the bottom at 1080 p).</summary>
    private const double GaugeBottomMargin = 170;

    private const double KeysRightMargin = 40;

    /// <summary>Bottom of the key list as a share of the screen height.</summary>
    private const double KeysBottomShare = 0.55;

    /// <summary>The dial's diameter as a share of the screen height (user: one dial can be bigger).</summary>
    private const double DialShareOfScreen = 0.13;

    private static double _contentHeight;

    private static void PositionGauge()
    {
        if (_gaugePanel?.Parent is not Visual parent || _gaugeScale == null || _gaugeContent == null)
            return;
        Size screen = parent.Bounds.Size;
        PositionHelp(screen);
        if (screen.Width <= 0 || screen.Height <= 0)
            return;
        PositionMiniMap(screen);
        if (_contentHeight <= 0)
        {
            _gaugeContent.Measure(Size.Infinity);
            _contentHeight = _gaugeContent.DesiredSize.Height;
        }
        double k = Math.Clamp(screen.Height * DialShareOfScreen / RollDial.Size, 0.4, 3);
        _gaugeScale.Width = RollDial.Size * k;
        _gaugeScale.Height = _contentHeight * k;
        double margin = GaugeBottomMargin * screen.Height / 1080;
        _gaugePanel.Measure(Size.Infinity);
        Size size = _gaugePanel.DesiredSize;
        Canvas.SetLeft(_gaugePanel, Math.Max(0, (screen.Width - size.Width) / 2));
        Canvas.SetTop(_gaugePanel, Math.Max(0, screen.Height - size.Height - margin));
        // Right edge: keys at the bottom (lined up with the cluster), spec card above them.
        // Right edge, from mid-screen upwards: the game's own buttons and power panel fill the lower
        // right corner (key list covered them, user 2026-12-06).
        double bottom = screen.Height * KeysBottomShare;
        if (_keysPanel != null && _keysPanel.IsVisible)
        {
            _keysPanel.Measure(Size.Infinity);
            Size k2 = _keysPanel.DesiredSize;
            Canvas.SetLeft(_keysPanel, Math.Max(0, screen.Width - k2.Width - KeysRightMargin));
            Canvas.SetTop(_keysPanel, Math.Max(0, bottom - k2.Height));
            bottom -= k2.Height + 14;
        }
        if (_chartPanel != null && _chartPanel.IsVisible)
        {   // left edge, upper-middle: clear of the dial (bottom centre) and the key list (right)
            _chartPanel.Measure(Size.Infinity);
            Canvas.SetLeft(_chartPanel, 14);
            Canvas.SetTop(_chartPanel, screen.Height * 0.25);   // user 2026-12-21: was 0.30; the full steering table reached the status panel
        }
        // Ecosystem (user 2026-12-21): the panels follow GPS HUD Control's HUD size, each towards the edge it is
        // fixed to. Read every update, so a change shows within a tick. The Gauge keeps its own size.
        FollowHudSize(_keysPanel, 1, 1);    // right edge, bottom fixed (seated and on foot)
        FollowHudSize(_chartPanel, 0, 0);   // left edge, top fixed: Lagometer + Vehicle Specs + Sherpa Metrics
    }

    /// <summary>Draw a panel at the shared HUD size (SE2Ecosystem.HudScale), shrunk towards (x, y) of itself so it stays
    /// at its place. Only the drawing is scaled. User 2026-12-21: the panels' main text (FontSize 10) reads at the HUD
    /// status-bar size (14) at 100 %, so the whole panel draws at 14/10 times the HUD size. User 2026-12-21 run 9: at
    /// 100 % the panels draw at the 75 % size, so the left panel clears the mission panel, control hints and bars.</summary>
    private const double PanelTextScale = 14.0 / 10.0;
    private const double PanelHudSizeCap = 0.75;
    private static void FollowHudSize(Control? panel, double x, double y)
    {
        if (panel == null)
            return;
        double f = System.Math.Min(SE2Ecosystem.HudScale.Factor, PanelHudSizeCap) * PanelTextScale;
        if (panel.RenderTransform is ScaleTransform now && now.ScaleX == f)
            return;
        panel.RenderTransformOrigin = new RelativePoint(x, y, RelativeUnit.Relative);
        panel.RenderTransform = new ScaleTransform(f, f);
    }

    /// <summary>Sherpa OFF (user 2026-12-12): dial, keys, specs, metrics and banners hidden; one small line, right edge.</summary>
    /// keysHint (user 2026-12-14): the Key Panel hidden with its key - the one key that brings it back stays shown,
    /// in the same place, like the Num7 / Num1 OFF line.
    private static void ShowOffLine(bool show, bool keysHint = false)
    {
        if (_offPanel == null || _offStack == null)
            return;
        _offPanel.IsVisible = show || keysHint;
        // The Num8 button fades to just visible when it is not used (user 2026-12-15): bright 5 s, then down over 1 s.
        double faded = show ? 0 : Math.Clamp((Environment.TickCount64 - Interlocked.Read(ref _keysButtonMs) - 5000) / 1000.0, 0, 1);
        _offPanel.Opacity = 0.92 - faded * (0.92 - 0.35);
        if (!_offPanel.IsVisible || _offPanel.Parent is not Visual parent)
            return;
        // Stacked, with the same key caps as the Key Panel (user 12-12).
        string sk = PluginKeys.Label("sherpaToggle", "Keyboard::Numpad7"), pk = PluginKeys.Label("pathfinder", "Keyboard::Numpad1");
        string gk = PluginKeys.Label("rollGauge", "Keyboard::Numpad8");
        string want = show ? sk + pk : "hint" + gk;
        if (_offShown != want)
        {
            _offShown = want;
            _offStack.Children.Clear();
            if (show)
            {
                _offStack.Children.Add(KeyRow(sk, "Sherpa: Off"));
                _offStack.Children.Add(KeyRow(pk, "Pathfinder: Off"));
            }
            else
                _offStack.Children.Add(KeyRow(gk, "Key Panel: Show"));
        }
        Size screen = parent.Bounds.Size;
        _offPanel.Measure(Size.Infinity);
        Size s = _offPanel.DesiredSize;
        Canvas.SetLeft(_offPanel, Math.Max(0, screen.Width - s.Width - KeysRightMargin));
        Canvas.SetTop(_offPanel, Math.Max(0, screen.Height * KeysBottomShare - s.Height));
        FollowHudSize(_offPanel, 1, 1);   // in the Key Panel's place, so the same size and corner
    }

    /// <summary>On foot, Physics Overlay on: the short Key Panel, and Num9 Specs for the vehicle you look at. Nothing else.</summary>
    private static void ShowFootPanels()
    {
        SetPanelsVisible(false, false, false);
        if (_mapPanel != null)
            _mapPanel.IsVisible = false;
        ShowOffLine(false);
        if (_keysPanel != null)
            _keysPanel.IsVisible = true;
        UpdateFootKeyList();
        if (_chartPanel != null)
        {
            _chartPanel.IsVisible = _chartOn && OverlayOn;
            if (_chartOn && OverlayOn)
            {
                ChartOnFoot(true);
                UpdateFootSpecCard();
            }
        }
        PositionGauge();
    }

    private static void SetPanelsVisible(bool cluster, bool spec, bool help)
    {
        if (_gaugePanel != null)
            _gaugePanel.IsVisible = cluster;
        if (_keysPanel != null)
            _keysPanel.IsVisible = cluster;
        if (_helpPanel != null)
            _helpPanel.IsVisible = help;
    }
}
