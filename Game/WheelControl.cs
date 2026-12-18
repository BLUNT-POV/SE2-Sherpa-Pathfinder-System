using System.Collections.Concurrent;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.Movement;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Core.Input;
using Keen.VRage.Input;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Physics.Data;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Stage 1: per-wheel settings, per-vehicle steering modes (Numpad5) and the Space brake.
///
/// The game decides each wheel's steering, throttle and brake in one place:
/// WheelCornerModuleComponent.WheelContext.TranslateControlIntent(wheel, controls). A postfix
/// there applies the wheel's own settings and the vehicle's mode. A vehicle with no tagged wheel
/// and no [SPS] tag is left exactly as the stock game drives it. The game's steering speed,
/// 20 degree max angle and brake force all stay as they are.
/// </summary>
internal static partial class WheelControl
{
    // WheelContext is a private record struct; its two public properties are read by reflection.
    public static PropertyInfo? RefOrientationProp, PivotProp;

    private static readonly DigitalInput CycleKey = PluginKeys.Get("cycleSteering", "Keyboard::Numpad5");
    private const long RefreshMs = 3000;

    /// <summary>One vehicle (grid): whether it is set up, its modes and steering mode.</summary>
    private sealed class Vehicle
    {
        public string Name = "";
        public volatile bool SetUp, ModesOn;
        /// <summary>Name of the [SPS]-tagged cockpit/seat: the driver seat (user 2026-12-09: one per vehicle; Sherpa
        /// drives only from it, any other seat gets the stock game). Null = no tagged seat (old setups): any seat.</summary>
        public volatile string? DriverSeat;
        public long ReadAtMs;
        public bool Loaded;
        /// <summary>Rearmost / frontmost wheel seen; only grows, so after the first input every axle is known.</summary>
        public float MinAlong, MaxAlong;
        /// <summary>Skid mode with steering held: the game's wheel-speed lock is lifted for this vehicle.</summary>
        public volatile bool SkidTurning;
        /// <summary>Skid mode driving straight: stronger motors (SkidAcceleration), game's own lock kept.</summary>
        public volatile bool SkidStraight;
        /// <summary>Learned multiplier on the geometric skid-turn wheel speed (tracks slip).</summary>
        public float CapGain = 3f;
        public long CapGainAtMs;
        /// <summary>Skid throttle turn: smoothed inside-brake share 0..1, its time and last log time.</summary>
        public float InnerBrake = 1f;
        public long InnerBrakeAtMs, InnerBrakeLogMs;
        /// <summary>When the current skid turn started (soft start), and the driver's up in grid space (yaw axis).</summary>
        public long SkidStartMs;
        /// <summary>Smoothed share of extra skid torque (0..1) and when it was last updated.</summary>
        public float Factor;
        public long FactorAtMs;
        /// <summary>Skid straight: hill-climb share of rated torque (0..1), last forward progress sample.</summary>
        public float Climb, ClimbProgress;
        public long ClimbAtMs;
        /// <summary>Anti-roll: last velocity sample and smoothed sideways acceleration (m/s2).</summary>
        public Vector3 LastVelocity;
        public float Lateral;
        public long LatAtMs;
        public Vector3 UpLocal = Vector3.Up, ForwardLocal = Vector3.Forward;
        /// <summary>True once a driving input set UpLocal/ForwardLocal from the game's own driver frame.</summary>
        public bool Driven;
        /// <summary>Roll gauge: smoothed wheel lift per side (0 = loaded normally, 1 = hanging fully out).</summary>
        public float LiftL, LiftR;
        public long LiftAtMs;
        /// <summary>Pitch control: smoothed pitch rate (deg/s) and forward acceleration (m/s2), last samples.</summary>
        public float PitchRate, AccelFwd, LastPitch, LastFwdSpeed;
        public long PitchAtMs;
        /// <summary>Hill climb: since when the stall test has held (0 = not stalled).</summary>
        public long StallSinceMs;
        public CubeGridComponent? Grid;
    }

    private sealed record WheelInfo(WheelSetup Setup, CubeGridComponent? Grid, long ReadAtMs);

    // Read lazily inside the hook (the game's simulation step, where reading blocks is safe), re-read
    // every few seconds so renaming a block takes effect. No session-wide scan from the plugin tick.
    private static readonly ConcurrentDictionary<WheelCornerModuleComponent, WheelInfo> _wheels = new();
    private static readonly ConcurrentDictionary<CubeGridComponent, Vehicle> _vehicles = new();
    /// <summary>
    /// Steering mode per vehicle NAME: in single player the wheel step may run in both the client and
    /// the server copy of the world (two grid objects per vehicle), and both must use the same mode.
    /// </summary>
    private static readonly ConcurrentDictionary<string, SteerMode> _modes = new();
    private static SteerMode ModeOf(Vehicle v) => _modes.TryGetValue(v.Name, out SteerMode m) ? m : SteerMode.Front;
    /// <summary>The vehicle that last got driving input: the one Numpad5 acts on.</summary>
    private static volatile Vehicle? _lastDriven;
    private static readonly HashSet<string> _loggedOnce = new();
    private static bool _inputHooked;
    private static bool _cycleWasDown;

    // ------------------------------------------------------------------ the hook

    /// <summary>Harmony postfix on WheelContext.TranslateControlIntent (runs in the game's wheel step).</summary>
    public static void TranslatePostfix(object __instance, WheelCornerModuleComponent wheel, ControlData controlData,
        ref ValueTuple<float, float, bool> __result)
    {
        Translate(__instance, wheel, controlData, ref __result);
        RecordBrake(wheel, __result);   // pitch control eases the brake from what was asked
    }

