using System.Collections.Concurrent;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels;
using Keen.VRage.Core.Input;
using Keen.VRage.Input;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Soft brake (user 2026-12-09, replaces the hard Space brake; Park stays the hard stop).
/// Hold Space: the vehicle is brought down to a SAFE SPEED for the slope and kept there, in whichever
/// direction it is actually moving (forward, reversing or rolling back). Only while Space is held -
/// never automatic braking. Tap = a light pulse.
/// - No grab: the brake level rises at most SoftRampPerS a second and eases off when slowing faster than SoftMaxDecelG.
/// - No dive: eased earlier than the normal brake-dive rule when the leading end dips (SoftEaseFrom); suspension
///   is stock (12-12). Flat: each wheel brakes by its load. Hill descent: trailing-axle bias (TrailSplit).
/// - Brake fade (12-12): releasing Space halves the level each second instead of resetting it (pulse = ride the brake).
/// The control hook seeds a tiny brake so the game is braking; the real level is written on the server step.
/// </summary>
internal static partial class WheelControl
{
    private const float SoftSafeFwd = 12f;        // m/s on the flat, forward
    private const float SoftSafeBack = 4f;        // m/s on the flat, backwards (you can't see behind)
    private const float SoftSafeMin = 1.5f;
    private const float SoftSlopeLoss = 0.35f;    // m/s less per degree of downhill (forward; backwards 0.1)
    private const float SoftGain = 0.4f;          // brake level per second per m/s over the safe speed (was 0.25; 12-09: "Space does nothing")
    private const float SoftRampPerS = 1.5f;      // fastest the level may rise (~0.7 s to full; was 0.8)
    private const float SoftMaxDecelG = 0.35f;   // was 0.18: ~15 s from 40 to 12 m/s, now ~8 s; dive easing still applies
    private const float SoftTapFloor = 0.1f;      // least brake while held: a tap is a light pulse
    private const float SoftEaseFrom = 0.4f, SoftLeastAt = 0.75f, SoftLeast = 0.1f;   // dive easing
    public const float SoftStiffShare = 0.5f;     // leading-end stiffening (anti-dive)
    public const float SoftSeed = 0.02f;
    public const float SoftSkidInside = 1.5f, SoftSkidOutside = 0.5f;   // brake steering in Skid mode (x soft level)
    /// <summary>Per wheel: brake-steering share for the soft brake (1 = even), set by the control hook.</summary>
    private static readonly ConcurrentDictionary<WheelCornerModuleComponent, float> _softSide = new();

    private const float FadeHalfS = 1f;           // brake fade: level halves every second while Space is up
    private const long FadeResetMs = 3000;        // Space up longer = next press starts fresh
    private static readonly ConcurrentDictionary<string, long> _softHeldMs = new(), _softAtMs = new(), _softLogMs = new(), _softUpMs = new();
    private static readonly ConcurrentDictionary<string, float> _softLevel = new();

    /// <summary>Control hook: Space is held on this vehicle.</summary>
    private static void SoftHeld(string name) => _softHeldMs[name] = Environment.TickCount64;

    // Every Space press is logged (user 12-12: a broken Space brake looked like an unused one, the old log noted only
    // the first use). A press = Space seen after more than 1 s without it.
    private static readonly ConcurrentDictionary<string, long> _spaceSeenMs = new();
    private static void SpaceLog(string name, string path)
    {
        long now = Environment.TickCount64;
        long last = _spaceSeenMs.TryGetValue(name, out long t) ? t : 0;
        _spaceSeenMs[name] = now;
        if (now - last > 1000)
            Log.Write($"Space pressed on '{name}': {path}.");
    }

    // User 12-12: Space "let go" after 0.2 s while held - the game passes the controls in gaps longer than the old
    // 0.2 s window. Now the real Space key (read with the Num keys) decides: held = braking, up = released.
    private static readonly DigitalInput SpaceKey = PluginKeys.Get("spaceBrake", "Keyboard::Space");
    private static volatile bool _spaceKeyDown;
    private static long _spaceKeyAtMs, _spacePressedMs;

