using System.Collections.Concurrent;
using System.Text.Json;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Climb learning (user 2026-12-06: "it should not have directed me there, it was too steep to drive
/// up"). How steep a vehicle can CLIMB depends on grip and motor power, not on when it would flip, so
/// it is learned from driving: holding throttle on an up-slope while barely moving for a few seconds =
/// a stall, and that slope (minus a little) becomes the vehicle's climb limit; driving up something
/// steeper at speed raises it again. Kept per vehicle name in climb.json (log folder) across sessions.
/// Unknown vehicles start at ClimbDefaultDeg. Server thread.
/// </summary>
internal static partial class WheelControl
{
    private const float ClimbDefaultDeg = 22f, ClimbMinDeg = 6f, StallSpeed = 0.6f, StallSeconds = 2.5f, ClimbSpeed = 2f;

    private static readonly ConcurrentDictionary<string, (float Forward, long Ms)> _driveInput = new();
    private static Dictionary<string, float>? _climbLearned;
    private static float _climbFwdSpeed;   // velocity along the vehicle's nose, m/s (negative = rolling back)
    private static long _climbStallSinceMs, _climbLastMs, _climbSavedMs;
    private static string? _climbStallVehicle;

    private static string ClimbFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", "Drivetrain", "climb.json");

    private static Dictionary<string, float> ClimbTable()
    {
        if (_climbLearned != null)
            return _climbLearned;
        try
        {
            _climbLearned = File.Exists(ClimbFile)
                ? JsonSerializer.Deserialize<Dictionary<string, float>>(File.ReadAllText(ClimbFile)) ?? new()
                : new();
        }
        catch (Exception ex)
        {
            Log.Write($"Pathfinder: climb.json unreadable ({ex.Message}) - starting fresh.");
            _climbLearned = new();
        }
        return _climbLearned;
    }

    private static void SaveClimb()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ClimbFile)!);
            File.WriteAllText(ClimbFile, JsonSerializer.Serialize(_climbLearned, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            FirstFire("climb-save", $"Pathfinder: could not save climb.json: {ex.Message}");
        }
    }

    /// <summary>The steepest climb to plan for this vehicle (learned, else the default), never past its flip angle.</summary>
    private static float ClimbLimitOf(string vehicle, float noseUp)
    {
        // Calculated from the base vehicle when known; the learned value is only the fallback.
        float learned = _baseClimbDeg.TryGetValue(vehicle, out float calc) ? calc : ClimbTable().TryGetValue(vehicle, out float d) ? d : ClimbDefaultDeg;
        return Math.Min(learned, noseUp > 1f ? 0.9f * noseUp : learned);
    }

    /// <summary>Server step (~20 Hz) for the seated vehicle: watch for stalls and good climbs.</summary>
    private static void LearnClimb(string vehicle, Vector3 forward, Vector3 skyUp, float speed /* along the nose */, float noseUp, long now)
    {
        float pitch = MathF.Asin(Math.Clamp(forward.Dot(skyUp), -1f, 1f)) * 180f / MathF.PI;
        bool pushing = _driveInput.TryGetValue(vehicle, out var input) && now - input.Ms < 400 && input.Forward > 0.5f;
        if (speed > 3f && now - input.Ms < 400 && MathF.Abs(input.Forward) > 0.5f)   // proves the input sign once
            FirstFire("climb-input", $"Pathfinder: climb learning sees drive input {input.Forward:+0;-0} at {speed:F1} m/s along the nose (+ = W).");
        if (!pushing || pitch < 8f || _climbStallVehicle != vehicle || now - _climbLastMs > 500)
            _climbStallSinceMs = 0;
        _climbStallVehicle = vehicle;
        _climbLastMs = now;
        if (!pushing || pitch < 8f || !float.IsFinite(speed))
            return;
        Dictionary<string, float> table = ClimbTable();
        float limit = table.TryGetValue(vehicle, out float d) ? d : ClimbDefaultDeg;
        if (speed < StallSpeed)
        {
            if (_climbStallSinceMs == 0)
                _climbStallSinceMs = now;
            else if (now - _climbStallSinceMs > StallSeconds * 1000 && pitch - 3f < limit)
            {
                float learned = Math.Max(ClimbMinDeg, pitch - 3f);
                table[vehicle] = learned;
                SaveClimb();
                _climbStallSinceMs = 0;
                Log.Write($"Pathfinder: '{vehicle}' stalled climbing {pitch:F0} deg - climb limit now {learned:F0} deg.");
                // With a destination the long route is planned again with the new limit (it led up here).
                if (_target != null && !_routeHidden)
                    _farReplanReason = $"Recalculating...  Too Steep, Max Climb {learned:F0}°";
                else
                    Toast($"Pathfinder   Too Steep - Max Climb Now {learned:F0}°", 3);
            }
        }
        else
        {
            _climbStallSinceMs = 0;
            // Climbing well at speed on a slope steeper than the limit: the vehicle can do more.
            if (speed > ClimbSpeed && pitch > limit + 1f && pitch < 0.9f * noseUp)
            {
                table[vehicle] = MathF.Floor(pitch);
                if (now - _climbSavedMs > 5000)
                {
                    _climbSavedMs = now;
                    SaveClimb();
                }
                FirstFire("climb-up-" + vehicle + (int)pitch, $"Pathfinder: '{vehicle}' climbed {pitch:F0} deg at {speed:F1} m/s - climb limit raised.");
            }
        }
    }
}
