using System.Collections.Concurrent;
using System.Reflection;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.GameSystems.Gravity;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Physics.Data;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Stage 2: anti-roll. While a set-up vehicle corners, its OUTSIDE wheels get a stiffer suspension
/// (real suspension, no invisible force - a badly driven vehicle can still roll). Triggered by the
/// measured cornering force (yaw rate x velocity = lateral g), so it works in Skid too.
/// Only the wheel's live suspension control is changed (private SuspensionControl data), never the
/// saved slider (SuspensionStiffness); the wheel goes back to its own value as the corner ends.
/// Runs on the server scene's own tick, ~20 Hz.
/// </summary>
internal static partial class WheelControl
{
    /// <summary>Private WheelCornerModuleComponent+SuspensionControl and its fields (set by Hooks).</summary>
    public static Type? SuspensionControlType;
    public static FieldInfo? ControlStiffness, ControlDamping;
    private static MethodInfo? _getControl, _writeControl;

    /// <summary>Wheels whose live stiffness anti-roll currently raises, with the value written.</summary>
    private static readonly ConcurrentDictionary<WheelCornerModuleComponent, float> _antiRolled = new();
    private static readonly ConcurrentDictionary<CubeGridComponent, (float Shape, bool Powered)> _shapes = new();
    /// <summary>Per vehicle: block count at the last scan, the count last seen, and when it last changed.</summary>
    private static readonly Dictionary<CubeGridComponent, (int Scanned, int Seen, long ChangedMs)> _blockCounts = new();
    private static long _antiRollAtMs, _antiRollLogMs;

    /// <summary>Harmony postfix on Scene.Tick: only the server scene, throttled to ~20 Hz.</summary>
    public static void SceneTickPostfix(Scene __instance)
    {
        Scene? server = Sessions.Server?.Scene;
        if (server == null || !ReferenceEquals(__instance, server))
            return;
        if (!ReferenceEquals(_announcedScene, server))
        {   // Proof the plugin runs (user 2026-12-09), once per world load.
            _announcedScene = server;
            Log.Write("World loaded: Sherpa running.");
            Toast("Sherpa Loaded - Sit in a Wheeled Vehicle to Use It", 6);
        }
        long now = Environment.TickCount64;
        if (now - _antiRollAtMs < 50)
            return;
        _antiRollAtMs = now;
        if (!EnsureAccessors())
            return;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        RunAntiRoll(server, now);
        Hooks.PhysicsOverlay.Run(() => StepPhysicsOverlay(server, now));   // Num6: any grid, measure only
        Hooks.BrakeLights.Run(() => StepBrakeLights(server, now));   // any wheeled vehicle, set up or not
        // Measure-only ray scanner (own ~3 ms budget, not counted in the anti-roll cost below).
        long scanStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        try { StepScans(server); }
        catch (Exception e) { _scans.Clear(); Log.Write($"Scan stopped: {e.GetBaseException().GetType().Name}: {e.GetBaseException().Message}"); }
        started += System.Diagnostics.Stopwatch.GetTimestamp() - scanStarted;
        // Self-check (slowdown seen in the 2026-12-05 test): how long our own step takes.
        double ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        _antiRollMaxMs = Math.Max(_antiRollMaxMs, ms);
        if (now - _antiRollPerfLogMs > 5000)
        {
            if (_antiRollMaxMs > 1.0 || _antiRollErrors > 0)
                Log.Write($"  anti-roll cost: slowest step {_antiRollMaxMs:F1} ms, errors {_antiRollErrors}, "
                    + $"vehicles {_vehicles.Count}, wheels {_wheels.Count}, stiffened {_antiRolled.Count}");
            if (_peakLean > 0.2f)
                Log.Write($"  lean: body lean {_peakLean:F1} deg at {_peakLeanG:F2} g sideways force, Sherpa {(SherpaOff ? "OFF" : "ON")}, speed {_peakSpeed:F0} m/s.");
            _peakLean = 0f;
            _peakLeanG = 0f;
            _antiRollPerfLogMs = now;
            _antiRollMaxMs = 0;
            _antiRollErrors = 0;
        }
    }

    private static double _antiRollMaxMs;
    private static int _antiRollErrors;
    private static long _antiRollPerfLogMs;

    private static void RunAntiRoll(Scene server, long now)
    {
        bool log = now - _antiRollLogMs > 1000;
        _outsideThisTick.Clear();
        // Only grids that still have known wheels are touched at all (a dead grid has none left).
        _gridsWithWheels.Clear();
        foreach (WheelInfo info in _wheels.Values)
            if (info.Grid != null)
                _gridsWithWheels.Add(info.Grid);
        try { AutoTagOnPowerCycle(now); }
        catch (Exception e)
        {
            FirstFire("autotag", $"Auto setup (power cycle) failed: {e.GetBaseException().GetType().Name}: {e.GetBaseException().Message}");
        }
        try { RegisterSeatedVehicle(now); }
        catch (Exception e)
        {
            _seatScanDone = _seatPose;   // do not retry (and pay for the exception) every second
            FirstFire("seat-register", $"Seated vehicle lookup failed: {e.GetBaseException().GetType().Name}: {e.GetBaseException().Message}");
        }
        foreach (Vehicle v in _vehicles.Values)
        {
            CubeGridComponent? grid = v.Grid;
            if (grid == null || !v.SetUp || !_gridsWithWheels.Contains(grid))
                continue;
            if (!ReferenceEquals(grid.Entity?.Scene, server))
                continue;
            try
            {
                if (StepVehicle(v, grid, log))
                    _antiRollLogMs = now;
            }
            catch (Exception e)
            {
                _antiRollErrors++;
                Exception b = e.GetBaseException();
                // Log OUR frames (the top frame is often inside Avalonia/game code and says nothing about the caller).
                string ours = string.Join(" <- ", (b.StackTrace ?? "").Split('\n')
                    .Select(l => l.Trim()).Where(l => l.Contains("SE2Drivetrain")).Take(5));
                // UI touched off the UI thread (12-12, once on the APC): a bug in our code, not a removed wheel -
                // keep the vehicle (dropping it forgets its wheels) and log where it came from.
                bool uiThread = b is InvalidOperationException && b.Message.Contains("invalid thread");
                FirstFire(uiThread ? "antiroll-uithread" : "antiroll-error", $"Anti-roll skipped '{v.Name}': {b.GetType().Name}: "
                    + $"{b.Message} at {(ours.Length > 0 ? ours : b.StackTrace?.Split('\n').FirstOrDefault()?.Trim())}");
                if (!uiThread)
                    DropVehicle(grid);   // a removed/destroyed wheel or grid: forget this vehicle's wheels, keep the others working
            }
        }
        // Every wheel still stiffened but not an outside wheel this tick (vehicle no longer set up,
        // wheel gone, grid left the scene, anti-roll switched off in settings) goes back to its own value.
        foreach (WheelCornerModuleComponent wheel in _antiRolled.Keys)
        {
            if (_outsideThisTick.Contains(wheel) || !_antiRolled.TryRemove(wheel, out _))
                continue;
            if (!Alive(wheel.Data))
                continue;
            try { WriteLiveStiffness(wheel, wheel.SuspensionStiffness); }
            catch { /* wheel is gone with its suspension */ }
        }
    }

