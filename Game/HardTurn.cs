using System.Collections.Concurrent;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Skid HARD TURN (user 12-13): steering held HardTurnHoldS or longer above the vehicle's turn speed = the rolling brake
/// (all its rules: dive easing, slide release, load split, hill descent cap) slows it at DumpDecel to the turn speed,
/// throttle ignored, with the toast "HARD TURN DETECTED - REDUCING SPEED TO ## m/s"; then the brakes let go and the
/// regenerative turn carves at the limit. Turn speed per vehicle = the lower of: 70 % of the wheels' own top speed
/// (the game fades motor push to 0 at 90-100 % of it - 09:14 run: no turn at 26-40 m/s) and the speed at which the
/// allowed turn rate pulls half the sideways force that tips the vehicle (dial tip angles from its centre of gravity).
/// Rolling-brake turn going downhill faster than the hill descent cap + DumpRestartOver: same dump, any press length
/// (09:14 run: sped up 15 -> 24 m/s with the turn held).
/// </summary>
internal static partial class WheelControl
{
    private const float HardTurnHoldS = 0.5f;      // user 12-13 (12:32 run): "immediate turn followed by a harder turn after holding"
    private const float TapScale = 0.35f;          // turn strength of a short tap at low speed (grows to full by HardTurnHoldS)
    private const float TapFullFrom = 10f;         // m/s: from here a press turns at the full safe rate at once (no soft start)
    private const float DumpDecel = 6.5f;          // m/s2 (user 12-13: 6-7)
    private const float DumpStartOver = 1f;        // m/s over the turn speed before a dump starts
    private const float DumpRestartOver = 2f;      // m/s over the hill descent cap before a downhill turn brakes first
    private const float HoldRestartOver = 3f;      // m/s over the held speed before a held hard turn slows down again
    private const float MotorShare = 0.7f, RollShare = 0.5f;
    private static readonly ConcurrentDictionary<string, float> _gravityMs2 = new(), _dumpTo = new();
    private static readonly ConcurrentDictionary<WheelCornerModuleComponent, bool> _dumpWritten = new();

    private static bool Dumping(string name) => _dumpTo.ContainsKey(name);

    // Anti-lock (user 12-13 "hard turns are delayed"): locked wheels skid and cannot steer (12:32 run: every wheel at
    // 0 m/s while braking from 30 m/s, turning 0-9 deg/s). During a hard-turn slowdown or a rolling-brake turn each
    // wheel's brake eases while it rolls more than AbsSlip slower than the ground, and comes back once it grips.
    private const float AbsSlip = 0.2f, AbsCutPerS = 5f, AbsBackPerS = 2f, AbsLeast = 0.15f, AbsFromSpeed = 3f;
    // 14:45 run: easing the INSIDE wheels at 20 % slip closed the side gap that turns a skid vehicle (inside 23.6 /
    // outside 26.0 m/s at 25 m/s, 6-7 deg/s). The inside track must roll slower - it is eased only near a lock.
    private const float AbsSlipInside = 0.6f;
    private static readonly ConcurrentDictionary<WheelCornerModuleComponent, float> _wheelAbs = new();
    private static readonly ConcurrentDictionary<string, long> _absLogMs = new();

    /// <summary>Is this wheel on the inside of the held Skid turn?</summary>
    private static bool InsideWheel(WheelCornerModuleComponent wheel, string name) =>
        HeldSteer(name) != 0 && _skidTrack.TryGetValue(wheel, out var tr) && tr.Side == HeldSteer(name);

