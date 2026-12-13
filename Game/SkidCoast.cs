using System.Collections.Concurrent;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Skid mode braking (user 2026-12-12): tracks never roll free.
/// - Space = no brake in Skid (user 2026-12-12); the coast brake below does the braking.
/// - Throttle released = COAST brake: slows at CoastDecel (4 m/s2) on the flat, with the soft brake's dive easing,
///   slide release and load split. Downhill it holds the hill descent cap; uphill gravity does the slowing; at a
///   standstill it holds (no rolling back).
/// - Steering while coasting = tank turn: inside side braked at the coast level, outside side driven. Softer on
///   slopes (CoastTurnLeast at CoastTurnLeastAtDeg of tilt) and near a tip limit (eased from CAUTION, straight at DANGER)
///   so it can't grab and flip.
/// The hook marks the vehicle coasting and seeds the brake; the server step writes the level (PitchControl).
/// </summary>
internal static partial class WheelControl
{
    private const float CoastDecel = 4f;              // m/s2 on the flat (user 12-12: 2 felt long, "try 4 with easing")
    private const float CoastGain = 0.25f;            // brake level per second per m/s2 short of the target
    private const float CoastRampPerS = 1.5f;
    private const float CoastMoveMin = 0.5f;          // m/s: slower than this, steering = the stock pivot turn
    private const float CoastTurnDrive = 0.6f;        // outside side drive in a coast turn (flat)
    private const float CoastTurnLeastAtDeg = 20f, CoastTurnLeast = 0.4f;
    private static readonly ConcurrentDictionary<string, long> _coastAtMs = new(), _coastLogMs = new();
    private static readonly ConcurrentDictionary<string, float> _coastLevel = new(), _coastSpeed = new();
    // Crest: hill descent cap drops more than CrestDrop (m/s) in one step above CrestFromSpeed -> for CrestHoldS the brake
    // rises at most CrestRampPerS (0.5 = 30 -> 80 % in about a second; normal 1.5).
    private const float CrestFromSpeed = 10f, CrestDrop = 5f, CrestHoldS = 1.2f, CrestRampPerS = 0.5f;
    private static readonly ConcurrentDictionary<string, long> _crestUntil = new();
    private const float CoastStart = 0.3f;           // first level when coasting starts (12-12: started at 0, never built up)

    /// <summary>
    /// Control hook, Skid with no throttle: true = plain pivot turn, no rolling brake. User 12-13: pivots paused
    /// (the 100 % stopped-hold was kept 1 s into the pivot) and crept forward/back (pivot creep past 0.5 m/s switched
    /// the rolling brake back on mid-pivot). A pivot starts below CoastMoveMin, cancels the hold at once, and stays a
    /// pivot while steering up to PivotKeepSpeed; letting go of the steering ends it.
    /// </summary>
    private static bool SkidPivot(string name, float fwdSpeed, bool turning)
    {
        if (!turning)
        {
            _pivoting.TryRemove(name, out _);
            return false;
        }
        float limit = _pivoting.ContainsKey(name) ? PivotKeepSpeed : CoastMoveMin;
        if (Math.Abs(fwdSpeed) >= limit)
        {
            _pivoting.TryRemove(name, out _);
            return false;
        }
        if (_pivoting.TryAdd(name, true))
            Log.Write($"Skid pivot '{name}': at {Math.Abs(fwdSpeed):F1} m/s - hold brake released, rolling brake off until {PivotKeepSpeed:0} m/s or steering released.");
        _coastOn.TryRemove(name, out _);   // drop the stopped-hold now
        return true;
    }
    private static readonly ConcurrentDictionary<string, bool> _pivoting = new();
    /// <summary>Pivot caps apply only to a flagged pivot that is still slow (never at speed, whatever the flag says).</summary>
    private static bool IsPivoting(string name, float speed) => Math.Abs(speed) < PivotKeepSpeed && _pivoting.ContainsKey(name);
    /// <summary>Per vehicle NAME: 0..1 inside-brake need of a rolling brake turn (turn rate short of the cap).</summary>
    private static readonly ConcurrentDictionary<string, float> _coastTurnNeed = new();
    private const float PivotKeepSpeed = 3f;