    private static long _seatScanMs;
    private static object? _seatScanDone;
    private static object? _announcedScene;
    /// <summary>Vehicle speed (m/s, along the driver's forward) from the server step, by vehicle name.</summary>
    private static readonly ConcurrentDictionary<string, float> _speedByName = new();
    private static object? _tagWatchPose;
    private static CubeGridComponent? _tagGrid;
    private static bool? _tagWasOn;
    private static long _tagScanMs;
    /// <summary>Sherpa On pressed in a stock vehicle (client); the next server check tags its cockpit.</summary>
    private static volatile bool _tagRequested;
    private static volatile string _tagHow = "Sherpa On pressed";   // which key asked for the setup

    /// <summary>
    /// Setup without hidden name tags (user 2026-12-09): seated in a stock vehicle, power off then on
    /// (Y) tags the cockpit with the [SPS] tag on the server copy (the name syncs to the client), so the
    /// vehicle counts as set up from then on, saved with the world. Server thread, 4 checks a second.
    /// </summary>
    private static void AutoTagOnPowerCycle(long now)
    {
        SeatPose? pose = _seatPose;
        Vehicle? seated = _seatedVehicle;
        if (seated == null || pose == null || !ReferenceEquals(pose.Vehicle, seated)
            || now - _tagScanMs < 250)
            return;
        _tagScanMs = now;
        if (!ReferenceEquals(_tagWatchPose, pose))
        {   // a new sitting: watch from scratch
            _tagWatchPose = pose;
            _tagGrid = null;
            _tagWasOn = null;
        }
        var session = Sessions.Server;
        if (session == null)
            return;
        if (_tagGrid == null || !Alive(_tagGrid.Data))
        {
            _tagGrid = null;
            double bestDist = 200.0 * 200.0;
            foreach (var e in session.GetEntitiesOfType<CubeGridComponent>())
            {
                CubeGridComponent? grid = e.TryGet<CubeGridComponent>();
                if (grid == null || !Alive(grid.Data) || (grid.DisplayName.ToString() ?? "") != seated.Name)
                    continue;
                double d = (grid.Data.GetWorldTransform().Position - pose.Pos).LengthSquared();
                if (d < bestDist)
                {
                    bestDist = d;
                    _tagGrid = grid;
                }
            }
            if (_tagGrid == null)
                return;
        }
        bool on = _tagGrid.GridIsTurnedOn;
        _tagWasOn = on;
        // _tagWasOn = the seated vehicle's power, for the Key Panel (unpowered = Sherpa / Pathfinder shown OFF).
        // Setup only on the Sherpa key now (user 2026-12-12): power-on no longer sets a vehicle up.
        bool asked = _tagRequested;
        if (seated.SetUp || !asked)
            return;
        _tagRequested = false;
        string how = _tagHow;

        // Tag the cockpit / seat nearest to where the driver sits.
        FunctionalBlockComponent? seat = null;
        double seatDist = double.MaxValue;
        _tagGrid.VisitAllBlocksWithComponent<FunctionalBlockComponent>(fb =>
        {
            bool isSeat = false;
            foreach (var c in fb.Entity.Components)
                if (c is CockpitComponent || c is Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable.SeatComponent)
                    isSeat = true;
            if (!isSeat)
                return;
            double d = (fb.Data.GetWorldTransform().Position - pose.SeatPos).LengthSquared();
            if (d < seatDist)
            {
                seatDist = d;
                seat = fb;
            }
        }, includeSubgrids: false);
        if (seat == null)
        {
            Log.Write($"Auto setup: {how} on '{seated.Name}', but no cockpit found to tag.");
            return;
        }
        string tag = string.IsNullOrWhiteSpace(WheelRules.Settings.ModesTag) ? "[SPS]" : WheelRules.Settings.ModesTag.Trim();
        string old = seat.DisplayName.ToString() ?? "";
        if (!WheelRules.HasModesTag(old))
            seat.DisplayName = (old.Length == 0 ? "Cockpit" : old.TrimEnd()) + " " + tag;
        // Act at once (2026-12-09 test: a Sherpa key press right after setup still saw "stock"): the
        // client copy counts as set up now and is re-read only after the name has synced; the server
        // copy re-reads now (its name is already changed). Then the seat scan runs straight away.
        _clientTagPending = tag;   // the client copy is tagged on its own thread (GaugeKeyCheck)
        seated.SetUp = true;
        seated.ModesOn = !SherpaOff;
        seated.ReadAtMs = Environment.TickCount64;
        if (_vehicles.TryGetValue(_tagGrid, out Vehicle? serverCopy))
            serverCopy.Loaded = false;
        _seatScanMs = 0;
        Log.Write($"Auto setup: {how} on '{seated.Name}' - cockpit '{old}' tagged {tag}; vehicle is set up.");
        Toast($"'{seated.Name}' Set Up (Cockpit Tagged {tag})", 4);
    }

