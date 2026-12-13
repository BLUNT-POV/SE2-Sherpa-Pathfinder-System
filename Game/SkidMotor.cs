using System.Collections.Concurrent;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels;

namespace SE2Drivetrain.Game;

/// <summary>
/// Skid SPEED-TURN MOTOR OVERRIDE (user 12-13: "not a cheat unless it does something besides braking and allowing a
/// carve"). 09:36 run: after a hard-turn dump the held turn at ~20 m/s did 0-2 deg/s, inside = outside wheel speed. Game
/// code (4.1.1.84 UpdatePropulsionController): motor strength = base torque, ramped to rated only while a wheel is "stuck"
/// (the ramp drains while braking / slipping), and faded to 0 between 90-100 % of the wheel's top speed. So a steady-speed
/// turn has weak motors that cannot hold the two sides apart.
///
/// Only while ALL hold: Skid, a regenerative turn held (throttle turn or rolling-brake turn, not a pivot), above
/// OverrideFrom m/s and no brake written on the wheel (12:45 run: also during a slow-down, for its unbraked outside wheels). Then, through the game's own motor step (a
/// prefix that changes its inputs, the game still writes the motor):
/// - motor target = the wheel's side target exactly (SlowestPeerPostfix: centre -/+ difference; the game's margins off);
/// - strength = the wheel's own rated MaxTorque, both ways (game ramp filled; never above rated - the game clamps to it);
/// - no top-speed fade. The centre is never above the vehicle's speed, so it never adds speed.
/// Steering released (checked every tick) = stock at once, the motor ramp handed back as it was.
/// </summary>
internal static partial class WheelControl
{
    /// <summary>Same layout as the game's private PropulsionControllerParameters (checked in Hooks).</summary>
    public struct PcParamsShim
    {
        public float RampSeconds, VelocityDelta, DifferentialLockSlack, StuckErrorThreshold, SkidBleedHysteresis, SpeedLimit;
    }

    /// <summary>Same layout as the game's private PropulsionControllerRuntime (checked in Hooks).</summary>
    public struct PcRuntimeShim
    {
        public bool IsWarm;
        public float Integrator;
        public float PreviousSpinVelocity;
        public int PreviousThrottleSign;
    }

    private const float OverrideFrom = 8f;   // m/s
    /// <summary>Per vehicle NAME, server step: a regenerative Skid turn above OverrideFrom (override allowed).</summary>
    private static readonly ConcurrentDictionary<string, bool> _motorOverride = new();
    /// <summary>Per wheel: overridden this tick (read by SlowestPeerPostfix in the same call); its target (m/s) and force (N m).</summary>
    private static readonly ConcurrentDictionary<WheelCornerModuleComponent, bool> _overrideNow = new();
    private static readonly ConcurrentDictionary<WheelCornerModuleComponent, float> _overrideTarget = new(), _overrideForce = new();
    /// <summary>Per wheel: the game's motor ramp before the override, handed back when it ends.</summary>
    private static readonly ConcurrentDictionary<WheelCornerModuleComponent, float> _savedRamp = new();

    /// <summary>Server step (StepSkidTurn): allow / stop the override for this vehicle.</summary>
    private static void SetMotorOverride(string name, bool allowed)
    {
        if (allowed && Hooks.SkidMotor.On)
            _motorOverride.TryAdd(name, true);
        else
            _motorOverride.TryRemove(name, out _);
    }

    /// <summary>Per tick: is this wheel overridden right now?</summary>
    private static bool OverrideWheel(WheelCornerModuleComponent wheel)
    {
        if (_motorOverride.IsEmpty)
            return false;
        Vehicle? v = SkidTurningVehicle(wheel);
        // User 12-13 (12:45 run): no longer off during a slow-down - an unbraked outside wheel keeps driving the turn
        // (a braked wheel is still left to the game, below).
        if (v == null || !_motorOverride.ContainsKey(v.Name) || HeldSteer(v.Name) == 0)
            return false;
        if (_brakeWritten.TryGetValue(wheel, out float b) && b > 0f)
            return false;
        return _skidTrack.TryGetValue(wheel, out var me) && me.Side != 0 && me.Sign != 0 && wheel.WheelRadius > 0.01f;
    }

