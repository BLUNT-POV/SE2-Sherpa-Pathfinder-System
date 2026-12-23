using System.Collections.Concurrent;
using System.Text;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeGrids.Physicss;
using Keen.Game2.Simulation.Utils;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.GameSystems.Queries;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Memory;
using Keen.VRage.Physics;
using Keen.VRage.Physics.Queries;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// MEASURE ONLY (2026-12-06): a ray SCANNER. Once per vehicle per session (and again after a power
/// off -> on with Y), physics rays every 0.1 m from behind (rear view) and from the right side (side
/// view, front on the right) record the depth and the block each ray hits. Spread over the server
/// step (~3 ms per step) and logged when done, so a real-outline dial icon can be previewed before
/// anything is built. Nothing on screen uses it. Server/engine thread only.
/// </summary>
internal static partial class WheelControl
{
    private const float ScanRes = 0.1f;
    private const double ScanBudgetMs = 3.0;
    private const int ScanMaxCols = 400, ScanMaxRows = 200;

    private static readonly HashSet<CubeGridComponent> _outlined = new();
    private static readonly List<ScanJob> _scans = new();
    private static readonly Dictionary<CubeGridComponent, bool> _scanPowered = new();
    private static long _scanIds;

    private static volatile bool _rescanSeated;

    /// <summary>Finished outlines by the exact server grid, not its name: same-named vehicles swapped pictures (user
    /// 2026-12-23). Engine thread writes, UI thread reads; records are immutable.</summary>
    internal static readonly ConcurrentDictionary<CubeGridComponent, ScanShape> ScanShapes = new();

    /// <summary>The outline of the vehicle you sit in; null until its grid is locked and scanned.</summary>
    internal static ScanShape? SeatedScan()
    {
        SeatPose? pose = _seatPose;
        CubeGridComponent? grid = _lockedGrid;
        if (pose == null)
            return null;
        if (grid != null && ReferenceEquals(_lockedFor, pose))
            return ScanShapes.TryGetValue(grid, out ScanShape? shape) ? shape : null;
        // Not locked (yet): only a name that is unique among the scanned vehicles is safe.
        string? name = _seatedVehicle?.Name;
        ScanShape? only = null;
        foreach (ScanShape s in ScanShapes.Values)
            if (s.Vehicle == name)
            {
                if (only != null)
                    return null;
                only = s;
            }
        return only;
    }

    /// <summary>Forgets vehicles that are gone.</summary>
    private static void PruneScans()
    {
        foreach (CubeGridComponent g in ScanShapes.Keys)
            if (!Alive(g.Data)) ScanShapes.TryRemove(g, out _);
        foreach (CubeGridComponent g in _shapes.Keys)
            if (!Alive(g.Data)) _shapes.TryRemove(g, out _);
        _outlined.RemoveWhere(g => !Alive(g.Data));
        foreach (CubeGridComponent g in _scanPowered.Keys.Where(g => !Alive(g.Data)).ToList()) _scanPowered.Remove(g);
        foreach (CubeGridComponent g in _blockCounts.Keys.Where(g => !Alive(g.Data)).ToList()) _blockCounts.Remove(g);
    }

    private sealed class ScanJob
    {
        public required string Name;
        public required CubeGridComponent Grid;
        public required HashSet<Entity> Ship;
        public HashSet<Entity> Tires = new();
        public List<PictureItem> Items = new();
        // Vehicle frame stored in GRID-LOCAL space, so driving during the scan doesn't smear it.
        public Vector3 OriginL, LeftL, UpL, FwdL;
        public float LMin, LMax, UMin, UMax, FMin, FMax;
        public int View; // 0 rear, 1 side
        public int Index;
        public int[] Cols = new int[2], Rows = new int[2];
        public float[][] Depth = new float[2][];
        public string?[][] Block = new string?[2][];
        public long StartedTs;
        public double BusyMs;
        public int Steps, Rays;
    }

