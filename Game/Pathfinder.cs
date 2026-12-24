using Keen.Game2.Client.GameSystems.UI3D;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.Utils;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Core.Input;
using Keen.VRage.Input;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Memory;
using Keen.VRage.Core.Game.GameSystems.Queries;
using Keen.VRage.Voxels.Components;
using Keen.VRage.Voxels.Components.Flora;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.VRage.Physics;
using Keen.VRage.Physics.Queries;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>Pathfinder route, published by the server step, drawn by the client (immutable).</summary>
internal sealed record PathRoute(Vector3D[] Points, bool[] Hard, long AtMs, PathMarker[] Markers, string Vehicle = "");

/// <summary>A hazard warning in the world: at the edge, facing the hazard (Toward), Hole or drop.</summary>
internal sealed record PathTarget(string Name, Vector3D Position);

internal readonly record struct PathMarker(Vector3D Pos, Vector3 Toward, Vector3 Up, bool Hole);

/// <summary>
/// Pathfinder stage 1 (user 2026-12-06): a ROUTE LINE on the ground ahead of the vehicle you sit in.
/// Server: rays straight down every 2 m over a strip ahead (real ground: holes, rocks, buildings),
/// spread over the server step (~2 ms per step), then PathRules finds the easiest drivable way within
/// this vehicle's limits. Client: the route is drawn in the world as a line, green = easy, yellow =
/// harder. Nothing drivable = no line. Advisory only: never brakes, steers or blocks. Numpad1 on/off.
/// </summary>
internal static partial class WheelControl
{
    private static readonly DigitalInput PathKey = PluginKeys.Get("pathfinder", "Keyboard::Numpad1");
    private static readonly DigitalInput PostsKey = PluginKeys.Get("guardPosts", "Keyboard::NumpadMultiply");
    private static bool _postsWasDown;
    private static volatile bool _pathOn = true;
    // Show Route (user 2026-12-23): Off = no line, pole or route messages; destination and stops are kept, hazards go on as without a route.
    private static volatile bool _routeHidden;
    private static readonly DigitalInput ShowRouteKey = PluginKeys.Get("showRoute", "Keyboard::NumpadDecimal");
    private static bool _showRouteWasDown;
    private static bool _pathWasDown;
    private static volatile PathRoute? _route;

    /// <summary>The GPS destination the player confirmed (stage 4); null = none, no route line.</summary>
    private static volatile PathTarget? _target;
    /// <summary>The long-route points the current near line (_route) was laid along.</summary>
    private static Vector3D[]? _routeFar;
    private static string? _lastStops;

    private const int PathCols = 31;            // 60 m wide strip
    private const double PathLeaveM = 50.0;     // further from the route than this = a new route (user: 15 -> 40 -> 50 m)
    private const double PathBudgetMs = 2.0;
    // Rays from 150 m above the vehicle's level, reaching 150 m below it: steep hills ahead do not start the
    // ray inside the ground, deep descents are still found (review 2026-12-06).
    private const float RayAbove = 150f, RayLength = 300f;

    private sealed class PathJob
    {
        public required string Vehicle;
        public required HashSet<Entity> Ship;
        public Vector3D Origin;                  // ground under the vehicle centre
        public Vector3 Fwd, Right, Up;           // level frame (Up = against gravity)
        public int Rows, Index, StartCol = PathCols / 2;
        public required float[] H;
        public required bool[] Blocked;          // a tree or boulder stands on the cell
        public bool Fresh;                       // a new route from the vehicle (not following the old one)
        public int Gen;
        public Vector3D VehiclePos;              // where the vehicle was, and where it faced (level)
        public Vector3 VehicleFwd;
        public Vector3D[]? Far;                  // the long route to the GPS destination (null = none)
        public float HalfWidth = 1.5f;           // half the vehicle's width (outer wheels + tyre), metres
        public bool Strayed;                     // ...because the driver left the old route (> PathLeaveM)
        public long StartedMs;
        public double BusyMs;
        public int Steps, Misses, Flora, FloraFarRow;
        // Gap fill (user 2026-12-14: a sinkhole got no bars - the rays found NOTHING past 34 m, pit or flat):
        // a missed ray is retried 2 km down, then read from the planet height map (finest level), so the normal
        // hazard checks see the whole strip. Missed = the normal ray found nothing (for the log).
        public bool[] Missed = System.Array.Empty<bool>();
        public VoxelPlanetComponent? Planet;
        public float Voxel = 1f;
        public double MapOffSum;
        public int MapOffN, FilledLong, FilledMap;
        public float NearestMiss = float.NaN;
    }

    private static PathJob? _pathJob;
    private static readonly List<(Vector3D Pos, long Ms)> _announced = new();

    /// <summary>World unload / leaving the seat: nothing old is surveyed or drawn.</summary>
    internal static void ClearPath() { _pathJob = null; _route = null; _pathLogMs = 0; _clearAnnounced = true; Interlocked.Increment(ref _pathGen); ClearMiniTrail(); ClearCircle(); _cautionVehicle = null; }
    private static volatile bool _clearAnnounced;
    private static int _pathGen;   // bumped on clear: a survey started before it is thrown away
    private static long _pathLogMs;
    private static int _noWayRuns;      // near surveys in a row with no drivable way
    private static long _aheadWarnMs;   // last "AHEAD: no drivable way" toast