    private static void Translate(object __instance, WheelCornerModuleComponent wheel, ControlData controlData,
        ref ValueTuple<float, float, bool> __result)
    {
        if (RefOrientationProp == null || PivotProp == null)
            return;
        FirstFire("fired", "Wheel hook fired (first driving input).");
        WheelInfo info = InfoOf(wheel);
        if (info.Grid == null)
            return;
        Vehicle v = VehicleOf(info.Grid);
        _lastDriven = v;
        if (!v.SetUp)
        {   // Not set up (manual setup, 12-12): the stock game, but Space keeps its plain full brake as before
            // (user 12-12: "I want the brakes back the way they were working").
            if (WheelRules.Settings.SpaceBrake && InDriverSeat(v) && RefOrientationProp != null)
            {
                var refO = (Quaternion)RefOrientationProp.GetValue(__instance)!;
                Vector3 mv = Vector3.Transform(controlData.Movement, Quaternion.Conjugate(refO));
                if (Vector3.Up.Dot(mv) > 0.5f)
                {
                    __result = info.Setup.Brakes ? (__result.Item1, 1f, true) : (__result.Item1, 0f, false);
                    SpaceLog(v.Name, "plain brake (not set up)");
                }
            }
            return;
        }
        if (!InDriverSeat(v))
        {
            SetSkidJob(v.Name, false, false);
            return;                                 // passenger seat: the stock game drives (driver seat rule)
        }

        var refOrientation = (Quaternion)RefOrientationProp.GetValue(__instance)!;
        var pivot = (Vector3)PivotProp.GetValue(__instance)!;

        // Same frame the game uses: controls and wheel pose relative to the driver's orientation.
        Quaternion toRef = Quaternion.Conjugate(refOrientation);
        Vector3 move = Vector3.Transform(controlData.Movement, toRef);
        RelativeTransform pose = wheel.Data.GetRelativeTransform();
        Quaternion wheelInRef = toRef * pose.Orientation;
        float rawSteer = Vector3.Up.Dot(wheelInRef.GetUp()) * Vector3.Left.Dot(move);
        Vector3 local = Vector3.Transform(pose.Position - pivot, Quaternion.Inverse(refOrientation));
        float along = Vector3.Forward.Dot(local);
        float minAlong, maxAlong;
        lock (v)
        {
            minAlong = v.MinAlong = Math.Min(v.MinAlong, along);
            maxAlong = v.MaxAlong = Math.Max(v.MaxAlong, along);
        }

        WheelSetup setup = info.Setup;
        WheelSettings s = WheelRules.Settings;
        (float gameSteer, float throttle, bool brake) = __result;
        float awsSpeed = _speedByName.TryGetValue(v.Name, out float sp) ? sp : 0f;
        float steer = WheelRules.Steer(v.ModesOn ? ModeOf(v) : null, setup, gameSteer, rawSteer, along, minAlong, maxAlong, awsSpeed);

        float leftInput = Vector3.Left.Dot(move);
        _driveInput[v.Name] = (Vector3.Forward.Dot(move), Environment.TickCount64);   // climb learning
        KeyLog(v, Vector3.Forward.Dot(move), leftInput, Vector3.Up.Dot(move));        // KeyLog.cs (user 12-13)
        // SPACEBAR (user 2026-12-12): Sherpa OFF = hard brake; Sherpa ON = soft brake / hill descent;
        // Skid = NO Space brake (the coast brake with its hill descent cap does the braking).
        bool sherpaStock = SherpaOff || (_tagWasOn == false && ReferenceEquals(_seatedVehicle, v));
        bool spaceBrake = s.SpaceBrake && Vector3.Up.Dot(move) > 0.5f
            && (sherpaStock || !(v.ModesOn && ModeOf(v) == SteerMode.Skid));
        _gameBraking[v.Name] = brake || spaceBrake;   // AWD climb: never boost a brake (same torque value)
        bool skidMode = !spaceBrake && v.ModesOn && ModeOf(v) == SteerMode.Skid;
        bool skidTurn = skidMode && Math.Abs(leftInput) > 0.01f;
        // Skid vehicles also get the stronger motors driving straight (tank engine), but not while
        // the game is reverse-braking (its brake force comes from the same torque value).
        bool skidStraight = skidMode && !skidTurn && !brake && Math.Abs(Vector3.Forward.Dot(move)) > 0.01f;
        if ((skidTurn || skidStraight) && !(v.SkidTurning || v.SkidStraight))
            v.SkidStartMs = Environment.TickCount64;
        v.UpLocal = Vector3.Transform(Vector3.Up, refOrientation);
        v.ForwardLocal = Vector3.Transform(Vector3.Forward, refOrientation);
        v.Driven = true;
        v.Grid = info.Grid;
        v.SkidTurning = skidTurn;
        v.SkidStraight = skidStraight;
        _steerInput[v.Name] = Math.Abs(leftInput);   // hill descent (Space downhill): lower cap while steering
        if (sherpaStock)
        {   // Unpowered (user 2026-12-12): the Key Panel reads Sherpa OFF, so the vehicle is stock too.
            // Sherpa OFF (user 2026-12-12) = the stock vehicle: the game's own steer / drive / brake, untouched. Only
            // Space stays, as a PLAIN full brake (the stock game has no Space brake): no soft ramp, hill descent or fade.
            if (spaceBrake)
            {
                __result = setup.Brakes ? (gameSteer, 1f, true) : (gameSteer, 0f, false);
                SpaceLog(v.Name, "plain brake (Sherpa OFF)");
            }
            SetSkidJob(v.Name, false, false);
            return;
        }
        bool skidVehicle = v.ModesOn && ModeOf(v) == SteerMode.Skid;
        if (skidVehicle && s.SpaceBrake && Vector3.Up.Dot(move) > 0.5f)
            SpaceLog(v.Name, "Skid - no Space brake (rolling brake only)");
        if (skidVehicle && Math.Abs(Vector3.Forward.Dot(move)) >= 0.05f)
            _pivoting.TryRemove(v.Name, out _);   // 07:23 run: throttle mid-pivot left the pivot cap on -> no steering at speed
        if (skidVehicle && Math.Abs(Vector3.Forward.Dot(move)) < 0.05f)
        {   // Skid, throttle released (user 2026-12-12): tracks never roll free - the coast brake (SkidCoast.cs).
            float fs = Motion(v).forwardSpeed;
            bool turning = Math.Abs(leftInput) > 0.01f;
            if (!SkidPivot(v.Name, fs, turning))   // a turn from a standstill stays the stock pivot turn (SkidCoast.cs)
            {
                SetSkidJob(v.Name, true, false);   // rolling brake on until a key changes (SkidTurn.cs)
                _gameBraking[v.Name] = !turning;
                _softSide[wheel] = 1f;
                float lat = Vector3.Left.Dot(local);
                int side = lat > 0.05f ? 1 : lat < -0.05f ? -1 : 0;
                _coastOuter[wheel] = false;
                _skidBraking[wheel] = false;
                if (turning)
                {   // Regenerative rolling-brake turn (12-13): both sides drive in the way of travel, held to their own speed
                    // targets (SkidTurn.cs: centre speed falls like the rolling brake, outside above it, inside below).
                    float travel = fs < 0f ? -1f : 1f;
                    float wheelForwardSign = Vector3.Forward.Dot(wheelInRef.GetForward());
                    __result = side != 0 ? (0f, WheelRules.Drive(setup, wheelForwardSign * travel), false) : (0f, 0f, false);
                    _skidTrack[wheel] = (side, MathF.Sign(__result.Item2), (int)travel, MathF.Abs(lat));
                }
                else
                    __result = setup.Brakes ? (0f, SoftSeed, true) : (0f, 0f, false);
                FirstFire("skid-coast", "Rolling brake (Skid, throttle released) live.");
                return;
            }
        }
        if (spaceBrake)
        {
            // Space: SOFT brake (SoftBrake.cs, 2026-12-09). No drive anywhere; a tiny seed brake turns the game's
            // braking on (it turns "throttle" into the brake amount when the flag is set) and the server step
            // writes the real level per wheel.
            SoftHeld(v.Name);
            // Brake steering in Skid mode (user 2026-12-09: "skid steer does not work with soft brake"): the wheels
            // stay straight, so steering while Space is held brakes the inside side harder and the outside lighter,
            // like a tracked vehicle. Other modes steer their wheels and brake evenly.
            float sideScale = 1f;
            if (v.ModesOn && ModeOf(v) == SteerMode.Skid && Math.Abs(leftInput) > 0.01f)
            {
                float lat = Vector3.Left.Dot(local);
                int wheelSide = lat > 0.05f ? 1 : lat < -0.05f ? -1 : 0;
                if (wheelSide != 0)
                    sideScale = wheelSide == MathF.Sign(leftInput) ? SoftSkidInside : SoftSkidOutside;
            }
            _softSide[wheel] = sideScale;
            __result = setup.Brakes ? (steer, SoftSeed, true) : (steer, 0f, false);
            SetSkidJob(v.Name, false, false);
            SpaceLog(v.Name, "soft brake");
            return;
        }
        if (skidTurn)
        {
            // Tank steering: wheels straight, each side driven at its own speed. The game's throttle
            // is in the wheel's own frame (x the wheel's forward sign), so the same conversion is used.
            float lateral = Vector3.Left.Dot(local);
            int side = lateral > 0.05f ? 1 : lateral < -0.05f ? -1 : 0;
            float wheelForwardSign = Vector3.Forward.Dot(wheelInRef.GetForward());
            float forwardInput = Vector3.Forward.Dot(move);
            bool throttleTurn = Math.Abs(forwardInput) > 0.01f;
            SetSkidJob(v.Name, false, throttleTurn);   // pivot (no throttle) = neither
            _skidBraking[wheel] = false;
            _coastOuter[wheel] = false;
            // Regenerative skid turn (user go 12-13, after the 08:55 run: the inside side in brake mode stopped dead - the
            // game switches a braking wheel's motor off). Turning while driving: BOTH sides drive in the way of travel;
            // each side's speed target (outside faster, inside slower, SlowestPeerPostfix + SkidTurn.cs) does the
            // turning, and the game's motor pushes both ways to hold it. Pivot (no throttle): sides opposite as before.
            float drive = throttleTurn ? MathF.Sign(forwardInput) : WheelRules.SkidDrive(forwardInput, leftInput, side);
            __result = (0f, WheelRules.Drive(setup, wheelForwardSign * drive), false);
            _skidTrack[wheel] = (side, MathF.Sign(__result.Item2), MathF.Sign(drive), MathF.Abs(lateral));
            FirstFire("skid", $"Skid steering live on '{v.Name}'.");
            FirstFire("skidwheel" + wheel.GetHashCode() + (leftInput > 0 ? "L" : "R"),
                $"  skid wheel along {along:F1} m, side {side}, fwdSign {wheelForwardSign:F2}, steer {leftInput:F2} -> drive {drive:F2}");
            return;
        }
        SetSkidJob(v.Name, false, false);
        if (brake)
            __result = setup.Brakes ? (steer, throttle, true) : (steer, 0f, false);   // game's reverse-braking
        else
            __result = (steer, WheelRules.Drive(setup, throttle), false);
        if (skidStraight)
        {
            // Driving straight in Skid: each side runs like a track (see SlowestPeerPostfix).
            float lateral = Vector3.Left.Dot(local);
            int side = lateral > 0.05f ? 1 : lateral < -0.05f ? -1 : 0;
            _skidTrack[wheel] = (side, MathF.Sign(__result.Item2), MathF.Sign(Vector3.Forward.Dot(move)), MathF.Abs(lateral));
            _skidBraking[wheel] = false;
        }
        FirstFire("hook", $"Wheel hook live on '{v.Name}' (modes {(v.ModesOn ? "on" : "off")}, mode {ModeOf(v)}).");
    }

