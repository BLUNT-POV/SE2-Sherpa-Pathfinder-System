using System.Globalization;
using System.Text.Json;
using SE2Core;

namespace SE2Drivetrain;

/// <summary>
/// Steering mode of a vehicle with modes switched on, cycled with Numpad5; it starts in Front.
/// Vehicles without modes steer by the wheels' own settings instead.
/// </summary>
internal enum SteerMode
{
    Front,      // front axle(s) steer; a 2nd front row steers less (turning point at the rear axle)
    Rear,       // rear axle(s) steer (forklift), mirror of Front
    AllWheel,   // each axle by its distance from the centre, rear opposite: tightest turns, any wheel count
    Crab,       // every wheel turns the same way: the vehicle slides sideways
    Skid,       // tank: wheels stay straight, left and right sides drive at different speeds
}

/// <summary>Auto = what the stock game does for this wheel.</summary>
internal enum Setting { Auto, Off, On, Inverted }

/// <summary>One wheel's own settings (for now read from tags in the wheel block's name).</summary>
internal readonly record struct WheelSetup(Setting Steering, float AnglePercent, Setting Drive, bool Brakes)
{
    public static readonly WheelSetup Stock = new(Setting.Auto, 100f, Setting.Auto, true);
    public bool IsStock => this == Stock;
}

/// <summary>Tuning, hot-reloaded from settings.json next to the plugin DLL.</summary>
internal sealed class WheelSettings
{
    /// <summary>Hold Space (the cockpit's "up" control) to brake, on vehicles that are set up.</summary>
    public bool SpaceBrake { get; set; } = true;
    /// <summary>How hard the Space brake bites, 0..1 of the wheel's full brake force.</summary>
    public float BrakeStrength { get; set; } = 1f;
    /// <summary>
    /// A wheel closer to the centre than this fraction of the farthest axle counts as a middle
    /// axle: it doesn't steer in the Front/Rear/AllWheel presets (it does in Crab).
    /// </summary>
    public float MiddleAxleFraction { get; set; } = 0.25f;
    /// <summary>Tag on any block of a vehicle (the cockpit is the natural place) that sets it up: steering
    /// modes, anti-roll, dial. The old tags [Sherpa] (before 2026-12-08) and [Modes] (before 2026-12-06) keep working.</summary>
    public string ModesTag { get; set; } = "[SPS]";
    /// <summary>
    /// Skid steering: how much steering speeds up one side and slows the other (0..1; 1 = full
    /// steer spins in place). Negative flips the direction if a build turns the wrong way.
    /// </summary>
    public float SkidStrength { get; set; } = 1f;
    /// <summary>
    /// Skid turns: motor torque as a fraction of the wheel's rated maximum (0..1). The game's
    /// traction control would otherwise cut power as soon as the wheels slip sideways.
    /// </summary>
    public float SkidPower { get; set; } = 1f;
    /// <summary>Skid turns: seconds for the extra power to build up (a tap nudges, a hold turns).</summary>
    public float SkidRampSeconds { get; set; } = 1.5f;   // was 1 (12-12: power came in too fast, turn-start jerk)
    /// <summary>Skid turns: the extra power eases off as the vehicle nears this turn rate (degrees/second).</summary>
    public float SkidMaxTurnRate { get; set; } = 30f;
    /// <summary>Skid turns: at this speed (m/s) and above the turn-rate cap is down to a third - turning at speed carves an arc.</summary>
    public float SkidFadeSpeed { get; set; } = 15f;
    /// <summary>Speed-sensitive All-wheel steering (m/s; share of full angle).</summary>
    /// <summary>Anti-roll added stiffness (0..1 scale): most at the tip limit / least in a hard turn.</summary>
    public float AntiRollBoostMax { get; set; } = 0.3f;
    public float AntiRollHardMin { get; set; } = 0.15f;
    /// <summary>
    /// Hill descent (user 2026-12-09: "limit the speed ... safe speed while descending hills", spin-outs and a
    /// flip at 18 m/s on a 60 deg slope). Downhill steeper than HdGentleDeg: speed held at HdCapGentle there,
    /// falling to HdCapSteep at HdSteepDeg and beyond; HdSteerLoss less with full steering. Sherpa ON only.
    /// </summary>
    public bool HillDescent { get; set; } = true;
    /// <summary>Pathfinder's white posts along hazard edges (user 2026-12-18: on / off, Num*).</summary>
    public bool GuardPosts { get; set; } = true;
    /// <summary>GPS stops on one Pathfinder route (user 2026-12-09: soft cap, readability not performance).</summary>
    public int MaxStops { get; set; } = 10;
    public float HdCapGentle { get; set; } = 12f;
    public float HdCapSteep { get; set; } = 5f;
    public float HdGentleDeg { get; set; } = 5f;
    public float HdSteepDeg { get; set; } = 25f;
    public float HdSteerLoss { get; set; } = 0.3f;
    public float AwsFadeFrom { get; set; } = 10f;
    public float AwsFadeTo { get; set; } = 20f;
    public float AwsInPhaseAt { get; set; } = 30f;
    public float AwsInPhase { get; set; } = 0.2f;
    public float AwsFrontLoss { get; set; } = 0.4f;
    /// <summary>Skid turns while driving: how hard the inner side brakes (0..1; 0 = it just coasts).</summary>
    public float SkidInnerBrake { get; set; } = 0.5f;
    /// <summary>
    /// Skid vehicles driving straight: acceleration as a PERCENT OF STOCK (100 = same as any other
    /// vehicle, 175 = 1.75x stock, max 400). Scales the game's own mass-based torque. 1 s soft start.
    /// </summary>
    public float SkidAcceleration { get; set; } = 175f;
    /// <summary>
    /// Skid vehicles driving straight (traction control): how much faster than the vehicle a wheel
    /// may roll before power is held back - SkidSlipSpeed m/s plus SkidSlipRatio x speed.
    /// </summary>
    /// <remarks>Off by default: in the sand-hill test (2026-12-05) holding the wheels near the
    /// vehicle's speed made it unable to climb even at full rated torque.</remarks>
    public bool SkidTractionControl { get; set; } = false;
    /// <summary>
    /// Anti-roll on set-up vehicles: outside wheels get stiffer while cornering. Strength 0..1 =
    /// how far from the wheel's own stiffness towards fully stiff at AntiRollFullG. Never changes
    /// the saved slider.
    /// </summary>
    public float AntiRollStrength { get; set; } = 1.0f;
    public float AntiRollStartG { get; set; } = 0.05f;
    public float AntiRollFullG { get; set; } = 0.4f;
    public float AntiRollMinSpeed { get; set; } = 3f;
    public float SkidSlipSpeed { get; set; } = 1.0f;
    public float SkidSlipRatio { get; set; } = 0.15f;
}