    /// <summary>Server step for the seated vehicle (inside the anti-roll step, ~20 Hz).</summary>
    private static void PathStep(Vehicle v, CubeGridComponent grid, Scene scene, Vector3D hubCentre, float wheelRadius,
        Vector3 forward, Vector3 skyUp, float speed, VehicleLimits limits, List<(WheelCornerModuleComponent Wheel, Vector3D Pos)> wheels)
    {
        LearnClimb(v.Name, forward, skyUp, _climbFwdSpeed, limits.NoseUp, Environment.TickCount64);
        // Sherpa and Pathfinder are independent (user 2026-12-12): routing runs with Sherpa OFF too (stock driving).
        if (!_pathOn || _tagWasOn == false)   // OFF, or the seated vehicle unpowered (user 2026-12-12): no routing / resume
        {
            _pathJob = null;
            _route = null;
            return;
        }
        long now = Environment.TickCount64;
        {   // route minimap (MiniMap.cs): where the vehicle is and which way it faces, every step
            Vector3 mapFwd = forward - skyUp * forward.Dot(skyUp);
            if (mapFwd.LengthSquared() > 0.01f)
                MiniMapPose(v.Name, hubCentre - (Vector3D)(skyUp * wheelRadius), Vector3.Normalize(mapFwd), skyUp, now);
        }
        // 200 m hazard circle (HazardCircle.cs, user 2026-12-14): always, before any route / stop logic can return.
        CircleStep(v, grid, scene, hubCentre - (Vector3D)(skyUp * wheelRadius), forward, skyUp, wheelRadius, limits, wheels, now);
        CautionStep(v.Name, grid.HasActiveParkingBrake, speed, hubCentre - (Vector3D)(skyUp * wheelRadius), forward, skyUp, now);
        PathJob? job = _pathJob;
        // A survey from another vehicle, or left unfinished (stood up, sat again), starts over.
        if (job != null && (job.Vehicle != v.Name || now - job.StartedMs > 3000))
            job = null;
        if (job == null)
        {
            if (!(limits.NoseUp > 1f && limits.NoseDown > 1f && limits.Left > 1f && limits.Right > 1f))
            {
                FirstFire("path-limits", $"Pathfinder: no usable tip limits for '{v.Name}' yet, no route.");
                return;
            }
            // A new survey at most every 300 ms.
            if (_route is { } last && now - last.AtMs < 300)
                return;
            // The route is LAID ONCE and stays where it is (user 2026-12-06: "it should just lay down a path
            // to follow, not change with every direction change I make"). While you are on or near it, the
            // survey starts at the route point nearest the vehicle and looks along the ROUTE, not along the
            // vehicle; the old line is kept unless something now blocks it. A new route from the vehicle
            // only when you leave it (> PathLeaveM, user: 15 m was too tight), turn around, or there is none.
            Vector3 vfwd = forward - skyUp * forward.Dot(skyUp);
            if (vfwd.LengthSquared() < 0.01f)
                return;   // pointing straight up/down: no heading
            vfwd = Vector3.Normalize(vfwd);
            Vector3D ground = hubCentre - (Vector3D)(skyUp * wheelRadius);
            Vector3D origin = ground;
            Vector3 fwd = vfwd;
            bool fresh = true, strayed = false;
            RouteKeeping(v.Name, ground, now);   // GPS stops + saved route (GpsStops.cs): may resume a saved route
            PathTarget? target = _target;
            Vector3D[]? farPts = null;
            if (_routeHidden)
                target = null;   // the journey rests: hazard survey only
            else if (_waitingAt is { } waitStop)
            {   // middle stop reached: the journey waits (banner + continue key); only the hazard survey runs meanwhile
                WaitStep(waitStop, skyUp, now);
                target = null;
            }
            else if (target != null && _skipPressed)
            {
                _skipPressed = false;
                if (!ReferenceEquals(target, _departTarget))
                {
                    SkipCurrentStop(target);
                    return;
                }
                // Leaving a stop (user 2026-12-12): the skip key cancels the departure; the long route starts from here.
                FinishDeparture("departure cancelled (skip key)");
                return;
            }
            if (target != null)
            {
                // GPS destination (stages 3 + 4): arrived?
                Vector3 toTarget = (Vector3)(target.Position - ground);
                toTarget -= skyUp * toTarget.Dot(skyUp);
                float tDist = toTarget.Length();
                bool departing = ReferenceEquals(_departTarget, target);
                if (departing)
                {   // leaving the zone of the stop just done: done at the waypoint, or once ~ZoneM from that stop
                    Vector3 fromOld = (Vector3)(ground - _departFrom!.Position);
                    fromOld -= skyUp * fromOld.Dot(skyUp);
                    if (tDist < 30f || fromOld.Length() >= ZoneM - 10.0)
                    {
                        FinishDeparture();
                        return;
                    }
                    // Departure point unreachable (12-12: off a plateau edge): the fine route ends at the last reachable
                    // spot; reaching that spot ends the departure, and the long route takes over from there.
                    if (_farRoute is { Fine: true, ReachesTarget: false } dfr && ReferenceEquals(dfr.Target, target)
                        && dfr.Points.Length > 0 && GroundDist(dfr.Points[^1], ground, skyUp) < 20f)
                    {
                        FinishDeparture("departure point unreachable: ended at the last reachable spot");
                        return;
                    }
                    if (_farRoute == null && _farFailedMs >= _departStartMs)
                    {   // no fine route at all to the departure point: leave straight on the long route
                        FinishDeparture("no way to the departure point");
                        return;
                    }
                }
                else if (tDist < 30f)
                {
                    _zoneTarget = null;
                    ReachedStop(target);   // ARRIVED, or WAIT at a middle stop (GpsStops.cs)
                    return;
                }
                // Arrival zone (user 2026-12-12): within ZoneM of the point the long route gives way to a FINE route
                // (4 m cells) that threads round buildings; one toast on entry; no re-plan toasts inside.
                bool zone = departing || ReferenceEquals(_zoneTarget, target);
                if (!zone && tDist < ZoneM)
                {
                    zone = true;
                    _zoneTarget = target;
                    _farReplanReason = null;
                    Log.Write($"Pathfinder: in the arrival zone of '{target.Name}' ({tDist:F0} m): fine route to the point.");
                    Toast("Arrived - Continue to the Location", 6);
                }
                else if (zone && !departing && tDist > ZoneM + 60f)
                {
                    zone = false;
                    _zoneTarget = null;   // drove away from the zone: the long route again
                }
                // The long route: being planned, missing, left behind (> PathLeaveM) or running out.
                if (StepFarPlan(limits, now))
                    return;
                FarRoute? fr = _farRoute;
                if (fr == null || fr.Vehicle != v.Name || !ReferenceEquals(fr.Target, target))
                {
                    if (now - _farFailedMs > 10000 && MayPlan(v.Name, target, ground))
                    {
                        if (StartFarPlan(v.Name, target, ground, skyUp, false, now, announce: !zone && _noSafeFor != target.Name, fine: zone && !ReferenceEquals(_fineFailedFor, target)))
                            return;   // "Plotting Route to ..., Please Stand By" (FarPlan.cs)
                        _farFailedMs = now;   // no planet here (space, station): hazard survey only, retry in 10 s
                        FirstFire("path-noplanet", "Pathfinder: no planet for the long route here - hazards only.");
                    }
                    target = null;   // meanwhile: the survey without a destination (hazards keep working)
                }
                else if (zone != fr.Fine && now - _farFailedMs > 4000)
                {   // entering (or leaving) the zone: swap the long route for the fine one (or back); the old one guides meanwhile
                    if (StartFarPlan(v.Name, target, ground, skyUp, false, now, fine: zone))
                        return;
                    _farFailedMs = now;
                }
                if (target != null && fr != null)
                {
                double fd = NearestPoint(fr.Points, ground, out int fi);
                if (fd > PathLeaveM * PathLeaveM)
                {
                    StartFarPlan(v.Name, target, ground, skyUp, true, now, fine: zone && !ReferenceEquals(_fineFailedFor, target));
                    return;
                }
                if (_farReplanReason is { } why)
                {   // a hazard found on the long route ahead: plan it again around the known hazards
                    _farReplanReason = null;
                    if (!zone && ReplanAllowed(why, target, tDist) && StartFarPlan(v.Name, target, ground, skyUp, false, now))
                    {
                        Log.Write($"Pathfinder: {why} ({_knownHazards.Count} hazard points known).");
                        Toast(why, 4);
                        return;
                    }
                }
                if (fr.Capped && !zone && fr.Points.Length - fi < 50 && now - fr.AtMs > 20000)
                {   // partial long route running out: plan the next stretch from here (not more than every 20 s:
                    // a stretch that stopped short may stop short again until the ground ahead is known)
                    StartFarPlan(v.Name, target, ground, skyUp, false, now);
                    return;
                }
                farPts = fr.Points;
                // The route is LAID ONCE and stays where it is (user 2026-12-06: "it should just lay down a
                // path to follow, not change with every direction change I make"): the survey starts at the
                // point of the line nearest the vehicle and looks along the LINE, not along the vehicle. The
                // line = the near route while you are on it, else the long route.
                // The long route itself is the guide (it never moves until re-planned), so the near line
                // can not drift away from it survey after survey (4th test: "second guessing itself").
                Vector3D[] guide = farPts;
                NearestPoint(guide, ground, out int ni);
                int far = Math.Min(ni + (guide == farPts ? 2 : 5), guide.Length - 1);
                int from = Math.Max(0, far - (guide == farPts ? 2 : 5));
                Vector3 along = (Vector3)(guide[far] - guide[from]);
                along -= skyUp * along.Dot(skyUp);
                if (far > from && along.LengthSquared() > 1f)
                {
                    fwd = Vector3.Normalize(along);
                    origin = guide[ni] - (Vector3D)(skyUp * 0.4f);
                    fresh = false;
                }
                }
            }
            // At least 70 m even when crawling (8th test: 30 m at low speed let the line run up to trees and
            // only then swing aside; "plan farther out"). Beyond the loaded ground (~50-80 m) rays find nothing.
            // 100 m minimum (user 2026-12-06: green line looked short next to the long yellow one); the line
            // still ends where the loaded ground ends (9th test log: ground found out to ~50-85 m).
            float ahead = float.IsFinite(speed) ? Math.Clamp(4f * speed, 100f, 120f) : 100f;
            int rows = (int)(ahead / PathRules.Cell) + 1;
            var ship = new HashSet<Entity>(grid.GetAllGridsInShip());
            foreach (var (w, _) in wheels)
                if (w.WheelEntity is { } tyre)
                    ship.Add(tyre);
            job = new PathJob
            {
                Vehicle = v.Name, Ship = ship, H = new float[rows * PathCols], Blocked = new bool[rows * PathCols], Rows = rows,
                Origin = origin, Fresh = fresh, Strayed = strayed, Gen = Volatile.Read(ref _pathGen), VehiclePos = ground, VehicleFwd = vfwd, Far = farPts,
                Fwd = fwd, Up = skyUp, Right = Vector3.Cross(fwd, skyUp), StartedMs = now,
                HalfWidth = HalfWidthOf(wheels, hubCentre, Vector3.Cross(forward, skyUp), wheelRadius),
                Missed = new bool[rows * PathCols],
            };
            job.Planet = NearestPlanet(ground, out job.Voxel);
            _pathJob = job;
        }
        IPhysics? physics = Sessions.Server?.Get<IPhysics>();
        if (physics == null)
            return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        job.Steps++;
        int n = job.Rows * PathCols;
        while (job.Index < n)
        {
            int r = job.Index / PathCols, c = job.Index % PathCols;
            Vector3D top = CellPoint(job, r, c, RayAbove);
            float raw = GroundBelow(physics, scene, job.Ship, top, -job.Up, out float flora);
            job.H[job.Index] = raw;
            if (float.IsNaN(raw))
            {
                job.Missed[job.Index] = true;
                FillMiss(job, physics, scene, r, c, top);
            }
            else if (job.Planet != null && job.MapOffN < 8 && float.IsNaN(flora))
            {   // height map vs this ray: the offset that turns map heights into strip heights (log "terrain check": 0.1 m)
                float m = MapHeight(job.Planet, CellPoint(job, r, c, raw), job.Voxel, 0, false);
                if (float.IsFinite(m)) { job.MapOffSum += m - raw; job.MapOffN++; }
            }
            job.Blocked[job.Index] = !float.IsNaN(flora) && !float.IsNaN(job.H[job.Index]) && flora > job.H[job.Index] + 0.8f;
            // Trunks are thinner than the 2 m ray spacing (6th test: the line threaded trees the vehicle
            // did not fit between): a sphere swept down to just above the ground catches what is near.
            if (!job.Blocked[job.Index] && !float.IsNaN(job.H[job.Index]))
                job.Blocked[job.Index] = ObstacleNear(physics, scene, job.Ship, CellPoint(job, r, c, job.H[job.Index] + 3.5f), -job.Up * 2.5f);
            if (job.Blocked[job.Index])
            {
                job.Flora++;
                job.FloraFarRow = Math.Max(job.FloraFarRow, r);   // how far out trees are seen at all
            }
            if (float.IsNaN(raw))
            {
                job.Misses++;
                float dist = r * PathRules.Cell;
                if (float.IsNaN(job.NearestMiss) || dist < job.NearestMiss)
                    job.NearestMiss = dist;
            }
            job.Index++;
            if ((job.Index & 7) == 0 && System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds > PathBudgetMs)
                break;
        }
        job.BusyMs += System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        NoteScanStep(System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        NotePiece(LagPiece.Rays, System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        if (job.Index < n)
            return;
        if (job.Gen != Volatile.Read(ref _pathGen))
        {   // cleared (stood up, key off, world unload) while this survey ran
            _pathJob = null;
            return;
        }
        if (_clearAnnounced) { _clearAnnounced = false; _announced.Clear(); }
        _pathJob = null;
        long tg = System.Diagnostics.Stopwatch.GetTimestamp();
        GapProbe(job, physics, scene, now);   // gap fill rays
        NotePiece(LagPiece.Rays, System.Diagnostics.Stopwatch.GetElapsedTime(tg).TotalMilliseconds);
        long tf = System.Diagnostics.Stopwatch.GetTimestamp();
        FinishPath(job, wheelRadius, limits, now);
        NotePiece(LagPiece.Route, System.Diagnostics.Stopwatch.GetElapsedTime(tf).TotalMilliseconds);
        NoteScanStep(System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);   // the step that also plans
    }

    private static long _gapLogMs;

    /// <summary>A missed ray: try 2 km down (a pit deeper than the normal ray), then the planet height map.</summary>
    private static void FillMiss(PathJob job, IPhysics physics, Scene scene, int r, int c, Vector3D top)
    {
        int i = r * PathCols + c;
        float deep = GroundBelow(physics, scene, job.Ship, top, -job.Up, out _, DeepRayLength);
        if (!float.IsNaN(deep))
        {
            job.H[i] = deep;
            job.FilledLong++;
            return;
        }
        if (job.Planet == null || job.MapOffN == 0)
            return;
        float m = MapHeight(job.Planet, CellPoint(job, r, c, 0f), job.Voxel, 0, true);
        if (float.IsFinite(m))
        {
            job.H[i] = (float)(m - job.MapOffSum / job.MapOffN);
            job.FilledMap++;
        }
    }

    private const float DeepRayLength = 2150f;   // from RayAbove (150 m up) to 2 km below the vehicle

    /// <summary>The planet height map at a point (level 0 = finest; pinned = load that map tile first), metres.</summary>
    private static float MapHeight(VoxelPlanetComponent p, Vector3D world, float voxel, int level, bool pinned)
    {
        try { return p.QueryMaterialAndBiome(p.WorldToLocalPosition(world), level, pinned).SampledHeight * voxel; }
        catch { return float.NaN; }
    }

    private static VoxelPlanetComponent? NearestPlanet(Vector3D at, out float voxel)
    {
        voxel = 1f;
        VoxelPlanetComponent? planet = null;
        double best = double.MaxValue;
        if (Sessions.Server is not { } session)
            return null;
        foreach (var e in session.GetEntitiesOfType<VoxelPlanetComponent>())
        {
            VoxelPlanetComponent? p = e.TryGet<VoxelPlanetComponent>();
            if (p == null)
                continue;
            double d = (p.Data.GetWorldTransform().Position - at).LengthSquared();
            if (d < best) { best = d; planet = p; }
        }
        if (planet != null)
            voxel = planet.VoxelSize;
        return planet;
    }

    /// <summary>
    /// DIAGNOSTIC (user 2026-12-14: a big sinkhole 34 m ahead got no warning; the rays found no ground from 34 m on,
    /// across the whole strip). When ground is missing closer than 60 m, at most every 10 s, log height profiles
    /// through the first gap: the ray height, a 2 km ray (is it just too deep?) and the planet height map at
    /// levels 0-3 (0 = finest) plus level 0 pinned (loaded on demand). Heights in metres vs the ground under the
    /// vehicle. Logging only: changes nothing the driver sees.
    /// </summary>
    private static void GapProbe(PathJob job, IPhysics physics, Scene scene, long now)
    {
        if (float.IsNaN(job.NearestMiss) || job.NearestMiss >= 60f || now - _gapLogMs < 10000)
            return;
        _gapLogMs = now;
        int missRow = -1, missCol = -1;
        for (int i = 0; i < job.Rows * PathCols && missRow < 0; i++)
            if (job.Missed[i]) { missRow = i / PathCols; missCol = i % PathCols; }
        if (missRow < 0)
            return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        VoxelPlanetComponent? planet = job.Planet;
        float refRay = job.H[job.StartCol];
        var refMap = new float[5];
        if (planet != null)
            for (int l = 0; l < 5; l++)
                refMap[l] = MapAt(planet, CellPoint(job, 0, job.StartCol, float.IsNaN(refRay) ? 0f : refRay), l);
        Log.Write($"Pathfinder GAP PROBE: no ground from {missRow * PathRules.Cell:F0} m (row {missRow} col {missCol}), {job.Misses} of {job.Rows * PathCols} rays missed, "
            + $"filled {job.FilledLong} by the 2 km ray and {job.FilledMap} from the height map ({job.MapOffN} calibration points). "
            + "Per point: ray / 2 km ray / height map L0 L1 L2 L3 L0pinned, metres vs the ground under the vehicle ('--' = nothing)"
            + (planet == null ? "; NO planet found." : "."));
        foreach (int col in new[] { missCol, Math.Clamp(missCol - 6, 0, PathCols - 1), Math.Clamp(missCol + 6, 0, PathCols - 1), job.StartCol }.Distinct())
        {
            var sb = new System.Text.StringBuilder($"  col {col} ({(col - job.StartCol) * PathRules.Cell:+0;-0} m side):");
            for (int r = Math.Max(0, missRow - 4); r < job.Rows && r <= missRow + 24; r += 2)
            {
                bool missed = job.Missed[r * PathCols + col];
                float ray = missed ? float.NaN : job.H[r * PathCols + col];
                float lng = float.NaN;
                if (missed)
                    lng = GroundBelow(physics, scene, job.Ship, CellPoint(job, r, col, RayAbove), -job.Up, out _, DeepRayLength);
                sb.Append($" | {r * PathRules.Cell:F0}m {Fmt(ray - refRay)} / {Fmt(lng - refRay)}");
                if (planet != null)
                {
                    sb.Append(" /");
                    Vector3D at = CellPoint(job, r, col, float.IsNaN(ray) ? 0f : ray);
                    for (int l = 0; l < 5; l++)
                        sb.Append(' ').Append(Fmt(MapAt(planet, at, l) - refMap[l]));
                }
            }
            Log.Write(sb.ToString());
        }
        Log.Write($"Pathfinder GAP PROBE took {System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F1} ms.");

        static string Fmt(float v) => float.IsNaN(v) ? "--" : v.ToString("+0.0;-0.0");
        float MapAt(VoxelPlanetComponent p, Vector3D world, int level) => MapHeight(p, world, job.Voxel, level == 4 ? 0 : level, level == 4);
    }

    /// <summary>Squared distance to the nearest point of a line, and its index.</summary>
    private static double NearestPoint(Vector3D[] pts, Vector3D p, out int index)
    {
        index = 0;
        double best = double.MaxValue;
        for (int i = 0; i < pts.Length; i++)
        {
            double d = (pts[i] - p).LengthSquared();
            if (d < best) { best = d; index = i; }
        }
        return best;
    }

    private static Vector3D CellPoint(PathJob job, float r, float c, float up)
        => job.Origin + (Vector3D)(job.Fwd * (r * PathRules.Cell) + job.Right * ((c - job.StartCol) * PathRules.Cell) + job.Up * up);

    /// <summary>
    /// Ground height (along Up, from the origin plane) under a point, or NaN if the ray hits nothing.
    /// Trees and boulders (the planet's flora colliders) are not ground: the ground under them is
    /// returned, and floraTop = the top of the flora (NaN if none) - the planner drives around it, and a
    /// tree crown next to the ground is never read as a cliff (1st hazard test: a bar stood in a tree).
    /// </summary>
    private static float GroundBelow(IPhysics physics, Scene scene, HashSet<Entity> ship, Vector3D top, Vector3 down, out float floraTop, float length = RayLength)
    {
        using Buffer<SweepQueryHit> hits = default;
        var args = new RayCastArgs { Position = top, Direction = down * length };
        physics.CastRay(hits, in args, CollisionPreset.Default);
        // Ground = whatever is NOT a known obstacle. Obstacles = trees / rocks (flora) and grids
        // (buildings, other vehicles): the line drives around them and they are never a hazard (3rd test:
        // tree tops and building walls read as cliffs). The 4th test showed the planet ground entity
        // carries no VoxelPhysicsComponent, so ground is "everything else"; its components are logged once.
        double ground = double.MaxValue, obstacle = double.MaxValue;
        foreach (SweepQueryHit hit in hits.Data)
        {
            Entity? e = Entity.TryGetFromDataEntity((Scene: scene, Entity: hit.Body));
            if (e != null && ship.Contains(e))
                continue;   // our own vehicle
            // Trees and rocks are NOT the Pathfinder's business (user 2026-12-07: "Pathfinder is about finding
            // terrain hazards and not flora" - the driver steers between trees; a line that keeps bending around
            // them is fatiguing). Rays look straight through flora to the ground under it.
            if (IsFlora(e))
                continue;
            string? kind = ObstacleKind(e);
            if (kind != null)
            {
                obstacle = Math.Min(obstacle, hit.Fraction);
                _rayObstacle++;
                if (_seenKinds.Count < 12 && _seenKinds.Add(kind))
                    Log.Write($"Pathfinder: rays hit {kind} - treated as an obstacle.");
            }
            else
            {
                ground = Math.Min(ground, hit.Fraction);
                _rayGround++;
                if (_groundLogs < 3 && _groundSamples++ < 200)
                {
                    string what = e == null ? "(no entity)" : string.Join(", ", e.Components.Select(c => c.GetType().Name));
                    if (_seenKinds.Add("ground:" + what)) { _groundLogs++; Log.Write($"Pathfinder: rays hit ground = {what}."); }
                }
            }
        }
        floraTop = obstacle < ground ? (float)(RayAbove - obstacle * length) : float.NaN;
        return ground > 1.0 ? float.NaN : (float)(RayAbove - ground * length);
    }

    private static int _rayGround, _rayObstacle, _groundLogs, _groundSamples;
    private static readonly HashSet<string> _seenKinds = new();

    private static bool IsFlora(Entity? e)
        => e != null && (e.TryGet<PlanetFloraSectorPhysicsComponent>() != null || e.TryGet<FloraEntityPhysicsComponent>() != null);

    /// <summary>Tree / rock / grid, or null for ground.</summary>
    private static string? ObstacleKind(Entity? e)
    {
        if (e == null) return null;
        if (e.TryGet<PlanetFloraSectorPhysicsComponent>() != null) return "trees/rocks (flora sector)";
        if (e.TryGet<FloraEntityPhysicsComponent>() != null) return "a tree/rock (flora entity)";
        if (e.TryGet<GridPhysicsComponent>() != null || e.TryGet<CubeGridComponent>() != null) return "a grid (building or vehicle)";
        if (e.TryGet<WheelColliderComponent>() != null) return "another vehicle's tyre";
        return null;
    }

    /// <summary>Ground height between cell centres (for the smoothed line), NaN-safe.</summary>
    private static float HeightAt(PathJob job, float r, float c)
    {
        int r0 = Math.Clamp((int)MathF.Floor(r), 0, job.Rows - 1), c0 = Math.Clamp((int)MathF.Floor(c), 0, PathCols - 1);
        int r1 = Math.Min(r0 + 1, job.Rows - 1), c1 = Math.Min(c0 + 1, PathCols - 1);
        float fr = Math.Clamp(r - r0, 0f, 1f), fc = Math.Clamp(c - c0, 0f, 1f);
        float sum = 0f, w = 0f;
        void Add(int rr, int cc, float ww)
        {
            float v = job.H[rr * PathCols + cc];
            if (!float.IsNaN(v) && ww > 0f) { sum += v * ww; w += ww; }
        }
        Add(r0, c0, (1 - fr) * (1 - fc)); Add(r0, c1, (1 - fr) * fc); Add(r1, c0, fr * (1 - fc)); Add(r1, c1, fr * fc);
        return w > 0f ? sum / w : float.NaN;
    }

    /// <summary>
    /// From this row on (30 m), a gap with no ground is ground not loaded yet, not a hole - the same distance
    /// the hazard finder uses (PathRules.FindHazards maxHoleRow).
    /// </summary>
    private const int UnknownFromRow = 15;

    /// <summary>
    /// The long route past survey row fromRow, every ~2 m, until it leaves the strip (far edge or side): where
    /// the near line carries on over ground that is not loaded yet. Same walk as the goal search in FinishPath.
    /// </summary>
    private static List<Vector3D> RouteBeyond(PathJob job, Vector3D[] far, int fromRow)
    {
        var more = new List<Vector3D>();
        NearestPoint(far, job.VehiclePos, out int startI);
        Vector3D lift = (Vector3D)(job.Up * 0.4f);
        for (int i = Math.Max(1, startI); i < far.Length; i++)
        {
            Vector3D a = far[i - 1], b = far[i];
            int steps = Math.Max(1, (int)((b - a).Length() / PathRules.Cell));
            for (int s = 1; s <= steps; s++)
            {
                Vector3D p = a + (b - a) * ((double)s / steps);
                Vector3 d = (Vector3)(p - job.Origin);
                int r = (int)MathF.Round(d.Dot(job.Fwd) / PathRules.Cell);
                int c = (int)MathF.Round(d.Dot(job.Right) / PathRules.Cell) + job.StartCol;
                if (r <= fromRow)
                    continue;   // the checked line covers this part
                if (r >= job.Rows || c < 1 || c > PathCols - 2)
                    return more;   // the route leaves the strip: the thin long route is drawn on from here
                more.Add(p + lift);
            }
        }
        return more;
    }

    // Side slope, as a part of the sideways tip angle: normal route up to SideEasy, only without an easier way up to SideMax
    // (user 2026-12-17: 39 deg with a limit of 38 was called no drivable way, the rover drove it). Yellow outline from SideEasy on.
    private const float SideEasy = 0.7f, SideMax = 0.8f;

    private static void FinishPath(PathJob job, float wheelRadius, VehicleLimits limits, long now)
    {
        var lim = new PathLimits(
            ClimbDeg: ClimbLimitOf(job.Vehicle, limits.NoseUp),   // learned from driving (ClimbMemory)
            DescendDeg: Math.Min(limits.NoseDown, 35f),
            TiltDeg: SideEasy * Math.Min(limits.Left, limits.Right),
            DropM: Math.Max(1.5f, 1.5f * wheelRadius),
            Soft: 0.6f) { TiltMaxDeg = SideMax * Math.Min(limits.Left, limits.Right) };
        // Stickiness: cells under the last route are a little cheaper, so the line does not flip
        // between two equal ways every survey.
        HashSet<int>? prefer = null;
        // The line already laid stays preferred, with or without a long route (user 2026-12-07: "the thread
        // should be set") - a detour around a hazard, once laid, is kept instead of being re-picked.
        // Only a line laid along THIS long route: after a re-plan the old line must not pull the new one back.
        if (_route is { } old && ReferenceEquals(_routeFar, job.Far))
        {
            prefer = new HashSet<int>();
            foreach (Vector3D p in old.Points)
            {
                Vector3 d = (Vector3)(p - job.Origin);
                int r = (int)MathF.Round(d.Dot(job.Fwd) / PathRules.Cell);
                int c = (int)MathF.Round(d.Dot(job.Right) / PathRules.Cell) + job.StartCol;
                if (r >= 0 && r < job.Rows && c >= 0 && c < PathCols)
                    prefer.Add(r * PathCols + c);
            }
        }
        // With a GPS destination: cells along the long route are preferred too, and the line should end where
        // the long route crosses the far edge of the survey.
        int goalCol = -1, goalRow = -1;
        if (job.Far is { Length: > 1 } farPts)
        {
            prefer ??= new HashSet<int>();
            // Walk the long route FORWARD from the point nearest the vehicle; the near line ends where the
            // long route first leaves the surveyed strip (5th test: the goal was taken from ANY part of the
            // long route near the far edge - a later bend off to the side - and the green line swung to
            // the strip edge while the long route went straight on).
            NearestPoint(farPts, job.VehiclePos, out int startI);
            bool left = false;
            for (int i = Math.Max(1, startI); i < farPts.Length && !left; i++)
            {
                Vector3D a = farPts[i - 1], b = farPts[i];
                int steps = Math.Max(1, (int)((b - a).Length() / 1.0));
                for (int s = 0; s <= steps; s++)
                {
                    Vector3 d = (Vector3)(a + (b - a) * ((double)s / steps) - job.Origin);
                    float fwdM = d.Dot(job.Fwd), sideM = d.Dot(job.Right);
                    int r = (int)MathF.Round(fwdM / PathRules.Cell);
                    int c = (int)MathF.Round(sideM / PathRules.Cell) + job.StartCol;
                    if (r < 0)
                        continue;   // still behind the survey start
                    if (r >= job.Rows || c < 1 || c > PathCols - 2)
                    {
                        left = true;   // the long route leaves the strip here
                        break;
                    }
                    prefer.Add(r * PathCols + c);
                    goalCol = c;
                    goalRow = r;
                }
            }
        }
        // The obstacle sweep already keeps ObstacleSphereR clear of a trunk, so grow by the rest of the
        // half-width only (8th test: "NO drivable way" in open savanna - every tree closed off ~10 m).
        // Hazard edges (steep banks, drops) are walls for the route too (run 15: the green line ran straight through a
        // marked hazard wall): found here first, then treated like obstacles by the planner.
        bool[] planBlocked = (bool[])job.Blocked.Clone();
        var preEdges = new List<PathRules.Hazard>();
        foreach (PathRules.Hazard _ in PathRules.FindHazards(job.H, PathCols, job.Rows, Math.Max(4f, 3f * lim.DropM),
            Math.Min(75f, Math.Max(lim.DescendDeg + 15f, 0.9f * limits.NoseDown)), 5, preEdges,
            bankDeg: 0.9f * Math.Min(limits.Left, limits.Right), covered: job.Blocked)) { }
        foreach (PathRules.Hazard e in preEdges)
            if (e.Row >= 4)   // never close off the start of the strip
                planBlocked[e.Row * PathCols + e.Col] = true;
        bool[] roomy = GrowBlocked(planBlocked, PathCols, job.Rows, Math.Max(0.5f, job.HalfWidth - ObstacleSphereR), PathRules.Cell, job.StartCol);
        float[] clearance = PathRules.ClearanceCost(roomy, PathCols, job.Rows, 3, 6f);   // ~6 m margin where there is room
        List<int>? path = PathRules.Plan(job.H, PathCols, job.Rows, job.StartCol, lim, prefer, roomy, out bool[] harder, PathRules.Cell, goalCol, goalRow, clearance,
            follow: job.Far is { Length: > 1 });
        PathRoute? route = null;
        int unloadedFrom = -1;   // row where the line went on over not-yet-loaded ground (-1 = it didn't)
        if (path != null)
        {
            // Smooth the grid steps (user 2026-12-06: the line was not smooth or straight): both the
            // sideways and the forward position, several passes, ends fixed; heights read between cells.
            var cs = path.Select(k => (float)(k % PathCols)).ToArray();
            var rs = path.Select(k => (float)(k / PathCols)).ToArray();
            for (int it = 0; it < 10; it++)
            {
                var nc = (float[])cs.Clone();
                var nr = (float[])rs.Clone();
                for (int i = 1; i < cs.Length - 1; i++)
                {
                    nc[i] = (cs[i - 1] + 2 * cs[i] + cs[i + 1]) / 4f;
                    nr[i] = (rs[i - 1] + 2 * rs[i] + rs[i + 1]) / 4f;
                }
                cs = nc;
                rs = nr;
            }
            var pts = new Vector3D[path.Count];
            var hard = new bool[path.Count];
            for (int i = 0; i < path.Count; i++)
            {
                float h = HeightAt(job, rs[i], cs[i]);
                if (float.IsNaN(h))
                    h = job.H[path[i]];
                pts[i] = CellPoint(job, rs[i], cs[i], h + 0.4f);
                hard[i] = harder[path[i]];
            }
            // Colour by stretch, not by cell (in-game 2026-12-07: green / orange stripes where the slope sat
            // near the 60 % line): each point takes the majority of the 7 around it.
            var raw = (bool[])hard.Clone();
            for (int i = 0; i < hard.Length; i++)
            {
                int votes = 0, n = 0;
                for (int j = Math.Max(0, i - 3); j <= Math.Min(hard.Length - 1, i + 3); j++, n++)
                    if (raw[j]) votes++;
                hard[i] = votes * 2 > n;
            }
            // Unknown ground (user 2026-12-07: "the thread should be set unless there is an actual hazard"): when
            // the line stops only because the ground past UnknownFromRow is not loaded yet (in-game: stops at
            // 40-80 m, "no ground"), it carries on along the long route to where that leaves the strip. A real
            // limit (too steep, a drop, a building) still stops it; close gaps may be holes and stop it too.
            int endRow = path[^1] / PathCols;
            if (job.Far is { Length: > 1 } farLine && goalRow >= 0 && endRow < goalRow && endRow >= UnknownFromRow
                && PathRules.WhyStops(job.H, PathCols, job.Rows, path[^1], lim, prefer, roomy) is { } why && why.StartsWith("no ground"))
            {
                List<Vector3D> more = RouteBeyond(job, farLine, endRow);
                if (more.Count > 0)
                {
                    pts = pts.Concat(more).ToArray();
                    hard = hard.Concat(new bool[more.Count]).ToArray();
                    unloadedFrom = endRow;
                }
            }
            route = new PathRoute(pts, hard, now, Array.Empty<PathMarker>(), job.Vehicle);
        }
        // No GPS destination = no route line, hazard bars only (user 2026-12-06: without a destination the
        // line looked random).
        if (job.Far == null)
            route = null;
        // Stage 2: true hazards (holes, cliffs, big drops) get yellow-and-black bars in the world;
        // only the ones the route passes near (or all, when nothing ahead is drivable).
        float bigDrop = Math.Max(4f, 3f * lim.DropM);
        var markers = new List<PathMarker>();
        string? recalc = null;
        var edges = new List<PathRules.Hazard>();
        // A hazard wall is near what THIS vehicle can take (user 2026-12-06: steep hills the buggy drove
        // fine were flagged): 90 % of its nose-down tipping angle, at least 15 deg past its comfortable descent.
        float wallDeg = Math.Min(75f, Math.Max(lim.DescendDeg + 15f, 0.9f * limits.NoseDown));
        foreach (PathRules.Hazard z in PathRules.FindHazards(job.H, PathCols, job.Rows, bigDrop, wallDeg, 5, edges,
            bankDeg: 0.9f * Math.Min(limits.Left, limits.Right),   // steep bank = 90 % of the sideways tip angle
            covered: job.Blocked))
        {
            Vector3 toward = Vector3.Normalize(job.Fwd * z.DirRow + job.Right * z.DirCol);
            Vector3D pos = CellPoint(job, z.Row, z.Col, job.H[z.Row * PathCols + z.Col]) + (Vector3D)(toward * 1f);
            // Every hazard in the surveyed strip is flagged, on the line or roadside (user 2026-12-06: "in
            // case you feel like deviating").
            markers.Add(new PathMarker(pos, toward, job.Up, z.Hole));
            // CAUTION: CautionRule.cs.
            // Recalculating (user 2026-12-06): only when the line we were showing led into this hazard,
            // once per hazard.
            if (recalc == null && z.Row >= 3 && _route is { Points.Length: > 0 } before && before.Points.Any(p => (p - pos).LengthSquared() < 5.0 * 5.0)   // 5 m, like CAUTION (2026-12-15)
               
                && !_announced.Any(a => (a.Pos - pos).LengthSquared() < 25.0 * 25.0 && now - a.Ms < 60000))
            {
                _announced.RemoveAll(a => now - a.Ms > 60000);
                _announced.Add((pos, now));
                recalc = $"Recalculating...  {Spot(pos, z.Kind, CircleRocks()).Kind} Ahead, {z.Row * PathRules.Cell:F0} m";
            }
            if (markers.Count >= 5)
                break;
        }
        route = route == null
            ? new PathRoute(Array.Empty<Vector3D>(), Array.Empty<bool>(), now, markers.ToArray(), job.Vehicle)
            : route with { Markers = markers.ToArray() };
        // The red lines, nets and posts are the circle's alone (HazardCircle.cs): the strip's grid turns with the route.
        _route = route;
        _routeFar = job.Far;
        HazardRock[]? boulders = CircleRocks();
        _cautionStrip = edges.Select(z => Spot(CellPoint(job, z.Row, z.Col, job.H[z.Row * PathCols + z.Col]), z.Kind, boulders)).ToArray();
        _cautionStripMs = now;
        RememberHazards(job, edges, now);
        // Off the route by more than PathLeaveM (user 2026-12-06): a new route from here, announced.
        if (recalc == null && job.Strayed && route.Points.Length > 1)
            recalc = $"Recalculating...  Off Route";
        if (recalc != null)
        {
            Log.Write($"Pathfinder: {recalc}");
            Toast(recalc, 4);
        }
        // User 2026-12-09: the warning belongs to the path you can see - scanned ground, not the height-map guess.
        // Two surveys in a row with no way (one can be a not-yet-loaded blip), then at most every 15 s.
        _noWayRuns = path == null ? _noWayRuns + 1 : 0;
        // The dimmed line stays while it is so (user 2026-12-17: same words as a destination without a safe route; Pathfinder only advises).
        if (path != null)
            _noWayFor = null;
        else if (_noWayRuns >= 2)
        {
            Interlocked.Exchange(ref _noWaySeenMs, now);
            _noWayFor = job.Vehicle;
        }
        if (_noWayRuns == 2 && !_routeHidden && now - _aheadWarnMs > 15000)
        {
            _aheadWarnMs = now;
            Log.Write("Pathfinder: AHEAD: no drivable way (near survey).");
            Toast("No Safe Route - Use Caution", 4);
        }
        // Why the line stops short of its goal (diagnostics, user 2026-12-07: line hooked / stopped before
        // crests). Logged whenever the reason changes, so the moment it happens is in the log.
        string? stops = null;
        if (unloadedFrom >= 0)
            stops = "ground not loaded - drawn on along the route";   // fixed text: logged once, not every survey
        else if (path != null && goalRow >= 0 && path[^1] / PathCols < goalRow)
            stops = PathRules.WhyStops(job.H, PathCols, job.Rows, path[^1], lim, prefer, roomy) ?? "ends early (no limit broken)";
        if (stops != _lastStops)
        {
            _lastStops = stops;
            int endRow = path == null ? 0 : path[^1] / PathCols, endCol = path == null ? 0 : path[^1] % PathCols;
            Log.Write(stops == null
                ? "Pathfinder line: reaches its goal again."
                : unloadedFrom >= 0
                    ? $"Pathfinder line: ground not loaded past {unloadedFrom * PathRules.Cell:F0} m - drawn on along the route."
                    : $"Pathfinder line: stops at {endRow * PathRules.Cell:F0} m (col {endCol}, goal row {goalRow} col {goalCol}) - {stops}.");
        }
        if (now - _pathLogMs > 5000)
        {
            _pathLogMs = now;
            // Terrain check (user 2026-12-08: the long line headed for a cliff): does the planet height map the long
            // line is planned from follow the real ground the rays found? Offset-free: spread of (map - ray) heights.
            if (_calPlanet is { } cp)
            {
                var diffs = new List<float>();
                for (int r = 4; r < job.Rows; r += 6)
                    for (int c = 4; c < PathCols - 3; c += 8)
                    {
                        float hr = job.H[r * PathCols + c];
                        if (float.IsNaN(hr))
                            continue;
                        float hq = cp.QueryMaterialAndBiome(cp.WorldToLocalPosition(CellPoint(job, r, c, hr)), 2, false).SampledHeight * _calVoxel;
                        diffs.Add(hq - hr);
                    }
                if (diffs.Count >= 6)
                {
                    diffs.Sort();
                    float med = diffs[diffs.Count / 2];
                    Log.Write($"Pathfinder terrain check: height map vs scanned ground at {diffs.Count} points, spread {diffs[^1] - diffs[0]:F1} m "
                        + $"(worst {Math.Max(Math.Abs(diffs[^1] - med), Math.Abs(diffs[0] - med)):F1} m off the middle).");
                }
            }
            int lastRow = path == null ? 0 : path[^1] / PathCols;
            Log.Write($"Pathfinder '{job.Vehicle}' ({(job.Fresh ? "NEW route from the vehicle" : "following the route")}, {job.Flora} cells with buildings/vehicles, farthest {job.FloraFarRow * PathRules.Cell:F0} m ahead; ray hits so far: ground {_rayGround}, obstacles {_rayObstacle}):{PathCols} x {job.Rows} cells ({(job.Rows - 1) * PathRules.Cell:F0} m ahead), "
                + $"{job.BusyMs:F1} ms over {job.Steps} steps, no ground on {job.Misses} rays"
                + (float.IsNaN(job.NearestMiss) ? "" : $" (nearest {job.NearestMiss:F0} m ahead; filled {job.FilledLong} by 2 km ray, {job.FilledMap} from height map)")
                + (path == null ? ", NO drivable way" : $", route {path.Count} points to {lastRow * PathRules.Cell:F0} m, {path.Count(k => harder[k])} harder")
                + $", hazards {route.Markers.Length} ({edges.Count(z => z.Bank)} bank edges), width {2 * job.HalfWidth:F1} m, goal row {goalRow} col {goalCol} (start col {job.StartCol}); limits climb {lim.ClimbDeg:F0} / descend {lim.DescendDeg:F0} / tilt {lim.TiltDeg:F0} (last resort {lim.TiltWall:F0}) deg, drop {lim.DropM:F1} m.");
        }
    }

    // ------------------------------------------------------------------ client: drawing + key

    private static readonly ColorSRGB PathGreen = new(90, 210, 110), PathYellow = new(255, 140, 0);   // orange, hue 33 (user 2026-12-07: yellow too light on this terrain)
    private static readonly ColorSRGB PathGreenGlow = new(90, 210, 110, 70), PathYellowGlow = new(255, 140, 0, 70);

    // Hazards are RED and plain (user 2026-12-07: yellow-black bars hid the yellow route line).
    private static readonly ColorSRGB HazardRed = new(230, 30, 25), HazardPost = new(60, 10, 10), HazardGlow = new(255, 40, 30, 80);
    private static readonly ColorSRGB RimRed = new(255, 40, 30), RimGlow = new(255, 40, 30, 80);
    private static readonly ColorSRGB FarUnscanned = new(170, 205, 255, 200);
    private static readonly ColorSRGB FarYellow = new(255, 140, 0, 170), TargetCyan = new(80, 220, 255), TargetGlow = new(80, 220, 255, 70);

    /// <summary>Harmony postfix on UI3DSessionComponent.UpdateTransform (the only window for world drawing).</summary>
    public static void PathDrawPostfix(UI3DSessionComponent __instance)
    {
        if (!_pathOn || _seatedVehicle == null || _tagWasOn == false)   // unpowered: Key Panel reads OFF, draw nothing
            return;
        long drawT0 = System.Diagnostics.Stopwatch.GetTimestamp();
        _drawLines = _drawRim = _drawMesh = _drawRail = 0;
        try { PathDraw(__instance); }
        finally { NoteDraw(System.Diagnostics.Stopwatch.GetElapsedTime(drawT0).TotalMilliseconds, _drawLines); }
    }

    private static void PathDraw(UI3DSessionComponent __instance)
    {
        PathRoute? route = _route;
        bool routeLive = route != null && Environment.TickCount64 - route.AtMs <= 2000;
        DrawCircleMarkers(__instance);   // 200 m circle hazards, with or without a route
        if (!_routeHidden && _farRoute == null && _noSafeAt is { } ns && ReferenceEquals(ns.Target, _target))
        {   // no safe route: no line, but the destination still shows (user 2026-12-23)
            Vector3D nUp = ns.Target.Position - ns.Centre;
            nUp.Normalize();
            __instance.DrawLine(ns.Target.Position, TargetGlow, ns.Target.Position + nUp * 60.0, TargetGlow, 20f, UI3DSessionComponent.DepthBehavior.Both);
            __instance.DrawLine(ns.Target.Position, TargetCyan, ns.Target.Position + nUp * 60.0, TargetCyan, 6f, UI3DSessionComponent.DepthBehavior.Both);
        }
        if (route == null || !routeLive)
            return;
        for (int i = 1; i < route.Points.Length; i++)
        {
            bool hard = route.Hard[i];
            __instance.DrawLine(route.Points[i - 1], hard ? PathYellowGlow : PathGreenGlow, route.Points[i], hard ? PathYellowGlow : PathGreenGlow, 12f);
            __instance.DrawLine(route.Points[i - 1], hard ? PathYellow : PathGreen, route.Points[i], hard ? PathYellow : PathGreen, 4f);
            _drawLines += 2;
        }
        // The long route beyond the near line (thin yellow = height-map plan, not yet surveyed) and a beacon
        // at the destination.
        if (!_routeHidden && _target is { } target && _farRoute is { } fr && ReferenceEquals(fr.Target, target) && fr.Points.Length > 1)
        {
            int startAt = 0;
            if (route.Points.Length > 0)
                NearestPoint(fr.Points, route.Points[^1], out startAt);
            // Dashed pale blue (user 2026-12-08): not yet scanned, so it may still cross a hazard until you get close.
            // User 2026-12-09: the WHOLE long route (was the first ~1.1 km), to look it over from F8 or find the way
            // back. Drawing is cheap (one line per 15 m cell, at most ~550 for 8 km); past ~1.1 km a thinner dash.
            for (int i = startAt + 1; i < fr.Points.Length; i++)
                if (((i - startAt) / 2) % 2 == 0)
                { __instance.DrawLine(fr.Points[i - 1], FarUnscanned, fr.Points[i], FarUnscanned, i - startAt <= 75 ? 3f : 2f); _drawLines++; }
            Vector3D up = target.Position - fr.Centre;
            up.Normalize();
            if (fr.Blocked)
            {   // No way through (user 2026-12-09: the line led to a cliff edge): a red post where the route dead-ends.
                Vector3D end = fr.Points[^1];
                __instance.DrawLine(end, RimGlow, end + up * 25.0, RimGlow, 20f, UI3DSessionComponent.DepthBehavior.Both);
                __instance.DrawLine(end, RimRed, end + up * 25.0, RimRed, 6f, UI3DSessionComponent.DepthBehavior.Both);
            }
            __instance.DrawLine(target.Position, TargetGlow, target.Position + up * 60.0, TargetGlow, 20f, UI3DSessionComponent.DepthBehavior.Both);
            __instance.DrawLine(target.Position, TargetCyan, target.Position + up * 60.0, TargetCyan, 6f, UI3DSessionComponent.DepthBehavior.Both);
            // Later GPS stops (GpsStops.cs): a thinner, shorter pole each, so the whole trip shows from F8.
            foreach (PathTarget stop in _nextStops)
            {
                Vector3D sUp = stop.Position - fr.Centre;
                sUp.Normalize();
                __instance.DrawLine(stop.Position, TargetCyan, stop.Position + sUp * 35.0, TargetCyan, 3f, UI3DSessionComponent.DepthBehavior.Both);
            }
        }
        if (route.Points.Length > 1)
            FirstFire("path-draw", $"Pathfinder line drawn ({route.Points.Length} points).");
    }

    /// <summary>
    /// A plain red barrier at a hazard edge, across the way into it: a 6 m wide bar 0.6-1.6 m above the ground
    /// on two dark posts, and a tall red beacon pole seen over a rise (user 2026-12-07: simpler, red).
    /// </summary>
    private static void DrawBarrier(UI3DSessionComponent ui, PathMarker m)
    {
        Vector3 side = Vector3.Cross(m.Toward, m.Up);
        if (side.LengthSquared() < 0.01f)
            return;
        side = Vector3.Normalize(side);
        const float half = 3f, low = 0.6f, high = 1.6f;
        Vector3D At(float x, float y) => m.Pos + (Vector3D)(side * x + m.Up * y);
        Vector3D p0 = At(-half, low), p1 = At(half, low), p2 = At(half, high), p3 = At(-half, high);
        ui.DrawQuad(p0, p1, p2, p3, HazardRed);
        ui.DrawQuad(p3, p2, p1, p0, HazardRed);   // both faces: seen from either side
        ui.DrawLine(At(-half, 0f), HazardPost, At(-half, high + 0.1f), HazardPost, 8f);
        ui.DrawLine(At(half, 0f), HazardPost, At(half, high + 0.1f), HazardPost, 8f);
        // Beacon: seen over a rise and through the terrain (Both), so a drop behind a crest is flagged early.
        ui.DrawLine(At(0f, 0f), HazardGlow, At(0f, 10f), HazardGlow, 18f, UI3DSessionComponent.DepthBehavior.Both);
        ui.DrawLine(At(0f, 0f), HazardRed, At(0f, 10f), HazardRed, 6f, UI3DSessionComponent.DepthBehavior.Both);
    }
    /// <summary>Show Route switched: drop the line and any plan under way; shown again, it is planned from where the vehicle is.</summary>
    private static void RestartRoute()
    {
        Interlocked.Increment(ref _pathGen);   // a survey under way is thrown away
        _pathJob = null;
        _route = null;
        _farJob = null;
        _farRoute = null;
        _farFailedMs = 0;
        _farReplanReason = null;
        _zoneTarget = null;
        ForgetNoSafe();
        _continuePressed = _skipPressed = false;
    }

    /// <summary>Called from the input handler every frame.</summary>
    private static void PathKeyCheck(InputDeviceManager dm)
    {
        RouteKeysCheck(dm);   // continue / skip stop (GpsStops.cs)
        bool down = dm.Keyboard?.GetDigitalState(PathKey) ?? false;
        if (down && !_pathWasDown)
        {
            if (_seatedVehicle is { SetUp: false } fresh)
            {   // A vehicle never set up (user 2026-12-15): Pathfinder is independent of Sherpa, so its key sets the vehicle up
                // too (same seat tag), with Sherpa left OFF. Always ON here: Pathfinder cannot have been running in it.
                SherpaOff = true;
                foreach (var vh in _vehicles.Values)
                    vh.Loaded = false;   // re-read with Sherpa OFF, as the Sherpa key does
                _pathOn = true;
                _tagHow = "Pathfinder On pressed";
                _tagRequested = true;
                Log.Write($"Pathfinder ON pressed in stock '{fresh.Name}' - setting it up, Sherpa OFF.");
            }
            else
                _pathOn = !_pathOn;
            if (!_pathOn)
                ClearPath();
            else
            {   // user 2026-12-12: stops picked while Pathfinder was OFF count - plan fresh from the journey as it is now
                _farRoute = null;
                _farFailedMs = 0;
                ForgetNoSafe();
            }
            _continuePressed = _skipPressed = false;   // no route key press carries across the switch
            Log.Write($"Pathfinder {(_pathOn ? "on" : "off")}.");
            Toast(_pathOn ? "Pathfinder On" : "Pathfinder Off");
        }
        _pathWasDown = down;
        bool posts = dm.Keyboard?.GetDigitalState(PostsKey) ?? false;
        if (posts && !_postsWasDown && _pathOn && _seatedVehicle != null)
        {   // white posts on / off (user 2026-12-18); remembered in settings.json
            WheelRules.SaveGuardPosts(!WheelRules.Settings.GuardPosts);
            Toast(WheelRules.Settings.GuardPosts ? "White Posts On" : "White Posts Off");
        }
        _postsWasDown = posts;
        bool show = dm.Keyboard?.GetDigitalState(ShowRouteKey) ?? false;
        if (show && !_showRouteWasDown && _pathOn && _seatedVehicle is { SetUp: true })
        {
            _routeHidden = !_routeHidden;
            RestartRoute();
            Log.Write($"Show Route {(_routeHidden ? "off" : "on")}.");
            Toast(_routeHidden ? "Show Route Off" : "Show Route On");
        }
        _showRouteWasDown = show;
    }
}
