using HarmonyLib;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// The plugin's features and every game hook/member each one needs. SE2Core runs Declare() once
/// the engine is up, checks EVERYTHING exists before patching anything, then patches only the
/// features that are complete. A game update that removes something switches off just the feature
/// that needed it, with a log line naming what's gone, and scripts\compat-check.ps1 finds it
/// before anyone launches the new build.
///
/// Rules (they're what make this survive updates):
/// - Write targets as literals: typeof(T) or "Full.Type.Name", a "Method" string (use "New|Old"
///   for a renamed method), the patch via nameof.
/// - Patch methods take only the parameters they use. Harmony matches them BY NAME.
/// - Prefer a postfix; a prefix that returns bool can skip the game's code (and other plugins').
/// - Private members: f.NeedField / NeedMethod / NeedProperty (tolerant, checked up front).
///   Public API: plain C# is fine - a break there is a compile error in compat-check.
/// - Feature code outside hooks (ticks, UI): wrap in feature.Run(() => ...) so it stops cleanly
///   if the feature is off and can't crash the game.
/// </summary>
[FeatureDeclarations]
internal static class Hooks
{
    public static Feature Main = null!, Skid = null!, Seat = null!, AntiRoll = null!, Pathfinder = null!, PathGps = null!, AutoAwd = null!, PitchControl = null!, BrakeLights = null!, EdgeArrow = null!, SkidMotor = null!;

    private const string WheelType = "Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels.WheelCornerModuleComponent";

    /// <summary>
    /// The prefixes on UpdatePropulsionController read the private ThrottleControl struct through our
    /// ThrottleShim (same layout): only safe while the game's struct is still exactly one float.
    /// </summary>
    private static void NeedThrottleShim(Feature f)
    {
        Type? throttle = f.NeedType(WheelType + "+ThrottleControl");
        var throttleField = f.NeedField(throttle, "ThrottleNormalized");
        if (throttle != null && (System.Runtime.InteropServices.Marshal.SizeOf(throttle) != sizeof(float)
            || (throttleField != null && throttleField.FieldType != typeof(float))))
            throw new InvalidOperationException("ThrottleControl is no longer a single float");
    }

    /// <summary>The game's private struct must have exactly the shim's instance fields (names, types, order).</summary>
    private static void NeedShim(Feature f, string gameType, Type shim)
    {
        Type? t = f.NeedType(gameType);
        if (t == null)
            return;
        const System.Reflection.BindingFlags Inst = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        static string Shape(Type x) => string.Join(",", x.GetFields(Inst).OrderBy(fi => fi.MetadataToken).Select(fi => fi.FieldType.Name + " " + fi.Name));
        string game = Shape(t), ours = Shape(shim);
        f.Need($"{gameType} layout '{game}' = '{ours}'", () => game == ours);
    }