    /// <summary>Server step: brake share 0..1 for this wheel so it keeps rolling (1 = no easing).</summary>
    private static float AntiLock(WheelCornerModuleComponent wheel, string name, float fwdSpeed, float dtS, bool active)
    {
        float slipLimit = InsideWheel(wheel, name) ? AbsSlipInside : AbsSlip;
        float speed = Math.Abs(fwdSpeed);
        if (!active || speed < AbsFromSpeed)
        {
            _wheelAbs.TryRemove(wheel, out _);
            return 1f;
        }
        float rolling = Math.Abs(wheel.CurrentSpinSpeed) * wheel.WheelRadius;
        float slip = 1f - rolling / speed;
        float f = _wheelAbs.TryGetValue(wheel, out float s) ? s : 1f;
        f = slip > slipLimit ? Math.Max(AbsLeast, f - AbsCutPerS * dtS) : Math.Min(1f, f + AbsBackPerS * dtS);
        _wheelAbs[wheel] = f;
        long now = Environment.TickCount64;
        if (f < 0.7f && (!_absLogMs.TryGetValue(name, out long at) || now - at > 1000))
        {
            _absLogMs[name] = now;
            Log.Write($"Anti-lock '{name}': wheel rolling {rolling:F1} m/s at {speed:F1} m/s ({slip:P0} slip) - its brake eased to {f:P0} so it keeps steering.");
        }
        return f;
    }

    // Turn while braking (user 12-13): during a dump the OUTSIDE wheels brake less (down to 1 - DumpSplit of the level)
    // while the vehicle turns slower than its cap, so it starts turning at once and tightens as it slows.
    // 12:45 run: at 0.6 the outside still braked 40 % and the motors (off on any braked wheel) could not turn it - 0-5 deg/s
    // for ~1.5 s. Now the outside lets go fully while the turn is under half its cap, so its motors drive the turn.
    private const float DumpSplit = 1f;
    /// <summary>Per vehicle NAME: outside-wheel brake share during a dump (server step).</summary>
    private static readonly ConcurrentDictionary<string, float> _dumpOuter = new();
    /// <summary>Per vehicle NAME: after a hard turn's slowdown, speed held at this (m/s) while the same turn is held.</summary>
    private static readonly ConcurrentDictionary<string, float> _turnHold = new();

    /// <summary>Brake share for this wheel during a dump: outside wheels less while the turn is still building.</summary>
    private static float DumpSide(WheelCornerModuleComponent wheel, string name) =>
        _dumpOuter.TryGetValue(name, out float o) && _skidTrack.TryGetValue(wheel, out var tr) && tr.Side != 0
        && HeldSteer(name) != 0 && tr.Side != HeldSteer(name) ? o : 1f;

    /// <summary>Server step (StepSkidTurn): set the outside share from how far the turn rate is under its cap.</summary>
    private static void StepDumpSplit(string name, bool dumping, float yaw, float cap)
    {
        if (!dumping || HeldSteer(name) == 0)
        {
            _dumpOuter.TryRemove(name, out _);
            _dumpRoom.TryRemove(name, out _);
            return;
        }
        float room = Math.Clamp((cap - yaw) / Math.Max(1f, cap), 0f, 1f);   // 1 = not turning yet, 0 = at the cap
        _dumpOuter[name] = 1f - DumpSplit * Math.Clamp(room * 2f, 0f, 1f);
        _dumpRoom[name] = room;
    }

    // 15:09 run: with throttle held the wheels' speed lock already slowed it 4.5-7 m/s2, the rolling brake fell to 1-2 %,
    // inside = outside wheel speed and the turn stayed at 0-1 deg/s from 29 to 11 m/s. While the turn is under its cap
    // the INSIDE wheels brake at least DumpInsideMin x room (anti-lock still applies), so the side gap that turns it exists.
    private const float DumpInsideMin = 0.6f;
    private static readonly ConcurrentDictionary<string, float> _dumpRoom = new();

    /// <summary>Least brake for this wheel during a dump: the inside floor while the turn builds, else 0.</summary>
    private static float DumpInsideFloor(WheelCornerModuleComponent wheel, string name) =>
        _dumpRoom.TryGetValue(name, out float r) && InsideWheel(wheel, name) ? DumpInsideMin * r : 0f;

    /// <summary>Speed cap for the turn's centre while a hard turn is held after its slowdown (NaN = none).</summary>
    private static float TurnHold(string name) => _turnHold.TryGetValue(name, out float h) ? h : float.NaN;

