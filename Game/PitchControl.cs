using System.Collections.Concurrent;
using System.Reflection;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Pitch control (user 2026-12-07: backflips are "the opposite end of nose dive"). One rule for both ends:
/// how close the vehicle is to tipping over its nose or tail, PREDICTED - the pitch angle, plus the lean that
/// speeding up / slowing down adds (atan(a / g): accelerating pushes the nose up, braking down), plus where
/// the pitch is heading in PitchLeadS at its current rate. Shares of the vehicle's own tip limits (dial data).
///
/// Power (the leading end rising: nose when driving forward, tail in reverse):
/// - our extra torque (Skid boost, hill climb) fades from ExtraFullBelow to none at ExtraNoneAt;
/// - from CutAt the motors are switched OFF (zero throttle -> the game freewheels them) until the share
///   falls below CutReleaseBelow: wheelie control, like a bike's. The game's own torque is cut too.
/// Braking (the end in the direction of travel diving): the brake value is eased like ABS - full brake up to
/// BrakeEaseFrom, down to BrakeLeast of what was asked at BrakeLeastAt. Never released completely.
///
/// The game only re-reads the brake when its input changes, so the eased value is written into the wheel's
/// own brake control (private BrakeControl, the same way anti-roll writes the suspension) on the server
/// step, ~20 Hz. Only [SPS] vehicles; a stock vehicle is never touched.
/// </summary>
internal static partial class WheelControl
{
    /// <summary>Private WheelCornerModuleComponent+BrakeControl and its one field (set by Hooks).</summary>
    public static Type? BrakeControlType;
    public static FieldInfo? BrakingField;
    private static MethodInfo? _getBrake, _writeBrake;

    private const float PitchLeadS = 0.3f;
    // Our extra fades from 50 % to none at 80 % (Skid's climbing edge kept on ordinary steep hills; the dial's
    // CAUTION is 70 %); the motors go off at 85 %.
    private const float ExtraFullBelow = 0.5f, ExtraNoneAt = 0.8f;
    private const float CutAt = 0.85f, CutReleaseBelow = 0.7f;
    private const long CutHoldMs = 300;
    private const float CutUrgentAt = 0.95f, CutUrgentRiseDeg = 3f;   // cut at once: deep, or heading over >= 10 deg/s
    private const long CutMinMs = 700;            // a cut lasts at least this long
    private const float PowerReturnS = 1.0f;      // then power comes back over this long (0 -> full)
    private const long BrakeHoldMs = 500;         // eased brakes stay eased at least this long
    private const float BrakeReturnS = 1.0f;      // then ramp back (full range per this many seconds)
    private static readonly ConcurrentDictionary<string, long> _pitchStepMs = new(), _cutHoldUntil = new(), _brakeHoldUntil = new();
    /// <summary>Per vehicle NAME: share of the brake let through (1 = as asked), eased and ramped.</summary>
    private static readonly ConcurrentDictionary<string, float> _brakeScale = new();
    private static readonly ConcurrentDictionary<string, long> _overSince = new();
    private const float BrakeEaseFrom = 0.6f, BrakeLeastAt = 0.9f, BrakeLeast = 0.15f;

    /// <summary>Per vehicle NAME: share of throttle let through (0 = motors off, ramps back to 1). Read by PitchPrefix.</summary>
    private static readonly ConcurrentDictionary<string, float> _powerScale = new();
    /// <summary>Per wheel: brake the game was asked for (0..1, from the control hook) / the eased value we wrote.</summary>
    private static readonly ConcurrentDictionary<WheelCornerModuleComponent, float> _brakeAsked = new(), _brakeWritten = new();
    /// <summary>Per vehicle NAME: brake easing on (for the log), and when the extra-power line was last logged.</summary>
    private static readonly ConcurrentDictionary<string, bool> _brakeEasing = new();
    private static readonly ConcurrentDictionary<string, long> _extraLogMs = new();

