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

/// <summary>
/// HAZARD CIRCLE (user decision 2026-12-14): besides the strip along the route, a 200 m radius around the vehicle
/// is scanned at all times - on route or off, with or without a GPS destination - so a sinkhole BESIDE the route
/// gets bars too. 2 m squares on a 201 x 201 grid. Within 80 m: straight-down probes (re-probed every cycle; a miss
/// = ground not loaded -> height map). 80-200 m: planet height map only, computed once and kept. The grid moves in
/// whole squares when the vehicle is 20 m from its centre; only uncovered squares are read. Own budget per step.
/// After the scan the hazard search runs 8 rows at a time over several steps (user 2026-12-14: it took 4-7 ms in one).
/// Same hazard rules, look (HazardShape: rim, net, guard rail) and CAUTION notices as the strip.
/// Advisory only; does not feed long-route re-plans.
/// </summary>
internal static partial class WheelControl
{
    private const int CircleN = 201, CircleMid = CircleN / 2;   // 400 m across, centre square
    private const float CircleR = 200f, CircleProbeR = 80f;
    private const double CircleShiftM = 20.0, CircleResetM = 1000.0;
    private const double CircleBudgetMs = 1.5;
    private const int CircleMarkersMax = 12;

    private sealed class Circle
    {
        public required string Vehicle;
        public Vector3D Origin;                   // centre square (CircleMid, CircleMid), on the frame plane
        public Vector3D FrameStart;               // where the frame was made (reset after CircleResetM: the planet curves)
        public Vector3 Fwd, Right, Up;            // fixed level frame
        public float[] H = new float[CircleN * CircleN];
        public byte[] Src = new byte[CircleN * CircleN];   // 0 unknown, 1 probe, 2 height map, 3 nothing found
        public bool[] Cov = new bool[CircleN * CircleN];   // a building / vehicle stands on the square
        public VoxelPlanetComponent? Planet;
        public float Voxel = 1f;
        public Vector3D PlanetCentre;
        public double MapOffSum;                  // (probe height - map height + distance to planet centre), summed
        public int MapOffN;
        // the cycle in progress
        public int Index;
        public HashSet<Entity>? Ship;
        public int VehR, VehC;                    // vehicle square at cycle start
        public int Probed, Mapped, Empty, Steps;
        public double BusyMs;
        public long CycleStartMs;
        // the hazard search after the scan, in row bands over several steps (-1 = not searching)
        public int FindRow = -1, FindSteps;
        public List<PathRules.Hazard> FindEdges = new();
        public double FindMs, FindMaxMs;
    }

    private sealed record CircleMarkers(PathMarker[] Markers, HazardDraw Draw, long AtMs);

    private static Circle? _circle;
    private static volatile CircleMarkers? _circleMarkers;
    private static long _circleLogMs;

    private static void ClearCircle() { _circle = null; _circleMarkers = null; _cautionCircle = Array.Empty<CautionSpot>(); }

    private static Vector3D CirclePoint(Circle k, float r, float c, float up)
        => k.Origin + (Vector3D)(k.Fwd * ((r - CircleMid) * PathRules.Cell) + k.Right * ((c - CircleMid) * PathRules.Cell) + k.Up * up);

