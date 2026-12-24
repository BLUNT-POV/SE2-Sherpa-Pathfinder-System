using System.Text.Json;
using Keen.VRage.Core.Input;
using Keen.VRage.Input;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// GPS stops and the saved route (user 2026-12-09).
/// - Stops: picking a GPS while a route runs offers GO THERE INSTEAD / ADD AS STOP / CANCEL. A stop is slotted
///   where it adds the least distance (on the way = before the destination, else after it as the next leg).
///   _target is always the stop being driven to; _nextStops the ones after it, in order. Soft cap MaxStops.
///   Picking a later stop's GPS again removes it; picking the current one stops the whole route.
/// - Saved route: the list is written to route.json whenever it changes and deleted when the route ends.
///   After a quit, sitting back in the same vehicle near where you left it resumes it automatically.
/// Only the goals are saved: the line is planned again on resume.
/// </summary>
internal static partial class WheelControl
{
    private static volatile PathTarget[] _nextStops = Array.Empty<PathTarget>();
    private sealed record RouteFrom(string Vehicle, Vector3D Pos);
    private static volatile RouteFrom? _routeFrom;   // the seated vehicle on the ground (server step)
    private static long _routeSavedMs;
    private static readonly HashSet<string> _resumeTried = new();
    private const double ResumeWithinM = 300;

    private static string RouteFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", "Drivetrain", "route.json");

    private sealed class SavedStop { public string Name { get; set; } = ""; public double X { get; set; } public double Y { get; set; } public double Z { get; set; } }
    private sealed class SavedRoute
    {
        public string Vehicle { get; set; } = "";
        public double X { get; set; }
        public double Y { get; set; }
        public double Z { get; set; }
        public List<SavedStop> Stops { get; set; } = new();
        public bool Waiting { get; set; }   // saved while waiting at a middle stop for the continue key
    }

    /// <summary>A brand-new route (no route yet, or GO THERE INSTEAD): any stops are dropped.</summary>
    private static void SetRoute(PathTarget target, string dist)
    {
        _nextStops = Array.Empty<PathTarget>();
        _farRoute = null;
        _farFailedMs = 0;
        ResetJourneyPhase();
        ForgetNoSafe();
        _routeHidden = false;   // a route just asked for is shown
        _target = target;
        Log.Write($"Pathfinder: destination '{target.Name}' ({dist}) at {target.Position}.");
        Toast($"Route Set   {target.Name}", 3);
        SaveRoute(force: true);
    }

    /// <summary>ADD AS STOP: slot it where it adds the least distance.</summary>
    private static void AddStop(PathTarget stop)
    {
        PathTarget? current = _target;
        if (current == null)
        {
            SetRoute(stop, "");
            return;
        }
        PathTarget[] rest = _nextStops;
        if (1 + rest.Length >= Math.Max(1, WheelRules.Settings.MaxStops))
        {
            Toast($"Route Full ({WheelRules.Settings.MaxStops} Stops) - Remove One First", 4);
            return;
        }
        // Sequence: vehicle -> current -> rest...; try every gap and the end.
        var seq = new List<Vector3D>();
        Vector3D from = _routeFrom?.Pos ?? current.Position;
        seq.Add(from);
        seq.Add(current.Position);
        seq.AddRange(rest.Select(s => s.Position));
        int bestGap = seq.Count;   // = append after the last
        double bestCost = (stop.Position - seq[^1]).Length();
        for (int i = 1; i < seq.Count; i++)
        {
            double cost = (stop.Position - seq[i - 1]).Length() + (seq[i] - stop.Position).Length() - (seq[i] - seq[i - 1]).Length();
            if (cost < bestCost - 1.0)
            {
                bestCost = cost;
                bestGap = i;
            }
        }
        // bestGap: insert before seq[bestGap]. seq[1] = current, seq[2..] = rest.
        var all = new List<PathTarget> { current };
        all.AddRange(rest);
        all.Insert(bestGap - 1, stop);
        string where = bestGap == seq.Count ? $"after {all[^2].Name}" : $"on the way, before {all[bestGap].Name}";
        ApplyRouteList(all);
        _routeHidden = false;   // a stop just asked for is shown
        Log.Write($"Pathfinder: stop '{stop.Name}' added ({where}, +{bestCost / 1000:F2} km); {all.Count} stops: {string.Join(" > ", all.Select(s => s.Name))}.");
        Toast($"Stop Added: {stop.Name} ({where})", 4);
    }