    /// <summary>
    /// Harmony postfix on the private WheelCornerModuleComponent.ComputeSlowestPeerThrottleSpin.
    /// The game keeps every driven wheel on a grid near the speed of the slowest one (a built-in
    /// diff lock). In a skid turn the scrubbing wheels are slow, so the lock would hold the whole
    /// vehicle still; it is lifted only while a skid-mode vehicle is being steered.
    /// </summary>
    public static void SlowestPeerPostfix(WheelCornerModuleComponent __instance, ref float? __result)
    {
        if (__result == null)
            return;
        Vehicle? v = SkidTurningVehicle(__instance);
        bool straight = false;
        if (v == null)
        {
            if (!_wheels.TryGetValue(__instance, out WheelInfo? info) || info.Grid == null
                || !_vehicles.TryGetValue(info.Grid, out v))
                return;
            if (!v.SkidStraight)
            {
                AwdTraction(__instance, v, ref __result);
                return;
            }
            straight = true;
        }
        // Instead of the whole vehicle, the lock now holds each SIDE together, like a track:
        // the same rule as the game's (slowest wheel, measured in its own drive direction), but
        // only over wheels on this wheel's side that are being driven.
        if (!_skidTrack.TryGetValue(__instance, out var me) || me.Side == 0 || me.Sign == 0)
        {
            __result = null;
            return;
        }
        float slowest = float.PositiveInfinity;
        foreach (WheelCornerModuleComponent peer in __instance.GetCornerModulesOnThisGrid())
        {
            if (peer.WheelEntity == null || !_skidTrack.TryGetValue(peer, out var p) || p.Side != me.Side || p.Sign == 0)
                continue;
            slowest = Math.Min(slowest, -peer.CurrentSpinSpeed * p.Sign);
        }
        // Turn-rate cap as a SPEED limit (smooth, like cruise control): this wheel may roll no
        // faster than the vehicle's speed in its drive direction plus the allowed turn rate x its
        // distance from the centre line. The game's motor then holds that speed instead of
        // surging between grip and slip.
        (float yawDeg, float speed, float forwardSpeed) = Motion(v);
        float omega = TurnCap(v, speed) * MathF.PI / 180f;
        float radius = __instance.WheelRadius;
        var pcStraight = __instance.Definition.PropulsionController;
        if (straight)
        {
            // Traction control, track-style: a wheel may roll only a little faster than the
            // vehicle actually moves, so it stays gripping (sand: 0.8 gripping vs 0.35 spinning).
            // As the vehicle speeds up the limit rises with it.
            if (radius > 0.01f && WheelRules.Settings.SkidTractionControl)
            {
                float slip = WheelRules.SlipAllowance(speed);
                // Rolling backwards (losing a hill) must not cap the wheels at zero: use forward progress only.
                float cap = (Math.Max(0f, forwardSpeed * me.DriveDir) + slip) / radius;
                float margins = (pcStraight?.VelocityDelta ?? 4f) + (pcStraight?.DifferentialLockSlack ?? 4f);
                slowest = Math.Min(slowest, cap - margins);
            }
            __result = float.IsPositiveInfinity(slowest) ? null : slowest;
            FirstFire("skid-track", $"Skid straight on '{v.Name}': track-style lock + traction control.");
            return;
        }
        if (radius > 0.01f)
        {
            // Tracks slip, so the geometric wheel speed turns the vehicle much slower than it
            // suggests. The gain is LEARNED per vehicle: nudged up while it turns slower than
            // allowed, down while faster, over about a second - smooth, and it fits any build/ground.
            // 12-13 rebuild: the gain is learned once per server step in StepSkidTurn (SkidTurn.cs), at every speed; the
            // same gain sets the inside wheels' target, so both sides open the same speed difference.
            float gain = v.CapGain;
            if (Math.Abs(yawDeg) > OverCapCut * Math.Max(1f, TurnCap(v, speed)))
                omega = 0f;   // well over the cap: both sides only keep up with the vehicle
            float capSpin;
            if (IsPivoting(v.Name, speed))
            {   // Pivot (07:03 run 12-13: crept 0.6 -> 6.6 m/s): both sides the same cap, no forward-speed term.
                capSpin = Math.Max(0f, omega * me.Lat * gain) / radius;
            }
            else
            {
                // Regenerative turn (12-13): every driven wheel runs to its side's target speed along the way of travel -
                // outside = centre + difference, inside = centre - difference. Centre = the vehicle's speed (throttle) or
                // the rolling brake's falling speed (SkidTurn.cs). Below 5 m/s the inside may go backwards, fully so at
                // 2 m/s (pivot-style, like real skid steers); above 5 m/s it never goes below 0.
                bool inside = me.Side == HeldSteer(v.Name);
                float diff = omega * me.Lat * gain * SkidTurnScale(v.Name);
                float centre = SkidCentre(v.Name, forwardSpeed * me.DriveDir);
                float target = inside ? centre - diff : centre + diff;
                float floor = -diff * Math.Clamp((5f - speed) / 3f, 0f, 1f);
                capSpin = Math.Max(floor, target) / radius;
                if (OverriddenNow(__instance))
                {   // Skid speed-turn motor override (SkidMotor.cs): centre never above the vehicle's speed; this wheel's
                    // target is its side target exactly (no side lock to the slowest peer, the game's margins are off).
                    centre = Math.Min(centre, Math.Abs(forwardSpeed));
                    float hold = TurnHold(v.Name);   // after a hard turn's slowdown: speed held while the turn is held (HardTurn.cs)
                    if (!float.IsNaN(hold))
                        centre = Math.Min(centre, hold);
                    target = inside ? centre - diff : centre + diff;
                    capSpin = Math.Max(0f, target) / radius;
                    _overrideTarget[__instance] = capSpin * radius;
                    __result = capSpin;
                    return;
                }
            }
            // The game aims each wheel at min(own + VelocityDelta, returned + VelocityDelta +
            // DifferentialLockSlack): take both margins off so the target is the cap itself.
            var pc = __instance.Definition.PropulsionController;
            float margin = (pc?.VelocityDelta ?? 4f) + (pc?.DifferentialLockSlack ?? 4f);
            slowest = Math.Min(slowest, capSpin - margin);
            FirstFire("skid-cap", $"Skid speed cap: wheel spin now {-__instance.CurrentSpinSpeed * me.Sign:F2}, cap {capSpin:F2} "
                + $"(radius {radius:F2} m, {me.Lat:F2} m off centre, turning {yawDeg:F0} deg/s).");
        }
        __result = float.IsPositiveInfinity(slowest) ? null : slowest;
        FirstFire("skid-lock", $"Skid turn on '{v.Name}': wheels locked per side (track-style).");
    }