    private static void EndTurnHold(string name)
    {
        if (_turnHold.TryRemove(name, out float h))
            Log.Write($"Skid hard turn '{name}': speed hold at {h:F1} m/s ended (steering released).");
    }

    private const float CarveShare = 0.6f;       // user 12-13 "carve harder": Skid turns may pull sideways up to this share of what tips the vehicle
    private const float HardCarveShare = 0.75f;  // hard turn only (user 12-13 after the 14:45 run: 10-13 deg/s at 25-30 m/s was too gentle)
    private const float DumpTurnDecel = 4.5f;    // m/s2: hard-turn slow-down while the turn is still building (grip left for turning)

    /// <summary>Sideways pull (m/s2) that tips this vehicle on flat ground (dial tip angles), or NaN without dial data.</summary>
    private static float TipAccel(string name)
    {
        if (!_gauges.TryGetValue(name, out RollGauge? g) || g.Limits is not { } lim
            || !_gravityMs2.TryGetValue(name, out float grav) || grav < 0.5f)
            return float.NaN;
        float tip = Math.Min(lim.Left, lim.Right);
        return tip > 1f && tip < 89f ? grav * MathF.Tan(tip * MathF.PI / 180f) : float.NaN;
    }

    /// <summary>
    /// Skid turn-rate cap (deg/s) for this vehicle at this speed (user 12-13: "we can carve more or harder"): the turn rate
    /// whose sideways pull is CarveShare of the vehicle's tip pull, softened live on a side slope / near a roll tip; never
    /// below the old flat cap (WheelRules.AllowedTurnRate), never above SkidMaxTurnRate.
    /// </summary>
    private static float TurnCap(Vehicle v, float speed)
    {
        float flat = WheelRules.AllowedTurnRate(speed);
        float a = TipAccel(v.Name);
        if (float.IsNaN(a) || speed < 1f)
            return flat;
        // User 12-13 (after the 14:45 run, "a bit harder"): a hard turn (slowing or held) may pull HardCarveShare.
        float share = _dumpTo.ContainsKey(v.Name) || _turnHold.ContainsKey(v.Name) ? HardCarveShare : CarveShare;
        float rate = share * a / speed * 180f / MathF.PI;
        if (_gauges.TryGetValue(v.Name, out RollGauge? g))
        {
            float risk = Math.Max(g.LeftThreat, g.RightThreat);
            if (!float.IsNaN(risk) && risk > 0.3f)
                rate *= Math.Clamp(1.3f - risk, 0.4f, 1f);
        }
        return Math.Max(flat, Math.Min(Math.Max(flat, WheelRules.Settings.SkidMaxTurnRate), rate));
    }

