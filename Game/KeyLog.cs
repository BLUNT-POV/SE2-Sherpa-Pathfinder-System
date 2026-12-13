using System.Collections.Concurrent;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Key log (user 2026-12-13: "add the key log and learn the full picture"). From the control hook: a line on every
/// change of throttle / steer / Space, and once a second while any is held, with speed and turn rate. A gap of more
/// than KeyGapMs between hook calls is logged too (it shows whether the game stops sending controls while a key is held).
/// </summary>
internal static partial class WheelControl
{
    private const long KeyGapMs = 150;
    private sealed class KeyState
    {
        public int Throttle, Steer;
        public bool Space;
        public long LastCallMs, LastLogMs;
        /// <summary>When the current steer press started (0 = no steer held), its speed then, and its direction.</summary>
        public long SteerSinceMs;
        public float SteerStartSpeed;
    }

    /// <summary>How long the current steer press has been held (ms), 0 when no steer key is held. Server step safe.</summary>
    private static long SteerHeldMs(string name) =>
        _keys.TryGetValue(name, out KeyState? k) && k.Steer != 0 && k.SteerSinceMs > 0 ? Environment.TickCount64 - k.SteerSinceMs : 0;
    private static readonly ConcurrentDictionary<string, KeyState> _keys = new();

    private static void KeyLog(Vehicle v, float forwardInput, float leftInput, float upInput)
    {
        long now = Environment.TickCount64;
        int throttle = forwardInput > 0.05f ? 1 : forwardInput < -0.05f ? -1 : 0;
        int steer = leftInput > 0.01f ? 1 : leftInput < -0.01f ? -1 : 0;   // +1 = left
        bool space = upInput > 0.5f;
        KeyState k = _keys.GetOrAdd(v.Name, _ => new KeyState());
        string? why = null, press = null;
        long gap;
        lock (k)
        {
            // Steer press timing (user 12-13: "detect my key presses" - hard turn = held 1 s or more; the log shows how
            // long each press lasted so the threshold can be set from real presses later).
            if (steer != k.Steer)
            {
                if (k.Steer != 0 && k.SteerSinceMs > 0)
                {
                    float heldS = (now - k.SteerSinceMs) / 1000f;
                    press = $"STEER PRESS '{v.Name}': {(k.Steer > 0 ? "LEFT" : "RIGHT")} held {heldS:F2} s from {k.SteerStartSpeed:F1} m/s -> "
                        + (heldS >= HardTurnHoldS ? "HARD TURN" : "normal");
                }
                k.SteerSinceMs = steer != 0 ? now : 0;
                if (steer != 0)
                    k.SteerStartSpeed = Math.Abs(Motion(v).forwardSpeed);
            }
            gap = k.LastCallMs == 0 ? 0 : now - k.LastCallMs;
            k.LastCallMs = now;
            if (throttle != k.Throttle || steer != k.Steer || space != k.Space)
                why = "change";
            else if (gap > KeyGapMs && (throttle != 0 || steer != 0 || space))
                why = $"gap {gap} ms";
            else if ((throttle != 0 || steer != 0 || space) && now - k.LastLogMs > 1000)
                why = "held";
            k.Throttle = throttle;
            k.Steer = steer;
            k.Space = space;
            if (why != null)
                k.LastLogMs = now;
        }
        if (press != null)
            Log.Write(press);
        if (why == null)
            return;
        (float yaw, float speed, float fwd) = Motion(v);
        string mode = v.ModesOn ? ModeOf(v).ToString() : "stock";
        Log.Write($"KEYS '{v.Name}' ({why}): throttle {(throttle > 0 ? "FWD" : throttle < 0 ? "BACK" : "-")}, "
            + $"steer {(steer > 0 ? "LEFT" : steer < 0 ? "RIGHT" : "-")}, Space {(space ? "ON" : "-")} | "
            + $"{mode}, {fwd:F1} m/s, turning {yaw:F0} deg/s");
    }
}