    /// <summary>Per vehicle NAME: the downhill speed cap the rolling brake is holding to (for the on-screen line).</summary>
    private static readonly ConcurrentDictionary<string, float> _rollCap = new();

    /// <summary>Control hook: strength 0..1 of a coast turn - full on the flat, softer on slopes and near a tip limit.</summary>
    private static float CoastTurnScale(string name)
    {
        if (!_gauges.TryGetValue(name, out RollGauge? g))
            return 1f;
        // User 12-13 (12:45 run: "no turning options while descending"): nose-down pitch cut downhill turns to 15-22 %
        // (1-2 deg/s). Pitch tips the vehicle over its nose, which pitch control already handles - only sideways lean
        // (roll) and the roll threat soften the turn now.
        float tilt = float.IsNaN(g.Roll) ? 0f : Math.Abs(g.Roll);
        float s = 1f - (1f - CoastTurnLeast) * Math.Clamp(tilt / CoastTurnLeastAtDeg, 0f, 1f);
        float risk = Math.Max(g.LeftThreat, g.RightThreat);
        if (!float.IsNaN(risk))
        {
            if (risk >= DangerAt)
                return 0f;   // brake straight until it is safe
            if (risk > CautionAt)
                s *= 1f - (risk - CautionAt) / (DangerAt - CautionAt);
        }
        return s;
    }