    /// <summary>
    /// Predicted nose-up and nose-down shares of the tip limits (1 = tips), updated on the server step.
    /// fwdSpeed = speed along the driver's forward (m/s), gravity = m/s2.
    /// </summary>
    private static (float Up, float Down, float RateDeg, float AccelDeg) PitchRisk(Vehicle v, float pitch, float fwdSpeed, float gravity,
        VehicleLimits limits, long now)
    {
        float dt = (now - v.PitchAtMs) / 1000f;
        bool fresh = v.PitchAtMs == 0 || dt > 0.5f;
        if (fresh)
        {   // first sample or a pause: no rate yet
            v.PitchRate = 0f;
            v.AccelFwd = 0f;
        }
        else if (dt >= 0.02f)
        {
            float rawRate = (pitch - v.LastPitch) / dt;
            float rawAccel = (fwdSpeed - v.LastFwdSpeed) / dt;
            // Smoothed: a single bump must not read as a flip (the AWD climb log showed -22 m/s2 spikes).
            v.PitchRate += (rawRate - v.PitchRate) * (1f - MathF.Exp(-dt / 0.15f));
            v.AccelFwd += (rawAccel - v.AccelFwd) * (1f - MathF.Exp(-dt / 0.25f));
        }
        if (fresh || dt >= 0.02f)
        {   // (too soon for a new sample: keep the last)
            v.LastPitch = pitch;
            v.LastFwdSpeed = fwdSpeed;
            v.PitchAtMs = now;
        }
        // Capped at 15 deg: reversing or launching hard read -30..-44 deg and cut the motors with the tail barely lifted (run 7).
        float accelDeg = Math.Clamp(MathF.Atan(v.AccelFwd / Math.Max(1f, gravity)) * 180f / MathF.PI, -15f, 15f);
        float rateDeg = Math.Clamp(v.PitchRate * PitchLeadS, -30f, 30f);
        float ahead = pitch + accelDeg + rateDeg;   // + = towards nose up
        float up = limits.NoseUp > 1f ? ahead / limits.NoseUp : float.NaN;
        float down = limits.NoseDown > 1f ? -ahead / limits.NoseDown : float.NaN;
        return (up, down, rateDeg, accelDeg);
    }