    /// <summary>
    /// Sitting down (client) registers only the client copy of the vehicle; the server copy, which
    /// anti-roll and the gauge read, used to appear only with the first driving input. Here (server
    /// thread, about once a second while seated) the server grid with the seated vehicle's name -
    /// the nearest one if several share it - and its wheels are registered right away.
    /// </summary>
    /// <summary>
    /// The exact server grid you sit in (user 2026-12-09: a copied vehicle has the same name, and its
    /// parked twin ended the route with ARRIVED). Locked once per sitting: the grid with the seated name
    /// nearest the seat. Name-keyed state (route, speed, gauge, pitch control) is written only by it.
    /// </summary>
    private static CubeGridComponent? _lockedGrid;
    private static SeatPose? _lockedFor;

    /// <summary>True when this server grid has the seated vehicle's name but is NOT the one you sit in.</summary>
    private static bool IsSeatedTwin(Vehicle v, CubeGridComponent grid)
    {
        if (_seatedVehicle?.Name != v.Name)
            return false;
        SeatPose? pose = _seatPose;
        if (pose == null)
            return false;
        if (!ReferenceEquals(_lockedFor, pose) || _lockedGrid == null || !Alive(_lockedGrid.Data))
        {
            var session = Sessions.Server;
            if (session == null)
                return false;
            CubeGridComponent? best = null;
            double bestDist = double.MaxValue;
            int count = 0;
            foreach (var e in session.GetEntitiesOfType<CubeGridComponent>())
            {
                CubeGridComponent? g = e.TryGet<CubeGridComponent>();
                if (g == null || !Alive(g.Data) || (g.DisplayName.ToString() ?? "") != v.Name)
                    continue;
                count++;
                // Match grid origin to the seated (client) grid's origin: the server copy of the grid you sit in is
                // at ~0 m. (12-09 run 6: matching to the cockpit block picked a parked 'Grid' 37 m away, and the
                // real vehicle lost steering and brakes.)
                double d = (g.Data.GetWorldTransform().Position - pose.Pos).LengthSquared();
                if (d < bestDist)
                {
                    bestDist = d;
                    best = g;
                }
            }
            if (best == null)
                return false;
            if (bestDist > 2.0 * 2.0)
            {
                // No server grid sits where the seated grid is: fail safe - treat none as a twin (no lock).
                FirstFire("twin-nolock", $"Seated grid: no '{v.Name}' within 2 m of the seated grid ({Math.Sqrt(bestDist):F0} m nearest) - twin lock skipped.");
                return false;
            }
            _lockedGrid = best;
            _lockedFor = pose;
            if (count > 1)
                Log.Write($"Seated grid locked: {count} vehicles named '{v.Name}', using the one you sit in ({Math.Sqrt(bestDist):F0} m from the seat); twins ignored.");
        }
        return !ReferenceEquals(grid, _lockedGrid);
    }