    /// <summary>
    /// Harmony postfix on the private WheelCornerModuleComponent.CalculateBasePropulsionTorque.
    /// The game's motor torque ramps between this base value and the wheel's MaxTorque, and its
    /// traction control drops back toward the base whenever the wheel slips - which a skid turn
    /// does on purpose. While a skid-mode vehicle is steered the base is raised to SkidPower x the
    /// wheel's rated MaxTorque (the game still clamps to MaxTorque): the motors at full strength,
    /// real wheel torque, no invisible force. Braking also uses this value, but a skid turn never
    /// brakes (Space cancels it).
    /// </summary>
    private const float SkidBoostFullSpeed = 5f, SkidBoostNoneSpeed = 15f;   // m/s: extra tank-turn power fades between

    public static void BaseTorquePostfix(WheelCornerModuleComponent __instance, ref float __result)
    {
        Vehicle? v = SkidTurningVehicle(__instance);
        bool turningBoost = v != null;
        float maxTorque = __instance.Definition.MaxTorque;
        float full;
        if (v != null)
        {
            // A braking inner wheel's brake force also comes from here, so it gets the same smoothed
            // boost: at speed the inner brake has to be strong enough to swing the vehicle round.
            // (Turns are held by the wheel speed limit, so full rated torque is safe here.)
            full = maxTorque * Math.Clamp(WheelRules.Settings.SkidPower, 0f, 1f);
        }
        else
        {
            // Driving straight in Skid mode: MORE of the game's own acceleration, not rated
            // torque - rated torque is sized for heavy loads and flipped a light rover over.
            // The game's base value is what gives its normal acceleration for this vehicle's mass.
            if (!_wheels.TryGetValue(__instance, out WheelInfo? info) || info.Grid == null
                || !_vehicles.TryGetValue(info.Grid, out v))
                return;
            if (!v.SkidStraight)
            {
                AwdClimb(v, maxTorque, ref __result);
                return;
            }
            float extra = Math.Clamp(WheelRules.Settings.SkidAcceleration / 100f - 1f, 0f, 3f);
            full = Math.Min(maxTorque, __result * (1f + extra));
            FirstFire("skid-straight", $"Skid straight on '{v.Name}': up to {extra:P0} more acceleration than stock.");
            // Hill climb: the game ramps a stuck wheel up to its rated torque, but traction control
            // keeps the wheel's target so close to its speed that the game never sees it as stuck.
            // So we do the same ramp: crawling and not gaining speed -> towards rated torque over ~1 s.
            float dir = _skidTrack.TryGetValue(__instance, out var me) && me.DriveDir != 0 ? me.DriveDir : 1f;
            full += (maxTorque - full) * ClimbFactor(v, dir, "skid");
            // Pitch control (user 2026-12-07: "backflipped a few times in skid"): all the extra power,
            // boost and climb, fades out as the leading end is predicted to rise towards its tip angle.
            full = __result + Math.Max(0f, full - __result) * (TipGuard(v, dir) ?? 1f);
        }
        if (full <= __result)
            return;
        // Soft start, turn-rate cap and speed fade only ever lower the extra torque. The result is
        // smoothed per vehicle (~0.4 s) so the power doesn't flick on and off around the cap.
        long nowTick = Environment.TickCount64;
        float seconds = (nowTick - v.SkidStartMs) / 1000f;
        (float yawDegPerSec, float speed, _) = Motion(v);
        float target = WheelRules.SkidPowerFactor(seconds);
        if (turningBoost)
        {   // 16:46 rollover (user 12-12): full steer at 30 m/s got 97 % extra power, turn rate 16 -> 113 deg/s, rolled.
            // 16:43 jerk: turns overshot the 30 deg/s cap (42-44) then dropped. So the extra turn power fades with
            // speed (full to SkidBoostFullSpeed, none from SkidBoostNoneSpeed - turning there only brakes the inside)
            // and eases off from 60 % of the allowed turn rate, before the cap instead of at it.
            float bySpeed = Math.Clamp((SkidBoostNoneSpeed - speed) / (SkidBoostNoneSpeed - SkidBoostFullSpeed), 0f, 1f);
            float allowed = Math.Max(1f, TurnCap(v, speed));
            // Pivot (07:03 run: turned "in quarters" on 5-10 % power at 22-31 deg/s): ease only from 90 % of the cap.
            float easeBand = IsPivoting(v.Name, speed) ? 0.1f : 0.4f;
            float byRate = Math.Clamp((allowed - Math.Abs(yawDegPerSec)) / (easeBand * allowed), 0f, 1f);
            target *= bySpeed * byRate;
        }
        float factor;
        lock (v)
        {
            float dt = Math.Clamp((nowTick - v.FactorAtMs) / 1000f, 0f, 1f);
            v.FactorAtMs = nowTick;
            if (seconds < 0.05f)
                v.Factor = 0f;                              // a new turn starts from nothing
            v.Factor += (target - v.Factor) * (1f - MathF.Exp(-dt / 0.4f));
            factor = v.Factor;
        }
        __result += (full - __result) * factor;
        long nowMs = Environment.TickCount64;
        if (nowMs - Interlocked.Read(ref _lastSkidLogMs) > 1000 && Interlocked.Exchange(ref _lastSkidLogMs, nowMs) != nowMs)
            Log.Write($"  skid: {seconds:F1} s, turning {yawDegPerSec:F0} deg/s, speed {speed:F1} m/s -> extra power {factor:P0}, climb {v.Climb:P0}, {(v.SkidTurning ? $"turn speed gain {v.CapGain:F1}" : "straight")}");
        FirstFire("skid-power", $"Skid turn on '{v.Name}': motors up to {WheelRules.Settings.SkidPower:P0} of rated torque "
            + $"(soft start {WheelRules.Settings.SkidRampSeconds:0.#} s, max {WheelRules.Settings.SkidMaxTurnRate:0} deg/s, fade by {WheelRules.Settings.SkidFadeSpeed:0} m/s).");
    }