    /// <summary>Server step (from PathStep, after the ON / powered gate, before any destination logic).</summary>
    private static void CircleStep(Vehicle v, CubeGridComponent grid, Scene scene, Vector3D ground, Vector3 forward, Vector3 skyUp,
        float wheelRadius, VehicleLimits limits, List<(WheelCornerModuleComponent Wheel, Vector3D Pos)> wheels, long now)
    {
        if (!(limits.NoseUp > 1f && limits.NoseDown > 1f && limits.Left > 1f && limits.Right > 1f))
            return;
        IPhysics? physics = Sessions.Server?.Get<IPhysics>();
        if (physics == null)
            return;
        Circle? k = _circle;
        if (k != null && (k.Vehicle != v.Name || (ground - k.FrameStart).LengthSquared() > CircleResetM * CircleResetM))
            k = null;   // another vehicle, or far from where the frame was made: a fresh grid
        if (k == null)
        {
            Vector3 fwd = forward - skyUp * forward.Dot(skyUp);
            if (fwd.LengthSquared() < 0.01f)
                return;
            fwd = Vector3.Normalize(fwd);
            k = new Circle { Vehicle = v.Name, Origin = ground, FrameStart = ground, Fwd = fwd, Up = skyUp, Right = Vector3.Cross(fwd, skyUp) };
            for (int i = 0; i < k.H.Length; i++) k.H[i] = float.NaN;
            k.Planet = NearestPlanet(ground, out k.Voxel);
            if (k.Planet != null)
                k.PlanetCentre = k.Planet.Data.GetWorldTransform().Position;
            _circle = k;
        }
        if (k.FindRow >= 0)
        {   // the scan is done: search it for hazards, a band of rows at a time (user 2026-12-14: LAG)
            CircleFindStep(k, ground, forward, skyUp, wheelRadius, limits, now);
            return;
        }
        if (k.Ship == null)
        {   // a new cycle: move the grid if the vehicle left the middle, then scan from the vehicle's square
            Vector3 d = (Vector3)(ground - k.Origin);
            int sr = (int)MathF.Round(d.Dot(k.Fwd) / PathRules.Cell), sc = (int)MathF.Round(d.Dot(k.Right) / PathRules.Cell);
            if ((sr * sr + sc * sc) * PathRules.Cell * PathRules.Cell > CircleShiftM * CircleShiftM)
                ShiftCircle(k, sr, sc);
            d = (Vector3)(ground - k.Origin);
            k.VehR = CircleMid + (int)MathF.Round(d.Dot(k.Fwd) / PathRules.Cell);
            k.VehC = CircleMid + (int)MathF.Round(d.Dot(k.Right) / PathRules.Cell);
            var ship = new HashSet<Entity>(grid.GetAllGridsInShip());
            foreach (var (w, _) in wheels)
                if (w.WheelEntity is { } tyre)
                    ship.Add(tyre);
            k.Ship = ship;
            k.Index = 0;
            k.Probed = k.Mapped = k.Empty = k.Steps = 0;
            k.BusyMs = 0;
            k.CycleStartMs = now;
        }
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        k.Steps++;
        float probeSq = CircleProbeR * CircleProbeR / (PathRules.Cell * PathRules.Cell);
        float outerSq = CircleR * CircleR / (PathRules.Cell * PathRules.Cell);
        int n = CircleN * CircleN, work = 0;
        while (k.Index < n)
        {
            int i = k.Index++;
            int r = i / CircleN, c = i % CircleN;
            int dr = r - CircleMid, dc = c - CircleMid;
            if (dr * dr + dc * dc > outerSq)
                continue;   // outside the circle round the grid centre
            int vr = r - k.VehR, vc = c - k.VehC;
            if (vr * vr + vc * vc <= probeSq)
            {
                float raw = GroundBelow(physics, scene, k.Ship!, CirclePoint(k, r, c, RayAbove), -k.Up, out float top);
                work++;
                if (!float.IsNaN(raw))
                {
                    k.H[i] = raw;
                    k.Src[i] = 1;
                    k.Cov[i] = !float.IsNaN(top) && top > raw + 0.8f;   // a grid stands here (flora is looked through)
                    k.Probed++;
                    if (k.Planet != null && k.MapOffN < 16 && float.IsNaN(top))
                    {   // probe vs map: learns the offset that turns map heights into frame heights
                        Vector3D at = CirclePoint(k, r, c, raw);
                        float m = MapHeight(k.Planet, at, k.Voxel, 0, false);
                        if (float.IsFinite(m)) { k.MapOffSum += raw - m + PlaneRadius(k, r, c); k.MapOffN++; }
                    }
                }
                else if (k.Src[i] != 1)
                    MapSquare(k, i, r, c);   // ground not loaded for physics: the height map
            }
            else if (k.Src[i] == 0)
            {
                MapSquare(k, i, r, c);
                work++;
            }
            if ((work & 7) == 7 && System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds > CircleBudgetMs)
                break;
        }
        k.BusyMs += System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        NoteScanStep(System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        NotePiece(LagPiece.Rays, System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
        if (k.Index < n)
            return;
        k.Ship = null;   // scan done; the hazard search runs next, then a new cycle starts
        k.FindRow = 0;
        k.FindEdges = new List<PathRules.Hazard>();
        k.FindMs = k.FindMaxMs = 0;
        k.FindSteps = 0;
    }

    /// <summary>Hazard search on the finished scan, 8 rows at a time within the circle's step budget; the last step builds the look.</summary>
    private static void CircleFindStep(Circle k, Vector3D ground, Vector3 forward, Vector3 skyUp, float wheelRadius, VehicleLimits limits, long now)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        float descend = Math.Min(limits.NoseDown, 35f);
        float dropM = Math.Max(1.5f, 1.5f * wheelRadius);
        float bigDrop = Math.Max(4f, 3f * dropM);
        float wallDeg = Math.Min(75f, Math.Max(descend + 15f, 0.9f * limits.NoseDown));
        k.FindSteps++;
        while (k.FindRow < CircleN)
        {
            int to = Math.Min(CircleN, k.FindRow + 8);
            // maxHoleRow -1: a gap is never called a hole here (gaps are filled from the height map; a leftover gap
            // is unknown ground). Holes are found by their walls.
            PathRules.FindHazards(k.H, CircleN, CircleN, bigDrop, wallDeg, 1, k.FindEdges, maxHoleRow: -1,
                bankDeg: 0.9f * Math.Min(limits.Left, limits.Right), covered: k.Cov, rowFrom: k.FindRow, rowTo: to);
            k.FindRow = to;
            if (System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds > CircleBudgetMs)
                break;
        }
        double ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        k.FindMs += ms;
        if (ms > k.FindMaxMs) k.FindMaxMs = ms;
        NotePiece(LagPiece.Search, ms);
        if (k.FindRow < CircleN)
        {
            NoteScanStep(ms);
            return;
        }
        k.FindRow = -1;   // the next step starts a new scan cycle
        CircleHazards(k, k.FindEdges, bigDrop, PathRules.Cell * MathF.Tan(0.6f * wallDeg * MathF.PI / 180f), ground, forward, skyUp, now, limits.NoseUp, SideEasy * Math.Min(limits.Left, limits.Right));
        NoteScanStep(System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
    }

    /// <summary>
    /// Distance from the planet centre to the frame-plane point of a square. Map heights are taken as heights above
    /// a base radius, so frame height = offset + map - this (keeps far squares right where the plane leaves the
    /// curved ground; the CIRCLE log shows the probe-vs-map spread to check it).
    /// </summary>
    private static float PlaneRadius(Circle k, int r, int c)
        => k.Planet == null ? 0f : (float)(CirclePoint(k, r, c, 0f) - k.PlanetCentre).Length();

    private static void MapSquare(Circle k, int i, int r, int c)
    {
        if (k.Planet == null || k.MapOffN == 0)
        {
            if (k.Planet == null) { k.Src[i] = 3; k.Empty++; }
            return;   // no probe yet to learn the offset from: try again next cycle
        }
        float m = MapHeight(k.Planet, CirclePoint(k, r, c, 0f), k.Voxel, 0, true);
        if (float.IsFinite(m))
        {
            k.H[i] = (float)(k.MapOffSum / k.MapOffN + m - PlaneRadius(k, r, c));
            k.Src[i] = 2;
            k.Cov[i] = false;
            k.Mapped++;
        }
        else { k.Src[i] = 3; k.Empty++; }
    }

    /// <summary>Move the grid by whole squares (same frame): known squares are kept, the new edge is unknown.</summary>
    private static void ShiftCircle(Circle k, int sr, int sc)
    {
        int n = CircleN * CircleN;
        var h = new float[n];
        var src = new byte[n];
        var cov = new bool[n];
        for (int r = 0; r < CircleN; r++)
            for (int c = 0; c < CircleN; c++)
            {
                int orw = r + sr, oc = c + sc, i = r * CircleN + c;
                if (orw >= 0 && orw < CircleN && oc >= 0 && oc < CircleN)
                {
                    int o = orw * CircleN + oc;
                    h[i] = k.H[o]; src[i] = k.Src[o]; cov[i] = k.Cov[o];
                }
                else
                    h[i] = float.NaN;
            }
        k.H = h; k.Src = src; k.Cov = cov;
        k.Origin += (Vector3D)(k.Fwd * (sr * PathRules.Cell) + k.Right * (sc * PathRules.Cell));
    }

    /// <summary>Hazards on the whole circle (edges from CircleFindStep): rim / net / guard rail; CAUTION like the strip.</summary>
    private static void CircleHazards(Circle k, List<PathRules.Hazard> edges, float bigDrop, float wallStepM, Vector3D ground, Vector3 forward, Vector3 skyUp, long now, float noseUp, float sideDeg)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        HazardDraw look = HazardShape.Build(k.H, CircleN, CircleN, edges, (r, c, u) => CirclePoint(k, r, c, u), k.Up, k.VehR, k.VehC, bigDrop, wallStepM, known: _circleMarkers?.Draw.Rocks);
        string rockNote = HazardShape.RockNote;
        float climbDeg = Math.Min(ClimbLimitOf(k.Vehicle, noseUp), sideDeg);   // steep to climb, or to cross sideways
        look = look with { Steep = SteepSlope.Outline(k.H, CircleN, CircleN, edges, look.Rocks, k.Cov, climbDeg, (r, c, u) => CirclePoint(k, r, c, u), k.VehR, k.VehC) };
        double shapeMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        NotePiece(LagPiece.Shape, shapeMs);
        edges.Sort((a, b) => Sq(a.Row - k.VehR, a.Col - k.VehC).CompareTo(Sq(b.Row - k.VehR, b.Col - k.VehC)));
        var kept = new List<PathRules.Hazard>();
        foreach (PathRules.Hazard z in edges)
        {
            if (kept.Any(q => Math.Abs(q.Row - z.Row) <= 5 && Math.Abs(q.Col - z.Col) <= 5))
                continue;   // one bar per hazard (edges within 10 m merge), like the strip
            kept.Add(z);
            if (kept.Count >= CircleMarkersMax)
                break;
        }
        Vector3 vfwd = forward - skyUp * forward.Dot(skyUp);
        vfwd = vfwd.LengthSquared() > 0.01f ? Vector3.Normalize(vfwd) : k.Fwd;
        var markers = new List<PathMarker>();
        float nearest = float.NaN;
        foreach (PathRules.Hazard z in kept)
        {
            Vector3 toward = Vector3.Normalize(k.Fwd * z.DirRow + k.Right * z.DirCol);
            Vector3D pos = CirclePoint(k, z.Row, z.Col, k.H[z.Row * CircleN + z.Col]) + (Vector3D)(toward * 1f);
            markers.Add(new PathMarker(pos, toward, k.Up, z.Hole));
            Vector3 rel = (Vector3)(pos - ground);
            float aheadM = rel.Dot(vfwd), sideM = MathF.Abs(rel.Dot(Vector3.Cross(vfwd, skyUp)));
            if (float.IsNaN(nearest)) nearest = MathF.Sqrt(aheadM * aheadM + sideM * sideM);
        }
        _circleMarkers = new CircleMarkers(markers.ToArray(), look, now);
        // CAUTION: CautionRule.cs, from every edge square.
        _cautionCircle = edges.Select(z => Spot(CirclePoint(k, z.Row, z.Col, k.H[z.Row * CircleN + z.Col]), z.Kind, look.Rocks)).ToArray();
        if (now - _circleLogMs > 5000)
        {
            _circleLogMs = now;
            int probe = 0, map = 0, none = 0;
            foreach (byte s in k.Src) { if (s == 1) probe++; else if (s == 2) map++; else if (s == 3) none++; }
            // probe vs map check (does the height map follow the probed ground here?): spread over a few probed squares
            string check = "";
            if (k.Planet != null && k.MapOffN > 0)
            {
                var diffs = new List<float>();
                for (int r = CircleMid - 40; r <= CircleMid + 40 && diffs.Count < 40; r += 8)
                    for (int c = CircleMid - 40; c <= CircleMid + 40; c += 8)
                    {
                        int i = r * CircleN + c;
                        if (k.Src[i] != 1) continue;
                        float m = MapHeight(k.Planet, CirclePoint(k, r, c, k.H[i]), k.Voxel, 0, false);
                        if (float.IsFinite(m)) diffs.Add((float)(k.MapOffSum / k.MapOffN + m - PlaneRadius(k, r, c)) - k.H[i]);
                    }
                if (diffs.Count >= 4)
                    check = $", map vs probe {diffs.Min():F1}..{diffs.Max():F1} m at {diffs.Count} squares";
            }
            Log.Write($"Pathfinder CIRCLE '{k.Vehicle}': squares probed {probe} / map {map} / nothing {none} (this cycle probed {k.Probed}, mapped {k.Mapped}), "
                + $"{k.BusyMs:F1} ms over {k.Steps} steps ({now - k.CycleStartMs} ms), hazards {edges.Count} edge squares -> {markers.Count} hazards"
                + (float.IsNaN(nearest) ? "" : $" (nearest {nearest:F0} m)")
                + $", find {k.FindMs:F1} ms over {k.FindSteps} steps (max step {k.FindMaxMs:F1} ms), shape {shapeMs:F1} ms "
                + $"(rim {look.Rim.Length / 2}, mesh {look.Mesh.Length / 2}, rail {look.Rail.Length / 2}, difficult ground {look.Steep.Length / 2} dashes over {climbDeg:F0} deg){check}; rocks: {(rockNote.Length > 0 ? rockNote : "none")}");
        }
    }

    private static int Sq(int a, int b) => a * a + b * b;

    /// <summary>The rocks the circle draws now (the strip leaves those to it).</summary>
    private static HazardRock[]? CircleRocks()
        => _circleMarkers is { } cm && Environment.TickCount64 - cm.AtMs <= 5000 ? cm.Draw.Rocks : null;

    /// <summary>Client: circle hazard look (kept 5 s), skipping what lies inside the strip's survey (drawn by the strip).</summary>
    private static void DrawCircleMarkers(Keen.Game2.Client.GameSystems.UI3D.UI3DSessionComponent ui, HazardArea? strip)
    {
        CircleMarkers? cm = _circleMarkers;
        if (cm == null || Environment.TickCount64 - cm.AtMs > 5000)
            return;
        DrawHazards(ui, cm.Draw, strip);
        if (cm.Draw.Rim.Length > 0)
            FirstFire("circle-hazard-draw", $"Pathfinder circle hazard rim drawn ({cm.Draw.Rim.Length / 2} segments, mesh {cm.Draw.Mesh.Length / 2}, rail {cm.Draw.Rail.Length / 2}).");
    }
}