    /// <summary>Server step: the coast brake level (0..1), or NaN when the vehicle isn't coasting.</summary>
    private static float CoastBrakeLevel(Vehicle v, RollGauge g, float fwdSpeed)
    {
        long now = Environment.TickCount64;
        bool dump = Dumping(v.Name);   // Skid hard turn (HardTurn.cs): same rules, stronger slow-down, throttle or not
        if (!CoastOn(v) && !dump)
        {   // 12-13 rebuild: the rolling brake is on exactly while the held keys say so (SkidTurn.cs) - no keep-alive timers.
            if (_coastLevel.TryGetValue(v.Name, out float endLevel))
                Log.Write($"Rolling brake '{v.Name}' ended: {Math.Abs(fwdSpeed):F1} m/s, brake was {endLevel:P0} (throttle, pivot, mode change or seat left).");
            _rollCap.TryRemove(v.Name, out _);
            _coastTurnNeed.TryRemove(v.Name, out _);
            _coastLevel.TryRemove(v.Name, out _);
            _coastAtMs.TryRemove(v.Name, out _);
            _coastSpeed.TryRemove(v.Name, out _);
            _crestUntil.TryRemove(v.Name, out _);
            return float.NaN;
        }
        float dt = _coastAtMs.TryGetValue(v.Name, out long at) ? Math.Clamp((now - at) / 1000f, 0f, 0.25f) : 0f;
        _coastAtMs[v.Name] = now;
        bool fresh = !_coastLevel.TryGetValue(v.Name, out float level);
        if (fresh)
            level = dump ? 0.6f * Math.Clamp(WheelRules.Settings.BrakeStrength, 0.1f, 1f) : CoastStart;   // hard turn: start firm
        float max = Math.Clamp(WheelRules.Settings.BrakeStrength, 0.1f, 1f);
        float speed = Math.Abs(fwdSpeed);
        bool back = fwdSpeed < 0f;
        float travel = back ? -1f : 1f;
        float pitch = float.IsNaN(g.Pitch) ? 0f : g.Pitch;
        float downhill = Math.Max(0f, -pitch * travel);
        // Hard turn (user 12-13 after the 14:45 run): brake softer while the turn is still building (outside share 0),
        // back to DumpDecel once it turns near its cap (share 1) - braking at 6.5 left no grip to turn with.
        float outer = _dumpOuter.TryGetValue(v.Name, out float od) ? Math.Clamp(od, 0f, 1f) : 1f;
        float decelWant = dump ? DumpTurnDecel + (DumpDecel - DumpTurnDecel) * outer : CoastDecel;
        float target = decelWant;
        string why = "flat";
        bool overCap = false;
        if (speed < 0.3f)
        {
            level = max;   // stopped: hold (no rolling back on a hill)
            why = "hold";
        }
        else
        {
            if (WheelRules.Settings.HillDescent && downhill >= WheelRules.Settings.HdGentleDeg)
            {   // downhill: slow to the hill descent cap, then hold it
                float steer = _steerInput.TryGetValue(v.Name, out float st) ? st : 0f;
                float cap = HdCapFor(downhill, steer, back);
                float risk = Math.Max(back ? g.NoseUpRisk : g.NoseDownRisk, Math.Max(g.LeftThreat, g.RightThreat));
                if (!float.IsNaN(risk) && risk > 0.3f)
                    cap = Math.Max(SoftSafeMin, cap * Math.Clamp(1.3f - risk, 0.4f, 1f));
                overCap = speed > cap + 0.3f;
                target = overCap ? decelWant : 0f;
                why = $"downhill {downhill:F0} deg, cap {cap:F1} m/s";
                // 16:45 crash: released at 14-19 m/s on 33-38 deg (cap ~3) and the brake started at 30 %. Far over the
                // cap at the start = start hard (dive easing in the server step still eases it off the nose).
                if (fresh && speed > cap + 3f)
                    level = Math.Max(level, 0.8f * max);
                // CREST (user go 12-13, 09:53 run: flat -> 33-45 deg drop at 21-28 m/s, cap fell to 2-4 m/s, brake 30 -> 80 %
                // in a third of a second, rear stepped out twice): a sudden cap drop at speed = the brake rises slowly for a while.
                float before = _rollCap.TryGetValue(v.Name, out float pc) ? pc : speed;
                if (!fresh && speed > CrestFromSpeed && before - cap > CrestDrop)
                {
                    if (!_crestUntil.ContainsKey(v.Name))
                    {   // No on-screen message (user 12-13 after the 15:27 run: "as long as it is working in hill brake it is fine") - log only.
                        Log.Write($"Rolling brake '{v.Name}': CREST - cap {Math.Min(before, speed):F1} -> {cap:F1} m/s at {speed:F1} m/s, brake rises slowly for {CrestHoldS:F1} s.");
                    }
                    _crestUntil[v.Name] = now + (long)(CrestHoldS * 1000f);
                }
                _rollCap[v.Name] = cap;   // on-screen ROLLING BRAKE line (user 12-12: an indicator it is working)
                if (overCap)
                    MarkSlopeHeld(v.Name);   // "Descents held" counts this slope too
            }
            else
                _rollCap.TryRemove(v.Name, out _);
            // Slowing measured from our own speed samples (+ = slowing); AccelFwd read the wrong way in the 12-12 log.
            float last = _coastSpeed.TryGetValue(v.Name, out float ls) ? ls : speed;
            float decel = dt > 0.001f ? (last - speed) / dt : target;
            float change = Math.Clamp(CoastGain * (target - decel), -CoastRampPerS, CoastRampPerS);
            if (overCap && decel < 0f)
                change = CoastRampPerS;   // downhill over the cap and still speeding up: full ramp
            if (_crestUntil.TryGetValue(v.Name, out long cu))
            {
                if (now < cu)
                    change = Math.Min(change, CrestRampPerS);   // just over a crest: rise slowly, let the wheels settle and grip
                else
                    _crestUntil.TryRemove(v.Name, out _);
            }
            level = Math.Clamp(level + change * dt, 0f, max);
        }
        _coastLevel[v.Name] = level;
        _coastSpeed[v.Name] = speed;
        if (fresh || !_coastLogMs.TryGetValue(v.Name, out long lg) || now - lg > 2000)
        {
            _coastLogMs[v.Name] = now;
            Log.Write($"Rolling brake '{v.Name}': {speed:F1} m/s {(back ? "back" : "fwd")}, {why}, brake {level:P0}{(dump ? $", hard-turn decel {decelWant:F1}" : "")}{(fresh ? " (start)" : "")}, step {dt * 1000f:F0} ms.");
        }
        return level;
    }
}