    /// <summary>
    /// Server step, per vehicle (~20 Hz): power cut on/off and the eased brake. fwdSpeed as in PitchRisk.
    /// </summary>
    private static void StepPitchControl(Vehicle v, List<(WheelCornerModuleComponent Wheel, Vector3D Pos)> wheels, RollGauge g, float fwdSpeed)
    {
        bool on = Hooks.PitchControl.On && v.ModesOn && !float.IsNaN(g.NoseUpRisk) && !float.IsNaN(g.NoseDownRisk);
        bool braking = _gameBraking.TryGetValue(v.Name, out bool b) && b;
        float dir = _driveInput.TryGetValue(v.Name, out var input) && Math.Abs(input.Forward) >= 0.05f ? MathF.Sign(input.Forward) : 0f;

        long nowMs = Environment.TickCount64;
        float dtS = _pitchStepMs.TryGetValue(v.Name, out long lastStep) ? Math.Clamp((nowMs - lastStep) / 1000f, 0f, 0.5f) : 0f;
        _pitchStepMs[v.Name] = nowMs;
        StepSkidTurn(v, wheels, fwdSpeed, dtS);   // Skid turn levels, live while the key is held (SkidTurn.cs)

        // Power: wheelie control. 2026-12-09 flip 2: the cut came at 126 % (it waited 0.3 s over the line)
        // and let go 0.06 s later. Now: an urgent reading (deep, or heading over fast) cuts at once; a cut
        // holds at least CutMinMs and until the share is clearly back down; then power returns over PowerReturnS.
        float powerShare = dir > 0f ? g.NoseUpRisk : dir < 0f ? g.NoseDownRisk : 0f;
        float powerNow = _powerScale.TryGetValue(v.Name, out float ps) ? ps : 1f;
        bool wasCut = powerNow < 0.999f;
        bool overLine = on && !braking && dir != 0f && powerShare >= CutAt;
        float rising = dir > 0f ? g.PitchRateDeg : -g.PitchRateDeg;   // deg in PitchLeadS towards that end's tip
        bool urgent = overLine && (powerShare >= CutUrgentAt || rising >= CutUrgentRiseDeg);
        // Ignore jolts: a bump or landing spikes the share for < 0.25 s; a moderate share must STAY over the line.
        if (!overLine)
            _overSince.TryRemove(v.Name, out _);
        else
            _overSince.TryAdd(v.Name, nowMs);
        bool trigger = overLine && (urgent || nowMs - _overSince[v.Name] >= CutHoldMs);
        float powerNew = powerNow;
        if (trigger)
        {
            powerNew = 0f;
            _cutHoldUntil[v.Name] = nowMs + CutMinMs;
        }
        else if (wasCut)
        {
            bool clear = !(on && dir != 0f && powerShare >= CutReleaseBelow);
            if (clear && nowMs >= (_cutHoldUntil.TryGetValue(v.Name, out long hu) ? hu : 0))
                powerNew = Math.Min(1f, powerNow + dtS / PowerReturnS);
        }
        _powerScale[v.Name] = powerNew;
        if (powerNew <= 0f && !wasCut)
        {
            Log.Write($"Pitch control '{v.Name}': MOTORS OFF{(urgent ? " (urgent)" : "")} - {(dir > 0f ? "nose" : "tail")} at {powerShare:P0} of its tip limit "
                + $"(pitch {g.Pitch:F0} deg, speeding up adds {g.AccelDeg:F0}, rising {g.PitchRateDeg:F0} deg in {PitchLeadS:F1} s).");
            Toast("Wheelie - Power Cut");
            CountTipSave();
        }
        else if (wasCut && powerNew >= 0.999f)
            Log.Write($"Pitch control '{v.Name}': motors back to full ({(float.IsNaN(powerShare) ? "no data" : $"{powerShare:P0}")}).");

        // Brakes: nose (tail) dive eased like ABS - now also in skid turns (flip 1 was in Skid mode).
        // 2026-12-09 flip 1: eased 0.13 s, then snapped back to full. Now: ease at once, hold at least
        // BrakeHoldMs, then ramp back up over BrakeReturnS - no snapping, no flutter.
        float easeTo = 1f, brakeShare = 0f;
        if (on && braking && Math.Abs(fwdSpeed) > 1f)
        {
            brakeShare = fwdSpeed > 0f ? g.NoseDownRisk : g.NoseUpRisk;
            if (brakeShare > BrakeEaseFrom)
                easeTo = Math.Clamp(1f - (brakeShare - BrakeEaseFrom) / (BrakeLeastAt - BrakeEaseFrom) * (1f - BrakeLeast), BrakeLeast, 1f);
        }
        float scale = _brakeScale.TryGetValue(v.Name, out float bs) ? bs : 1f;
        if (!braking)
            scale = 1f;
        else if (easeTo < scale)
        {
            scale = easeTo;
            _brakeHoldUntil[v.Name] = nowMs + BrakeHoldMs;
        }
        else if (nowMs >= (_brakeHoldUntil.TryGetValue(v.Name, out long bh) ? bh : 0))
            scale = Math.Min(easeTo, scale + dtS / BrakeReturnS);
        _brakeScale[v.Name] = scale;
        bool easing = scale < 0.999f;
        bool wasEasing = _brakeEasing.TryGetValue(v.Name, out bool e) && e;
        if (easing != wasEasing)
        {
            _brakeEasing[v.Name] = easing;
            if (easing)
                CountTipSave();   // brake dive eased near the tip limit
            Log.Write(easing
                ? $"Pitch control '{v.Name}': brake dive - brakes eased to {scale:P0} ({(fwdSpeed > 0f ? "nose" : "tail")} at {brakeShare:P0} of its tip limit, "
                    + $"pitch {g.Pitch:F0} deg, slowing adds {Math.Abs(g.AccelDeg):F0}, {fwdSpeed:F1} m/s)."
                : $"Pitch control '{v.Name}': brakes back to full.");
        }
        // Soft brake (Space): its own level, its own (earlier) dive easing, split by wheel load.
        StepHillDescent(v, g, fwdSpeed, on, nowMs);   // may make the soft brake below hold a downhill cap
        // Wheels nearly stopped turning while the vehicle moves = locked (slide release only acts on those).
        int lockedN = 0;
        if (Math.Abs(fwdSpeed) > 3f)
            foreach (var (wheel, _) in wheels)
                if (Math.Abs(wheel.CurrentSpinSpeed) * wheel.WheelRadius < 0.4f * Math.Abs(fwdSpeed))
                    lockedN++;
        float abs = SlideRelease(v, fwdSpeed, nowMs, dtS, wheels.Count > 0 ? (float)lockedN / wheels.Count : 0f);
        float softDive = SoftDiveScale(on && Math.Abs(fwdSpeed) > 1f ? (fwdSpeed > 0f ? g.NoseDownRisk : g.NoseUpRisk) : float.NaN);
        float soft = SoftBrakeLevel(v, g, fwdSpeed, softDive);
        if (float.IsNaN(soft))
            soft = CoastBrakeLevel(v, g, fwdSpeed);   // Skid, throttle released (SkidCoast.cs): same easing, split and slide release
        float meanComp = 0f;
        if (!float.IsNaN(soft))
        {
            int n = 0;
            foreach (var (wheel, _) in wheels)
            {
                float wc = Compression(wheel);
                if (!float.IsNaN(wc)) { meanComp += wc; n++; }
            }
            meanComp = n > 0 ? meanComp / n : float.NaN;
        }
        if (!EnsureBrakeAccessors())
            return;
        bool dumping = Dumping(v.Name) && !float.IsNaN(soft);   // Skid hard turn: rolling brake on EVERY wheel (HardTurn.cs)
        foreach (var (wheel, _) in wheels)
        {
            bool eased = _brakeWritten.TryGetValue(wheel, out float last);
            float asked = _brakeAsked.TryGetValue(wheel, out float a) ? a : 0f;
            if (dumping)
                _dumpWritten[wheel] = true;   // written over a driven wheel: released below when the dump ends
            else if (asked <= 0f)
            {   // brake released: the game wrote its own 0 already - except over a driven wheel after a hard-turn dump
                if (_dumpWritten.TryRemove(wheel, out _))
                    WriteBrake(wheel, 0f);
                if (eased)
                    _brakeWritten.TryRemove(wheel, out _);
                continue;
            }
            else
                _dumpWritten.TryRemove(wheel, out _);
            float innerTurn = InnerTurnBrake(wheel);   // Skid turn: inside wheel-speed hold (SkidTurn.cs)
            if (float.IsNaN(soft) && !float.IsNaN(innerTurn))
            {   // Skid throttle turn: inside brake holds its wheels at the target speed, dive-eased like any brake.
                float it = Math.Clamp(innerTurn * scale, 0f, 1f);
                if ((!eased || Math.Abs(last - it) > 0.02f) && WriteBrake(wheel, it))
                    _brakeWritten[wheel] = it;
                continue;
            }
            if (!float.IsNaN(soft))
            {
                float side = dumping ? DumpSide(wheel, v.Name) : _softSide.TryGetValue(wheel, out float sideScale) ? sideScale : 1f;   // Skid brake steering; hard-turn dump: outside wheels less while the turn builds
                bool locked = Math.Abs(fwdSpeed) > 3f && Math.Abs(wheel.CurrentSpinSpeed) * wheel.WheelRadius < 0.4f * Math.Abs(fwdSpeed);
                float split = HillDescentOn(v.Name) ? TrailSplit(v, wheel, fwdSpeed, locked) : SoftSplit(wheel, meanComp);
                float st = Math.Clamp(soft * softDive * split * side * abs, 0f, 1f);
                // Skid rolling brake turn (08:05 run: the rolling brake level on the inside locked it, 0 deg/s at speed):
                // the inside wheels hold their target speed instead; near a stop the rolling brake's hold still wins.
                if (!float.IsNaN(innerTurn))
                    st = Math.Abs(fwdSpeed) < 1f ? Math.Max(st, innerTurn) : Math.Clamp(innerTurn * softDive, 0f, 1f);
                if (dumping)   // hard-turn slow-down: inside wheels keep a brake floor while the turn builds (HardTurn.cs)
                    st = Math.Max(st, Math.Clamp(DumpInsideFloor(wheel, v.Name) * softDive, 0f, 1f));
                // Anti-lock (HardTurn.cs): while turning on the brakes, no wheel locks - a skidding wheel cannot steer.
                st *= AntiLock(wheel, v.Name, fwdSpeed, dtS, dumping || (CoastOn(v) && HeldSteer(v.Name) != 0));
                if ((!eased || Math.Abs(last - st) > 0.02f) && WriteBrake(wheel, st))
                    _brakeWritten[wheel] = st;
                continue;
            }
            if (!easing)
            {
                if (eased && WriteBrake(wheel, asked))
                    _brakeWritten.TryRemove(wheel, out _);
                continue;
            }
            float target = asked * scale;
            if ((!eased || Math.Abs(last - target) > 0.02f) && WriteBrake(wheel, target))
                _brakeWritten[wheel] = target;
        }
    }