    /// <summary>Space held: the real key while it's being read, for as long as it stays down, once this vehicle's
    /// control hook saw Space during this press (16:04 run: a 2 s limit cut the hold off - the game passes the
    /// controls only when they change, so a steady hold is seen once). Else the old rule (seen in the last 0.2 s).</summary>
    private static bool SoftBraking(string name)
    {
        if (!_softHeldMs.TryGetValue(name, out long t))
            return false;
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _spaceKeyAtMs) < 500)
            return _spaceKeyDown && t >= Interlocked.Read(ref _spacePressedMs) - 300;
        return now - t < 200;
    }

    /// <summary>
    /// Server step: this tick's soft-brake level (0..1) for the vehicle, or NaN when Space isn't held.
    /// fwdSpeed = m/s along the driver's forward (negative = moving backwards).
    /// </summary>
    private static float SoftBrakeLevel(Vehicle v, RollGauge g, float fwdSpeed, float diveScale)
    {
        long now = Environment.TickCount64;
        // Hill descent (HillDescent.cs) drives this same brake with its own cap when Space isn't held.
        bool hd = SoftBraking(v.Name) && _hdCap.ContainsKey(v.Name);   // Space held downhill: the hill descent cap
        float dt = _softAtMs.TryGetValue(v.Name, out long at) ? Math.Clamp((now - at) / 1000f, 0f, 0.25f) : 0f;
        if (!SoftBraking(v.Name))
        {
            // Brake fade (user 2026-12-12): Space up = the level HALVES every second instead of resetting, so pulsing
            // Space rides the brake (12-12 log: pulsing every ~0.4 s never got past 16 %). Gone after FadeResetMs.
            // The level is remembered only; no brake is applied while Space is up.
            if (_softLevel.TryGetValue(v.Name, out float held))
            {
                _softAtMs[v.Name] = now;
                if (!_softUpMs.TryGetValue(v.Name, out long up))
                {
                    _softUpMs[v.Name] = now;
                    Log.Write($"Soft brake '{v.Name}': released at {Math.Abs(fwdSpeed):F1} m/s, brake {held:P0} fading.");
                }
                else if (now - up > FadeResetMs)
                {
                    _softLevel.TryRemove(v.Name, out _);
                    _softAtMs.TryRemove(v.Name, out _);
                    _softUpMs.TryRemove(v.Name, out _);
                    return float.NaN;
                }
                _softLevel[v.Name] = held * MathF.Pow(0.5f, dt / FadeHalfS);
            }
            return float.NaN;
        }
        _softAtMs[v.Name] = now;
        if (_softUpMs.TryRemove(v.Name, out long upAt) && _softLevel.TryGetValue(v.Name, out float faded))
            Log.Write($"Soft brake '{v.Name}': pressed again after {(now - upAt) / 1000f:F1} s, brake picks up at {faded:P0}.");
        bool fresh = !_softLevel.TryGetValue(v.Name, out float level);
        float speed = Math.Abs(fwdSpeed);
        bool back = fwdSpeed < 0f;
        float travel = back ? -1f : 1f;

        // Safe speed: lower downhill (along the way it is moving) and when near a tip limit.
        float pitch = float.IsNaN(g.Pitch) ? 0f : g.Pitch;
        float downhill = Math.Max(0f, -pitch * travel);
        float safe = back ? SoftSafeBack - 0.1f * downhill : SoftSafeFwd - SoftSlopeLoss * downhill;
        float risk = Math.Max(back ? g.NoseUpRisk : g.NoseDownRisk, Math.Max(g.LeftThreat, g.RightThreat));
        if (!float.IsNaN(risk) && risk > 0.3f)
            safe *= Math.Clamp(1.3f - risk, 0.4f, 1f);
        safe = Math.Max(SoftSafeMin, safe);
        if (hd)
            safe = _hdCap.TryGetValue(v.Name, out float cap) ? cap : safe;
        string who = hd ? "Hill descent" : "Soft brake";

        // Level: rises with the overspeed (capped ramp), falls when under the safe speed or slowing too hard.
        float change = Math.Clamp(SoftGain * (speed - safe), -SoftRampPerS, SoftRampPerS);
        float decel = -v.AccelFwd * travel;   // + = slowing down
        if (decel > SoftMaxDecelG * 9.81f)
            change = Math.Min(change, -SoftRampPerS);
        level = Math.Clamp(level + change * dt, SoftTapFloor, Math.Clamp(WheelRules.Settings.BrakeStrength, SoftTapFloor, 1f));
        _softLevel[v.Name] = level;

        if (fresh)
            Log.Write($"{who} '{v.Name}': brake on at {speed:F1} m/s {(back ? "backwards" : "forward")}, safe {safe:F1} m/s (downhill {downhill:F0} deg).");
        else if (!_softLogMs.TryGetValue(v.Name, out long lg) || now - lg > 2000)
        {
            _softLogMs[v.Name] = now;
            Log.Write($"{who} '{v.Name}': {speed:F1} m/s {(back ? "back" : "fwd")} -> safe {safe:F1} (downhill {downhill:F0} deg, risk "
                + $"{(float.IsNaN(risk) ? "-" : risk.ToString("P0"))}), brake {level:P0}, dive ease {diveScale:P0}, slowing {decel / 9.81f:F2} g.");
        }
        return level;
    }

    // Slide release (ABS, user 2026-12-09): run 4 spun at 26 m/s, Space went to 100 % brake while sliding backwards
    // down 26 deg and speed still rose 14 -> 21 m/s before the flip - locked wheels sled. Sliding more than
    // AbsFromDeg off the heading eases the soft / hill-descent brake, off at AbsOffDeg, so the wheels roll and grip;
    // held AbsHoldMs after the slide is caught, then back over AbsReturnS.
    private const float AbsFromDeg = 20f, AbsOffDeg = 35f, AbsReturnS = 0.5f;
    private const long AbsHoldMs = 300;
    private const float YawCatchFreeDeg = 15f;     // deg/s with no steering held = a turn nobody asked for
    private const float YawCatchSpanDeg = 20f;     // that much over the line = brakes at their least
    private const float YawCatchLeast = 0.2f;      // never fully off (a steep hill must still be held back)
    private const float YawCatchFromSpeed = 5f;    // m/s
    private static readonly ConcurrentDictionary<string, float> _slipDeg = new(), _absScale = new();
    private static readonly ConcurrentDictionary<string, long> _absHoldUntil = new();

    /// <summary>Server step: brake share let through by the slide release (1 = all).</summary>
    private static float SlideRelease(Vehicle v, float fwdSpeed, long now, float dtS, float lockedShare)
    {
        string name = v.Name;
        float slip = _slipDeg.TryGetValue(name, out float s) ? s : 0f;
        float target = Math.Clamp(1f - (slip - AbsFromDeg) / (AbsOffDeg - AbsFromDeg), 0f, 1f);
        // EARLY YAW CATCH (user go 12-13, 09:53 run: 2 crest spin-outs went 0 -> 40 deg sideways in ~0.25 s, the slip rule
        // above never fired first). Braking and turning when the driver did not ask (no steer: over YawCatchFreeDeg; steering:
        // over OverCapCut x the allowed rate) = the start of a spin: brakes eased at once, down to YawCatchLeast.
        bool braking = SoftBraking(name) || _coastLevel.ContainsKey(name);
        float yawExcess = 0f;
        if (braking && Math.Abs(fwdSpeed) > YawCatchFromSpeed)
        {
            (float yaw, float spd, _) = Motion(v);
            float limit = HeldSteer(name) == 0 ? YawCatchFreeDeg : OverCapCut * Math.Max(YawCatchFreeDeg, TurnCap(v, spd));
            yawExcess = yaw - limit;
            if (yawExcess > 0f)
                target = Math.Min(target, Math.Clamp(1f - yawExcess / YawCatchSpanDeg, YawCatchLeast, 1f));
        }
        // Locked and sledding straight (run 4: backwards, small slide angle): braking hard yet SPEEDING UP, AND most
        // wheels nearly stopped turning. Run 5: without the lock check, brakes that were merely not strong enough on a
        // steep hill (wheels still rolling) were released too, and hill descent let speed climb 13 -> 27 m/s.
        float travel = fwdSpeed < 0f ? -1f : 1f;
        bool sledding = SoftBraking(name) && Math.Abs(fwdSpeed) > 3f && lockedShare >= 0.5f && _softLevel.TryGetValue(name, out float lvl) && lvl > 0.6f
            && v.AccelFwd * travel > 0.5f;
        if (sledding)
            target = Math.Min(target, 0.3f);
        float scale = _absScale.TryGetValue(name, out float sc) ? sc : 1f;
        float was = scale;
        if (target < scale)
        {
            scale = target;
            _absHoldUntil[name] = now + AbsHoldMs;
        }
        else if (now >= (_absHoldUntil.TryGetValue(name, out long h) ? h : 0))
            scale = Math.Min(target, scale + dtS / AbsReturnS);
        _absScale[name] = scale;
        if (braking && was >= 0.999f && scale < 0.999f)
        {
            CountSkidCaught();
            Log.Write($"Slide release '{name}': {(sledding ? "speeding up under hard brake (wheels locked)" : yawExcess > 0f ? $"YAW CATCH - turning {yawExcess:F0} deg/s more than asked (steer {(HeldSteer(name) == 0 ? "none" : "held")}, sliding {slip:F0} deg)" : $"sliding {slip:F0} deg off heading")} "
                + $"at {Math.Abs(fwdSpeed):F1} m/s - brakes eased to {scale:P0} so the wheels can grip.");
        }
        else if (braking && was < 0.999f && scale >= 0.999f)
            Log.Write($"Slide release '{name}': slide caught, brakes back.");
        return scale;
    }

    /// <summary>Dive easing for the soft brake: starts earlier and goes lower than the normal brake rule.</summary>
    private static float SoftDiveScale(float brakeShare) =>
        float.IsNaN(brakeShare) || brakeShare <= SoftEaseFrom ? 1f
            : Math.Clamp(1f - (brakeShare - SoftEaseFrom) / (SoftLeastAt - SoftEaseFrom) * (1f - SoftLeast), SoftLeast, 1f);

    /// <summary>Per-wheel share by load: a wheel pressed in further carries more weight and brakes harder.</summary>
    private static float SoftSplit(WheelCornerModuleComponent wheel, float meanComp)
    {
        float c = Compression(wheel);
        if (float.IsNaN(c) || float.IsNaN(meanComp) || meanComp < 0.05f)
            return 1f;
        return Math.Clamp(c / meanComp, 0.6f, 1.4f);
    }

    // Hill descent trailing-axle braking (user 2026-12-12): front braking downhill dives the nose and lifts the rear;
    // braking the TRAILING wheels (rear going forward, front rolling backwards) drags without dive. Guards against the
    // rear swinging out: an even split while steering, a trailing wheel that locks gives way, and the trailing brake
    // eases from a few degrees of sideways slide (the slide release still covers big slides).
    private const float TrailShare = 1.4f, LeadShare = 0.6f;   // per wheel, x soft level: ~70 / 30 with equal axles
    private const float TrailCentreM = 0.5f;                   // wheels this close to the centre brake evenly
    private const float TrailSlipFromDeg = 3f, TrailSlipOffDeg = 10f, TrailSlipLeast = 0.3f;
    private const float TrailLockedScale = 0.5f;
    private const float TrailFullBelowMs = 6f, TrailEvenFromMs = 12f;   // m/s: rear bias full below, even split above
    /// <summary>Per wheel: distance ahead of the vehicle's centre along its forward (m), set by the anti-roll step.</summary>
    private static readonly ConcurrentDictionary<WheelCornerModuleComponent, float> _wheelAhead = new();

    /// <summary>Hill descent: this wheel's brake share by axle (trailing more), steering, sideways slide and lock.</summary>
    private static float TrailSplit(Vehicle v, WheelCornerModuleComponent wheel, float fwdSpeed, bool locked)
    {
        if (!_wheelAhead.TryGetValue(wheel, out float along) || Math.Abs(along) < TrailCentreM)
            return 1f;
        float travel = fwdSpeed < 0f ? -1f : 1f;
        bool trailing = along * travel < 0f;
        float share = trailing ? TrailShare : LeadShare;
        float steer = _steerInput.TryGetValue(v.Name, out float st) ? Math.Clamp(st, 0f, 1f) : 0f;
        share = 1f + (share - 1f) * (1f - steer);   // steering: towards an even split
        // 12-13 06:46-06:47: hill descent at 14-16 m/s on 14-28 deg -> 3 spin-outs + a flip (rear locked, swapped ends).
        // Rear-heavy braking only at low speed; even split from TrailEvenFromMs up (dive easing still guards the nose).
        float bySpeed = Math.Clamp((TrailEvenFromMs - Math.Abs(fwdSpeed)) / (TrailEvenFromMs - TrailFullBelowMs), 0f, 1f);
        share = 1f + (share - 1f) * bySpeed;
        if (trailing)
        {
            float slip = _slipDeg.TryGetValue(v.Name, out float s) ? s : 0f;
            float ease = Math.Clamp((slip - TrailSlipFromDeg) / (TrailSlipOffDeg - TrailSlipFromDeg), 0f, 1f);
            share *= 1f - (1f - TrailSlipLeast) * ease;
            if (locked)
                share *= TrailLockedScale;
        }
        return share;
    }

    private static void ClearSoftBrake()
    {
        _wheelAhead.Clear();
        _softHeldMs.Clear();
        _softAtMs.Clear();
        _softLogMs.Clear();
        _softUpMs.Clear();
        _softLevel.Clear();
        _softSide.Clear();
        _slipDeg.Clear();
        _absScale.Clear();
        _absHoldUntil.Clear();
    }
}
