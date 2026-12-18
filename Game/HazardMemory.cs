using Keen.VRage.Core;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Memory;
using Keen.VRage.Physics;
using Keen.VRage.Physics.Colliders;
using Keen.VRage.Physics.Queries;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Hazard memory (user 2026-12-06: the route REMEMBERS blocked spots so the long plan avoids them; 6th
/// test: the long yellow route ran straight through a pit the near survey had flagged). Every hazard
/// edge the near survey finds is kept (this world session, server thread); the long plan treats 20 m
/// cells near a known hazard as blocked, and a NEW hazard on the long route ahead re-plans it.
/// </summary>
internal static partial class WheelControl
{
    private const double HazardMergeM = 4.0, HazardOnRouteM = 12.0, HazardRouteAheadM = 400.0, FarBlockM = 14.0;
    private const int HazardMax = 3000;
    private const double HazardIgnoreNearM = 50.0;
    private const double ZoneM = 100.0;                  // arrival zone (2026-12-12): fine route inside it, no long-route re-plans
    private static PathTarget? _zoneTarget;              // the target whose zone the vehicle is in (one toast per entry)
    private const long HazardReplanGapMs = 6000;
    private static long _hazardReplanMs;

    private static readonly List<Vector3D> _knownHazards = new();
    private static readonly HashSet<(long, long, long)> _hazardKeys = new();

    private static (long, long, long) HazardKey(Vector3D p)
        => ((long)Math.Floor(p.X / HazardMergeM), (long)Math.Floor(p.Y / HazardMergeM), (long)Math.Floor(p.Z / HazardMergeM));

    private static void ClearHazardMemory()
    {
        _knownHazards.Clear();
        _hazardKeys.Clear();
        _hazardVer++;   // minimap copy (MiniMap.cs)
        _farReplanReason = null;
    }
    private static string? _farReplanReason;

    // Retry limit (user 2026-12-12: "kept trying to recalculate to a bad situation"): the same re-plan reason for the same
    // target 3 times without getting 100 m closer = stop re-planning and say NO SAFE ROUTE once.
    private static string? _rpKey;
    private static float _rpDist;
    private static int _rpCount;
    private static bool _rpGaveUp;
    // User 2026-12-17: after "No Safe Route ..." a dimmed "No Safe Route - Use Caution" stays up until a plan finds a way (FarPlan.cs).
    // Pathfinder only advises: the driver may still find a way.
    private static volatile string? _noSafeFor;   // destination it is about; null = no line
    private static long _noSafeFromMs;            // shown once the big message is gone

    private static bool ReplanAllowed(string why, PathTarget target, float distToGoal)
    {
        string key = why + "|" + target.Name;
        if (_rpKey != key || distToGoal < _rpDist - 100f)
        {
            _rpKey = key;
            _rpDist = distToGoal;
            _rpCount = 0;
            _rpGaveUp = false;
        }
        if (_rpGaveUp)
            return false;
        if (++_rpCount > 3)
        {
            _rpGaveUp = true;
            string reason = why.Replace("Recalculating...", "").Trim();
            Log.Write($"Pathfinder: NO SAFE ROUTE to '{target.Name}': '{reason}' re-planned 3 times with no progress, {distToGoal:F0} m from the goal. Re-planning stopped for this reason until you get 100 m closer.");
            Toast($"No Safe Route - {reason}, {distToGoal:F0} m from the goal. Not recalculating again.", 8);
            Interlocked.Exchange(ref _noSafeFromMs, Environment.TickCount64 + 8000);
            _noSafeFor = target.Name;
            return false;
        }
        return true;
    }

    private static void RememberHazards(PathJob job, List<PathRules.Hazard> edges, long now)
    {
        bool newOnRoute = false;
        string? kind = null;
        FarRoute? fr = _farRoute;
        int fromI = 0;
        if (fr != null && job.Far != null)
            NearestPoint(fr.Points, job.VehiclePos, out fromI);
        var pts = new List<(Vector3D P, string Kind)>();
        foreach (PathRules.Hazard z in edges)
            { CautionSpot q = Spot(CellPoint(job, z.Row, z.Col, job.H[z.Row * PathCols + z.Col]), z.Kind, CircleRocks()); pts.Add((q.Pos, q.Kind)); }
        // Buildings and vehicles seen by the near scan are remembered too, so the long route goes round them (run 8: drove through buildings on the blue line).
        for (int bi = 0; bi < job.Blocked.Length; bi++)
            if (job.Blocked[bi] && !float.IsNaN(job.H[bi]))
                pts.Add((CellPoint(job, bi / PathCols, bi % PathCols, job.H[bi]), "Building"));
        // 2026-12-12: inside the arrival zone (or for a hazard within ZoneM of the goal) the near survey steers round
        // buildings; the long route is never re-planned for them (user: base at the end kept re-planning).
        PathTarget? goal = _target;
        bool inZone = goal != null && ReferenceEquals(_zoneTarget, goal);
        Vector3D hazardAt = default;
        foreach (var (p, zKind) in pts)
        {
            if (!_hazardKeys.Add(HazardKey(p)))
                continue;   // already known (4 m buckets)
            if (_knownHazards.Count >= HazardMax)
            {
                _hazardKeys.Remove(HazardKey(_knownHazards[0]));
                _knownHazards.RemoveAt(0);
            }
            _knownHazards.Add(p);
            _hazardVer++;
            if (!newOnRoute && fr != null && job.Far != null && !inZone && !(goal != null && (p - goal.Position).Length() < ZoneM))
            {
                double along = 0;
                for (int i = Math.Max(fromI, 1); i < fr.Points.Length && along < HazardRouteAheadM; i++)
                {
                    along += (fr.Points[i] - fr.Points[i - 1]).Length();
                    // Close by, the near line already steers round it; re-planning the long route there only
                    // moved the line's end every second (9th test: 5 re-plans in 4 s beside a steep bank).
                    if (along < HazardIgnoreNearM)
                        continue;
                    if (DistToSegment(p, fr.Points[i - 1], fr.Points[i]) < HazardOnRouteM)
                    {
                        newOnRoute = true;
                        kind = zKind;
                        hazardAt = p;
                        break;
                    }
                }
            }
        }
        // At most one hazard re-plan per HazardReplanGapMs: the long route stays put while you drive past.
        if (newOnRoute && _farReplanReason == null && now - _hazardReplanMs > HazardReplanGapMs)
        {
            _hazardReplanMs = now;
            _farReplanReason = $"Recalculating...  {kind} on the Route";
            WheelControl.CountReplan();   // metrics: route re-planned around a hazard
            // Diagnostic (2026-12-12): what is it and where? 17 of 18 "Building" re-plans on 12-11 were far from the goal.
            Log.Write($"Pathfinder: replan cause '{kind}' at {hazardAt.X:F0},{hazardAt.Y:F0},{hazardAt.Z:F0}, "
                + $"{(goal != null ? (hazardAt - goal.Position).Length() : -1):F0} m from the goal, {job.Flora} blocked cells in this scan "
                + $"({job.Blocked.Count(b => b)} blocked, ship '{job.Vehicle}').");
        }
    }

    /// <summary>For the long plan: 20 m cells near a known hazard are blocked (null if none).</summary>
    private static bool[]? FarBlocked(Vector3D origin, Vector3 fwd, Vector3 right, int startCol, int rows, int cols, float cell, int startRow = 0, double blockM = FarBlockM)
    {
        if (_knownHazards.Count == 0)
            return null;
        bool[]? blocked = null;
        int reach = (int)Math.Ceiling(blockM / cell);
        foreach (Vector3D h in _knownHazards)
        {
            Vector3 d = (Vector3)(h - origin);
            float fr = d.Dot(fwd) / cell, fc = d.Dot(right) / cell + startCol;
            int r0 = (int)MathF.Round(fr), c0 = (int)MathF.Round(fc);
            for (int r = r0 - reach; r <= r0 + reach; r++)
                for (int c = c0 - reach; c <= c0 + reach; c++)
                {
                    if (r < 0 || r >= rows || c < 0 || c >= cols || (Math.Abs(r - startRow) <= 1 && Math.Abs(c - startCol) <= 1))
                        continue;   // never block the vehicle's own cell (and its neighbours)
                    if (Sq0f((r - fr) * cell) + Sq0f((c - fc) * cell) > blockM * blockM)
                        continue;
                    blocked ??= new bool[rows * cols];
                    blocked[r * cols + c] = true;
                }
        }
        return blocked;
    }

    private static float Sq0f(float x) => x * x;

    // One sphere collider for the obstacle sweeps, made lazily per physics world and kept (as the game's
    // own SphereShapeEntityDetectorComponent does); released on world unload.
    private const float ObstacleSphereR = 1.2f;
    private static IPhysicsCollider? _sphere;
    private static IPhysics? _spherePhysics;

    /// <summary>Is a building or other vehicle (not flora) within ~1.2 m of this short downward sweep?</summary>
    private static bool ObstacleNear(IPhysics physics, Scene scene, HashSet<Entity> ship, Vector3D from, Vector3 sweep)
    {
        if (!ReferenceEquals(physics, _spherePhysics))
        {
            _sphere?.Dispose();
            _sphere = physics.AllocateCollider(new SphereColliderArgs(ObstacleSphereR));
            _spherePhysics = physics;
        }
        using Buffer<SweepQueryHit> hits = default;
        var args = new ColliderCastArgs { Transform = new WorldTransform(from), Direction = sweep, Collider = _sphere! };
        physics.CastCollider(hits, in args, CollisionPreset.Default);
        foreach (SweepQueryHit hit in hits.Data)
        {
            Entity? e = Entity.TryGetFromDataEntity((Scene: scene, Entity: hit.Body));
            if (e != null && !ship.Contains(e) && !IsFlora(e) && ObstacleKind(e) != null)
                return true;
        }
        return false;
    }

    /// <summary>Half the vehicle's width: the outermost wheel sideways from the hub centre, plus a tyre.</summary>
    private static float HalfWidthOf(List<(Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels.WheelCornerModuleComponent Wheel, Vector3D Pos)> wheels,
        Vector3D hub, Vector3 right, float wheelRadius)
    {
        float half = 0f;
        foreach (var (_, pos) in wheels)
            half = Math.Max(half, MathF.Abs(((Vector3)(pos - hub)).Dot(right)));
        float tyre = Math.Clamp(wheelRadius * 0.6f, 0.3f, 1.2f);
        return half > 0.1f ? half + tyre : 1.5f;
    }

    private static void ReleaseSphere()
    {
        try { _sphere?.Dispose(); } catch { }
        _sphere = null;
        _spherePhysics = null;
    }

    /// <summary>
    /// Blocked cells grown by half the vehicle's width, so the line only uses gaps the vehicle fits
    /// through. The start (under the vehicle) is never blocked.
    /// </summary>
    private static bool[] GrowBlocked(bool[] blocked, int cols, int rows, float halfWidthM, float cell, int startCol)
    {
        int reach = (int)MathF.Ceiling(halfWidthM / cell);
        if (reach <= 0)
            return blocked;
        var grown = (bool[])blocked.Clone();
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                if (!blocked[r * cols + c])
                    continue;
                for (int dr = -reach; dr <= reach; dr++)
                    for (int dc = -reach; dc <= reach; dc++)
                    {
                        int rr = r + dr, cc = c + dc;
                        if (rr < 0 || rr >= rows || cc < 0 || cc >= cols)
                            continue;
                        if ((dr * dr + dc * dc) * cell * cell > (halfWidthM + 0.5f * cell) * (halfWidthM + 0.5f * cell))
                            continue;
                        grown[rr * cols + cc] = true;
                    }
            }
        for (int r = 0; r <= 1 && r < rows; r++)
            grown[r * cols + startCol] = false;
        return grown;
    }

    private static double DistToSegment(Vector3D p, Vector3D a, Vector3D b)
    {
        Vector3D ab = b - a;
        double len2 = ab.LengthSquared();
        double t = len2 < 1e-6 ? 0 : Math.Clamp((p - a).Dot(ab) / len2, 0, 1);
        return (p - (a + ab * t)).Length();
    }
}