    /// <summary>Logs bounds + wheels, then queues the ray scan.</summary>
    private static void LogOutline(CubeGridComponent grid, Vector3D origin, Vector3 up, Vector3 forward, Vector3 left,
        List<(WheelCornerModuleComponent Wheel, Vector3D Pos)> wheels, string name)
    {
        const float half = 0.125f;
        float lMin = float.MaxValue, lMax = float.MinValue, uMin = float.MaxValue, uMax = float.MinValue, fMin = float.MaxValue, fMax = float.MinValue;
        int blocks = 0;
        grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            BoundingBoxI a = b.AABB;
            Vector3 p0 = (Vector3)(grid.GetWorldTransform(a.Min).Position - origin);
            Vector3 p1 = (Vector3)(grid.GetWorldTransform(a.Max).Position - origin);
            void Grow(float x, float y, ref float mn, ref float mx) { mn = Math.Min(mn, Math.Min(x, y) - half); mx = Math.Max(mx, Math.Max(x, y) + half); }
            Grow(p0.Dot(left), p1.Dot(left), ref lMin, ref lMax);
            Grow(p0.Dot(up), p1.Dot(up), ref uMin, ref uMax);
            Grow(p0.Dot(forward), p1.Dot(forward), ref fMin, ref fMax);
            blocks++;
        }, includeSubgrids: false);
        if (blocks == 0)
            return;
        Log.Write($"Outline '{name}': {blocks} blocks, width {lMax - lMin:F2} m (left {lMax:F2} .. right {lMin:F2}), "
            + $"height {uMax - uMin:F2} m (up {uMin:F2} .. {uMax:F2} from hub centre), length {fMax - fMin:F2} m (back {fMin:F2} .. front {fMax:F2}).");
        foreach (var (w, pos) in wheels)
        {
            Vector3 p = (Vector3)((w.WheelEntity?.Data.GetWorldTransform().Position ?? pos) - origin);
            Log.Write($"Outline '{name}' wheel: left {p.Dot(left):F2} up {p.Dot(up):F2} forward {p.Dot(forward):F2} radius {w.WheelRadius:F2}");
        }
        // Margins: subgrids (turrets on rotors) are not in the block walk, so leave room, most on top.
        lMin -= 0.5f; lMax += 0.5f; fMin -= 0.5f; fMax += 0.5f; uMin = Math.Min(uMin, -wheels.Select(w => w.Wheel.WheelRadius).DefaultIfEmpty(0f).Max()) - 0.2f; uMax += 2.5f;
        var wt = grid.Data.GetWorldTransform();
        Vector3 o = CubeGridCoords.WorldToLocal(origin, wt);
        var job = new ScanJob
        {
            Name = name, Grid = grid, Ship = new HashSet<Entity>(grid.GetAllGridsInShip()),
            OriginL = o,
            LeftL = CubeGridCoords.WorldToLocal(origin + left, wt) - o,
            UpL = CubeGridCoords.WorldToLocal(origin + up, wt) - o,
            FwdL = CubeGridCoords.WorldToLocal(origin + forward, wt) - o,
            LMin = lMin, LMax = lMax, UMin = uMin, UMax = uMax, FMin = fMin, FMax = fMax,
            StartedTs = System.Diagnostics.Stopwatch.GetTimestamp(),
        };
        int rows = Math.Min(ScanMaxRows, (int)Math.Ceiling((uMax - uMin) / ScanRes));
        job.Rows[0] = job.Rows[1] = rows;
        job.Cols[0] = Math.Min(ScanMaxCols, (int)Math.Ceiling((lMax - lMin) / ScanRes));
        job.Cols[1] = Math.Min(ScanMaxCols, (int)Math.Ceiling((fMax - fMin) / ScanRes));
        for (int v = 0; v < 2; v++)
        {
            job.Depth[v] = new float[rows * job.Cols[v]];
            job.Block[v] = new string?[rows * job.Cols[v]];
        }
        // Tyres are their own physics bodies (1st scan 2026-12-06 showed only the wheel mounts).
        foreach (var (w, _) in wheels)
            if (w.WheelEntity is { } tyre) { job.Ship.Add(tyre); job.Tires.Add(tyre); }
        try
        {   // Every wheel module on the vehicle, not only the registered ones (the buggy's spare wheel).
            grid.VisitAllBlocksWithComponent<WheelCornerModuleComponent>(w =>
            {
                if (w.WheelEntity is { } tyre) { job.Ship.Add(tyre); job.Tires.Add(tyre); }
            }, includeSubgrids: true);
        }
        catch (Exception ex) { Log.Write($"Scan '{name}': wheel walk failed ({ex.GetType().Name}), registered wheels only."); }
        try { job.Items = CollectBlocks(grid, job.Tires, origin, up, forward, left); }
        catch (Exception ex) { job.Items.Clear(); Log.Write($"Picture '{name}': blocks not readable ({ex.GetType().Name}: {ex.Message}), the outline stays."); }
        PruneScans();
        _scans.RemoveAll(j => ReferenceEquals(j.Grid, grid));
        _scans.Add(job);
        Log.Write($"Scan '{name}' started: rear {job.Cols[0]} x {rows}, side {job.Cols[1]} x {rows} rays at {ScanRes} m.");
    }

    /// <summary>Called from the server step: fires rays for the queued scans within the time budget.</summary>
    private static void StepScans(Scene scene)
    {
        if (_scans.Count == 0)
            return;
        var job = _scans[0];
        if (!Alive(job.Grid.Data))
        {
            Log.Write($"Scan '{job.Name}' dropped: vehicle gone.");
            _scans.RemoveAt(0);
            return;
        }
        IPhysics? physics = Sessions.Server?.Get<IPhysics>();
        if (physics == null)
            return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var wt = job.Grid.Data.GetWorldTransform();
        Vector3D Point(float l, float u, float f) => CubeGridCoords.LocalToWorld(job.OriginL + job.LeftL * l + job.UpL * u + job.FwdL * f, wt);
        Vector3D zero = CubeGridCoords.LocalToWorld(job.OriginL, wt);
        job.Steps++;
        while (job.View < 2)
        {
            int cols = job.Cols[job.View], rows = job.Rows[job.View];
            if (job.Index >= cols * rows) { job.View++; job.Index = 0; continue; }
            int r = job.Index / cols, c = job.Index % cols;
            float u = job.UMax - (r + 0.5f) * ScanRes;
            Vector3D start, dir;
            float len;
            if (job.View == 0)
            {   // Rear view: picture left = vehicle's left side; ray from behind towards the front.
                float l = job.LMax - (c + 0.5f) * ScanRes;
                start = Point(l, u, job.FMin);
                len = job.FMax - job.FMin;
                dir = Point(l, u, job.FMax) - start;
            }
            else
            {   // Side view from the right: picture left = back, right = front; ray towards the left.
                float f = job.FMin + (c + 0.5f) * ScanRes;
                start = Point(job.LMin, u, f);
                len = job.LMax - job.LMin;
                dir = Point(job.LMax, u, f) - start;
            }
            CastOne(physics, scene, job, start, dir, len, out job.Depth[job.View][job.Index], out job.Block[job.View][job.Index]);
            job.Rays++;
            job.Index++;
            if ((job.Rays & 15) == 0 && System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds > ScanBudgetMs)
                break;
        }
        job.BusyMs += System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (job.View >= 2)
        {
            _scans.RemoveAt(0);
            LogScan(job);
            PublishScan(job);
        }
    }

    private static void CastOne(IPhysics physics, Scene scene, ScanJob job, Vector3D start, Vector3D dir, float len,
        out float depth, out string? block)
    {
        depth = float.NaN;
        block = null;
        using Buffer<SweepQueryHit> hits = default;
        var args = new RayCastArgs { Position = start, Direction = (Vector3)dir };
        physics.CastRay(hits, in args, CollisionPreset.Default);
        double best = double.MaxValue;
        SweepQueryHit bestHit = default;
        Entity? bestEntity = null, other = null;
        double otherBest = double.MaxValue;
        foreach (SweepQueryHit hit in hits.Data)
        {
            if (hit.Fraction >= best)
                continue;
            Entity? e = Entity.TryGetFromDataEntity((Scene: scene, Entity: hit.Body));
            if (e == null)
                continue;
            if (!job.Ship.Contains(e))
            {   // Diagnostic: other bodies inside the scan box (turret barrels as separate parts? terrain).
                if (hit.Fraction < otherBest) { otherBest = hit.Fraction; other = e; }
                continue;
            }
            best = hit.Fraction;
            bestHit = hit;
            bestEntity = e;
        }
        if (bestEntity == null)
        {
            if (other != null)
                try { block = "X:" + (other.ToString() ?? "?"); } catch { block = "X:?"; }
            return;
        }
        if (job.Tires.Contains(bestEntity))
        {
            depth = (float)(best * len);
            block = "Tyre";
            return;
        }
        depth = (float)(best * len);
        try
        {
            Entity? b = bestEntity.TryGet<GridPhysicsComponent>()?.TryGetBlockFromHit(bestHit.SubCollider, bestHit.Position, bestHit.Normal);
            block = b?.TryGet<CubeBlockComponent>()?.Definition.DebugNameShort ?? "?";
        }
        catch { block = "?"; }
    }

    private static char TypeChar(string? block)
    {
        if (block == null) return '.';
        if (block.StartsWith("X:")) return 'X';
        if (block == "Tyre") return 'O';
        if (block.Contains("Window", StringComparison.OrdinalIgnoreCase) || block.Contains("Glass", StringComparison.OrdinalIgnoreCase)) return 'W';
        // Block name only (before "_"): the interior turret's definition type is also "...GatlingTurret..." (2026-12-06).
        string model = block.Split('_')[0];
        // Interior turret: no drawing of its own - the Gatling art, scaled to its smaller scanned size (user 2026-12-06).
        if (model.StartsWith("InteriorTurret", StringComparison.OrdinalIgnoreCase)) return 'I';   // Gatling art, whole art inside the dome (user 2026-12-06: looked big)
        if (model.StartsWith("GatlingTurret", StringComparison.OrdinalIgnoreCase)) return 'G';
        if (model.StartsWith("RocketTurret", StringComparison.OrdinalIgnoreCase) || model.StartsWith("MissileTurret", StringComparison.OrdinalIgnoreCase)) return 'M';
        if (block.Contains("Turret", StringComparison.OrdinalIgnoreCase)) return 'T';
        return '#';
    }

    /// <summary>Turns the finished scan into the dial outline (ground and other bodies dropped, turrets drawn).</summary>
    private static void PublishScan(ScanJob job)
    {
        try
        {
            ScanView View(int v)
            {
                int cols = job.Cols[v], rows = job.Rows[v];
                var g = new char[rows, cols];
                for (int r = 0; r < rows; r++)
                    for (int c = 0; c < cols; c++)
                    {
                        char t = TypeChar(job.Block[v][r * cols + c]);
                        g[r, c] = t switch { 'X' => '.', 'T' => '#', _ => t };   // X = ground / other bodies; other turrets = scanned shape
                    }
                // Rear: the column of the centreline (left 0); side: the column of forward 0 (Physics Overlay). Both: the row of height 0.
                ScanView trimmed = ScanOutline.Trim(g, v == 0 ? job.LMax / ScanRes : -job.FMin / ScanRes, job.UMax / ScanRes);
                return ScanOutline.PlaceTurrets(trimmed, rear: v == 0);
            }
            var shape = new ScanShape(job.Name, View(0), View(1), Interlocked.Increment(ref _scanIds),
                new ScanFrame(job.OriginL, job.LeftL, job.UpL, job.FwdL));
            ScanShapes[job.Grid] = shape;
            Log.Write($"Scan '{job.Name}' outline ready: rear {shape.Rear.Cols} x {shape.Rear.Rows}, side {shape.Side.Cols} x {shape.Side.Rows} cells.");
            DrawSolid(job.Grid, shape, job.Items);
        }
        catch (Exception ex)
        {
            Log.Write($"Scan '{job.Name}' outline failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void LogScan(ScanJob job)
    {
        double wall = System.Diagnostics.Stopwatch.GetElapsedTime(job.StartedTs).TotalMilliseconds;
        Log.Write($"Scan '{job.Name}' took {job.BusyMs:F0} ms of work over {job.Steps} steps ({wall / 1000:F1} s), {job.Rays} rays, "
            + $"{job.BusyMs * 1000 / Math.Max(1, job.Rays):F1} us per ray.");
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        for (int v = 0; v < 2; v++)
        {
            string view = v == 0 ? "rear" : "side";
            int cols = job.Cols[v], rows = job.Rows[v];
            float[] d = job.Depth[v];
            string?[] blk = job.Block[v];
            // Trim empty rows/columns around the hits.
            int r0 = rows, r1 = -1, c0 = cols, c1 = -1;
            float dMin = float.MaxValue, dMax = float.MinValue;
            var names = new Dictionary<string, int>();
            for (int i = 0; i < d.Length; i++)
            {
                if (blk[i] is { } bn && bn.StartsWith("X:")) { string xn = bn.Length > 70 ? bn[..70] : bn; names[xn] = names.TryGetValue(xn, out int xk) ? xk + 1 : 1; }
                if (blk[i] == null) continue;
                int r = i / cols, c = i % cols;
                r0 = Math.Min(r0, r); r1 = Math.Max(r1, r); c0 = Math.Min(c0, c); c1 = Math.Max(c1, c);
                if (float.IsNaN(d[i])) continue;
                dMin = Math.Min(dMin, d[i]); dMax = Math.Max(dMax, d[i]);
                string n = blk[i] ?? "?";
                names[n] = names.TryGetValue(n, out int k) ? k + 1 : 1;
            }
            if (r1 < 0)
            {
                Log.Write($"Scan '{job.Name}' {view}: no hits.");
                continue;
            }
            float step = Math.Max(0.05f, (dMax - dMin) / 35f);
            float left0 = v == 0 ? job.LMax - c0 * ScanRes : job.FMin + c0 * ScanRes;
            Log.Write($"Scan '{job.Name}' {view}: {c1 - c0 + 1} x {r1 - r0 + 1} cells of {ScanRes} m, top row at up {job.UMax - r0 * ScanRes:F2}, "
                + $"first column at {(v == 0 ? "left" : "forward")} {left0:F2}; depth = {dMin:F2} + digit x {step:F2} m from the "
                + $"{(v == 0 ? "back" : "right side")}.");
            Log.Write($"Scan '{job.Name}' {view} blocks: " + string.Join(", ", names.OrderByDescending(p => p.Value).Take(25).Select(p => $"{p.Key} {p.Value}")));
            var depthLine = new StringBuilder();
            var typeLine = new StringBuilder();
            for (int r = r0; r <= r1; r++)
            {
                depthLine.Clear();
                for (int c = c0; c <= c1; c++)
                {
                    int i = r * cols + c;
                    depthLine.Append(float.IsNaN(d[i]) ? '.' : digits[Math.Clamp((int)((d[i] - dMin) / step), 0, 35)]);
                }
                Log.Write($"Scan '{job.Name}' {view} depth |{depthLine}|");
            }
            for (int r = r0; r <= r1; r++)
            {
                typeLine.Clear();
                for (int c = c0; c <= c1; c++)
                    typeLine.Append(TypeChar(blk[r * cols + c]));
                Log.Write($"Scan '{job.Name}' {view} type |{typeLine}|");
            }
        }
    }
}