    private static void RemoveStop(int index)
    {
        PathTarget[] rest = _nextStops;
        if (index < 0 || index >= rest.Length)
            return;
        string name = rest[index].Name;
        _nextStops = rest.Where((_, i) => i != index).ToArray();
        Log.Write($"Pathfinder: stop '{name}' removed.");
        Toast($"Stop Removed: {name}", 3);
        SaveRoute(force: true);
    }

    /// <summary>Make all[0] the stop being driven to (re-planned if it changed) and the rest the next stops.</summary>
    private static void ApplyRouteList(List<PathTarget> all)
    {
        PathTarget? old = _target;
        _nextStops = all.Skip(1).ToArray();
        if (!ReferenceEquals(old, all[0]))
        {
            _farRoute = null;
            _farFailedMs = 0;
            _target = all[0];
        }
        SaveRoute(force: true);
    }

    private static void ClearRouteList(string why)
    {
        _target = null;
        _farRoute = null;
        _nextStops = Array.Empty<PathTarget>();
        ResetJourneyPhase();
        Log.Write($"Pathfinder: {why}.");
        Toast("Route Cleared", 3);
        SaveRoute(force: true);
    }

    /// <summary>Server step: reached the stop being driven to. True = handled (caller returns).</summary>
    private static bool ReachedStop(PathTarget reached)
    {
        PathTarget[] rest = _nextStops;
        _farRoute = null;
        _route = null;
        CountStopReached();   // metrics
        if (rest.Length == 0)
        {
            Log.Write($"Pathfinder: arrived at '{reached.Name}'.");
            Toast($"Arrived   {reached.Name}", 5);
            _target = null;
            ResetJourneyPhase();
            SaveRoute(force: true);
            return true;
        }
        // Middle stop (user 2026-12-12): the journey WAITS here - leave the vehicle, do the pickup / delivery - until the
        // continue key is pressed (in any Sherpa vehicle). _target stays this stop so the saved route keeps it.
        _waitingAt = reached;
        _waitToastMs = 0;
        _zoneTarget = null;
        Log.Write($"Pathfinder: stop '{reached.Name}' reached; waiting for the continue key ({rest.Length} stops to go).");
        SaveRoute(force: true);
        return true;
    }

    // ------------------------------------------------------------------ journey phases (user 2026-12-12)
    // travel (long route) -> arrival zone (fine route to the point) -> Arrived -> [middle stop: WAIT for the continue key]
    // -> departure (fine route to the zone edge) -> travel to the next stop. The journey belongs to the player: any
    // Sherpa vehicle resumes it; only closing the GPS (or the last arrival) ends it.
    private static readonly DigitalInput ContinueKey = PluginKeys.Get("routeContinue", "Keyboard::Numpad2");
    private static readonly DigitalInput SkipKey = PluginKeys.Get("routeSkip", "Keyboard::Numpad0");
    private static volatile PathTarget? _waitingAt;      // middle stop reached: waiting for the continue key
    private static volatile PathTarget? _departTarget;   // departure waypoint ~110 m from the stop, towards the next one
    private static volatile PathTarget? _departFrom;     // the stop being left
    private static volatile bool _continuePressed, _skipPressed;
    private static bool _contWasDown, _skipWasDown;
    private static long _waitToastMs;
    private static long _departStartMs;                  // when the departure began (a fine-route failure after it ends it)

    /// <summary>Distance along the ground (height difference ignored).</summary>
    private static float GroundDist(Vector3D a, Vector3D b, Vector3 skyUp)
    {
        Vector3 d = (Vector3)(a - b);
        d -= skyUp * d.Dot(skyUp);
        return d.Length();
    }

    private static void ResetJourneyPhase()
    {
        _waitingAt = null;
        _departTarget = null;
        _departFrom = null;
        _zoneTarget = null;
        _continuePressed = _skipPressed = false;
    }

