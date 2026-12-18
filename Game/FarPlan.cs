using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Voxels.Components;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>The long-range route to the GPS destination (planet height map), world points at the surface.</summary>
internal sealed record FarRoute(string Vehicle, PathTarget Target, Vector3D[] Points, bool ReachesTarget, long AtMs, Vector3D Centre, bool Capped = false, bool Blocked = false, bool Fine = false);

/// <summary>
/// Pathfinder stages 3 + 4 (user 2026-12-06): with a GPS destination the route must be "worth
/// following", not recalculated around the planet. The game only has ground loaded ~50 m around the
/// vehicle, so the LONG plan uses the planet's height map (original ground: no caves, holes or digging)
/// in 20 m cells along a 1.2 km wide corridor towards the destination, up to 8 km at a time; the near
/// survey (rays) then follows it and steers around what the height map cannot see. Server thread,
/// spread over the server step (~2 ms per step).
/// </summary>
internal static partial class WheelControl
{
    private const float FarCell = 15f;   // run 16: the height map matches scanned ground to 0.1 m, so 20 m cells hide cliffs
    // User 2026-12-09: search ALL AROUND, not a strip towards the target (the strip ran to a cliff edge 5 times
    // while the safe way doubled back first). The area reaches behind the vehicle, both sides and past the
    // target, scaled with the distance (run 17: a 1.2 km strip was too narrow for an escarpment).
    private const float FarBackMinM = 600f, FarBackMaxM = 2000f;     // behind the vehicle
    private const float FarSideMinM = 1200f, FarSideMaxM = 3000f;    // each side of the vehicle-target line
    private const float FarPastM = 300f;                             // beyond the target
    private const float FarMaxM = 8000f;
    // 2026-12-12 arrival zone: inside ZoneM of the GPS point the long route is replaced by a FINE route (4 m cells, small area,
    // small hazard margin) that threads between buildings. Quiet: no re-plan toasts, never capped.
    private const float FineCell = 4f, FineBackM = 60f, FineSideM = 120f, FinePastM = 40f, FineBlockM = 6f;
    private const double FarBudgetMs = 2.0;

    private sealed class FarJob
    {
        public required string Vehicle;
        public required PathTarget Target;
        public required VoxelPlanetComponent Planet;
        public Vector3D Centre, Origin;
        public Vector3 Fwd, Right, Up;
        public double BaseR;                     // planet centre -> height 0 of the height map, metres
        public float Voxel;
        public float Cell = FarCell;
        public bool Fine;
        public int Rows, Cols, Index, StartCol, StartRow, GoalCell;
        public required float[] H;
        public bool ReachesTarget, Strayed, Reached;
        public long StartedMs;
        public double BusyMs;
        public int Gen;
        public System.Threading.Tasks.Task<List<int>?>? Planning;   // the search runs off the server thread
        public PathLimits Lim;                   // kept to log why a partial route stops
        public bool[]? BlockedArr;
        public long ToastMs;                     // last "Plotting route" refresh
        public bool Announce;                    // first plan after picking the GPS: shows "Plotting route" / "Route Ready"
    }

    private static FarJob? _farJob;
    private static VoxelPlanetComponent? _calPlanet;
    private static float _calVoxel = 1f;
    private static volatile FarRoute? _farRoute;
    private static long _farFailedMs;

    /// <summary>World point of a far cell, on the flat plane (its direction from the centre is what counts).</summary>
    private static Vector3D FarFlat(FarJob j, int r, float c)
        => j.Origin + (Vector3D)(j.Fwd * (r * j.Cell) + j.Right * ((c - j.StartCol) * j.Cell));

    private static float PlanetHeight(FarJob j, Vector3D world)
        => j.Planet.QueryMaterialAndBiome(j.Planet.WorldToLocalPosition(world), 2, false).SampledHeight * j.Voxel;

    /// <summary>Surface point (+lift) of a far cell, from its height-map height.</summary>
    private static Vector3D FarSurface(FarJob j, int r, float c, float h, float lift)
    {
        Vector3D dir = FarFlat(j, r, c) - j.Centre;
        dir.Normalize();
        return j.Centre + dir * (j.BaseR + h + lift);
    }