    /// <summary>
    /// Skid straight: 0..1 share of rated torque for climbing. Rises (1/s) while the vehicle makes
    /// under 1.5 m/s forward progress, rolls back no faster than ClimbRollBackMs and gains less than
    /// 0.5 m/s per second, for ClimbStallMs (stalled on a hill); falls twice as fast once it moves or
    /// rolls back. A flat-ground launch accelerates, so
    /// it never triggers there (full rated torque at launch flipped a light rover).
    /// </summary>
    private static float ClimbFactor(Vehicle v, float dir, string label)
    {
        (_, _, float forwardSpeed) = Motion(v);
        float progress = forwardSpeed * dir;
        lock (v)
        {
            long now = Environment.TickCount64;
            float dt = (now - v.ClimbAtMs) / 1000f;
            if (dt < 0.1f)
                return v.Climb;
            v.ClimbAtMs = now;
            if (dt > 1f)
            {
                v.ClimbProgress = progress;                 // first sample after a pause
                return v.Climb = 0f;
            }
            float gain = (progress - v.ClimbProgress) / dt;
            v.ClimbProgress = progress;
            // Stalled = crawling (under 1.5 m/s), not rolling back faster than ClimbRollBackMs, and not
            // gaining speed - held for ClimbStallMs, so a bump or a landing (in-game 2026-12-07: the climb
            // started on -22 m/s2 jolts) is not a stall. Rolling back with the nose up is where a wheelie
            // flips over (in-game 2026-12-07: every backflip came with the climb on while rolling back).
            bool stalledNow = progress < 1.5f && progress > -ClimbRollBackMs && gain < 0.5f;
            if (!stalledNow)
                v.StallSinceMs = 0;
            else if (v.StallSinceMs == 0)
                v.StallSinceMs = now;
            bool stalled = stalledNow && now - v.StallSinceMs >= ClimbStallMs;
            float before = v.Climb;
            v.Climb = Math.Clamp(v.Climb + (stalled ? dt : -2f * dt), 0f, 1f);
            if (before == 0f && v.Climb > 0f)
                Log.Write($"  {label} climb: '{v.Name}' stalled {ClimbStallMs / 1000f:F1} s ({progress:F1} m/s, gaining {gain:F1} m/s2) -> ramping to rated torque");
            return v.Climb;
        }
    }

    /// <summary>
    /// The Skid climb ramp for every other [Sherpa] driving mode (user 2026-12-07: Skid "powers through
    /// steep inclines that AWD cannot"). Throttle held, crawling and not gaining speed -> the driven wheels'
    /// motors build towards their rated torque over ~1 s, and ease back to stock (2x as fast) once the
    /// vehicle moves. Real motor torque, as approved for Skid; no extra acceleration on flat ground.
    /// Feature ClimbHelp (rides on the Skid feature's torque hook, so it needs both ON).
    /// </summary>
    private static void AwdClimb(Vehicle v, float maxTorque, ref float torque)
    {
        if (!Hooks.ClimbHelp.On || !v.ModesOn || ModeOf(v) == SteerMode.Skid
            || !_driveInput.TryGetValue(v.Name, out var input) || Math.Abs(input.Forward) < 0.05f)
            return;
        float dir = MathF.Sign(input.Forward);
        // The game's brake force comes from this same value: never while the game (reverse-braking) or Space
        // brakes, and not while rolling back (pitch control, in-game 2026-12-07 backflips).
        if ((_gameBraking.TryGetValue(v.Name, out bool braking) && braking) || Motion(v).forwardSpeed * dir < -ClimbRollBackMs)
            return;
        float climb = ClimbFactor(v, dir, "AWD") * (TipGuard(v, dir) ?? 0f);
        if (climb > 0f && maxTorque > torque)
            torque += (maxTorque - torque) * climb;
    }