internal static class WheelRules
{
    public static WheelSettings Settings { get; private set; } = new();
    private static string? _path;
    private static DateTime _stamp;

    public static SteerMode Next(SteerMode m) => (SteerMode)(((int)m + 1) % Enum.GetValues<SteerMode>().Length);

    public static string Label(SteerMode m) => m switch
    {
        SteerMode.Front => "FRONT steering",
        SteerMode.Rear => "REAR steering",
        SteerMode.AllWheel => "ALL-WHEEL steering",
        SteerMode.Crab => "CRAB steering",
        _ => "SKID steering",
    };

    /// <summary>
    /// Skid (tank) steering: the drive this wheel should get, in the vehicle's frame (+ = forward).
    /// <paramref name="forward"/>: driver's forward input (-1..1); <paramref name="left"/>: steering
    /// input (+ = turn left); <paramref name="side"/>: +1 left-side wheel, -1 right-side, 0 centre.
    /// Turning left slows (or reverses) the left side and speeds up the right side; standing
    /// still it spins in place. SkidStrength &lt; 0 flips it if a build turns the wrong way.
    /// </summary>
    public static float SkidDrive(float forward, float left, int side) =>
        Math.Clamp(forward - Settings.SkidStrength * left * side, -1f, 1f);

    /// <summary>0..1 share of the extra skid-turn torque: soft start over SkidRampSeconds.</summary>
    public static float SkidPowerFactor(float secondsTurning)
    {
        float r = Settings.SkidRampSeconds;
        return r > 0.01f ? Math.Clamp(secondsTurning / r, 0f, 1f) : 1f;
    }