    /// <summary>
    /// Start a long plan from the vehicle to the target. Returns false when there is no planet here.
    /// </summary>
    private static bool StartFarPlan(string vehicle, PathTarget target, Vector3D ground, Vector3 skyUp, bool strayed, long now, bool announce = false, bool fine = false)
    {
        var session = Sessions.Server;
        if (session == null)
            return false;
        VoxelPlanetComponent? planet = null;
        double best = double.MaxValue;
        foreach (var e in session.GetEntitiesOfType<VoxelPlanetComponent>())
        {
            VoxelPlanetComponent? p = e.TryGet<VoxelPlanetComponent>();
            if (p == null)
                continue;
            double d = (p.Data.GetWorldTransform().Position - ground).LengthSquared();
            if (d < best) { best = d; planet = p; }
        }
        if (planet == null)
            return false;
        Vector3D centre = planet.Data.GetWorldTransform().Position;
        Vector3 to = (Vector3)(target.Position - ground);
        Vector3 fwd = to - skyUp * to.Dot(skyUp);
        float dist = fwd.Length();
        if (dist < 1f)
            return false;
        fwd /= dist;
        float cell = fine ? FineCell : FarCell;
        bool reaches = fine || dist <= FarMaxM;
        float along = fine ? dist : Math.Min(dist, FarMaxM);
        float back = fine ? FineBackM : Math.Clamp(0.5f * along, FarBackMinM, FarBackMaxM);
        float side = fine ? FineSideM : Math.Clamp(0.6f * along, FarSideMinM, FarSideMaxM);
        float past = fine ? FinePastM : FarPastM;
        int startRow = (int)MathF.Ceiling(back / cell);
        int goalRow = startRow + (int)MathF.Round(along / cell);
        int rows = goalRow + (int)MathF.Ceiling(past / cell) + 1;
        int half = (int)MathF.Ceiling(side / cell), cols = 2 * half + 1;
        var job = new FarJob
        {
            Vehicle = vehicle, Target = target, Planet = planet, Centre = centre, Origin = ground - (Vector3D)(fwd * (startRow * cell)), Cell = cell, Fine = fine,
            Fwd = fwd, Up = skyUp, Right = Vector3.Cross(fwd, skyUp), Voxel = planet.VoxelSize,
            Rows = rows, Cols = cols, StartCol = half, StartRow = startRow, GoalCell = goalRow * cols + half,
            H = new float[rows * cols], ReachesTarget = reaches, Strayed = strayed,
            StartedMs = now, Gen = Volatile.Read(ref _pathGen),
        };
        // Calibration: height 0 of the map = vehicle's distance from the centre minus its map height.
        float h0 = PlanetHeight(job, ground);
        job.BaseR = (ground - centre).Length() - h0;
        Log.Write($"Pathfinder: {(fine ? "FINE" : "long")} plan to '{target.Name}' {dist / 1000f:F2} km ({(reaches ? "whole way" : $"first {FarMaxM / 1000f:F0} km")}), "
            + $"all-round area {cols} x {rows} cells of {cell:F0} m ({back:F0} m behind, {side:F0} m each side); planet radius here {job.BaseR + h0:F0} m (map height {h0:F1} m, voxel {job.Voxel}).");
        _farJob = job;
        // User 2026-12-09: a long route takes a while - say so. Only for the first plan after picking the GPS; later
        // stretches and re-plans are quiet (user: "way beyond line of sight and has no impact to the operator").
        job.Announce = announce;
        if (announce)
        {
            Toast($"Plotting Route to {target.Name}, Please Stand By...", 30);
            job.ToastMs = now;
        }
        return true;
    }

    /// <summary>Extra cost (x run) of a hard step on the straight line: worth a short detour, not a long one.</summary>
    private const float FarHardCost = 8f;

    /// <summary>
    /// Hazards are traps (user 2026-12-09): extra cost at a cliff edge / wall cell (x1.5), fading to 0 over this
    /// many cells. ~30 m (user: "they don't jump out at us"): just the height map's own uncertainty (15 m cells) plus one.
    /// </summary>
    private const int FarTrapReach = 2;
    private const float FarTrapWeight = 40f;