    /// <summary>Input thread, every frame: edge-detect the continue / skip keys (acted on in the server step).</summary>
    private static void RouteKeysCheck(InputDeviceManager dm)
    {
        // Pathfinder OFF: the route keys do nothing (12-12 log: a Num0 press held while OFF skipped a stop on Pathfinder ON).
        bool c = dm.Keyboard?.GetDigitalState(ContinueKey) ?? false;
        if (c && !_contWasDown && _pathOn && !_routeHidden && _seatedVehicle != null && _target != null)
            _continuePressed = true;
        _contWasDown = c;
        bool s = dm.Keyboard?.GetDigitalState(SkipKey) ?? false;
        if (s && !_skipWasDown && _pathOn && !_routeHidden && _seatedVehicle != null && _target != null)
            _skipPressed = true;
        _skipWasDown = s;
    }

    /// <summary>Server step while waiting at a middle stop: the banner stays, the continue key starts the departure.</summary>
    private static void WaitStep(PathTarget stop, Vector3 skyUp, long now)
    {
        PathTarget[] rest = _nextStops;
        _skipPressed = false;
        if (rest.Length == 0)
        {   // the next stops were removed while waiting: this is the last one
            Log.Write($"Pathfinder: arrived at '{stop.Name}' (no stops left).");
            Toast($"Arrived   {stop.Name}", 5);
            _target = null;
            ResetJourneyPhase();
            SaveRoute(force: true);
            return;
        }
        if (_continuePressed)
        {
            _continuePressed = false;
            Vector3 dir = (Vector3)(rest[0].Position - stop.Position);
            dir -= skyUp * dir.Dot(skyUp);
            if (dir.LengthSquared() < 1f)
                dir = Vector3.Cross(skyUp, Vector3.Left);
            dir = Vector3.Normalize(dir);
            _departTarget = new PathTarget($"leaving {stop.Name}", stop.Position + (Vector3D)(dir * (float)(ZoneM + 10.0)));
            _departFrom = stop;
            _departStartMs = now;
            _waitingAt = null;
            _farRoute = null;
            _farFailedMs = 0;
            _zoneTarget = null;
            _target = _departTarget;
            Log.Write($"Pathfinder: continuing from '{stop.Name}' to '{rest[0].Name}' ({rest.Length} stops to go): fine route to the zone edge first.");
            Toast($"Continuing to {rest[0].Name}", 4);
            SaveRoute(force: true);
            return;
        }
        if (now - _waitToastMs > 2500)
        {   // a toast replaces the last one, so repeating it keeps the banner up
            _waitToastMs = now;
            Toast($"Arrived {stop.Name}  -  Press {PluginKeys.Label("routeContinue", "Keyboard::Numpad2")} to Continue to {rest[0].Name}", 4);
        }
    }

    /// <summary>The departure waypoint is reached (or the zone edge passed): on to the next stop.</summary>
    private static void FinishDeparture(string? why = null)
    {
        PathTarget[] r = _nextStops;
        if (why != null)
        {
            Log.Write($"Pathfinder: {why}.");
            Toast(r.Length > 0 ? $"Departure {(why.StartsWith("departure cancelled") ? "Cancelled" : "Ended Here")} - Long Route to {r[0].Name}" : "Departure Ended", 4);
        }
        _departTarget = null;
        _departFrom = null;
        _farRoute = null;
        _farFailedMs = 0;
        _zoneTarget = null;
        if (r.Length == 0)
        {
            _target = null;
            Log.Write("Pathfinder: left the zone but no stops are left - route ended.");
        }
        else
        {
            _target = r[0];
            _nextStops = r.Skip(1).ToArray();
            Log.Write($"Pathfinder: left the zone; travelling to '{r[0].Name}' ({_nextStops.Length} more after it).");
        }
        SaveRoute(force: true);
    }