    /// <summary>
    /// Fastest a skid turn may rotate (deg/s) at this speed: SkidMaxTurnRate standing still, down
    /// to a third of it at SkidFadeSpeed and above, so a fast tank turns in a wider arc. Enforced
    /// as a wheel SPEED limit (the motors hold it smoothly), not by cutting power.
    /// </summary>
    /// <summary>How much faster than the vehicle (m/s) a wheel may roll before traction control holds it.</summary>
    public static float SlipAllowance(float speed) =>
        Math.Max(0.1f, Settings.SkidSlipSpeed) + Math.Max(0f, Settings.SkidSlipRatio) * Math.Abs(speed);

    /// <summary>
    /// Anti-roll: share (0..1) of the way from the wheel's own stiffness to fully stiff for the
    /// OUTSIDE wheels, from the measured cornering force (lateral g) - not from the steering, so it
    /// also works in Skid. Nothing below AntiRollMinSpeed (parked / crawling = stock: the parked tank
    /// rocked, user 2026-12-06); ramps in to full at twice that speed.
    /// </summary>
    public static float AntiRollShare(float lateralG, float speed)
    {
        float start = Math.Max(0f, Settings.AntiRollStartG);
        float full = Math.Max(start + 0.01f, Settings.AntiRollFullG);
        float byForce = Math.Clamp((lateralG - start) / (full - start), 0f, 1f);
        float min = Math.Max(0.1f, Settings.AntiRollMinSpeed);
        float bySpeed = Math.Clamp((speed - min) / min, 0f, 1f);
        return byForce * bySpeed * Math.Clamp(Settings.AntiRollStrength, 0f, 1f);
    }

    /// <summary>
    /// Adaptive Suspension V1.2 profile, as the user gave it: BASE (the wheel's own stiffness) = 100 %, then
    /// STAGE 1 = 130 %, STAGE 2 = 165 %, MAX = 200 % of BASE (the stronger profile the user pasted; the first was 120 / 147 / 173) for the outside wheel. share 0..1 ramps through the stages.
    /// </summary>
    public static float AntiRollStiffness(float saved, float share)
    {
        float s = Math.Clamp(share, 0f, 1f) * 3f;
        float f = s < 1f ? 1f + 0.30f * s : s < 2f ? 1.30f + 0.35f * (s - 1f) : 1.65f + 0.35f * (s - 2f);   // 100-130-165-200 (user 2026-12-08: "if too weak, try")
        // Soft suspensions (user 2026-12-09: 0.08 x 2 is still soft, lean read SAME): an added boost that
        // ramps with the turn, up to AntiRollBoostMax, and at least AntiRollHardMin in a hard turn (share >= 0.5).
        float sh = Math.Clamp(share, 0f, 1f);
        float add = Math.Max(sh * Settings.AntiRollBoostMax, sh >= 0.5f ? Settings.AntiRollHardMin : 0f);
        return Math.Clamp(Math.Max(saved * f, saved + add), 0f, 1f);
    }

    public static float AllowedTurnRate(float speed)
    {
        WheelSettings s = Settings;
        float allowed = Math.Max(0f, s.SkidMaxTurnRate);
        if (s.SkidFadeSpeed > 0.1f)
            allowed *= Math.Clamp(1f - speed / s.SkidFadeSpeed * (2f / 3f), 1f / 3f, 1f);
        return allowed;
    }