    public static void Declare()
    {
        // Stage 1: per-wheel settings, steering modes, Space brake - all in the game's per-wheel
        // control step (one postfix, no skipping of the game's code).
        const string Context = "Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels.WheelCornerModuleComponent+WheelContext";
        Main = Feature.Define("Wheel control (wheel settings, steering modes, Space brake)", f =>
        {
            f.Postfix(Context, "TranslateControlIntent", typeof(WheelControl), nameof(WheelControl.TranslatePostfix));
            WheelControl.RefOrientationProp = f.NeedProperty(Context, "ReferenceOrientation");
            WheelControl.PivotProp = f.NeedProperty(Context, "WheelsPivot");
        });
        // Skid steering needs the game's wheel-speed lock lifted while turning; without this
        // feature Skid mode still sets the sides' drive but the lock mostly holds the vehicle.
        Skid = Feature.Define("Skid steering (lift wheel speed lock while turning)", f =>
        {
            const string Wheel = "Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels.WheelCornerModuleComponent";
            f.Postfix(Wheel, "ComputeSlowestPeerThrottleSpin", typeof(WheelControl), nameof(WheelControl.SlowestPeerPostfix));
            // ...and the traction control (power cut on slip) bypassed with full motor torque.
            f.Postfix(Wheel, "CalculateBasePropulsionTorque", typeof(WheelControl), nameof(WheelControl.BaseTorquePostfix));
        }, Main);
        // Numpad5 while parked: know which vehicle you sit in without waiting for driving input.
        Seat = Feature.Define("Seat detection (Numpad5 works while parked)", f =>
        {
            const string Handler = "Keen.Game2.Client.GameSystems.PlayerControl.PlayerInput.InputHandlers.CockpitInputHandlerComponent";
            f.Postfix(Handler, "Activate", typeof(WheelControl), nameof(WheelControl.CockpitActivatePostfix));
            f.Postfix(Handler, "Deactivate", typeof(WheelControl), nameof(WheelControl.CockpitDeactivatePostfix));
            WheelControl.ObservedBlockField = f.NeedField(Handler, "_observedBlock");
        }, Main);
        // Automatic AWD: rear drive, front wheels join when the rear slips or the vehicle is stuck (Numpad6 locks).
        // The motor step runs every tick; a void prefix hands idle front wheels zero throttle (freewheel).
        AutoAwd = Feature.Define("Automatic AWD (rear drive, front joins on slip)", f =>
        {
            NeedThrottleShim(f);
            f.Prefix(WheelType, "UpdatePropulsionController", typeof(WheelControl), nameof(WheelControl.AwdPrefix));
        }, Main);
        // Stage 2: anti-roll - outside wheels stiffen with the cornering force (live value only).
        AntiRoll = Feature.Define("Anti-roll (outside wheels stiffen in corners)", f =>
        {
            f.Postfix("Keen.VRage.DCS.Scenes.Scene", "Tick", typeof(WheelControl), nameof(WheelControl.SceneTickPostfix));
            Type? control = f.NeedType("Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels.WheelCornerModuleComponent+SuspensionControl");
            WheelControl.SuspensionControlType = control;
            WheelControl.ControlStiffness = f.NeedField(control, "Stiffness");
            WheelControl.ControlDamping = f.NeedField(control, "Damping");
        }, Main);
        // Pitch control (user 2026-12-07, "the opposite end of nose dive"): wheelie control cuts the motors near
        // the nose-up / tail-up tip limit; braking is eased like ABS near the nose-dive limit. Reads the dial
        // data the anti-roll step makes and writes the wheel's private brake control in that same step.
        PitchControl = Feature.Define("Pitch control (wheelie power cut, brake dive easing)", f =>
        {
            NeedThrottleShim(f);
            f.Prefix(WheelType, "UpdatePropulsionController", typeof(WheelControl), nameof(WheelControl.PitchPrefix));
            Type? brake = f.NeedType(WheelType + "+BrakeControl");
            WheelControl.BrakeControlType = brake;
            WheelControl.BrakingField = f.NeedField(brake, "BrakingNormalized");
        }, AntiRoll);
        // Brake lights (user 2026-12-15): LCDs / lights in a [Brake] group, driven from the server step (BrakeLights.cs).
        BrakeLights = Feature.Define("Brake lights ([Brake] group turns red when braking)", f => { }, PitchControl);
        // Skid speed-turn motor override (user 12-13): during a regenerative Skid turn above 8 m/s each wheel's motor
        // aims at its side target with full rated strength, no top-speed fade (SkidMotor.cs). A void prefix that only
        // changes the motor step's inputs through layout shims - checked here field by field.
        SkidMotor = Feature.Define("Skid speed-turn motor override (rated strength in turns at speed)", f =>
        {
            NeedThrottleShim(f);
            NeedShim(f, WheelType + "+PropulsionControllerParameters", typeof(WheelControl.PcParamsShim));
            NeedShim(f, WheelType + "+PropulsionControllerRuntime", typeof(WheelControl.PcRuntimeShim));
            f.Prefix(WheelType, "UpdatePropulsionController", typeof(WheelControl), nameof(WheelControl.MotorOverridePrefix));
        }, Skid, PitchControl);
        // Pathfinder stage 1: route line on the ground ahead (surveyed in the anti-roll step,
        // drawn in the world by the client's 3D UI). Numpad9 on/off.
        Pathfinder = Feature.Define("Pathfinder (route line ahead)", f =>
        {
            f.Postfix("Keen.Game2.Client.GameSystems.UI3D.UI3DSessionComponent", "UpdateTransform", typeof(WheelControl), nameof(WheelControl.PathDrawPostfix));
        }, AntiRoll);
        // Pathfinder stage 4: pick one of your own GPS points on the map as the destination (asks Yes / No).
        PathGps = Feature.Define("Pathfinder GPS destination (pick on the map)", f =>
        {
            f.Postfix("Keen.Game2.Client.UI.MapScreen.GPSViewModel", "set_SelectedMarker", typeof(WheelControl), nameof(WheelControl.GpsSelectedPostfix));
            WheelControl.MarkersConfigField = f.NeedField("Keen.Game2.Client.UI.MapScreen.GPSViewModel", "_markersConfiguration");
        }, Pathfinder);
        // Edge arrow (user 2026-12-07): route off screen -> an arrow at the screen edge pointing to it. Drawn in
        // the Pathfinder's draw hook; needs the 3D UI's private player field to find the camera.
        EdgeArrow = Feature.Define("Pathfinder edge arrow (route off screen)", f =>
        {
            WheelControl.UI3DPlayersField = f.NeedField("Keen.Game2.Client.GameSystems.UI3D.UI3DSessionComponent", "_players");
        }, Pathfinder);
    }

    /// <summary>Engine thread, 1 Hz (called by the plugin's pump).</summary>
    public static void Tick() => Main.Run(WheelControl.Tick);
}