    /// <summary>Server step: sample the height map within the budget; plan when done. True while busy.</summary>
    private static bool StepFarPlan(VehicleLimits limits, long now)
    {
        FarJob? job = _farJob;
        if (job == null)
            return false;
        if (job.Gen != Volatile.Read(ref _pathGen) || !ReferenceEquals(job.Target, _target))
        {
            _farJob = null;
            if (job.Announce)
                Toast("Route Plotting Stopped", 2);   // don't leave "Please Stand By" up for 30 s
            return false;
        }
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int n = job.Rows * job.Cols;
        while (job.Index < n)
        {
            int r = job.Index / job.Cols, c = job.Index % job.Cols;
            job.H[job.Index] = PlanetHeight(job, FarFlat(job, r, c));
            job.Index++;
            if ((job.Index & 15) == 0 && System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds > FarBudgetMs)
                break;
        }
        job.BusyMs += System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (job.Index < n)
        {
            PlottingToast(job, now, $"{100 * job.Index / n}%");
            return true;
        }
        if (job.Planning == null)
        {
            _calPlanet = job.Planet;   // kept so the near scan can check the height map against real ground (log "terrain check")
            _calVoxel = job.Voxel;
            // Big cells average out small bumps, so the long plan stays a little under the vehicle's limits.
            // Review 2026-12-09: back to the 2026-12-07 margins (descent 0.85, tilt 0.6, no drop limit). The tighter
            // ones added 2026-12-08 were untested guesses and the plan got shorter with them. A "drop" over a 15 m
            // cell is just a slope, which the descent limit already checks.
            var lim = new PathLimits(
                ClimbDeg: 0.8f * ClimbLimitOf(job.Vehicle, limits.NoseUp),
                DescendDeg: 0.85f * Math.Min(limits.NoseDown, 35f),
                TiltDeg: 0.6f * Math.Min(limits.Left, limits.Right),
                DropM: 1000f,
                Soft: 0.6f);
            // The search over up to ~275k cells: off the server thread (plain data only).
            float[] heights = job.H;
            int rowsN = job.Rows, colsN = job.Cols, startCell = job.StartRow * job.Cols + job.StartCol, goalCell = job.GoalCell;
            // Hazards found on the way (holes, cliffs) block the cells around them.
            bool[]? blocked = FarBlocked(job.Origin, job.Fwd, job.Right, job.StartCol, rowsN, colsN, job.Cell, job.StartRow, job.Fine ? FineBlockM : FarBlockM);
            // User 2026-12-09: the EASIEST terrain, any direction (it may double back), but efficient - every metre
            // costs, steep / tilted ground costs more, orange (past 60 % of a limit) costs FarHardCost x more. This
            // replaces the 2026-12-07 "hug the straight thread" rule. Hazards are traps: cliff edges, walls and
            // remembered hazards cost a lot and keep a ~30 m margin. Decided once per plan; the near line follows.
            job.Lim = lim;
            job.BlockedArr = blocked;
            float cellM = job.Cell;
            int trapReach = job.Fine ? (int)MathF.Ceiling(8f / cellM) : FarTrapReach;
            job.Planning = System.Threading.Tasks.Task.Run(() =>
            {
                float[] trap = PathRules.TrapMargin(heights, colsN, rowsN, lim, blocked, cellM, trapReach, FarTrapWeight);
                List<int>? p = PathRules.PlanArea(heights, colsN, rowsN, startCell, goalCell, lim, blocked, out _, out bool reached, cellM, FarHardCost, trap);
                // User 2026-12-17: no full way -> don't send the driver backwards for a dead end (36 of 92 plans did). The second
                // search may not go back further than NoFullBackM; doubling back stays only when it leads all the way.
                if (!reached && !job.Fine)
                    p = PathRules.PlanArea(heights, colsN, rowsN, startCell, goalCell, lim, blocked, out _, out _, cellM, FarHardCost, trap,
                        Math.Max(0, job.StartRow - (int)(NoFullBackM / cellM)));
                job.Reached = reached;
                return p;
            });
            return true;
        }
        if (!job.Planning.IsCompleted)
        {
            PlottingToast(job, now, "Finding the Way");
            return true;
        }
        _farJob = null;
        List<int>? path = job.Planning.IsCompletedSuccessfully ? job.Planning.Result : null;
        if (path == null || path.Count < 2)
        {
            _farFailedMs = now;
            Log.Write($"Pathfinder: NO long route to '{job.Target.Name}' ({job.BusyMs:F0} ms).");
            if (job.Announce)   // only replaces "Please Stand By"; the long route never shouts (user 2026-12-09, again 12-17)
                Toast($"Route to {job.Target.Name}: Planning Again as You Drive", 3);
            return false;
        }
        // Smooth, then lift onto the surface.
        int cols = job.Cols;
        var cs = path.Select(k => (float)(k % cols)).ToArray();
        var rs = path.Select(k => (float)(k / cols)).ToArray();
        for (int it = 0; it < 6; it++)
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
        for (int i = 0; i < path.Count; i++)
        {
            Vector3D flat = job.Origin + (Vector3D)(job.Fwd * (rs[i] * job.Cell) + job.Right * ((cs[i] - job.StartCol) * job.Cell));
            float h = PlanetHeight(job, flat);
            Vector3D dir = flat - job.Centre;
            dir.Normalize();
            pts[i] = job.Centre + dir * (job.BaseR + h + 0.4);
        }
        bool reaches = job.ReachesTarget && job.Reached;
        // User 2026-12-09: the long route is far beyond sight and only a height-map guess - it never declares a dead
        // end (two false NO WAY THROUGH on 12-09: the exact 8 km point of a first stretch sat on a steep ridge). A plan
        // that stops short is just a stretch: driven as far as it goes, re-planned as you get there and the ground is
        // known. Real dead ends come from the near line and "No Safe Route".
        bool blockedEnd = !job.Reached;                    // logged only
        bool capped = !reaches && !job.Fine;                      // stretch: next one planned as you go
        _farRoute = new FarRoute(job.Vehicle, job.Target, pts, reaches, now, job.Centre, capped, false, job.Fine);
        double lengthM = 0;
        for (int i = 1; i < pts.Length; i++)
            lengthM += (pts[i] - pts[i - 1]).Length();
        int gr = job.GoalCell / cols, gc = job.GoalCell % cols, er = path[^1] / cols, ec = path[^1] % cols;
        float leftM = job.Cell * MathF.Sqrt((gr - er) * (gr - er) + (gc - ec) * (gc - ec));
        float straightM = job.Cell * (gr - job.StartRow);
        int backCells = path.Count(k => k / cols < job.StartRow);
        if (blockedEnd)
        {
            int blockedN = job.BlockedArr?.Count(b => b) ?? 0, nanN = job.H.Count(float.IsNaN);
            Log.Write($"Pathfinder: long route stops short (quiet, re-planned as you go): no way to '{job.Target.Name}' inside the {cols} x {job.Rows} area; ends {leftM:F0} m short of the goal. "
                + $"Limits climb {job.Lim.ClimbDeg:F0} / descend {job.Lim.DescendDeg:F0} / tilt {job.Lim.TiltDeg:F0} deg; remembered-hazard cells {blockedN}, no-ground cells {nanN}.");
        }
        Log.Write($"Pathfinder: {(job.Fine ? "FINE" : "long")} route to '{job.Target.Name}' ready: {pts.Length} points, {lengthM / 1000:F2} km driven for {straightM / 1000f:F2} km straight, "
            + $"{backCells} cells behind the start, "
            + $"{(reaches ? "reaches it" : blockedEnd ? "stops short (stretch)" : "first stretch (re-planned as you go)")}, {job.BusyMs:F0} ms sampling.");
        if (!blockedEnd)
            _noSafeFor = null;   // a way was found: the dimmed line goes
        if (job.Strayed && !job.Fine)
            Toast("Recalculating...  Off Route", 4);
        else if (job.Announce)
            Toast($"Route Ready - {lengthM / 1000:F1} km{(capped ? " (First Stretch)" : "")}", 4);
        return false;
    }

    private const float NoFullBackM = 150f;          // a route that stops short may go back this far (to get round something close)

    /// <summary>Refresh the "Plotting route" message about once a second, with how far along the plan is.</summary>
    private static void PlottingToast(FarJob job, long now, string progress)
    {
        if (!job.Announce || now - job.ToastMs < 1000)
            return;
        job.ToastMs = now;
        Toast($"Plotting Route to {job.Target.Name}, Please Stand By...  {progress}", 30);
    }
}