    /// <summary>Skip key while travelling: drop the stop being driven to (the last one can only be ended by closing its GPS).</summary>
    private static void SkipCurrentStop(PathTarget current)
    {
        PathTarget[] r = _nextStops;
        if (r.Length == 0)
        {
            Toast("Last Stop - Close Its GPS to End the Journey", 4);
            return;
        }
        Log.Write($"Pathfinder: stop '{current.Name}' skipped; next '{r[0].Name}'.");
        Toast($"Stop Skipped: {current.Name} - Now {r[0].Name}", 4);
        _farRoute = null;
        _farFailedMs = 0;
        _zoneTarget = null;
        _target = r[0];
        _nextStops = r.Skip(1).ToArray();
        SaveRoute(force: true);
    }

    /// <summary>Server step (Pathfinder): where the vehicle is, the saved file kept fresh, a saved route resumed.</summary>
    private static void RouteKeeping(string vehicle, Vector3D ground, long now)
    {
        _routeFrom = new RouteFrom(vehicle, ground);
        if (_target != null)
        {
            if (now - _routeSavedMs > 30000)
                SaveRoute(force: false);
            return;
        }
        lock (_resumeTried)
            if (!_resumeTried.Add(vehicle))
                return;   // once per vehicle per world load
        try
        {
            if (!File.Exists(RouteFile))
                return;
            SavedRoute? saved = JsonSerializer.Deserialize<SavedRoute>(File.ReadAllText(RouteFile));
            if (saved == null || saved.Stops.Count == 0)
                return;
            // 2026-12-12: the journey belongs to the player, not the vehicle - any Sherpa vehicle resumes it, wherever it is.
            var all = saved.Stops.Select(s => new PathTarget(s.Name, new Vector3D(s.X, s.Y, s.Z))).ToList();
            _nextStops = all.Skip(1).ToArray();
            _farRoute = null;
            _farFailedMs = 0;
            ResetJourneyPhase();
            _target = all[0];
            if (saved.Waiting && all.Count > 1)
                _waitingAt = all[0];
            Log.Write($"Pathfinder: saved route resumed in '{vehicle}' (left by '{saved.Vehicle}'): {string.Join(" > ", all.Select(s => s.Name))}{(_waitingAt != null ? " (waiting at the first stop)" : "")}.");
            if (_waitingAt == null)
                Toast($"Resuming Route to {all[0].Name}{(all.Count > 1 ? $" (+{all.Count - 1} stops)" : "")}", 4);
        }
        catch (Exception e)
        {
            FirstFire("route-resume", $"Pathfinder: saved route not read ({e.GetType().Name}: {e.Message}).");
        }
    }

    /// <summary>Write the route list (or delete the file when there is none). force = on every change.</summary>
    private static void SaveRoute(bool force)
    {
        long now = Environment.TickCount64;
        if (!force && now - _routeSavedMs < 30000)
            return;
        _routeSavedMs = now;
        try
        {
            PathTarget? current = _target;
            if (current == null)
            {
                if (File.Exists(RouteFile))
                    File.Delete(RouteFile);
                return;
            }
            RouteFrom? at = _routeFrom;
            if (at == null)
                return;
            var saved = new SavedRoute { Vehicle = at.Vehicle, X = at.Pos.X, Y = at.Pos.Y, Z = at.Pos.Z, Waiting = _waitingAt != null };
            // The departure waypoint is not a stop: while leaving a zone only the stops after it are saved.
            IEnumerable<PathTarget> list = ReferenceEquals(current, _departTarget) ? _nextStops : new[] { current }.Concat(_nextStops);
            foreach (PathTarget t in list)
                saved.Stops.Add(new SavedStop { Name = t.Name, X = t.Position.X, Y = t.Position.Y, Z = t.Position.Z });
            if (saved.Stops.Count == 0)
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(RouteFile)!);
            File.WriteAllText(RouteFile, JsonSerializer.Serialize(saved, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e)
        {
            FirstFire("route-save", $"Pathfinder: route not saved ({e.GetType().Name}: {e.Message}).");
        }
    }

    /// <summary>World unloaded: forget what was tried (the file stays, for the next load).</summary>
    private static void ClearRouteKeeping()
    {
        lock (_resumeTried)
            _resumeTried.Clear();
        ResetJourneyPhase();
        _nextStops = Array.Empty<PathTarget>();
        _routeFrom = null;
        ForgetNoSafe();
        _routeHidden = false;   // every world load starts with the route shown
    }
}