    /// <summary>
    /// Skid's traction control for every other [Sherpa] driving mode (user 2026-12-07: Skid still "stronger than
    /// the AWD"): a driven wheel may roll only a little faster than the vehicle actually moves, so it keeps
    /// gripping instead of spinning up (sand: 0.8 gripping vs 0.35 spinning). Turning adds room for the outside
    /// wheels (yaw rate x AwdTurnRoomM). Same setting as Skid (SkidTractionControl); feature ClimbHelp.
    /// </summary>
    private static void AwdTraction(WheelCornerModuleComponent wheel, Vehicle v, ref float? result)
    {
        if (result == null || !Hooks.ClimbHelp.On || !v.ModesOn || ModeOf(v) == SteerMode.Skid || !WheelRules.Settings.SkidTractionControl
            || !_driveInput.TryGetValue(v.Name, out var input) || Math.Abs(input.Forward) < 0.05f
            || (_gameBraking.TryGetValue(v.Name, out bool braking) && braking))
            return;
        float radius = wheel.WheelRadius;
        if (radius <= 0.01f)
            return;
        (float yawDeg, float speed, float forwardSpeed) = Motion(v);
        float dir = MathF.Sign(input.Forward);
        var pc = wheel.Definition.PropulsionController;
        float room = Math.Abs(yawDeg) * MathF.PI / 180f * AwdTurnRoomM;
        // Rolling backwards (losing a hill) must not cap the wheels at zero: forward progress only.
        float cap = (Math.Max(0f, forwardSpeed * dir) + WheelRules.SlipAllowance(speed) + room) / radius
            - ((pc?.VelocityDelta ?? 4f) + (pc?.DifferentialLockSlack ?? 4f));
        if (cap < result.Value)
        {
            result = cap;
            FirstFire("awd-traction", $"AWD traction control on '{v.Name}' (Skid's: wheels kept near the vehicle's speed).");
        }
    }

    private const float AwdTurnRoomM = 3f;

    /// <summary>Hill climb: the stall must hold this long, and rolling back faster than this (m/s) is no stall.</summary>
    private const long ClimbStallMs = 500;
    private const float ClimbRollBackMs = 0.5f;

    /// <summary>
    /// Vehicle's yaw rate (deg/s, about the driver's up), speed and forward speed (m/s, + = the
    /// driver's forward); zeros if unknown.
    /// </summary>
    private static (float yawDegPerSec, float speed, float forwardSpeed) Motion(Vehicle v)
    {
        CubeGridComponent? grid = v.Grid;
        if (grid == null || !grid.Data.TryGet<RigidBodyData>(out RigidBodyData rb))
            return (0f, 0f, 0f);
        Quaternion gridOrientation = grid.Data.GetWorldTransform().Orientation;
        Vector3 up = Vector3.Transform(v.UpLocal, gridOrientation);
        Vector3 forward = Vector3.Transform(v.ForwardLocal, gridOrientation);
        float yaw = MathF.Abs(rb.AngularVelocity.Dot(up)) * 180f / MathF.PI;
        return (yaw, rb.LinearVelocity.Length(), rb.LinearVelocity.Dot(forward));
    }

    private static long _lastSkidLogMs;
    /// <summary>Wheels currently braking as the inner side of a skid turn.</summary>
    private static readonly ConcurrentDictionary<WheelCornerModuleComponent, bool> _skidBraking = new();
    /// <summary>Skid turns: each wheel's side (+1 left, -1 right) and drive sign (0 = braking/off).</summary>
    /// DriveDir: +1/-1 forward/backward in the vehicle's frame; Lat: metres off the centre line.
    private static readonly ConcurrentDictionary<WheelCornerModuleComponent, (int Side, int Sign, float DriveDir, float Lat)> _skidTrack = new();

    private static Vehicle? SkidTurningVehicle(WheelCornerModuleComponent wheel) =>
        _wheels.TryGetValue(wheel, out WheelInfo? info) && info.Grid != null
        && _vehicles.TryGetValue(info.Grid, out Vehicle? v) && v.SkidTurning ? v : null;

    private static WheelInfo InfoOf(WheelCornerModuleComponent wheel)
    {
        long now = Environment.TickCount64;
        if (_wheels.TryGetValue(wheel, out WheelInfo? info) && now - info.ReadAtMs < RefreshMs)
            return info;
        // The wheel's own block (public CubeBlock). FunctionalBlockComponent derives from
        // CubeBlockComponent, so one component carries both the name and the grid.
        CubeBlockComponent? block = wheel.CubeBlock;
        CubeGridComponent? grid = block?.Grid;
        string name = (block as FunctionalBlockComponent)?.DisplayName.ToString() ?? "";
        if (block == null || grid == null)
            FirstFire("nogrid", "Wheel hook: wheel has no block/grid yet; left stock.");
        WheelSetup setup = WheelRules.SetupFromName(name);
        _wheels[wheel] = info = new WheelInfo(setup, grid, now);
        return info;
    }

    /// <summary>
    /// The vehicle's state, re-read every few seconds from its block names: set up = any wheel has a
    /// setting tag or any block (the cockpit) has the [SPS] tag (or the old [Sherpa] or [Modes]); modes on = that tag.
    /// </summary>
    private static Vehicle VehicleOf(CubeGridComponent grid)
    {
        Vehicle v = _vehicles.GetOrAdd(grid, _ => new Vehicle());
        long now = Environment.TickCount64;
        if (v.Loaded && now - v.ReadAtMs < RefreshMs)
            return v;
        lock (v)
        {
            if (v.Loaded && now - v.ReadAtMs < RefreshMs)
                return v;
            v.ReadAtMs = now;
            v.Loaded = true;
            bool modes = WheelRules.HasModesTag(grid.DisplayName.ToString() ?? "");
            bool tagged = false;
            string? driverSeat = null;
            grid.VisitAllBlocksWithComponent<FunctionalBlockComponent>(fb =>
            {
                string n = fb.DisplayName.ToString() ?? "";
                if (WheelRules.HasModesTag(n))
                {
                    modes = true;
                    if (driverSeat == null && IsSeatBlock(fb))
                        driverSeat = n;
                }
                else if (!WheelRules.SetupFromName(n).IsStock)
                    tagged = true;
            }, includeSubgrids: false);
            string name = grid.DisplayName.ToString() ?? "vehicle";
            if (v.Name != name || v.ModesOn != modes || v.SetUp != (modes || tagged))
                Log.Write($"Vehicle '{name}': {(modes || tagged ? "set up" : "stock")}, modes {(modes ? "on" : "off")}.");
            v.Name = name;
            v.DriverSeat = driverSeat;
            v.ModesOn = modes && !SherpaOff;
            v.SetUp = modes || tagged;
            if (!modes)
                _modes.TryRemove(name, out _);
        }
        return v;
    }