    /// <summary>
    /// Harmony prefix (void) on WheelCornerModuleComponent.UpdatePropulsionController - every tick, every wheel. Changes
    /// only the game's motor-step inputs for an overridden wheel; the game itself then writes the motor.
    /// </summary>
    public static void MotorOverridePrefix(WheelCornerModuleComponent __instance, ref ThrottleShim throttleControl,
        ref PcParamsShim ctrlParams, ref PcRuntimeShim ctrlRuntime)
    {
        if (!OverrideWheel(__instance) || throttleControl.ThrottleNormalized == 0f)
        {
            if (_overrideNow.TryRemove(__instance, out _))
            {   // turn released: stock again now, with the motor ramp the game had before
                if (_savedRamp.TryRemove(__instance, out float ramp))
                    ctrlRuntime.Integrator = Math.Clamp(ramp, 0f, ctrlParams.RampSeconds);
                _overrideTarget.TryRemove(__instance, out _);
                _overrideForce.TryRemove(__instance, out _);
            }
            return;
        }
        if (_overrideNow.TryAdd(__instance, true))
            _savedRamp[__instance] = ctrlRuntime.Integrator;
        // Ramp over full: the game's own +/- step and clamp leave it exactly full -> strength = rated MaxTorque.
        ctrlRuntime.Integrator = ctrlParams.RampSeconds + 1f;
        // Target = our side target exactly (the game adds VelocityDelta to the peer result).
        ctrlParams.VelocityDelta = 0f;
        ctrlParams.DifferentialLockSlack = 0f;
        // No fade near the wheel's top speed (the centre never exceeds the vehicle's speed, so nothing speeds up).
        ctrlParams.SpeedLimit = float.MaxValue;
        _overrideForce[__instance] = __instance.Definition.MaxTorque;
        FirstFire("skid-motor-override", $"Skid speed-turn motor override: first wheel overridden (rated {__instance.Definition.MaxTorque:F0} N m).");
    }

    /// <summary>SlowestPeerPostfix: is this wheel overridden in the current motor step.</summary>
    private static bool OverriddenNow(WheelCornerModuleComponent wheel) => _overrideNow.ContainsKey(wheel);

    /// <summary>For the turn log: mean side target (m/s) and force (N m) of the overridden wheels on one side.</summary>
    private static (float Target, float Force, int N) OverrideSide(List<(WheelCornerModuleComponent Wheel, Keen.VRage.Library.Mathematics.Vector3D Pos)> wheels, int side)
    {
        float t = 0f, f = 0f;
        int n = 0;
        foreach (var (wheel, _) in wheels)
        {
            if (!_skidTrack.TryGetValue(wheel, out var tr) || tr.Side != side
                || !_overrideTarget.TryGetValue(wheel, out float tw) || !_overrideForce.TryGetValue(wheel, out float fw))
                continue;
            t += tw; f += fw; n++;
        }
        return n > 0 ? (t / n, f / n, n) : (0f, 0f, 0);
    }

    /// <summary>Turn log part: override on/off, each side's motor target and force (actual wheel speeds are logged beside it).</summary>
    private static string OverrideLog(List<(WheelCornerModuleComponent Wheel, Keen.VRage.Library.Mathematics.Vector3D Pos)> wheels, int steer, string name)
    {
        if (!_motorOverride.ContainsKey(name))
            return "motor override off";
        var inside = OverrideSide(wheels, steer);
        var outside = OverrideSide(wheels, -steer);
        if (inside.N + outside.N == 0)
            return "motor override on, no wheel overridden (no throttle / brake on)";
        return $"motor override ON: targets inside {inside.Target:F1} / outside {outside.Target:F1} m/s, force {Math.Max(inside.Force, outside.Force):F0} N m (rated), "
            + $"wheels {inside.N}+{outside.N}";
    }

    private static void ClearMotorOverride()
    {
        _motorOverride.Clear(); _overrideNow.Clear(); _overrideTarget.Clear(); _overrideForce.Clear(); _savedRamp.Clear();
    }
}