    private static void RegisterSeatedVehicle(long now)
    {
        // One lookup per sitting down: a ship, base or stock vehicle (not set up) is never searched
        // again; a set-up vehicle whose grid was not found yet (still loading) retries ~1 s later.
        SeatPose? pose = _seatPose;
        Vehicle? seated = _seatedVehicle;
        if (seated == null || pose == null || !ReferenceEquals(pose.Vehicle, seated) || !seated.SetUp
            || ReferenceEquals(_seatScanDone, pose) || now - _seatScanMs < 1000)
            return;
        Vector3D? seatPos = pose.Pos;
        _seatScanMs = now;
        var session = Sessions.Server;
        if (session == null)
            return;
        foreach (Vehicle v in _vehicles.Values)
            if (v.Name == seated.Name && v.Grid is { } g && _gridsWithWheels.Contains(g)
                && ReferenceEquals(g.Entity?.Scene, session.Scene))
                return;   // already known on the server with its wheels

        CubeGridComponent? best = null;
        double bestDist = 200.0 * 200.0;   // client and server copies sit in the same place
        foreach (var e in session.GetEntitiesOfType<CubeGridComponent>())
        {
            CubeGridComponent? grid = e.TryGet<CubeGridComponent>();
            if (grid == null || !Alive(grid.Data) || (grid.DisplayName.ToString() ?? "") != seated.Name)
                continue;
            double d = (grid.Data.GetWorldTransform().Position - seatPos.Value).LengthSquared();
            if (d < bestDist)
            {
                bestDist = d;
                best = grid;
            }
        }
        if (best == null)
            return;
        _seatScanDone = pose;
        int wheels = 0;
        best.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            foreach (var c in b.Entity.Components)
                if (c is WheelCornerModuleComponent w)
                {
                    InfoOf(w);
                    wheels++;
                }
        }, includeSubgrids: false);
        Vehicle sv = VehicleOf(best);
        _gridsWithWheels.Add(best);
        sv.Grid = best;
        if (!sv.Driven)
        {
            sv.UpLocal = pose.Up;
            sv.ForwardLocal = pose.Forward;
        }
        Log.Write($"Seated vehicle '{sv.Name}' registered on the server: {wheels} wheels ({(sv.SetUp ? "set up" : "stock")}).");
    }

    /// <summary>Wheels stiffened as outside wheels during the current anti-roll tick.</summary>
    private static readonly HashSet<WheelCornerModuleComponent> _outsideThisTick = new();
    // User 2026-12-12: suspension back to STOCK (no proof the stiffening beat stock; it caused the bounce).
    // true = Sherpa never changes suspension stiffness (anti-roll, slope, bottom-out, soft-brake anti-dive all off);
    // the restore pass puts every wheel back to its own value. Gauges, threat, pitch control, brakes unchanged.
    public const bool StockSuspension = true;
    // Bounce investigation: which rule stiffened each wheel last tick (logged only when it changes).
    private static readonly Dictionary<WheelCornerModuleComponent, string> _stiffCause = new();
    private static readonly HashSet<CubeGridComponent> _gridsWithWheels = new();

    private static bool StepVehicle(Vehicle v, CubeGridComponent grid, bool log)
    {
        // A removed grid must be skipped WITHOUT touching its data: each exception costs this game
        // ~150 ms (one hitch per removed vehicle in the 3rd test).
        if (!Alive(grid.Data))
        {
            DropVehicle(grid);
            return false;
        }
        if (!grid.Data.TryGet<RigidBodyData>(out RigidBodyData rb))
            return false;
        Vector3 up = Vector3.Transform(v.UpLocal, grid.Data.GetWorldTransform().Orientation);
        Vector3 forward = Vector3.Transform(v.ForwardLocal, grid.Data.GetWorldTransform().Orientation);
        Vector3 left = Vector3.Cross(up, forward);
        // Cornering force = the vehicle's REAL sideways acceleration (change of velocity along its
        // left axis), smoothed over ~0.25 s. The old yaw x speed estimate read ~3x too high when
        // sliding: the user's rover flipped around 300 % on the gauge (3rd test).
        float lateral = MeasureLateral(v, rb.LinearVelocity, left);
        // Side slope (user 2026-12-08): the downhill wheels count as the OUTSIDE (stiffer), the uphill wheels stay softer.
        // Gravity along the left axis pulls towards the downhill side, like the outward push in a turn.
        if (grid.Data.TryGet<GravityEffectData>(out GravityEffectData slopeGravity) && slopeGravity.GravitySum.LengthSquared() > 0.01f)
            lateral -= ((Vector3)slopeGravity.GravitySum).Dot(left);
        // Front / back slope: the downhill END's wheels are stiffened too, and any wheel near the end of its travel
        // (bottoming out) is stiffened hard (user 2026-12-08: on a front slope it must not bottom out).
        float slopeFwd = slopeGravity.GravitySum.LengthSquared() > 0.01f ? ((Vector3)slopeGravity.GravitySum).Dot(forward) : 0f;
        // One slope direction at a time: the end rule only applies when the slope is steeper along the vehicle than across it,
        // so a diagonal slope stiffens the downhill SIDE, not nearly every wheel (run 10: 5 of 6 wheels stiff = no anti-roll).
        float slopeSide = slopeGravity.GravitySum.LengthSquared() > 0.01f ? Math.Abs(((Vector3)slopeGravity.GravitySum).Dot(left)) : 0f;
        Vector3 centripetal = left * lateral;   // points to the inside of the turn
        float lateralG = Math.Abs(lateral) / 9.81f;
        float speed = rb.LinearVelocity.Length();
        float share = WheelRules.AntiRollShare(lateralG, speed);
        // Switched off (Y): the suspension is left completely stock (user 2026-12-06: a parked, powered-
        // off tank kept rocking while anti-roll nudged its springs in step with the rocking).
        bool powered = true;
        try { powered = grid.GridIsTurnedOn; } catch { }
        if (!powered)
            share = 0f;

        // This vehicle's wheels and their centre (the outside is judged from the wheel layout).
        List<(WheelCornerModuleComponent Wheel, Vector3D Pos)> wheels = new();
        Vector3D centre = Vector3D.Zero;
        Vector3D hubSum = Vector3D.Zero;   // wheel hubs (centres), for the rollover estimate
        float radiusSum = 0f;
        foreach (var (wheel, info) in _wheels)
        {
            if (!ReferenceEquals(info.Grid, grid) || wheel.WheelEntity is not { } hub
                || !Alive(wheel.Data) || !Alive(hub.Data))
                continue;
            Vector3D pos = wheel.Data.GetWorldTransform().Position;
            wheels.Add((wheel, pos));
            centre += pos;
            hubSum += hub.Data.GetWorldTransform().Position;
            radiusSum += wheel.WheelRadius;
        }
        if (wheels.Count < 2)
            return false;
        centre /= wheels.Count;

        int stiffened = 0;
        float savedSum = 0f, liveSum = 0f;
        // For the on-screen gauge: each side's live stiffness.
        float leftSum = 0f, rightSum = 0f, ownSum = 0f;
        // Body lean = how much further the outside suspension is pressed in than the inside
        // (block-to-hub distance along up per side) over the track width: what anti-roll fights.
        float leftDrop = 0f, rightDrop = 0f, leftLat = 0f, rightLat = 0f;
        // Suspension travel used per side (0 = hanging fully out / lifting, 1 = bottomed out).
        float leftComp = 0f, rightComp = 0f;
        int leftCompN = 0, rightCompN = 0;
        int leftCount = 0, rightCount = 0;
        float maxComp = float.NaN;   // most-pressed wheel this tick (bottoming out), for the ON/OFF comparison
        float softVel = rb.LinearVelocity.Dot(forward);
        float softDir = (SoftBraking(v.Name) || HillDescentOn(v.Name)) &&Math.Abs(softVel) > 1f ? MathF.Sign(softVel) : 0f;
        foreach (var (wheel, pos) in wheels)
        {
            float saved = wheel.SuspensionStiffness;
            Vector3 offset = (Vector3)(pos - centre);
            bool outside = share > 0.001f && offset.Dot(centripetal) < 0f;
            float useShare = outside ? share : 0f;
            float shareP = WheelRules.AntiRollShare(Math.Abs(slopeFwd) / 9.81f, speed);
            if (shareP > 0.001f && Math.Abs(slopeFwd) > slopeSide && offset.Dot(forward) * MathF.Sign(slopeFwd) > 0f)
            {
                outside = true;
                useShare = Math.Max(useShare, shareP);
            }
            string cause = outside ? (shareP > 0.001f && useShare >= shareP && useShare > 0f && share <= 0.001f ? "slope" : "corner") : "";
            if (outside && cause == "corner" && shareP > 0.001f && Math.Abs(slopeFwd) > slopeSide && offset.Dot(forward) * MathF.Sign(slopeFwd) > 0f)
                cause = "corner+slope";
            _wheelAhead[wheel] = offset.Dot(forward);   // + = ahead of the centre (hill descent trailing-axle braking)
            float compNow = Compression(wheel);
            if (!float.IsNaN(compNow) && (float.IsNaN(maxComp) || compNow > maxComp))
                maxComp = compNow;
            if (!float.IsNaN(compNow) && compNow > 0.92f && speed > 1f)
            {
                outside = true;
                useShare = Math.Max(useShare, 0.6f);   // nearly bottomed out: stiffen it
                cause += "+bottomed";
            }
            if (softDir != 0f && offset.Dot(forward) * softDir > 0f)
            {   // soft brake anti-dive: stiffen the leading end (front forward, rear when moving backwards)
                outside = true;
                useShare = Math.Max(useShare, SoftStiffShare);
                cause += "+softbrake";
            }
            if (SherpaOff || StockSuspension)
                cause = "";
            string causeKey = cause.Trim('+');
            _stiffCause.TryGetValue(wheel, out string? prevCause);
            if ((prevCause ?? "") != causeKey)
            {   // trigger log: a wheel's stiffening rule changed (stiff <-> soft flips = the bounce)
                _stiffCause[wheel] = causeKey;
                Log.Write($"  STIFF-TRIGGER t={Environment.TickCount64 % 1000000}ms '{v.Name}' wheel@{offset.Dot(forward):F1}f/{offset.Dot(left):F1}l: "
                    + $"{(string.IsNullOrEmpty(prevCause) ? "soft" : prevCause)} -> {(causeKey.Length == 0 ? "soft" : causeKey)}, "
                    + $"comp {compNow * 100:F0} %, share {useShare:F2}, speed {speed:F1} m/s, latG {lateralG:F2}, slopeFwd {slopeFwd / 9.81f:F2} g");
            }
            if (SherpaOff || StockSuspension)
                outside = false;   // Numpad9 off = stock wheels: the restore pass puts every wheel back to its own value
            float live = saved;
            // Soft base (user 2026-12-08): with Sherpa ON every wheel rides at SoftBase when its own setting is stiffer,
            // and the loaded wheels rise from there. Sherpa OFF = the wheel's own value (the restore pass below).
            float baseStiff = saved;   // BASE = the wheel's own stiffness (Adaptive Suspension V1.2 profile; no soft base)
            bool soft = baseStiff < saved - 0.005f;
            if (outside || soft)
            {
                float target = outside ? WheelRules.AntiRollStiffness(baseStiff, useShare) : baseStiff;
                if (!_antiRolled.TryGetValue(wheel, out float last) || Math.Abs(last - target) > 0.01f)
                {
                    if (WriteLiveStiffness(wheel, target))
                        _antiRolled[wheel] = target;
                }
                if (_antiRolled.ContainsKey(wheel))
                {
                    _outsideThisTick.Add(wheel);
                    if (outside)
                    {
                        stiffened++;
                        savedSum += saved;
                        liveSum += target;
                    }
                    live = target;
                }
            }
            ownSum += saved;
            Vector3 toHub = (Vector3)(wheel.WheelEntity!.Data.GetWorldTransform().Position - pos);
            float drop = toHub.Dot(up);      // more negative = hub further below = suspension extended
            float lat = offset.Dot(left);
            float comp = Compression(wheel);
            if (!float.IsNaN(comp))
            {
                if (lat >= 0f) { leftComp += comp; leftCompN++; }
                else { rightComp += comp; rightCompN++; }
            }
            if (lat >= 0f) { leftSum += live; leftCount++; leftDrop += drop; leftLat += lat; }
            else { rightSum += live; rightCount++; rightDrop += drop; rightLat += lat; }
        }
        float insideDot = centripetal.Dot(left);
        float leanDeg = 0f;
        if (leftCount > 0 && rightCount > 0)
        {
            float track = leftLat / leftCount - rightLat / rightCount;
            if (track > 0.2f)
                leanDeg = MathF.Atan((leftDrop / leftCount - rightDrop / rightCount) / track) * 180f / MathF.PI;
        }
        // Gauge only: a failure here must never stop anti-roll itself.
        VehicleLimits? limits = null;
        try { limits = TipLimits(grid, wheels, hubSum / wheels.Count, radiusSum / wheels.Count, up, forward, left, v.Name); }
        catch { limits = null; }
        // Measure-only (preview of a real vehicle outline for the dial, user 2026-12-06): once per
        // vehicle, the block layout goes to the log. Nothing on screen uses it yet.
        // Power off -> on (Y) rescans, like the icon shape below.
        bool wasOn = _scanPowered.TryGetValue(grid, out bool on) ? on : powered;
        _scanPowered[grid] = powered;
        if (powered && !wasOn)
            _outlined.Remove(grid);
        // Sherpa switched back on (Num7): rescan the vehicle you sit in, e.g. after a new paint job (user 2026-12-23).
        if (_rescanSeated && _seatedVehicle?.Name == v.Name && !IsSeatedTwin(v, grid))
        {
            _rescanSeated = false;
            _outlined.Remove(grid);
        }
        // Rebuilt (user 2026-12-09): the block count changed and then held still for 2 s -> rescan
        // outline and icon shape, no power cycle needed.
        try
        {
            int blocks = grid.CubeBlockStorage.CubeBlockCount;
            long tMs = Environment.TickCount64;
            if (!_blockCounts.TryGetValue(grid, out var bc))
                _blockCounts[grid] = (blocks, blocks, tMs);
            else if (blocks != bc.Seen)
                _blockCounts[grid] = (bc.Scanned, blocks, tMs);
            else if (blocks != bc.Scanned && tMs - bc.ChangedMs > 2000)
            {
                _blockCounts[grid] = (blocks, blocks, tMs);
                _outlined.Remove(grid);
                _shapes.TryRemove(grid, out _);
                Log.Write($"Vehicle '{v.Name}' changed: {bc.Scanned} -> {blocks} blocks, rescanning.");
            }
        }
        catch { }
        if (_outlined.Add(grid))
            try { LogOutline(grid, hubSum / wheels.Count, up, forward, left, wheels, v.Name); }
            catch (Exception ex) { Log.Write($"Outline '{v.Name}' skipped: {ex.GetType().Name} {ex.Message}"); }
        // Icon shape: measured when the vehicle is first seen, then again only when it is powered back
        // on (Y) after being off - never while driving (user 2026-12-06: flipping icons look cheap).
        if (limits != null)
        {
            float shape = _shapes.TryGetValue(grid, out var known) && !(powered && !known.Powered) ? known.Shape : limits.Shape;
            if (!_shapes.TryGetValue(grid, out var before) || before.Shape != shape)
                Log.Write($"Vehicle shape '{v.Name}': {shape:F0} deg ({(shape < RollDial.TallBelowDeg ? "tall" : "low")} icon){(known.Powered || !_shapes.ContainsKey(grid) ? "" : " - re-measured after power on")}.");
            _shapes[grid] = (shape, powered);
            limits = limits with { Shape = shape };
        }
        // Inclinometer: tilt against the horizon (slope + body lean) from the gravity acting on the
        // grid. Roll + = leaning to the right (left side up); pitch + = nose up. NaN = no gravity.
        float roll = float.NaN, pitch = float.NaN, gravityMs2 = 0f;
        if (grid.Data.TryGet<GravityEffectData>(out GravityEffectData gravity) && gravity.GravitySum.LengthSquared() > 0.01f)
        {
            gravityMs2 = gravity.GravitySum.Length();
            Vector3 skyUp = -Vector3.Normalize(gravity.GravitySum);
            // atan2 over the full turn: upside down reads ~180, not ~0 (3rd panel test).
            roll = MathF.Atan2(left.Dot(skyUp), up.Dot(skyUp)) * 180f / MathF.PI;
            pitch = MathF.Asin(Math.Clamp(forward.Dot(skyUp), -1f, 1f)) * 180f / MathF.PI;
            // Pathfinder (own feature): route survey for the vehicle you sit in only.
            if (limits != null && Hooks.Pathfinder.On && _seatedVehicle?.Name == v.Name && !IsSeatedTwin(v, grid) && grid.Entity?.Scene is { } pathScene)
            {
                VehicleLimits lim = limits;
                _climbFwdSpeed = rb.LinearVelocity.Dot(forward);   // climb learning: rolling back counts as stalled
                Hooks.Pathfinder.Run(() => PathStep(v, grid, pathScene, hubSum / wheels.Count, radiusSum / wheels.Count,
                    forward, skyUp, speed, lim, wheels));
            }
        }
        // Threat = share of this vehicle's own limit (1 = tips), per direction.
        // Tilt part: how far it leans towards the tipping angle on that side.
        // Wheel-lift part: cornering on flat ground tips a vehicle with only a few degrees of body
        // lean (p90 5 deg in the tests), so the tilt alone would never warn. The side that is about to
        // lift shows it in its suspension: stretched out to 0 % travel while the other side is loaded.
        // Smoothed ~0.3 s so a single bump does not flash a warning.
        float leftThreat = 0f, rightThreat = 0f, pitchThreat = 0f;
        float leftComp01 = leftCompN > 0 ? leftComp / leftCompN : float.NaN;
        float rightComp01 = rightCompN > 0 ? rightComp / rightCompN : float.NaN;
        float liftL = 0f, liftR = 0f;
        if (!float.IsNaN(leftComp01) && !float.IsNaN(rightComp01))
        {
            float mean = (leftComp01 + rightComp01) / 2f;
            if (mean > 0.05f)
            {
                liftL = Math.Clamp((mean - leftComp01) / mean, 0f, 1f);
                liftR = Math.Clamp((mean - rightComp01) / mean, 0f, 1f);
            }
        }
        long nowMs = Environment.TickCount64;
        float k = v.LiftAtMs == 0 ? 1f : Math.Clamp((nowMs - v.LiftAtMs) / 300f, 0f, 1f);
        v.LiftL += (liftL - v.LiftL) * k;
        v.LiftR += (liftR - v.LiftR) * k;
        v.LiftAtMs = nowMs;
        if (limits != null && !float.IsNaN(roll))
        {
            float rollRight = roll > 0f ? roll / limits.Right : 0f;
            float rollLeft = roll < 0f ? -roll / limits.Left : 0f;
            // Right wheels lifting = tipping over to the LEFT, and the other way round.
            leftThreat = Math.Max(rollLeft, v.LiftR);
            rightThreat = Math.Max(rollRight, v.LiftL);
            pitchThreat = pitch > 0f ? pitch / limits.NoseUp : -pitch / limits.NoseDown;
        }
        // Pitch control: predicted nose-up / nose-down shares (angle + speed-change lean + pitch rate).
        float fwdSpeed = rb.LinearVelocity.Dot(forward);
        // A same-name twin of the vehicle you sit in keeps its own anti-roll but writes no name-keyed
        // state (speed, comparison, gauge, pitch control): that all belongs to the grid you sit in.
        if (IsSeatedTwin(v, grid))
            return false;
        _speedByName[v.Name] = Math.Abs(fwdSpeed);
        // Slide angle (velocity vs heading) for the soft brake's slide release (ABS, PitchControl).
        float sideSpeed = rb.LinearVelocity.Dot(left);
        _slipDeg[v.Name] = speed > 3f ? MathF.Atan2(Math.Abs(sideSpeed), Math.Abs(fwdSpeed)) * 180f / MathF.PI : 0f;   // speed-sensitive All-wheel steering reads it
        (float upRisk, float downRisk, float rateDeg, float accelDeg) = limits != null && !float.IsNaN(pitch)
            ? PitchRisk(v, pitch, fwdSpeed, gravityMs2, limits, nowMs)
            : (float.NaN, float.NaN, 0f, 0f);
        if (_seatedVehicle?.Name == v.Name && speed > 3f)
        {
            // ON vs OFF comparison for the spec panel (Numpad 7) and the log (SpecCompare.cs).
            RecordCompare(!SherpaOff, speed, lateralG, leanDeg, maxComp, Math.Max(leftThreat, rightThreat),
                float.IsNaN(pitch) || float.IsNaN(roll) ? 0f : Math.Max(Math.Abs(pitch), Math.Min(Math.Abs(roll), 180f - Math.Abs(roll))));
            // Body lean relative to the ground (suspension), not the terrain slope; with the sideways force that caused it.
            if (Math.Abs(leanDeg) > _peakLean)
            {
                _peakLean = Math.Abs(leanDeg);
                _peakLeanG = lateralG;
                _peakSpeed = speed;
            }
        }
        var gauge = new RollGauge(roll, pitch, leftThreat, rightThreat, pitchThreat, limits, wheels.Count,
            leftCount > 0 ? leftSum / leftCount : 0f, rightCount > 0 ? rightSum / rightCount : 0f, ownSum / wheels.Count, nowMs,
            upRisk, downRisk, rateDeg, accelDeg,
            leanDeg, lateralG, stiffened > 0 && savedSum > 0.001f ? liveSum / savedSum : 1f);
        _gauges[v.Name] = gauge;
        if (_seatedVehicle?.Name == v.Name)
        {
            try
            {
                RecordBlackBox(v, rb.LinearVelocity, forward, left, up, rb.AngularVelocity, pitch, roll, lateralG,
                    Math.Max(Math.Max(leftThreat, rightThreat), pitchThreat), nowMs);
                RecordCapability(v, speed, fwdSpeed, pitch, Math.Max(Math.Max(leftThreat, rightThreat), pitchThreat), wheels, nowMs);
            }
            catch (Exception e)
            {
                FirstFire("blackbox", $"Incident recorder off: {e.GetType().Name}: {e.Message}");
            }
        }
        _gravityMs2[v.Name] = gravityMs2;   // Skid hard turn: rollover-safe turn speed (SkidTurn.cs)
        StepPitchControl(v, wheels, gauge, fwdSpeed);
        // Inside wheels that were stiffened go back to the player's own value in the restore pass.
        FirstFire("antiroll", $"Anti-roll live on '{v.Name}' ({wheels.Count} wheels).");
        if (log && stiffened > 0)
        {
            Log.Write($"  anti-roll '{v.Name}': {lateralG:F2} g at {speed:F1} m/s, lean {leanDeg:F1} deg -> {stiffened} outside wheels "
                + $"{savedSum / stiffened:F2} -> {liveSum / stiffened:F2}, suspension used L {leftComp01 * 100:F0} / R {rightComp01 * 100:F0} %, "
                + $"threat L {leftThreat * 100:F0} / R {rightThreat * 100:F0} / pitch {pitchThreat * 100:F0} %");
            return true;
        }
        return false;
    }

    /// <summary>
    /// This vehicle's tipping angles, each way: it tips over a side when it leans so far that its
    /// centre of mass passes over that side's wheels (static limit, tan = distance to those wheels /
    /// height of the centre of mass above the ground). Uses where the centre of mass really sits, so
    /// a heavy side or a heavy rear shows up as a lower limit that way.
    /// </summary>
    private static float _peakLean, _peakLeanG, _peakSpeed;
    private const float SoftBase = 0.3f;   // stiffness every Sherpa wheel rides at (user 2026-12-08: soft 0.3 vs the stock 0.6)
    private const float BaseGripSlope = 0.8f;   // tan of the steepest slope the ground grip holds (~39 deg)
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, float> _baseClimbDeg = new();

    private static VehicleLimits? TipLimits(CubeGridComponent grid, List<(WheelCornerModuleComponent Wheel, Vector3D Pos)> wheels,
        Vector3D hubCentre, float radius, Vector3 up, Vector3 forward, Vector3 left, string name)
    {
        if (!grid.Data.TryGet<RigidBodyMassProperties>(out RigidBodyMassProperties mass))
            return null;
        var t = grid.Data.GetWorldTransform();
        Vector3D com = t.Position + (Vector3D)Vector3.Transform(mass.CenterOfMass, t.Orientation);
        float minSide = float.MaxValue, maxSide = float.MinValue, minAlong = float.MaxValue, maxAlong = float.MinValue;
        foreach (var (wheel, _) in wheels)
        {
            Vector3 p = (Vector3)(wheel.WheelEntity!.Data.GetWorldTransform().Position - hubCentre);
            minSide = Math.Min(minSide, p.Dot(left));
            maxSide = Math.Max(maxSide, p.Dot(left));
            minAlong = Math.Min(minAlong, p.Dot(forward));
            maxAlong = Math.Max(maxAlong, p.Dot(forward));
        }
        Vector3 c = (Vector3)(com - hubCentre);
        float height = c.Dot(up) + radius;
        float side = c.Dot(left), along = c.Dot(forward);
        if (maxSide - minSide < 0.2f || maxAlong - minAlong < 0.2f || height < 0.05f)
            return null;
        static float Deg(float d, float h) => Math.Clamp(MathF.Atan(Math.Max(d, 0.01f) / h) * 180f / MathF.PI, 1f, 89f);
        var limits = new VehicleLimits(
            Left: Deg(maxSide - side, height), Right: Deg(side - minSide, height),
            NoseUp: Deg(along - minAlong, height), NoseDown: Deg(maxAlong - along, height),
            Shape: Deg((maxSide - minSide) / 2, height));
        // Base climb ability, calculated from the game's own numbers (user 2026-12-08: Pathfinder plans from the
        // base vehicle, never learned from Sherpa-boosted driving): rated wheel torque / wheel radius against
        // weight, capped by what the ground grip can hold. Motors at 80 % (losses).
        try
        {
            float torque = wheels.Sum(w => Math.Max(0f, w.Wheel.Definition.MaxTorque));
            if (mass.Mass > 1f && torque > 0f && radius > 0.05f)
            {
                float slope = Math.Min(0.8f * torque / radius / (mass.Mass * 9.81f), BaseGripSlope);
                _baseClimbDeg[name] = Math.Clamp(MathF.Atan(slope) * 180f / MathF.PI, 6f, 60f);
                FirstFire("baseclimb-" + name, $"Base climb '{name}': {mass.Mass:F0} kg, wheel torque {torque:F0} over radius {radius:F2} m -> {_baseClimbDeg[name]:F0} deg (calculated, not learned).");
            }
        }
        catch (Exception e)
        {
            FirstFire("baseclimb-fail", $"Base climb not calculated ({e.GetType().Name}: {e.Message}); using the learned value.");
        }
        FirstFire("rollover-" + name, $"Tip limits '{name}': track {maxSide - minSide:F2} m, wheelbase {maxAlong - minAlong:F2} m, "
            + $"centre of mass {height:F2} m up -> left {limits.Left:F0}, right {limits.Right:F0}, nose up {limits.NoseUp:F0}, nose down {limits.NoseDown:F0} deg.");
        return limits;
    }

    private static System.Reflection.FieldInfo? _suspensionInfoField;
    private static bool _suspensionInfoTried;

    /// <summary>
    /// Share of the wheel's suspension travel pressed in: public CurrentSuspensionDistance over the
    /// private travel length (_suspension.LineOfTravel.Length, the game's own debug shows the same
    /// ratio). NaN if the game renamed the field - the bars then just stay empty.
    /// </summary>
    private static float Compression(WheelCornerModuleComponent wheel)
    {
        if (!_suspensionInfoTried)
        {
            _suspensionInfoTried = true;
            _suspensionInfoField = Bind.Field(typeof(WheelCornerModuleComponent), "_suspension", out string? why);
            if (_suspensionInfoField == null)
                Log.Write($"Suspension travel not readable ({why}); balance bars disabled.");
        }
        if (_suspensionInfoField?.GetValue(wheel) is not WheelCornerModuleComponent.SuspensionInfo info)
            return float.NaN;
        float length = info.LineOfTravel.Length;
        if (length < 0.01f)
            return float.NaN;
        return Math.Clamp(wheel.CurrentSuspensionDistance / length, 0f, 1f);
    }

    /// <summary>
    /// Forget a vehicle whose grid is gone or failed: its wheels back to their own stiffness, then
    /// out of every list. A live vehicle is found again on its next driving input or seating.
    /// </summary>
    private static void DropVehicle(CubeGridComponent grid)
    {
        _vehicles.TryRemove(grid, out _);
        foreach (var w in _wheels.Where(p => ReferenceEquals(p.Value.Grid, grid)).Select(p => p.Key).ToList())
        {
            _wheels.TryRemove(w, out _);
            if (_antiRolled.TryRemove(w, out _) && Alive(w.Data))
            {
                try { WriteLiveStiffness(w, w.SuspensionStiffness); }
                catch { /* wheel is gone */ }
            }
        }
    }

    /// <summary>Entity data still belongs to a live entity (checked without throwing).</summary>
    private static bool Alive(Keen.VRage.DCS.Accessors.DEntityContext data) =>
        data.Scene != null && data.Scene.IsEntityAlive(data.Entity);

    /// <summary>Smoothed sideways acceleration (m/s2, + = towards the driver's left).</summary>
    private static float MeasureLateral(Vehicle v, Vector3 velocity, Vector3 left)
    {
        long now = Environment.TickCount64;
        float dt = (now - v.LatAtMs) / 1000f;
        Vector3 previous = v.LastVelocity;
        v.LastVelocity = velocity;
        v.LatAtMs = now;
        if (dt < 0.02f || dt > 0.5f)
            return v.Lateral;                    // first sample or a pause: keep the last value
        float raw = ((velocity - previous) / dt).Dot(left);
        v.Lateral += (raw - v.Lateral) * (1f - MathF.Exp(-dt / 0.25f));
        return v.Lateral;
    }

    /// <summary>Writes only the live control value; the game eases the suspension towards it.</summary>
    private static bool WriteLiveStiffness(WheelCornerModuleComponent wheel, float stiffness)
    {
        object data = wheel.Data;
        object? control = _getControl!.Invoke(data, null);
        if (control == null)
            return false;
        ControlStiffness!.SetValue(control, Math.Clamp(stiffness, 0f, 1f));
        return _writeControl!.Invoke(data, new[] { control }) is true;
    }

    private static bool EnsureAccessors()
    {
        if (_getControl != null && _writeControl != null)
            return true;
        if (SuspensionControlType == null || ControlStiffness == null)
            return false;
        _getControl = typeof(DEntityContext).GetMethod(nameof(DEntityContext.Get))?.MakeGenericMethod(SuspensionControlType);
        _writeControl = typeof(DEntityContext).GetMethod(nameof(DEntityContext.TryWrite))?.MakeGenericMethod(SuspensionControlType);
        return _getControl != null && _writeControl != null;
    }

    /// <summary>World unload: forget (the wheels are gone with it).</summary>
    private static void ClearAntiRoll() { _antiRolled.Clear(); _gauges.Clear(); _shapes.Clear(); _outlined.Clear(); _scans.Clear(); _scanPowered.Clear(); _blockCounts.Clear(); ScanShapes.Clear(); ClearPath(); _target = null; _farRoute = null; _farJob = null; ClearRouteKeeping(); ClearHazardMemory(); ReleaseSphere(); }
}