    /// <summary>
    /// Reads a wheel's settings from its name. Tags (case doesn't matter):
    /// [Steer:Off|On|Inv]  [Angle:50]  [Drive:Off|On|Inv]  [Brake:Off|On]. Missing = stock.
    /// </summary>
    public static WheelSetup SetupFromName(string name)
    {
        WheelSetup s = WheelSetup.Stock;
        string? v;
        if ((v = Tag(name, "Steer")) != null)
            s = s with { Steering = ParseSetting(v) };
        if ((v = Tag(name, "Angle")) != null && float.TryParse(v.TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out float pct))
            s = s with { AnglePercent = Math.Clamp(pct, 0f, 100f) };
        if ((v = Tag(name, "Drive")) != null)
            s = s with { Drive = ParseSetting(v) };
        if ((v = Tag(name, "Brake")) != null)
            s = s with { Brakes = ParseSetting(v) != Setting.Off };
        return s;
    }

    public static bool HasModesTag(string name) =>
        (!string.IsNullOrWhiteSpace(Settings.ModesTag) && name.Contains(Settings.ModesTag.Trim(), StringComparison.OrdinalIgnoreCase))
        || name.Contains("[Sherpa]", StringComparison.OrdinalIgnoreCase)
        || name.Contains("[Modes]", StringComparison.OrdinalIgnoreCase);

    private static Setting ParseSetting(string v)
    {
        v = v.Trim().ToLowerInvariant();
        if (v.StartsWith("inv")) return Setting.Inverted;
        if (v is "off" or "no" or "0") return Setting.Off;
        if (v is "on" or "yes" or "1") return Setting.On;
        return Setting.Auto;
    }

    /// <summary>Value of "[Key:value]" in the name, or null.</summary>
    private static string? Tag(string name, string key)
    {
        int i = name.IndexOf("[" + key + ":", StringComparison.OrdinalIgnoreCase);
        if (i < 0)
            return null;
        int start = i + key.Length + 2;
        int end = name.IndexOf(']', start);
        return end < 0 ? null : name[start..end];
    }

    /// <summary>
    /// How much of the driver's steering this wheel gets.
    /// <paramref name="gameSteer"/>: what the stock game gives it (front wheels steer, others 0);
    /// <paramref name="rawSteer"/>: the driver's input in this wheel's own frame (what a front wheel gets);
    /// <paramref name="along"/>: metres ahead (+) or behind (-) the wheels pivot;
    /// <paramref name="minAlong"/>/<paramref name="maxAlong"/>: rearmost / frontmost wheel seen on this vehicle.
    /// <paramref name="mode"/>: null = modes off, the wheel's own settings decide; otherwise the
    /// vehicle's mode decides (only [Steer:Off] and [Angle] still count).
    /// </summary>
    public static float Steer(SteerMode? mode, WheelSetup setup, float gameSteer, float rawSteer,
        float along, float minAlong, float maxAlong, float speed = 0f)
    {
        if (setup.Steering == Setting.Off)
            return 0f;                                  // fixed wheel: never steers, in any mode
        float steer = mode is SteerMode m
            ? rawSteer * AtSpeed(m, PresetFactor(m, along, Math.Min(minAlong, along), Math.Max(maxAlong, along)), speed)
            : setup.Steering switch
            {
                Setting.On => rawSteer,                 // turns with the driver (a rear wheel: crab-like)
                Setting.Inverted => -rawSteer,          // turns against the driver (a rear wheel: tight turns)
                _ => gameSteer,                         // Auto: the stock game's choice
            };
        return steer * setup.AnglePercent / 100f;
    }

