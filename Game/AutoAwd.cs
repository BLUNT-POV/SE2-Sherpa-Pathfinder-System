using System.Collections.Concurrent;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels;
using Keen.VRage.Core.Input;
using Keen.VRage.Input;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Automatic AWD (user 2026-12-07: "Rear-drive <-> all wheels", "automation is the idea", no tagging).
/// [SPS] vehicles drive on the REAR wheels; the front wheels join by themselves when the rear slips
/// (wheel surface faster than the vehicle moves) or the vehicle is stuck (throttle held, barely moving),
/// and drop out again AwdHoldMs after the last trigger. Numpad6 = AUTO / LOCK (all wheels always).
///
/// How: TranslateControlIntent only runs when the controls CHANGE, so it can't switch wheels mid-throttle.
/// The game's motor step (private UpdatePropulsionController) runs every tick per wheel; a void prefix
/// hands a front wheel a ZERO throttle while it is not needed - the game's own early-out then switches
/// that wheel's motor off (freewheel). Braking is a separate path and is untouched. Only untagged wheels
/// are managed (Drive:On / Inv / Off tags keep their meaning). Skid mode always drives every wheel.
/// Middle axles (within AwdMiddleBandM of the centre) count as rear: a 6-wheeler is 6x4 in rear drive.
/// </summary>
internal static partial class WheelControl
{
    private static readonly DigitalInput AwdKey = PluginKeys.Get("awd", "Keyboard::Numpad6");
    private static bool _awdWasDown;

    /// <summary>
    /// Same layout as the game's private struct WheelCornerModuleComponent.ThrottleControl (one float,
    /// checked in Hooks). The prefix takes it BY REF so it can zero the throttle the motor step reads.
    /// Not object[] __args: that method has by-ref-like parameters (EntityData, Optional) that can't be
    /// boxed - Harmony's patch then failed with InvalidProgramException (in-game test 2026-12-07).
    /// </summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public struct ThrottleShim { public float ThrottleNormalized; }

    private static bool _awdRearLogged;
    /// <summary>Per vehicle NAME: speed + forward speed, read once per ~tick (not per rear wheel).</summary>
    private static readonly ConcurrentDictionary<string, (long Ms, float Speed, float Ground)> _awdMotion = new();

    private const long AwdHoldMs = 3000, AwdStuckMs = 1500;   // 1.5 s: a heavy vehicle starting off is not "stuck" (review)
    private const float AwdMiddleBandM = 0.75f, AwdSlipMinMs = 1.0f, AwdSlipShare = 0.15f, AwdStuckSpeed = 0.5f;

    /// <summary>Wheel position along the vehicle (m, + = front), from the control hook.</summary>
    private static readonly ConcurrentDictionary<WheelCornerModuleComponent, float> _wheelAlong = new();
    /// <summary>Per vehicle NAME: AWD locked by the driver.</summary>
    private static readonly ConcurrentDictionary<string, bool> _awdLocked = new();
    /// <summary>Per vehicle NAME: front wheels engaged until (ms), and since when it has been stuck.</summary>
    private static readonly ConcurrentDictionary<string, long> _awdUntil = new(), _awdStuckSince = new();
    private static readonly ConcurrentDictionary<string, string> _awdWhy = new();

    private static bool AwdLocked(string name) => _awdLocked.TryGetValue(name, out bool on) && on;
    private static bool AwdEngaged(string name) => _awdUntil.TryGetValue(name, out long until) && Environment.TickCount64 < until;

    private static void ClearAwd()
    {
        _wheelAlong.Clear();
        _awdLocked.Clear();
        _awdUntil.Clear();
        _awdStuckSince.Clear();
        _awdWhy.Clear();
        _awdMotion.Clear();
        _awdRearLogged = false;
    }