    /// <summary>
    /// Harmony prefix (void) on WheelCornerModuleComponent.UpdatePropulsionController - every tick, every wheel:
    /// a vehicle in wheelie control gets zero throttle, so the game switches its motors off (freewheel).
    /// </summary>
    public static void PitchPrefix(WheelCornerModuleComponent __instance, ref ThrottleShim throttleControl)
    {
        if (throttleControl.ThrottleNormalized == 0f || (_powerScale.IsEmpty && _coastOuterScale.IsEmpty))
            return;
        if (!_wheels.TryGetValue(__instance, out WheelInfo? info) || info.Grid == null
            || !_vehicles.TryGetValue(info.Grid, out Vehicle? v))
            return;
        float k = _powerScale.TryGetValue(v.Name, out float share) ? Math.Clamp(share, 0f, 1f) : 1f;
        k *= CoastOuterShare(__instance, v);   // Skid rolling-brake turn: outside drive softened live on slopes / near a tip
        if (k < 0.999f)
            throttleControl.ThrottleNormalized *= k;
    }

    /// <summary>
    /// 1 = our extra power (Skid boost, hill climb) allowed, 0 = none: the predicted share of the tip limit
    /// at the leading end. Null = no fresh dial reading: the caller decides (Skid keeps its power, AWD climb off).
    /// </summary>
    private static float? TipGuard(Vehicle v, float dir)
    {
        if (!_gauges.TryGetValue(v.Name, out RollGauge? g) || float.IsNaN(g.NoseUpRisk) || float.IsNaN(g.NoseDownRisk)
            || Environment.TickCount64 - g.AtMs > 1000)
        {
            if (_tipNoData.TryAdd(v.Name, true))
                Log.Write($"Pitch control: no fresh dial reading for '{v.Name}' (anti-roll off?) - Skid keeps its old power, AWD climb off.");
            return null;
        }
        float share = dir >= 0f ? g.NoseUpRisk : g.NoseDownRisk;
        float guard = Math.Clamp((ExtraNoneAt - share) / (ExtraNoneAt - ExtraFullBelow), 0f, 1f);
        long now = Environment.TickCount64;
        if (guard < 1f && (!_extraLogMs.TryGetValue(v.Name, out long at) || now - at > 2000))
        {
            _extraLogMs[v.Name] = now;
            Log.Write($"Pitch control '{v.Name}': extra power {guard:P0} - {(dir >= 0f ? "nose" : "tail")} at {share:P0} of its tip limit "
                + $"(pitch {g.Pitch:F0} deg, speeding up adds {g.AccelDeg:F0}, rising {g.PitchRateDeg:F0} deg in {PitchLeadS:F1} s).");
        }
        return guard;
    }