    /// <summary>Turn speed (m/s) for this vehicle: lower of the motor limit and the rollover limit.</summary>
    private static float TurnSpeed(Vehicle v, List<(WheelCornerModuleComponent Wheel, Vector3D Pos)> wheels, out string why)
    {
        float motor = float.MaxValue;
        foreach (var (wheel, _) in wheels)
        {
            var pc = wheel.Definition.PropulsionController;
            if (pc != null && wheel.WheelRadius > 0.01f && pc.PropulsionSpeedLimit > 0f)
                motor = Math.Min(motor, MotorShare * pc.PropulsionSpeedLimit * wheel.WheelRadius);
        }
        if (motor == float.MaxValue)
            motor = 18f;
        float roll = float.MaxValue;
        if (_gauges.TryGetValue(v.Name, out RollGauge? g) && g.Limits is { } lim
            && _gravityMs2.TryGetValue(v.Name, out float grav) && grav > 0.5f)
        {
            float tip = Math.Min(lim.Left, lim.Right);
            if (tip > 1f && tip < 89f)
            {
                float a = RollShare * grav * MathF.Tan(tip * MathF.PI / 180f);   // sideways pull allowed (m/s2)
                float vv = motor;
                for (int i = 0; i < 4; i++)
                    vv = a / Math.Max(0.01f, WheelRules.AllowedTurnRate(vv) * MathF.PI / 180f);
                roll = vv;
            }
        }
        // Skid speed-turn motor override (user 12-13): the motors hold full rated strength with no top-speed fade in the
        // turn, so the motor limit is dropped - only the rollover limit stays (it falls back to the motor limit without dial data).
        // User 12-13 ("if I trigger a hard turn I am likely trying to avoid something & need a sharper course correction"):
        // brake to the speed where this vehicle can turn HardTurnRateDeg within CarveShare of its tip limit.
        float tipA = TipAccel(v.Name);
        if (Hooks.SkidMotor.On && !float.IsNaN(tipA))
        {
            // User 12-13: "dump speed to execute a sharp turn within rollover tolerances... the turn is as sharp as I make it" -
            // the speed where the Skid turn's full rate (SkidMaxTurnRate) fits CarveShare of the tip pull.
            float rate = Math.Max(5f, WheelRules.Settings.SkidMaxTurnRate);
            float sharp = CarveShare * tipA / (rate * MathF.PI / 180f);
            why = $"sharpest safe turn: {rate:F0} deg/s at {CarveShare:P0} of tip pull (motor limit {motor:F0} dropped)";
            return Math.Max(3f, sharp);
        }
        why = roll < motor ?$"rollover limit (motor limit {motor:F0})" : $"motor limit (rollover limit {(roll == float.MaxValue ? "n/a" : roll.ToString("F0"))})";
        return Math.Max(3f, Math.Min(motor, roll));
    }

    /// <summary>Server step: start / hold / end the hard-turn speed dump. True while dumping.</summary>
    private static bool StepDump(Vehicle v, List<(WheelCornerModuleComponent Wheel, Vector3D Pos)> wheels, float speed, float heldS, bool turning)
    {
        string n = v.Name;
        if (!turning)
        {
            EndDump(n, "turn ended");
            EndTurnHold(n);
            return false;
        }
        float target = TurnSpeed(v, wheels, out string why);
        bool downhillOver = false;
        if (CoastOn(v) && _rollCap.TryGetValue(n, out float cap))
        {
            if (cap < target)
            {
                target = cap;
                why = "hill descent cap";
            }
            downhillOver = speed > cap + DumpRestartOver;
        }
        if (_dumpTo.ContainsKey(n))
        {
            if (speed <= target)
            {
                EndDump(n, $"at {speed:F1} m/s - turning now");
                if (_turnHold.TryAdd(n, target))
                    Log.Write($"Skid hard turn '{n}': speed held at {target:F1} m/s while the turn is held (throttle cannot push it back up).");
                return false;
            }
            _dumpTo[n] = target;
            return true;
        }
        bool hard = heldS >= HardTurnHoldS && speed > target + DumpStartOver;
        // 15:09 run: the held speed crept to 11.7 m/s and re-started the slow-down every ~0.5 s. While the speed hold is
        // on (it caps the turn's centre already) a new slow-down needs a real runaway.
        if (hard && _turnHold.TryGetValue(n, out float held) && speed <= held + HoldRestartOver)
            hard = false;
        if (!hard && !downhillOver)
            return false;
        _dumpTo[n] = target;
        Log.Write($"Skid {(hard ? "HARD TURN" : "downhill turn")} '{n}': {speed:F1} m/s, steer held {heldS:F1} s -> rolling brake to {target:F1} m/s ({why}), then turn.");
        if (hard)
            Toast("HARD TURN - SLOWING",Math.Clamp((speed - target) / DumpDecel + 0.5f, 1.5f, 6f));
        return true;
    }

    private static void EndDump(string name, string why)
    {
        if (_dumpTo.TryRemove(name, out float to))
            Log.Write($"Skid hard-turn braking '{name}' ended ({why}; target was {to:F1} m/s).");
    }

    private static void ClearHardTurn()
    {
        _dumpTo.Clear();_dumpWritten.Clear(); _gravityMs2.Clear(); _dumpOuter.Clear(); _dumpRoom.Clear(); _turnHold.Clear(); _wheelAbs.Clear(); _absLogMs.Clear();
    }
}
