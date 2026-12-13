using System.Collections.Concurrent;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Skid turns, continuous (user 2026-12-13, key log 07:53: the control hook runs ONLY when a key changes, so every
/// speed / turn-rate decision made there froze at the press -> "pulse steering").
/// The control hook now only gives each wheel its job from the held keys (inside brake / outside drive / pivot /
/// rolling brake) and seeds the inside brake. HOW HARD is decided here, on the server step (~20 Hz), the whole time
/// the key is held: inside brake from speed and the live turn rate vs WheelRules.AllowedTurnRate (smoothed ~0.5 s),
/// rolling-brake turn outside drive from tilt / tip risk (applied per tick in PitchPrefix). The rolling brake stays
/// on while Skid has no throttle key held (no more keep-alive timers).
/// </summary>
internal static partial class WheelControl
{

    /// <summary>Per vehicle NAME, set by the control hook from the held keys: rolling brake on / throttle turn on.</summary>
    private static readonly ConcurrentDictionary<string, bool> _coastOn = new(), _throttleTurn = new(), _skidTurnLive = new();
    /// <summary>Per wheel: outside wheel of a rolling-brake turn (its drive is scaled live in PitchPrefix).</summary>
    private static readonly ConcurrentDictionary<WheelCornerModuleComponent, bool> _coastOuter = new();
    /// <summary>Per vehicle NAME, server step: throttle-turn inside brake level, rolling-brake turn outside drive share.</summary>
    private static readonly ConcurrentDictionary<string, float> _coastOuterScale = new();
    private static readonly ConcurrentDictionary<string, long> _skidTurnLogMs = new();

    /// <summary>Control hook: this vehicle's Skid job from the held keys (idempotent, no momentary gaps).</summary>
    private static void SetSkidJob(string name, bool coast, bool throttleTurn)
    {
        if (coast) _coastOn.TryAdd(name, true); else _coastOn.TryRemove(name, out _);
        if (throttleTurn) _throttleTurn.TryAdd(name, true); else _throttleTurn.TryRemove(name, out _);
    }

    private static bool SkidOn(Vehicle v) => v.ModesOn && ModeOf(v) == SteerMode.Skid;
    private static bool CoastOn(Vehicle v) => _coastOn.ContainsKey(v.Name) && SkidOn(v);
    private static int HeldSteer(string name) => _keys.TryGetValue(name, out KeyState? k) ? k.Steer : 0;

    /// <summary>Per wheel: inside brake level of a Skid turn (unused since the regenerative build; kept empty).</summary>
    private static readonly ConcurrentDictionary<WheelCornerModuleComponent, float> _innerWheelLevel = new();
    /// <summary>Per vehicle NAME: centre speed target of a rolling-brake turn (m/s), turn strength 0..1 (slope / tip).</summary>
    private static readonly ConcurrentDictionary<string, float> _skidCentre = new(), _skidTurnScale = new();
    private const float OverCapCut = 1.3f;      // turning faster than this x the cap: both sides go straight at once (safety)
    private const float CoastTurnSlow = 1.5f;   // m/s: rolling-brake turn centre target this much under the current speed

    /// <summary>Speed cap: centre speed for a Skid turn (rolling brake turn), else the given live speed.</summary>
    private static float SkidCentre(string name, float live) => _skidCentre.TryGetValue(name, out float c) ? c : live;
    private static float SkidTurnScale(string name) => _skidTurnScale.TryGetValue(name, out float t) ? t : 1f;

    /// <summary>
    /// Server step (from StepPitchControl): REGENERATIVE Skid turn (user go 12-13 after the 08:55 run; game code: the
    /// wheel motor is a velocity motor that pushes both ways, and a braking wheel's motor is off). Both sides drive; each
    /// side's speed target (SlowestPeerPostfix) = centre +/- turn rate x distance from the centre line x a learned gain
    /// (wheels slip), learned here all the time against WheelRules.AllowedTurnRate. Throttle: centre = vehicle speed.
    /// Rolling brake: centre falls CoastTurnSlow under the speed (held to the hill descent cap downhill).
    /// </summary>
    private static void StepSkidTurn(Vehicle v, List<(WheelCornerModuleComponent Wheel, Vector3D Pos)> wheels, float fwdSpeed, float dtS)
    {
        string n = v.Name;
        if (!SkidOn(v))
            SetSkidJob(n, false, false);
        bool coastTurn = CoastOn(v) && HeldSteer(n) != 0;
        bool throttleTurn = SkidOn(v) && _throttleTurn.ContainsKey(n);
        bool pivot = SkidOn(v) && v.SkidTurning && !coastTurn && !throttleTurn;   // stock pivot: still learns the gain
        if (!coastTurn && !throttleTurn && !pivot)
        {
            _skidTurnLive.TryRemove(n, out _);
            _skidCentre.TryRemove(n, out _);
            _skidTurnScale.TryRemove(n, out _);
            SetMotorOverride(n, false);
            EndDump(n, "turn ended");
            EndTurnHold(n);
            return;
        }
        (float yaw, float speed, _) = Motion(v);
        float allowed = Math.Max(1f, TurnCap(v, speed));
        float heldS = SteerHeldMs(n) / 1000f;
        bool dumping = StepDump(v, wheels, speed, heldS, coastTurn || throttleTurn);
        StepDumpSplit(n, dumping, yaw, allowed);   // turn while braking: outside wheels brake less (HardTurn.cs)
        float gain;
        lock (v)
        {
            // Turning slower than the cap raises the gain, faster lowers it, ~0.5 s. At speed the wheels need a much
            // bigger side difference than geometry says (08:55 run: 2 m/s gave 1-2 deg/s), so the top stays at 20.
            float gainMax = 40f - 20f * Math.Clamp((speed - 5f) / 10f, 0f, 1f);   // 40 up to 5 m/s, 20 from 15 m/s
            float err = Math.Clamp((allowed - yaw) / allowed, -1f, 1f);
            if (_skidTurnLive.TryAdd(n, true))
                v.CapGain = Math.Clamp(v.CapGain, 1f, gainMax);   // a new turn starts from the last learned gain
            else   // 14:45 run: frozen while braking, the turn stayed at 6-7 deg/s through the whole slow-down - now it learns throughout
                v.CapGain = Math.Clamp(v.CapGain * MathF.Exp(err * dtS * 2f), 0.3f, gainMax);
            v.CapGainAtMs = Environment.TickCount64;
            gain = v.CapGain;
        }
        // Skid speed-turn motor override (SkidMotor.cs, user 12-13): regenerative turn above OverrideFrom, not while dumping.
        // User 12-13 (12:45 run: hard turns went 0-5 deg/s for ~1.5 s while braking from 25-33 m/s - "I want to see it
        // turn, that is the indicator"): the motors keep turning it through every slow-down, hard turn or downhill.
        bool overrideOk = !pivot && speed > OverrideFrom;
        bool wasOverride = _motorOverride.ContainsKey(n);
        SetMotorOverride(n, overrideOk);
        if (wasOverride != _motorOverride.ContainsKey(n))
            Log.Write($"  skid motor override '{n}': {(wasOverride ? "OFF" : "ON")} at {speed:F1} m/s"
                + $"{(wasOverride ? (pivot ? " (pivot)" : dumping ? " (hard-turn braking)" : speed <= OverrideFrom ? $" (under {OverrideFrom:F0} m/s)" : "") : "")}.");
        if (pivot)
        {
            _skidCentre.TryRemove(n, out _);
            _skidTurnScale.TryRemove(n, out _);
            return;
        }
        bool overCap = yaw > OverCapCut * allowed;
        // Tap vs hold (user 12-13): a tap is a small course correction, the turn grows to full by HardTurnHoldS.
        // 12:32 run: at 30 m/s a tap turned 0-7 deg/s -> above TapFullFrom the turn is at full strength from the first frame.
        float ramp = speed > TapFullFrom ? 1f : Math.Clamp(TapScale + (1f - TapScale) * heldS / HardTurnHoldS, TapScale, 1f);
        string detail;
        if (coastTurn)
        {
            float centre = Math.Max(0f, Math.Abs(fwdSpeed) - CoastTurnSlow);
            // Downhill: never above the hill descent cap - except while the brakes are still slowing to it (12:45 run:
            // motors aimed every wheel at 2-5 m/s from 9-20 m/s, no side difference left to turn). The brakes do the
            // slowing then; the motors only open the side difference.
            if (_rollCap.TryGetValue(n, out float cap) && !dumping)
                centre = Math.Min(centre, cap);
            float turnScale = CoastTurnScale(n);                      // softer near a sideways tip, live
            _skidCentre[n] = centre;
            _skidTurnScale[n] = turnScale * ramp;
            detail = $"rolling brake turn, centre {centre:F1} m/s, strength {turnScale * ramp:P0}";
        }
        else
        {
            // Hard-turn slow-down: centre falls just under the speed so the motors help the brakes slow it while they
            // open the side difference (centre = full speed would drive against the brakes).
            if (dumping)
                _skidCentre[n] = Math.Max(0f, Math.Abs(fwdSpeed) - CoastTurnSlow);
            else
                _skidCentre.TryRemove(n, out _);
            _skidTurnScale[n] = ramp;
            detail = $"throttle turn, strength {ramp:P0}";
        }
        if (!float.IsNaN(TurnHold(n)))
            detail += $", speed held at {TurnHold(n):F1} m/s";
        if (dumping && _dumpRoom.TryGetValue(n, out float room))
            detail += $", inside floor {DumpInsideMin * room:P0}";
        long now = Environment.TickCount64;
        if (!_skidTurnLogMs.TryGetValue(n, out long at) || now - at > 1000)
        {
            _skidTurnLogMs[n] = now;
            int steer = HeldSteer(n);
            float sumIn = 0f, sumOut = 0f;
            int nIn = 0, nOut = 0;
            foreach (var (wheel, _) in wheels)
            {
                if (!_skidTrack.TryGetValue(wheel, out var tr) || tr.Side == 0)
                    continue;
                float rolling = Math.Abs(wheel.CurrentSpinSpeed) * wheel.WheelRadius;
                if (tr.Side == steer) { sumIn += rolling; nIn++; } else { sumOut += rolling; nOut++; }
            }
            float diff = (overCap ? 0f : allowed * MathF.PI / 180f) * gain * SkidTurnScale(n);   // per m off centre
            Log.Write($"  skid turn '{n}': steer {(steer > 0 ? "LEFT" : "RIGHT")}, {speed:F1} m/s, turning {yaw:F0}/{allowed:F0} deg/s"
                + $"{(overCap ? " OVER" : "")}{(dumping ? " HARD TURN BRAKING" : "")}, held {heldS:F1} s, gain {gain:F1} (side difference {diff:F1} m/s per m), {detail}, "
                + $"wheels inside {(nIn > 0 ? sumIn / nIn : 0f):F1} / outside {(nOut > 0 ? sumOut / nOut : 0f):F1} m/s, " + OverrideLog(wheels, steer, n));
        }
        FirstFire("skid-turn-live", $"Skid regenerative turn on '{n}': both sides driven, each to its own speed.");
    }


    /// <summary>Server step write: this inside wheel's turn brake, or NaN when it has none.</summary>
    private static float InnerTurnBrake(WheelCornerModuleComponent wheel) =>
        _innerWheelLevel.TryGetValue(wheel, out float l) ? l : float.NaN;


    /// <summary>PitchPrefix: extra throttle share for a rolling-brake turn's outside wheel (1 = as asked).</summary>
    private static float CoastOuterShare(WheelCornerModuleComponent wheel, Vehicle v) =>
        _coastOuter.TryGetValue(wheel, out bool o) && o && _coastOuterScale.TryGetValue(v.Name, out float cs) ? Math.Clamp(cs, 0f, 1f) : 1f;

    private static void ClearSkidTurn(string? name = null)
    {
        if (name != null)
        {
            SetSkidJob(name, false, false);
            SetMotorOverride(name, false);
            _keys.TryRemove(name, out _);   // no stale held keys after leaving the seat
            return;
        }
        _coastOn.Clear(); _throttleTurn.Clear(); _skidTurnLive.Clear(); _coastOuter.Clear();
        _innerWheelLevel.Clear(); _coastOuterScale.Clear(); _skidCentre.Clear(); _skidTurnScale.Clear(); ClearHardTurn(); ClearMotorOverride(); _skidTurnLogMs.Clear(); _keys.Clear();
    }
}