    private static readonly ConcurrentDictionary<string, bool> _tipNoData = new(), _gameBraking = new();

    /// <summary>Control hook: the brake the game was just asked for on this wheel (0 = none).</summary>
    private static void RecordBrake(WheelCornerModuleComponent wheel, (float, float, bool) result)
    {
        if (result.Item3)
            _brakeAsked[wheel] = Math.Clamp(Math.Abs(result.Item2), 0f, 1f);
        else
            _brakeAsked.TryRemove(wheel, out _);
    }

    private static bool WriteBrake(WheelCornerModuleComponent wheel, float value)
    {
        try
        {
            object data = wheel.Data;
            object? control = _getBrake!.Invoke(data, null);
            if (control == null)
                return false;
            BrakingField!.SetValue(control, Math.Clamp(value, 0f, 1f));
            return _writeBrake!.Invoke(data, new[] { control }) is true;
        }
        catch (Exception ex)
        {
            FirstFire("brake-write", $"Pitch control: brake write failed: {ex.GetBaseException().GetType().Name}: {ex.GetBaseException().Message}");
            return false;
        }
    }

    private static bool EnsureBrakeAccessors()
    {
        if (_getBrake != null && _writeBrake != null)
            return true;
        if (BrakeControlType == null || BrakingField == null)
            return false;
        _getBrake = typeof(DEntityContext).GetMethod(nameof(DEntityContext.Get))?.MakeGenericMethod(BrakeControlType);
        _writeBrake = typeof(DEntityContext).GetMethod(nameof(DEntityContext.TryWrite))?.MakeGenericMethod(BrakeControlType);
        return _getBrake != null && _writeBrake != null;
    }

    private static void ClearPitchControl()
    {
        _powerScale.Clear(); _brakeScale.Clear(); _pitchStepMs.Clear(); _cutHoldUntil.Clear(); _brakeHoldUntil.Clear();
        _overSince.Clear();
        _brakeAsked.Clear();
        _brakeWritten.Clear();
        _brakeEasing.Clear();
        _extraLogMs.Clear();
        ClearSoftBrake();
        ClearHillDescent();
    }
}