    /// <summary>Harmony prefix (void) on WheelCornerModuleComponent.UpdatePropulsionController - every tick, every wheel.</summary>
    public static void AwdPrefix(WheelCornerModuleComponent __instance, ref ThrottleShim throttleControl)
    {
        if (!_wheels.TryGetValue(__instance, out WheelInfo? info) || info.Grid == null
            || !_vehicles.TryGetValue(info.Grid, out Vehicle? v) || !v.ModesOn
            || info.Setup.Drive != Setting.Auto || !_wheelAlong.TryGetValue(__instance, out float along))
            return;
        if (ModeOf(v) == SteerMode.Skid || AwdLocked(v.Name))
            return;   // every wheel drives
        float mid = (v.MinAlong + v.MaxAlong) * 0.5f;
        if (v.MaxAlong - v.MinAlong < 1f)
            return;   // axles not known yet (first input)
        bool front = along > mid + AwdMiddleBandM;
        long now = Environment.TickCount64;
        if (!front)
        {
            WatchRearWheel(__instance, v, now);
            return;
        }
        if (AwdEngaged(v.Name))
            return;
        // Rear drive: this front wheel gets no throttle this tick -> the game turns its motor off (freewheel).
        if (throttleControl.ThrottleNormalized == 0f)
            return;
        throttleControl.ThrottleNormalized = 0f;
        if (!_awdRearLogged)
        {   // once, not FirstFire: this runs every tick per front wheel (no string or lock per tick)
            _awdRearLogged = true;
            Log.Write($"Automatic AWD: '{v.Name}' in rear drive (front wheels freewheel until needed).");
        }
    }

    /// <summary>Rear wheel: slipping or stuck engages the front wheels for AwdHoldMs.</summary>
    private static void WatchRearWheel(WheelCornerModuleComponent wheel, Vehicle v, long now)
    {
        if (!_driveInput.TryGetValue(v.Name, out var input) || Math.Abs(input.Forward) < 0.05f)
        {
            _awdStuckSince.TryRemove(v.Name, out _);
            return;   // no throttle: nothing to judge
        }
        if (!_awdMotion.TryGetValue(v.Name, out var m) || now - m.Ms > 15)
        {
            (_, float sp, float fwd) = Motion(v);
            m = (now, sp, Math.Abs(fwd));
            _awdMotion[v.Name] = m;
        }
        float speed = m.Speed;
        float surface = Math.Abs(wheel.CurrentSpinSpeed) * wheel.WheelRadius;   // rad/s x m, relative to the chassis
        float ground = m.Ground;
        bool slip = false, stuck = false;
        if (surface - ground > Math.Max(AwdSlipMinMs, AwdSlipShare * ground))
            slip = true;
        else if (speed < AwdStuckSpeed)
        {
            long since = _awdStuckSince.GetOrAdd(v.Name, now);
            stuck = now - since > AwdStuckMs;
        }
        else
            _awdStuckSince.TryRemove(v.Name, out _);
        if (!slip && !stuck)
            return;
        bool wasOn = AwdEngaged(v.Name);
        _awdUntil[v.Name] = now + AwdHoldMs;
        if (!wasOn)
        {   // the reason text is only built when the front actually joins (not every tick of a slip)
            string why = slip ? $"rear slip ({surface:F1} m/s wheel vs {ground:F1} m/s ground)" : "stuck (throttle held, not moving)";
            _awdWhy[v.Name] = why;
            CountAwdOn();   // metrics
            Log.Write($"Automatic AWD: '{v.Name}' front wheels engaged - {why}.");
        }
    }

    /// <summary>Numpad6: AUTO <-> LOCK for the vehicle you sit in (or last drove).</summary>
    private static void AwdKeyPressed()
    {
        Vehicle? seated = _seatedVehicle;
        Vehicle? driven = _lastDriven;
        Vehicle? v = seated != null && driven != null && driven.Name == seated.Name ? driven : seated ?? driven;
        string key = PluginKeys.Label("awd", "Keyboard::Numpad6");
        if (v == null || !v.ModesOn)
        {
            Log.Write(v == null ? $"{key}: no vehicle." : $"{key}: '{v.Name}' has no {WheelRules.Settings.ModesTag.Trim()} tag; AWD ignored.");
            return;
        }
        bool locked = _awdLocked.AddOrUpdate(v.Name, true, (_, old) => !old);
        Log.Write($"'{v.Name}': AWD {(locked ? "LOCKED (all wheels)" : "AUTO (rear drive, front joins when needed)")}.");
        Toast(locked ? "AWD LOCKED" : "AWD AUTO");
    }

    /// <summary>Lamp text + lit for the HUD (UI thread reads; all state is concurrent).</summary>
    private static (string Text, bool Lit) AwdLamp(Vehicle v)
    {
        if (ModeOf(v) == SteerMode.Skid)
            return ("AWD", true);
        if (AwdLocked(v.Name))
            return ("AWD LOCK", true);
        return AwdEngaged(v.Name) ? ("AWD", true) : ("AWD AUTO", false);
    }
}