    private static bool IsSeatBlock(FunctionalBlockComponent fb)
    {
        foreach (var c in fb.Entity.Components)
            if (c is CockpitComponent || c is Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable.SeatComponent)
                return true;
        return false;
    }

    /// <summary>
    /// Driver seat rule (user 2026-12-09): Sherpa takes the controls only when you sit in this vehicle's
    /// [SPS] seat. Any other seat (or a remote control) drives the stock game. No tagged seat = any seat.
    /// </summary>
    private static bool InDriverSeat(Vehicle v)
    {
        if (v.DriverSeat == null)
            return true;
        return _seatedVehicle?.Name == v.Name && _seatBlock is FunctionalBlockComponent sb && WheelRules.HasModesTag(sb.DisplayName.ToString() ?? "");
    }

    private static void FirstFire(string key, string message)
    {
        lock (_loggedOnce)
            if (!_loggedOnce.Add(key))
                return;
        Log.Write(message);
    }

    // ------------------------------------------------------------------ 1 Hz (engine thread)

    public static void Tick()
    {
        WheelRules.ReloadSettingsIfChanged();
        HookInput();
        // Loading a save from inside a world swaps the sessions between two ticks, never seen as "gone" (2026-12-18: the old
        // planet stayed in use = 5 errors = Pathfinder off, and old vehicles piled up). So: any session change clears too.
        bool gone = Sessions.Server == null && Sessions.Client == null && !_wheels.IsEmpty;
        bool swapped = (Sessions.Server != null && !ReferenceEquals(Sessions.Server, _seenServer))
            || (Sessions.Client != null && !ReferenceEquals(Sessions.Client, _seenClient));
        _seenServer = Sessions.Server;
        _seenClient = Sessions.Client;
        if (gone || swapped)
        {
            if (!_vehicles.IsEmpty || _calPlanet != null)
                Log.Write($"World changed: forgot {_vehicles.Count} vehicles and {_wheels.Count} wheels of the old one.");
            _wheels.Clear();    // world unloaded: drop references to its wheels and grids
            _skidBraking.Clear();
            _skidTrack.Clear();
            ClearSkidTurn();
            _vehicles.Clear();
            _modes.Clear();
            ClearPitchControl();
            ClearBrakeLights();
            _seatedVehicle = null;
            ClearAntiRoll();
            _lastDriven = null;
            _calPlanet = null;
            _seatPose = null;
            _seatBlock = null;
            _lockedGrid = null;
            _lockedFor = null;
            _tagGrid = null;
            _tagWatchPose = null;
            _seatScanDone = null;
        }
    }

    /// <summary>The sessions of the last tick: another one now = another world.</summary>
    private static object? _seenServer, _seenClient;


    // ------------------------------------------------------------------ seat detection

    /// <summary>The block field of the client's cockpit input handler (private _observedBlock).</summary>
    public static System.Reflection.FieldInfo? ObservedBlockField;
    private static volatile Vehicle? _seatedVehicle;
    /// <summary>The client's seat block (for the auto-setup tag on the client copy).</summary>
    private static volatile CubeBlockComponent? _seatBlock;
    /// <summary>Set by the server-side auto setup: the tag the client copy of the cockpit still needs.</summary>
    private static volatile string? _clientTagPending;
    /// <summary>Seat pose for the server side, published as one immutable record (client writes, server reads).</summary>
    private sealed record SeatPose(Vehicle Vehicle, Keen.VRage.Library.Mathematics.Vector3D Pos, Vector3 Up, Vector3 Forward,
        Keen.VRage.Library.Mathematics.Vector3D SeatPos);
    private static volatile SeatPose? _seatPose;

