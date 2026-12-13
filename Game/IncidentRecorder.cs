using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Incident recorder (user 2026-12-09: "make it record or log when crashes or flips occur so you can see them").
/// A black box for the vehicle you sit in: the last ~5 s of driving kept in memory (server step, ~20 Hz, nothing
/// logged), and written to the log only when a FLIP, SPIN-OUT or CRASH is detected - one "INCIDENT:" line plus
/// the seconds that led up to it. Grep "INCIDENT" after a run.
/// </summary>
internal static partial class WheelControl
{
    private readonly record struct BoxFrame(long Ms, float Fwd, float Side, float Pitch, float Roll, float LatG, float YawDeg,
        float Steer, float Throttle, bool Brake, float SoftLevel, float HdCap, string Mode, bool Sherpa, float TipShare);

    private const int BoxFrames = 120;          // ~6 s at the ~20 Hz step
    private static readonly BoxFrame[] _box = new BoxFrame[BoxFrames];
    private static int _boxNext, _boxCount;
    private static string? _boxVehicle;
    private static long _incidentMs;            // last incident: one report per event
    private static bool _flipLatched;           // a flip is reported once until the vehicle is upright again

    /// <summary>Server step for the seated vehicle: record one frame, detect an incident.</summary>
    private static void RecordBlackBox(Vehicle v, Vector3 velocity, Vector3 forward, Vector3 left, Vector3 up, Vector3 angular,
        float pitch, float roll, float latG, float tipShare, long now)
    {
        if (_boxVehicle != v.Name)
        {
            _boxVehicle = v.Name;
            _boxCount = _boxNext = 0;
            _flipLatched = false;
        }
        float fwd = velocity.Dot(forward), side = velocity.Dot(left);
        float yawDeg = angular.Dot(up) * 180f / MathF.PI;
        float steer = _steerInput.TryGetValue(v.Name, out float st) ? st : 0f;
        float thr = _driveInput.TryGetValue(v.Name, out var di) ? di.Forward : 0f;
        bool brake = _gameBraking.TryGetValue(v.Name, out bool b) && b;
        float soft = _softLevel.TryGetValue(v.Name, out float sl) ? sl : 0f;
        float hd = _hdCap.TryGetValue(v.Name, out float hc) ? hc : 0f;
        var frame = new BoxFrame(now, fwd, side, pitch, roll, latG, yawDeg, steer, thr, brake, soft, hd,
            v.ModesOn ? ModeOf(v).ToString() : "stock", v.ModesOn && !SherpaOff, tipShare);

        // Detection against the frames already kept.
        string? what = null;
        float speed = velocity.Length();
        bool upsideDown = !float.IsNaN(roll) && Math.Abs(roll) > 100f;
        bool overTip = tipShare > 1.3f;
        bool flip = false;
        if ((upsideDown || overTip) && !_flipLatched)
        {
            what = upsideDown ? $"FLIP (upside down, roll {roll:F0} deg)" : $"FLIP / TIP (at {tipShare:P0} of a tip limit, roll {roll:F0}, pitch {pitch:F0} deg)";
            flip = true;
        }
        else if (_flipLatched && !upsideDown && tipShare < 0.6f)
            _flipLatched = false;
        if (what == null && speed > 5f)
        {
            float slipDeg = MathF.Atan2(Math.Abs(side), Math.Abs(fwd)) * 180f / MathF.PI;
            if (slipDeg > 35f && Math.Abs(yawDeg) > 40f)
                what = $"SPIN-OUT (sliding {slipDeg:F0} deg off heading, turning {Math.Abs(yawDeg):F0} deg/s at {speed:F1} m/s)";
        }
        if (what == null && _boxCount > 0)
        {
            // Crash: speed lost much faster than any brake can (> ~3 g over the last ~0.3 s).
            BoxFrame back = FrameAgo(6);
            float dt = (now - back.Ms) / 1000f;
            float was = MathF.Sqrt(back.Fwd * back.Fwd + back.Side * back.Side);
            if (dt > 0.1f && dt < 0.6f && was > 6f && (was - speed) / dt > 3f * 9.81f)
                what = $"CRASH (speed {was:F1} -> {speed:F1} m/s in {dt:F2} s, {(was - speed) / dt / 9.81f:F1} g)";
        }

        _box[_boxNext] = frame;
        _boxNext = (_boxNext + 1) % BoxFrames;
        _boxCount = Math.Min(_boxCount + 1, BoxFrames);

        // 12-09 run 4: a flip 5 s after a spin-out was swallowed by the cooldown (and then latched unreported).
        // A flip always reports (once until upright); spin-outs and crashes keep the 5 s cooldown.
        if (what != null && (flip || now - _incidentMs > 5000))
        {
            _incidentMs = now;
            if (flip)
                _flipLatched = true;
            CountIncident(v);   // capability: incidents per 10 km, by steering mode
            DumpBlackBox(v.Name, what, now);
        }
    }

    private static BoxFrame FrameAgo(int n)
    {
        n = Math.Min(n, _boxCount);
        return _box[((_boxNext - n) % BoxFrames + BoxFrames) % BoxFrames];
    }

    /// <summary>The INCIDENT line and the last ~5 s, oldest first, about every 0.25 s.</summary>
    private static void DumpBlackBox(string vehicle, string what, long now)
    {
        Log.Write($"INCIDENT: {what} - '{vehicle}'. Last seconds (t, fwd/side m/s, pitch/roll deg, side g, yaw deg/s, "
            + "steer, throttle, brake, soft/hill brake, hill cap, mode, Sherpa, tip share):");
        long lastMs = 0;   // was long.MinValue: f.Ms - MinValue overflowed, so every frame was skipped (12-09 run 4)
        for (int i = _boxCount; i >= 1; i--)
        {
            BoxFrame f = FrameAgo(i);
            if (now - f.Ms > 5000 || f.Ms - lastMs < 240)
                continue;
            lastMs = f.Ms;
            Log.Write($"INCIDENT   t-{(now - f.Ms) / 1000f:F2}s  {f.Fwd,6:F1}/{f.Side,5:F1}  {f.Pitch,4:F0}/{f.Roll,4:F0}  {f.LatG:F2}g  yaw {f.YawDeg,4:F0}  "
                + $"steer {f.Steer:P0} thr {f.Throttle,4:F1} {(f.Brake ? "BRAKE" : "-----")} {(f.SoftLevel > 0 ? f.SoftLevel.ToString("P0") : "-")} "
                + $"{(f.HdCap > 0 ? $"cap {f.HdCap:F1}" : "")} {f.Mode} {(f.Sherpa ? "ON" : "OFF")} tip {f.TipShare:P0}");
        }
    }
}