    /// <summary>
    /// Every wheel points at one turning point, so nothing scrubs:
    /// Front: point level with the rearmost axle (a 2nd front row steers less, like a big truck).
    /// Rear: mirror of Front. All-wheel: point at the centre, rear opposite. Crab: all the same way.
    /// Wheels in the middle band (MiddleAxleFraction of the half-length) don't steer in Front/Rear.
    /// </summary>
    /// <summary>
    /// Speed-sensitive All-wheel (user 2026-12-09, spin-outs at 40 m/s): rear wheels steer opposite below
    /// AwsFadeFrom, fade to straight by AwsFadeTo, then steer slightly WITH the front (AwsInPhase of
    /// full) at AwsInPhaseAt and above, so the vehicle moves sideways instead of rotating. Front wheels
    /// lose up to AwsFrontLoss of their angle at high speed. Other modes untouched.
    /// </summary>
    private static float AtSpeed(SteerMode mode, float factor, float speed)
    {
        if (mode != SteerMode.AllWheel || speed <= Settings.AwsFadeFrom)
            return factor;
        float hi = Math.Max(Settings.AwsInPhaseAt, Settings.AwsFadeTo + 0.1f);
        if (factor < 0f)
        {   // rear axle: opposite -> straight -> a little in phase
            float fade = Math.Clamp((speed - Settings.AwsFadeFrom) / Math.Max(0.1f, Settings.AwsFadeTo - Settings.AwsFadeFrom), 0f, 1f);
            float inPhase = Math.Clamp((speed - Settings.AwsFadeTo) / (hi - Settings.AwsFadeTo), 0f, 1f);
            return factor * (1f - fade) + (-factor) * Settings.AwsInPhase * inPhase;
        }
        float loss = Math.Clamp((speed - Settings.AwsFadeFrom) / (hi - Settings.AwsFadeFrom), 0f, 1f) * Settings.AwsFrontLoss;
        return factor * (1f - loss);
    }

    private static float PresetFactor(SteerMode mode, float along, float min, float max)
    {
        float span = max - min;
        if (mode == SteerMode.Crab)
            return 1f;
        if (mode == SteerMode.Skid)
            return 0f;                                          // tank: wheels stay straight
        if (span < 1e-3f)
            return mode == SteerMode.Front ? 1f : 0f;
        float rel = (along - (min + max) / 2f) / (span / 2f);   // -1 rear .. +1 front
        float band = Math.Clamp(Settings.MiddleAxleFraction, 0f, 0.9f);
        return mode switch
        {
            SteerMode.Front => rel > band ? (along - min) / span : 0f,
            SteerMode.Rear => rel < -band ? -(max - along) / span : 0f,
            _ => Math.Clamp(rel, -1f, 1f),                      // AllWheel
        };
    }

    /// <summary>The wheel's throttle from the game's, by its Drive setting (not used while braking).</summary>
    public static float Drive(WheelSetup setup, float throttle) => setup.Drive switch
    {
        Setting.Off => 0f,
        Setting.Inverted => -throttle,
        _ => throttle,
    };

    /// <summary>White posts on / off, kept for the next start: only this one entry of settings.json is touched.</summary>
    public static void SaveGuardPosts(bool on)
    {
        Settings.GuardPosts = on;
        try
        {
            string path = Path.Combine(Path.GetDirectoryName(typeof(WheelRules).Assembly.Location) ?? ".", "settings.json");
            var all = (File.Exists(path) ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) as System.Text.Json.Nodes.JsonObject : null)
                ?? new System.Text.Json.Nodes.JsonObject();
            all[nameof(WheelSettings.GuardPosts)] = on;
            File.WriteAllText(path, all.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            Log.Write($"White posts {(on ? "on" : "off")}.");
        }
        catch (Exception ex)
        {
            Log.Write($"White posts {(on ? "on" : "off")}, not saved for the next start ({ex.Message}).");
        }
    }

    /// <summary>Call ~1 Hz: writes settings.json with defaults if missing, reloads it when edited.</summary>
    public static void ReloadSettingsIfChanged()
    {
        try
        {
            _path ??= Path.Combine(Path.GetDirectoryName(typeof(WheelRules).Assembly.Location) ?? ".", "settings.json");
            if (!File.Exists(_path))
            {
                File.WriteAllText(_path, JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true }));
                Log.Write($"Wrote default settings: {_path}");
            }
            DateTime stamp = File.GetLastWriteTimeUtc(_path);
            if (stamp == _stamp)
                return;
            _stamp = stamp;
            Settings = JsonSerializer.Deserialize<WheelSettings>(File.ReadAllText(_path)) ?? new WheelSettings();
            Log.Write($"Settings loaded: Space brake {(Settings.SpaceBrake ? "on" : "off")} at {Settings.BrakeStrength:0.##}, modes tag {Settings.ModesTag}.");
        }
        catch (Exception ex)
        {
            Log.Write($"Settings not loaded ({ex.Message}); keeping previous values.");
        }
    }
}