    /// <summary>Postfix on CockpitInputHandlerComponent.Activate (client): you sat in a cockpit.</summary>
    public static void CockpitActivatePostfix(object __instance)
    {
        if (ObservedBlockField?.GetValue(__instance) is CubeBlockComponent block && block.Grid is CubeGridComponent grid)
        {
            _seatedVehicle = VehicleOf(grid);
            _seatBlock = block;
            _spectating = false;
            // For the server side (gauge + anti-roll before any driving input): where the vehicle
            // is and which way the seat faces in grid space.
            try
            {
                Quaternion seat = Quaternion.Conjugate(grid.Data.GetWorldTransform().Orientation)
                    * block.Data.GetWorldTransform().Orientation;
                _seatPose = new SeatPose(_seatedVehicle, grid.Data.GetWorldTransform().Position,
                    Vector3.Transform(Vector3.Up, seat), Vector3.Transform(Vector3.Forward, seat),
                    block.Data.GetWorldTransform().Position);
            }
            catch (Exception e)
            {
                FirstFire("seatpose", $"Seat pose not read ({e.GetType().Name}); gauge waits for driving input.");
                _seatPose = null;
            }
            Log.Write($"Seated in '{_seatedVehicle.Name}' (modes {(_seatedVehicle.ModesOn ? "on" : "off")}).");
            if (!InDriverSeat(_seatedVehicle))
            {
                Log.Write($"Driver seat: '{(block as FunctionalBlockComponent)?.DisplayName}' is a passenger seat; Sherpa drives from '{_seatedVehicle.DriverSeat}'. Stock controls here.");
                Toast($"Passenger Seat - Sherpa Drives From '{_seatedVehicle.DriverSeat}'", 4);
            }
            // Key Panel in every wheeled vehicle (user 2026-12-09), set up or not, so the setup key shows.
            bool wheeled = _seatedVehicle.SetUp;
            if (!wheeled)
                try
                {
                    grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
                    {
                        if (!wheeled)
                            foreach (var c in b.Entity.Components)
                                if (c is WheelCornerModuleComponent)
                                    wheeled = true;
                    }, includeSubgrids: false);
                }
                catch { }
            // Set up: the panel opens. Never set up (user 2026-12-15): the "Num8 Key Panel: show" button, always - no check
            // decides it; the player opens the panel and chooses Sherpa On or Off.
            if (_seatedVehicle.SetUp)
                AutoOpenGauge();
            else
                ShowKeysButton();
            if (!_seatedVehicle.SetUp && wheeled)
            {
                // Manual setup (user 2026-12-12, replaces auto setup): a new vehicle starts with Sherpa and Pathfinder
                // OFF; Numpad7 sets it up, Numpad1 turns Pathfinder on. A set-up vehicle keeps how it was left.
                _pathOn = false;
                Log.Write($"New vehicle '{_seatedVehicle.Name}': Sherpa and Pathfinder OFF until turned on.");
            }
        }
    }

    /// <summary>Postfix on CockpitInputHandlerComponent.Deactivate: you left the cockpit.</summary>
    public static void CockpitDeactivatePostfix()
    {
        // F8 spectator (user 2026-12-09): the view leaves the cockpit but the character stays in the
        // seat. Keep everything (route included) while the seat still has its pilot; SpectatorCheck
        // (every frame) does the real leave once the seat is empty.
        if (_seatedVehicle != null && SeatHasPilot())
        {
            if (!_spectating)
                Log.Write($"View left the seat of '{_seatedVehicle.Name}', character still seated (spectator) - route kept.");
            _spectating = true;
            return;
        }
        LeaveSeat();
    }

    private static volatile bool _spectating;

    /// <summary>The client's seat block still has a pilot (the character sits in it).</summary>
    private static bool SeatHasPilot()
    {
        try
        {
            if (_seatBlock?.Entity is { } e)
                foreach (var c in e.Components)
                    if (c is Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable.SeatComponent s)
                        return s.Pilot != null;
        }
        catch { }
        return false;
    }

    /// <summary>Every frame (client input): while spectating, the character got out -> leave for real.</summary>
    private static void SpectatorCheck()
    {
        if (_spectating && !SeatHasPilot())
        {
            Log.Write("Character left the seat (was spectating) - route cleared.");
            LeaveSeat();
        }
    }

    private static void LeaveSeat()
    {
        _spectating = false;
        if (_seatedVehicle is { SetUp: true })
            _leftSetUpSeatMs = Environment.TickCount64;   // the map may count as leaving the seat (GPS pick)
        if (_seatedVehicle != null)
        {
            _driveInput.TryRemove(_seatedVehicle.Name, out _);   // no stale throttle for the AWD climb (review)
            ClearSkidTurn(_seatedVehicle.Name);                  // no stale held keys / rolling brake
        }
        _seatedVehicle = null;
        ClearPath();
    }

    private static long _leftSetUpSeatMs;
    // ------------------------------------------------------------------ mode key

    private static void HookInput()
    {
        if (_inputHooked)
            return;
        InputDeviceManager.Instance.OnBeforeProcessInput += OnInput;
        _inputHooked = true;      // only after it worked, so a not-ready input system is retried
        Log.Write($"Steering mode key: {PluginKeys.Label("cycleSteering", "Keyboard::Numpad5")}.");
    }

    public static void Unhook()
    {
        if (_inputHooked)
        {
            try { InputDeviceManager.Instance.OnBeforeProcessInput -= OnInput; } catch { }
            _inputHooked = false;
        }
    }

    private static void OnInput(InputDeviceManager dm)
    {
        Hooks.Main.Run(() =>
        {
            bool down = dm.Keyboard?.GetDigitalState(CycleKey) ?? false;
            if (down && !_cycleWasDown)
            {
                // Acts on the vehicle that last got driving input, and only if its modes are on.
                // The vehicle you are seated in (works parked, before any driving input); else the
                // last one driven. Its live state (modes on) comes from the wheel step when possible.
                Vehicle? seated = _seatedVehicle;
                Vehicle? driven = _lastDriven;
                Vehicle? v = seated != null && driven != null && driven.Name == seated.Name ? driven : seated ?? driven;
                if (v != null && v.ModesOn)
                {
                    SteerMode m = _modes.AddOrUpdate(v.Name, _ => WheelRules.Next(SteerMode.Front), (_, old) => WheelRules.Next(old));
                    Log.Write($"'{v.Name}': steering mode {m}");
                    // The game re-reads controls only when they change: the new mode takes effect
                    // with the next steering/throttle input.
                    Toast(WheelRules.Label(m));
                }
                else
                    Log.Write(v == null ? "Numpad5: no vehicle driven yet." : $"Numpad5: '{v.Name}' has no {WheelRules.Settings.ModesTag.Trim()} tag; ignored.");
            }
            _cycleWasDown = down;
        });
        Hooks.AntiRoll.Run(() => GaugeKeyCheck(dm));
        Hooks.Pathfinder.Run(() => PathKeyCheck(dm));
    }

    // ------------------------------------------------------------------ on-screen notice

    private static TextBlock? _toast;
    private static DispatcherTimer? _toastTimer;

    private static void CenterToast()
    {
        if (_toast == null)
            return;
        _toast.Measure(Size.Infinity);
        if (_toast.Parent is Visual parent)
        {
            double parentWidth = parent.Bounds.Width > 0 ? parent.Bounds.Width
                : (_toast.GetVisualRoot() as Visual)?.Bounds.Width ?? 0;
            Canvas.SetLeft(_toast, Math.Max(0, (parentWidth - _toast.DesiredSize.Width) / 2));
        }
    }

    /// <summary>Parked: a CAUTION notice on screen fades out over half a second; other notices stay.</summary>
    private static void FadeCaution() => Dispatcher.UIThread.Post(() =>
    {
        if (_toast is not { IsVisible: true } || _toast.Text?.StartsWith("CAUTION") != true)
            return;
        string was = _toast.Text;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) =>
        {
            if (_toast!.Text != was || !_toast.IsVisible) { timer.Stop(); _toast.Opacity = 1; return; }
            _toast.Opacity -= 0.1;
            if (_toast.Opacity <= 0.05) { timer.Stop(); _toast.IsVisible = false; _toast.Opacity = 1; }
        };
        timer.Start();
    });

    private static void Toast(string text, double seconds = 2)
    {
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                if (_toast == null)
                {
                    var top = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
                    var layer = top == null ? null : OverlayLayer.GetOverlayLayer(top);
                    if (layer == null)
                        return;
                    _toast = new TextBlock
                    {
                        FontSize = 26,
                        FontWeight = FontWeight.Bold,
                        Foreground = new SolidColorBrush(Color.FromRgb(255, 210, 80)),
                        Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)),
                        Padding = new Thickness(18, 8),
                        IsHitTestVisible = false,
                    };
                    layer.Children.Add(_toast);
                    _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    _toastTimer.Tick += (_, _) => { _toastTimer!.Stop(); if (_toast != null) _toast.IsVisible = false; };
                }
                _toast.Text = text;
                _toast.Opacity = 1;
                _toast.IsVisible = true;
                CenterToast();
                // The first time, the overlay hasn't laid the new notice out yet (width 0, so it
                // landed on the left): centre again once layout has run.
                Dispatcher.UIThread.Post(CenterToast, DispatcherPriority.Background);
                Canvas.SetTop(_toast, 140);
                _toastTimer!.Interval = TimeSpan.FromSeconds(seconds);
                _toastTimer!.Stop();
                _toastTimer.Start();
            }
            catch (Exception ex)
            {
                FirstFire("toast", $"On-screen notice failed: {ex.Message}");
            }
        });
    }
}
