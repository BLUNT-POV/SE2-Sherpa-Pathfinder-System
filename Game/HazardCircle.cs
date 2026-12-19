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
using Keen.VRage.Physics.Data;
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
/// DRAWN ONCE (user 2026-12-18: the lines crawled like marching ants): the ground of a square is read from far and once more
/// sharply; after that only a real change (digging, over 1 m, seen twice) counts. The limits are fixed per vehicle. The lines
/// belong to fixed 16 m tiles (TileLine.cs): a tile is drawn when its ground is known, once more when all of it has been
/// read sharply, and then stays as it is until its ground changes.
/// </summary>
internal static partial class WheelControl
{
    private const int CircleN = 201, CircleMid = CircleN / 2;   // 400 m across, centre square
    private const float CircleR = 200f, CircleProbeR = 80f;
    private const double CircleShiftM = 20.0, CircleResetM = 1000.0, CircleHighM = 80.0;
    private const double CircleBudgetMs = 1.5;
    private const int CircleMarkersMax = 12;
    private const long CircleKeepMs = 15000;   // markers stay on screen this long without a finished scan
    private const int TileMargin = 6;          // squares round a tile that must be known too before it is drawn
    private const float SameGroundM = 0.3f, DugM = 1f;

    private sealed class Circle
    {
        public required string Vehicle;
        public Vector3D Origin;                   // centre square (CircleMid, CircleMid), on the frame plane
        public Vector3D FrameStart;               // where the frame was made (reset after CircleResetM: the planet curves)
        public Vector3 Fwd, Right, Up;            // fixed level frame
        public float[] H = new float[CircleN * CircleN];
        public byte[] Src = new byte[CircleN * CircleN];   // 0 unknown, 1 probe, 2 height map, 3 nothing found
        public bool[] Cov = new bool[CircleN * CircleN];   // a building / vehicle stands on the square
        public byte[] Chg = new byte[CircleN * CircleN];   // readings in a row that differ from H
        public int AbsR, AbsC;                    // squares the grid has moved since the first one
        public bool Cycled;                       // one whole scan done in this frame
        // what is drawn, by tile (world points: they stay when the grid or its frame changes)
        public Dictionary<(int R, int C), HazardTile> Tiles = new();
        public List<HazardRock> Rocks = new();
        public HashSet<(int R, int C)> Dug = new();   // tiles whose ground changed
        public HazardDraw? Shown;
        public Vector3D ShownFrom;
        public Func<HazardDraw>? YellowDue;       // the yellow outlines are to be laid in the next step
        public bool[]? Open;                      // squares one could drive over (for this grid; moves with it)
        public int Redrawn;                       // tiles redrawn since the last log line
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

    /// <summary>The lines on one 16 m tile. Level 1 = drawn from the first reading, 2 = all of its ground read sharply.</summary>
    private sealed class HazardTile
    {
        public int Level;
        public List<Vector3D> Rim = new(), Mesh = new(), Rail = new(), Steep = new();
        public List<bool> RimLow = new(), RailLow = new();
        public List<float> MeshDown = new();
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
        if (FixedLimits(v.Name, grid, limits, wheelRadius, now) is not { } fix)
            return;   // still being measured (about a second)
        IPhysics? physics = Sessions.Server?.Get<IPhysics>();
        if (physics == null)
            return;
        Circle? k = _circle;
        if (k != null && k.Vehicle != v.Name)
        {   // another vehicle: a fresh grid
            k = null;
            _circleMarkers = null;
        }
        // Far from where the frame was made (the planet curves), or so far above / below it that the rays would start in the ground.
        if (k != null && k.FindRow < 0 && k.Ship == null
            && ((ground - k.FrameStart).LengthSquared() > CircleResetM * CircleResetM || Math.Abs((ground - k.Origin).Dot((Vector3D)k.Up)) > CircleHighM))
            _circle = k = NewFrame(k, ground, skyUp);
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
        if (k.YellowDue is { } yellow)
        {   // before anything moves the grid or reads ground
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            k.YellowDue = null;
            HazardDraw look = yellow();
            if (_circleMarkers is { } cm)
                _circleMarkers = cm with { Draw = look };
            double yellowMs = System.Diagnostics.Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
            NoteScanStep(yellowMs);
            NotePiece(LagPiece.Shape, yellowMs);
            return;
        }
        if (k.FindRow >= 0)
        {   // the scan is done: search it for hazards, a band of rows at a time (user 2026-12-14: LAG)
            CircleFindStep(k, ground, forward, skyUp, fix, now);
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
                    bool cov = !float.IsNaN(top) && top > raw + 0.8f;   // a grid stands here (flora is looked through)
                    if (k.Src[i] != 1)
                    {   // the one sharp reading
                        if (!(k.Src[i] == 2 && MathF.Abs(raw - k.H[i]) <= SameGroundM))
                            k.H[i] = raw;
                        k.Cov[i] = cov;
                        k.Src[i] = 1;
                        k.Chg[i] = 0;
                    }
                    else if (MathF.Abs(raw - k.H[i]) <= DugM && cov == k.Cov[i])
                        k.Chg[i] = 0;
                    else if (++k.Chg[i] >= 2)
                    {   // the ground really changed (digging, a building): what stands round it is drawn again
                        k.H[i] = raw;
                        k.Cov[i] = cov;
                        k.Chg[i] = 0;
                        for (int y = -TileMargin; y <= TileMargin; y += TileMargin)
                            for (int x = -TileMargin; x <= TileMargin; x += TileMargin)
                                k.Dug.Add(TileLine.Of(r + y, c + x, k.AbsR, k.AbsC));
                    }
                    k.Probed++;
                    if (k.Planet != null && k.MapOffN < 16 && float.IsNaN(top))
                    {   // probe vs map: learns the offset that turns map heights into frame heights
                        Vector3D at = CirclePoint(k, r, c, raw);
                        float m = MapHeight(k.Planet, at, k.Voxel, 0, false);
                        if (float.IsFinite(m)) { k.MapOffSum += raw - m + PlaneRadius(k, r, c); k.MapOffN++; }
                    }
                }
                else if (k.Src[i] is 0 or 3)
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
        k.Cycled = true;
        k.Ship = null;   // scan done; the hazard search runs next, then a new cycle starts
        k.FindRow = 0;
        k.FindEdges = new List<PathRules.Hazard>();
        k.FindMs = k.FindMaxMs = 0;
        k.FindSteps = 0;
    }

    /// <summary>Hazard search on the finished scan, 8 rows at a time within the circle's step budget; the last step builds the look.</summary>
    private static void CircleFindStep(Circle k, Vector3D ground, Vector3 forward, Vector3 skyUp, MarkerLimits fix, long now)
    {
        VehicleLimits limits = fix.Limits;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        float descend = Math.Min(limits.NoseDown, 35f);
        float dropM = Math.Max(1.5f, 1.5f * fix.Radius);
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
        CircleHazards(k, k.FindEdges, PathRules.Cell * MathF.Tan(0.6f * wallDeg * MathF.PI / 180f), ground, forward, skyUp, now,
            Math.Min(fix.ClimbDeg, SideEasy * Math.Min(limits.Left, limits.Right)),   // steep to climb, or to cross sideways
            0.9f * Math.Min(limits.Left, limits.Right));   // red from here on (the bank rule)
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
        if (k.Planet == null || k.MapOffN == 0 || (k.MapOffN < 8 && !k.Cycled))   // read once, so with a settled offset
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
        var chg = new byte[n];
        for (int r = 0; r < CircleN; r++)
            for (int c = 0; c < CircleN; c++)
            {
                int orw = r + sr, oc = c + sc, i = r * CircleN + c;
                if (orw >= 0 && orw < CircleN && oc >= 0 && oc < CircleN)
                {
                    int o = orw * CircleN + oc;
                    h[i] = k.H[o]; src[i] = k.Src[o]; cov[i] = k.Cov[o]; chg[i] = k.Chg[o];
                }
                else
                    h[i] = float.NaN;
            }
        k.H = h; k.Src = src; k.Cov = cov; k.Chg = chg;
        if (k.Open is { } old)
        {
            var open = new bool[n];
            for (int r = Math.Max(0, -sr); r < Math.Min(CircleN, CircleN - sr); r++)
                for (int c = Math.Max(0, -sc); c < Math.Min(CircleN, CircleN - sc); c++)
                    open[r * CircleN + c] = r > 0 && c > 0 && r < CircleN - 1 && c < CircleN - 1 && old[(r + sr) * CircleN + c + sc];
            k.Open = open;
        }
        k.AbsR += sr; k.AbsC += sc;
        k.Origin += (Vector3D)(k.Fwd * (sr * PathRules.Cell) + k.Right * (sc * PathRules.Cell));
    }

    /// <summary>A level frame for where the vehicle is now, its squares in line with the old ones: what is drawn stays as it is.</summary>
    private static Circle NewFrame(Circle old, Vector3D ground, Vector3 skyUp)
    {
        Vector3 d = (Vector3)(ground - old.Origin);
        int sr = (int)MathF.Round(d.Dot(old.Fwd) / PathRules.Cell), sc = (int)MathF.Round(d.Dot(old.Right) / PathRules.Cell);
        Vector3D at = old.Origin + (Vector3D)(old.Fwd * (sr * PathRules.Cell) + old.Right * (sc * PathRules.Cell));
        at += (Vector3D)(skyUp * ((Vector3)(ground - at)).Dot(skyUp));
        Vector3 fwd = Vector3.Normalize(old.Fwd - skyUp * old.Fwd.Dot(skyUp));
        var k = new Circle
        {
            Vehicle = old.Vehicle, Origin = at, FrameStart = ground, Fwd = fwd, Up = skyUp, Right = Vector3.Cross(fwd, skyUp),
            AbsR = old.AbsR + sr, AbsC = old.AbsC + sc, Tiles = old.Tiles, Rocks = old.Rocks, Dug = old.Dug, Shown = old.Shown, ShownFrom = old.ShownFrom,
        };
        for (int i = 0; i < k.H.Length; i++) k.H[i] = float.NaN;
        k.Planet = NearestPlanet(ground, out k.Voxel);
        if (k.Planet != null)
            k.PlanetCentre = k.Planet.Data.GetWorldTransform().Position;
        return k;
    }

    // ------------------------------------------------------------------ fixed limits

    /// <summary>The limits the markers go by: measured once per vehicle, again only when its blocks or its weight (cargo) change.</summary>
    private sealed record MarkerLimits(VehicleLimits Limits, float ClimbDeg, float Radius, int Blocks, float Mass);

    private static MarkerLimits? _markerLimits;
    private static string? _markerLimitsOf;
    private static VehicleLimits? _limitSum;     // the measuring in progress: sums, how many, since when
    private static int _limitN;
    private static long _limitSinceMs, _limitChangedMs;

    /// <summary>
    /// The live limits move with the suspension, so ground near a limit kept turning red and back (user 2026-12-18). Here: the average over a
    /// second in which they hold still (2 deg); after 5 s whatever they are. The gauge and the route keep the live ones.
    /// </summary>
    private static MarkerLimits? FixedLimits(string vehicle, CubeGridComponent grid, VehicleLimits live, float radius, long now)
    {
        if (_markerLimitsOf != vehicle)
        {
            _markerLimitsOf = vehicle;
            _markerLimits = null;
            _limitSum = null;
            _limitChangedMs = 0;
            _settled = false;
            _settleFromMs = 0;
        }
        int blocks = grid.CubeBlockStorage.CubeBlockCount;
        float mass = grid.Data.TryGet<RigidBodyMassProperties>(out RigidBodyMassProperties m) ? m.Mass : 0f;
        MarkerLimits? fix = _markerLimits;
        if (fix != null && blocks == fix.Blocks && MathF.Abs(mass - fix.Mass) <= 0.05f * fix.Mass)
        {
            _limitChangedMs = 0;
            _limitSum = null;
            return _settled ? fix : Settle(vehicle, fix, live, now);
        }
        if (_limitChangedMs == 0)
            _limitChangedMs = now;
        if (fix != null && now - _limitChangedMs < 2000)
            return fix;   // building or loading: wait until it holds still
        if (_limitSum is { } s && _limitN > 0 && Off(s, _limitN, live) > 2f && now - _limitSinceMs < 5000)
            _limitSum = null;
        if (_limitSum == null)
        {
            if (_limitN == 0 || now - _limitSinceMs >= 5000) _limitSinceMs = now;
            _limitSum = live;
            _limitN = 1;
            return fix;
        }
        VehicleLimits t = _limitSum;
        _limitSum = new VehicleLimits(t.Left + live.Left, t.Right + live.Right, t.NoseUp + live.NoseUp, t.NoseDown + live.NoseDown, live.Shape);
        if (++_limitN < 20)
            return fix;
        var mean = new VehicleLimits(_limitSum.Left / _limitN, _limitSum.Right / _limitN, _limitSum.NoseUp / _limitN, _limitSum.NoseDown / _limitN, live.Shape);
        _limitSum = null;
        _limitN = 0;
        _limitChangedMs = 0;
        _settled = false;
        _settleFromMs = 0;
        float climb = ClimbLimitOf(vehicle, mean.NoseUp);
        if (fix != null && Off(mean, 1, fix.Limits) < 2f && MathF.Abs(climb - fix.ClimbDeg) < 2f)
            return _markerLimits = fix with { Blocks = blocks, Mass = mass };   // it makes no difference: nothing is redrawn
        Log.Write($"Pathfinder marker limits '{vehicle}' {(fix == null ? "fixed" : "changed (blocks or cargo), everything drawn again")}: left {mean.Left:F0}, right {mean.Right:F0}, "
            + $"nose up {mean.NoseUp:F0}, nose down {mean.NoseDown:F0}, climb {climb:F0} deg ({blocks} blocks, {mass:F0} kg).");
        if (fix != null && _circle is { } k)
            k.Dug.UnionWith(k.Tiles.Keys);
        return _markerLimits = new MarkerLimits(mean, climb, radius, blocks, mass);

        static float Off(VehicleLimits sum, int n, VehicleLimits x) => Math.Max(
            Math.Max(MathF.Abs(sum.Left / n - x.Left), MathF.Abs(sum.Right / n - x.Right)),
            Math.Max(MathF.Abs(sum.NoseUp / n - x.NoseUp), MathF.Abs(sum.NoseDown / n - x.NoseDown)));
    }

    private static bool _settled;
    private static long _settleFromMs, _settleWinMs;
    private static VehicleLimits? _settleSum;
    private static int _settleN;
    private static float _settleLow, _settleHigh;

    /// <summary>
    /// A second reading, in case the first was taken while the vehicle still dropped onto its wheels after loading (2026-12-18: the Utility
    /// Rover gave 53 deg both times, parked; the live value only wanders, to about 56, while driving): 5 s in which it holds still, from 8 s after the first.
    /// </summary>
    private static MarkerLimits Settle(string vehicle, MarkerLimits fix, VehicleLimits live, long now)
    {
        if (_settleFromMs == 0) { _settleFromMs = now; _settleSum = null; }
        if (now - _settleFromMs < 8000)
            return fix;
        float side = Math.Min(live.Left, live.Right);
        if (_settleSum is not { } t)
        {
            _settleSum = live; _settleN = 1; _settleWinMs = now; _settleLow = _settleHigh = side;
            return fix;
        }
        _settleSum = t = new VehicleLimits(t.Left + live.Left, t.Right + live.Right, t.NoseUp + live.NoseUp, t.NoseDown + live.NoseDown, live.Shape);
        _settleN++;
        _settleLow = Math.Min(_settleLow, side); _settleHigh = Math.Max(_settleHigh, side);
        if (now - _settleWinMs < 5000)
            return fix;
        _settleSum = null;
        if (_settleHigh - _settleLow > 1.5f && now - _settleFromMs < 60000)
            return fix;   // bouncing about: the next 5 s
        _settled = true;
        var mean = new VehicleLimits(t.Left / _settleN, t.Right / _settleN, t.NoseUp / _settleN, t.NoseDown / _settleN, live.Shape);
        float climb = ClimbLimitOf(vehicle, mean.NoseUp);
        bool same = MathF.Abs(mean.Left - fix.Limits.Left) < 1f && MathF.Abs(mean.Right - fix.Limits.Right) < 1f
            && MathF.Abs(mean.NoseUp - fix.Limits.NoseUp) < 1f && MathF.Abs(mean.NoseDown - fix.Limits.NoseDown) < 1f;
        Log.Write($"Pathfinder marker limits '{vehicle}' settled{(same ? ", nothing changes" : ", everything drawn again once")}: left {mean.Left:F1}, right {mean.Right:F1}, "
            + $"nose up {mean.NoseUp:F1}, nose down {mean.NoseDown:F1}, climb {climb:F0} deg (was left {fix.Limits.Left:F1}, right {fix.Limits.Right:F1}; spread {_settleHigh - _settleLow:F1}).");
        if (same)
            return fix;
        if (_circle is { } k)
            k.Dug.UnionWith(k.Tiles.Keys);
        return _markerLimits = fix with { Limits = mean, ClimbDeg = climb };
    }

    // ------------------------------------------------------------------ the lines, by tile

    private const int ShowRim = 2000, ShowMesh = 6000, ShowRail = 800, ShowSteep = 1000;   // most lines on screen, nearest tiles first

    /// <summary>Draws the tiles that are new, read sharply for the first time, or changed; all others keep their lines.</summary>
    private static HazardDraw DrawTiles(Circle k, List<PathRules.Hazard> edges, float wallStepM, float climbDeg, float redDeg, Vector3D ground)
    {
        // On top of a rock (its blanket is no help there): its edges are drawn instead, from then on.
        foreach (HazardRock rock in k.Rocks)
            if (rock.Cells.Contains((k.VehR + k.AbsR, k.VehC + k.AbsC)))
                k.Dug.UnionWith(rock.Tiles);

        const int T = TileLine.Size;
        var ready = new Dictionary<(int R, int C), int>();
        var want = new HashSet<(int R, int C)>();
        var (r0, c0) = TileLine.Of(0, 0, k.AbsR, k.AbsC);
        var (r1, c1) = TileLine.Of(CircleN - 1, CircleN - 1, k.AbsR, k.AbsC);
        for (int tr = r0; tr <= r1; tr++)
            for (int tc = c0; tc <= c1; tc++)
            {
                int level = k.Tiles.TryGetValue((tr, tc), out HazardTile? t) ? t.Level : 0;
                bool dug = k.Dug.Contains((tr, tc));
                if (level == 2 && !dug)
                    continue;
                int got = Known(tr * T - k.AbsR, tc * T - k.AbsC);
                ready[(tr, tc)] = got;
                if (got > level || (dug && got > 0))
                    want.Add((tr, tc));
            }
        // A rock is sharpened once too: when all of it can be, not tile by tile.
        foreach (HazardRock rock in k.Rocks)
            if (!rock.Tiles.Overlaps(k.Dug) && rock.Tiles.Any(q => Level(q) == 1 && want.Contains(q)) && !rock.Tiles.All(q => Level(q) == 2 || ready.GetValueOrDefault(q) == 2))
                want.ExceptWith(rock.Tiles);
        int Level((int, int) q) => k.Tiles.TryGetValue(q, out HazardTile? t) ? t.Level : 0;
        bool changed = want.Count > 0;
        k.Dug.ExceptWith(want);
        if (want.Count > 0)
        {
            Func<float, float, float, Vector3D> point = (r, c, u) => CirclePoint(k, r, c, u);
            HazardBuild b = HazardShape.Build(k.H, CircleN, CircleN, edges, point, k.Up, k.VehR, k.VehC, wallStepM, k.AbsR, k.AbsC, want, k.Rocks);
            foreach (var key in want)
                k.Tiles[key] = new HazardTile { Level = Math.Max(ready.GetValueOrDefault(key, 2), 0), Steep = k.Tiles.TryGetValue(key, out HazardTile? was) ? was.Steep : new() };
            k.Rocks.RemoveAll(x => x.Tiles.Overlaps(want));
            k.Rocks.AddRange(b.Rocks.Where(x => x.Tiles.Overlaps(want)));
            for (int i = 0; i + 1 < b.Rim.Count; i += 2)
                if (Tile(b.Rim[i], b.Rim[i + 1]) is { } t) { t.Rim.Add(b.Rim[i]); t.Rim.Add(b.Rim[i + 1]); t.RimLow.Add(b.RimLow[i / 2]); }
            for (int i = 0; i + 1 < b.Rail.Count; i += 2)
                if (Tile(b.Rail[i], b.Rail[i]) is { } t) { t.Rail.Add(b.Rail[i]); t.Rail.Add(b.Rail[i + 1]); t.RailLow.Add(b.RailLow[i / 2]); }
            for (int i = 0; i + 1 < b.Mesh.Count; i += 2)
                if (Tile(b.Mesh[i], b.Mesh[i + 1]) is { } t)
                { t.Mesh.Add(b.Mesh[i]); t.Mesh.Add(b.Mesh[i + 1]); t.MeshDown.Add(b.MeshDown[i]); t.MeshDown.Add(b.MeshDown[i + 1]); }
            k.YellowDue = () => LayYellow(k, edges, climbDeg, redDeg, ground);   // a step of its own: less work in one frame
            // The sharp reading can slide a line over the edge into a tile that is not drawn now: without this the red line had a hole there.
            Fill(b.Rim, b.RimLow, t => t.Rim, t => t.RimLow, 1.2);
            Fill(b.Rail, b.RailLow, t => t.Rail, t => t.RailLow, 2.5);
            k.Redrawn += want.Count;
            foreach (var (r, c, text) in HazardShape.EndNotes)
                if (_endsLogged.Count < 150 && _endsLogged.Add((r, c)))
                    Log.Write($"Pathfinder LINE END: {text}.");

            (int R, int C) KeyOf(Vector3D a, Vector3D z) => TileOf(k, a, z);
            HazardTile? Tile(Vector3D a, Vector3D z)
            {
                var key = KeyOf(a, z);
                return want.Contains(key) ? k.Tiles[key] : null;
            }
            void Fill(IReadOnlyList<Vector3D> from, List<bool>? low, Func<HazardTile, List<Vector3D>> lines, Func<HazardTile, List<bool>>? lows, double near)
            {
                for (int i = 0; i + 1 < from.Count; i += 2)
                {
                    var key = KeyOf(from[i], from[i + 1]);
                    if (want.Contains(key) || !k.Tiles.TryGetValue(key, out HazardTile? t))
                        continue;
                    bool beside = false;
                    for (int y = -1; y <= 1; y++)
                        for (int x = -1; x <= 1; x++)
                            beside |= want.Contains((key.R + y, key.C + x));
                    if (!beside)
                        continue;
                    if (Has(from[i], key) && Has((from[i] + from[i + 1]) * 0.5, key) && Has(from[i + 1], key))
                        continue;
                    lines(t).Add(from[i]); lines(t).Add(from[i + 1]);
                    if (low != null) lows!(t).Add(low[i / 2]);
                }
                bool Has(Vector3D p, (int R, int C) key)
                {   // a line of this kind passes here already
                    for (int y = -1; y <= 1; y++)
                        for (int x = -1; x <= 1; x++)
                            if (k.Tiles.TryGetValue((key.R + y, key.C + x), out HazardTile? o))
                            {
                                var has = lines(o);
                                for (int j = 0; j + 1 < has.Count; j += 2)
                                    if (ToLine(p, has[j], has[j + 1]) < near * near)
                                        return true;
                            }
                    return false;
                }
            }
            static double ToLine(Vector3D p, Vector3D a, Vector3D z)
            {   // squared distance to the piece from a to z
                Vector3D w = z - a;
                double l = w.LengthSquared(), u = l < 1e-6 ? 0 : Math.Clamp((p - a).Dot(w) / l, 0, 1);
                return (a + w * u - p).LengthSquared();
            }
        }
        // Left behind: no longer on the grid.
        foreach (var key in k.Tiles.Keys.Where(q => q.R < r0 || q.R > r1 || q.C < c0 || q.C > c1).ToList())
        {
            k.Tiles.Remove(key);
            changed = true;
        }
        k.Dug.RemoveWhere(q => !k.Tiles.ContainsKey(q));
        k.Rocks.RemoveAll(x => !x.Tiles.Any(k.Tiles.ContainsKey));
        if (!changed && k.Shown is { } same && (ground - k.ShownFrom).LengthSquared() < 100.0)
            return same;   // standing about: exactly the same lines
        k.ShownFrom = ground;
        return k.Shown = Show(k, ground);

        // 0 = part of it (or of the ground round it) not read yet, 2 = all read sharply, else 1.
        int Known(int r, int c)
        {
            if (r < TileMargin || c < TileMargin || r + T + TileMargin > CircleN || c + T + TileMargin > CircleN)
                return 0;
            int got = 2;
            for (int y = r - TileMargin; y < r + T + TileMargin; y++)
                for (int x = c - TileMargin; x < c + T + TileMargin; x++)
                {
                    byte s = k.Src[y * CircleN + x];
                    if (s == 0) return 0;
                    if (s != 1) got = 1;
                }
            return got;
        }
    }

    /// <summary>What can be seen from here: the tiles and rocks, nearest first, without what lies far below and lower edges seen from above.</summary>
    private static HazardDraw Show(Circle k, Vector3D ground)
    {
        var rim = new List<Vector3D>();
        var mesh = new List<Vector3D>();
        var down = new List<float>();
        var rail = new List<Vector3D>();
        var steep = new List<Vector3D>();
        var rocks = new List<HazardRock>();
        bool Below(Vector3D p, double lift, bool low)
        {
            Vector3D d = ground - p;
            double below = d.Dot((Vector3D)k.Up) - lift;
            return (low && below >= HazardShape.LowerM) || HazardShape.FarBelow(below, (d - (Vector3D)k.Up * (below + lift)).Length());
        }
        // Yellow far below stays when there is a way down to it (user 2026-12-18: the hillside below the rover); on a cliff face there is none.
        bool[]? way = null;   // worked out when first asked for
        int SquareOf(Vector3D p)
        {
            Vector3 d = (Vector3)(p - k.Origin);
            return Math.Clamp((int)MathF.Round(d.Dot(k.Fwd) / PathRules.Cell) + CircleMid, 0, CircleN - 1) * CircleN
                + Math.Clamp((int)MathF.Round(d.Dot(k.Right) / PathRules.Cell) + CircleMid, 0, CircleN - 1);
        }
        double vr = k.VehR + k.AbsR, vc = k.VehC + k.AbsC;
        var order = k.Tiles.Select(t => (D: Sqd((t.Key.R + 0.5) * TileLine.Size - vr) + Sqd((t.Key.C + 0.5) * TileLine.Size - vc), Tile: (HazardTile?)t.Value, Rock: (HazardRock?)null))
            .Concat(k.Rocks.Select(x => (D: (x.Middle - ground).LengthSquared() / (PathRules.Cell * PathRules.Cell), Tile: (HazardTile?)null, Rock: (HazardRock?)x)))
            .OrderBy(x => x.D);
        foreach (var (_, t, rock) in order)
        {
            if (rock != null)
            {
                if (Below(rock.Middle, 0, false) || mesh.Count + rock.Mesh.Length > 2 * ShowMesh || rim.Count + rock.Rim.Length > 2 * ShowRim)
                    continue;
                rocks.Add(rock);
                rim.AddRange(rock.Rim);
                mesh.AddRange(rock.Mesh);
                down.AddRange(new float[rock.Mesh.Length]);
                continue;
            }
            for (int i = 0; i + 1 < t!.Rim.Count && rim.Count < 2 * ShowRim; i += 2)
                if (!Below(t.Rim[i], 0, t.RimLow[i / 2])) { rim.Add(t.Rim[i]); rim.Add(t.Rim[i + 1]); }
            for (int i = 0; i + 1 < t.Rail.Count && rail.Count < 2 * ShowRail; i += 2)
                if (!Below(t.Rail[i], 0, t.RailLow[i / 2])) { rail.Add(t.Rail[i]); rail.Add(t.Rail[i + 1]); }
            if (mesh.Count + t.Mesh.Count <= 2 * ShowMesh)
                for (int i = 0; i + 1 < t.Mesh.Count; i += 2)
                    if (!Below(t.Mesh[i], t.MeshDown[i], false))   // judged by the edge it hangs from
                    { mesh.Add(t.Mesh[i]); mesh.Add(t.Mesh[i + 1]); down.Add(t.MeshDown[i]); down.Add(t.MeshDown[i + 1]); }
            for (int i = 0; i + 1 < t.Steep.Count && steep.Count < 2 * ShowSteep; i += 2)
                if (!Below(t.Steep[i], 0, false) || (way ??= WayFrom(k, ground))[SquareOf(t.Steep[i])]) { steep.Add(t.Steep[i]); steep.Add(t.Steep[i + 1]); }
        }
        return new HazardDraw(rim.ToArray(), mesh.ToArray(), rail.ToArray()) { Rocks = rocks.ToArray(), MeshDown = down.ToArray(), Steep = steep.ToArray() };
    }

    private static (int R, int C) TileOf(Circle k, Vector3D a, Vector3D z)
    {
        Vector3 d = (Vector3)((a + z) * 0.5 - k.Origin);
        return TileLine.Of(d.Dot(k.Fwd) / PathRules.Cell + CircleMid, d.Dot(k.Right) / PathRules.Cell + CircleMid, k.AbsR, k.AbsC);
    }

    /// <summary>
    /// Yellow outlines are whole shapes: all of them are laid again when any ground was drawn (user 2026-12-18: broken shapes, each tile
    /// had its own moment). Ground is read once and dashes are fixed by tile: where nothing changed they come out the same.
    /// </summary>
    private static HazardDraw LayYellow(Circle k, List<PathRules.Hazard> edges, float climbDeg, float redDeg, Vector3D ground)
    {
        Vector3D[] steep = SteepSlope.Outline(k.H, CircleN, CircleN, edges, k.Rocks.ToArray(), k.Cov, climbDeg, redDeg, (r, c, u) => CirclePoint(k, r, c, u), k.AbsR, k.AbsC, out bool[] walls);
        k.Open = OpenGround(walls);
        foreach (HazardTile t in k.Tiles.Values)
            t.Steep.Clear();
        for (int i = 0; i + 1 < steep.Length; i += 2)
            if (k.Tiles.TryGetValue(TileOf(k, steep[i], steep[i + 1]), out HazardTile? t)) { t.Steep.Add(steep[i]); t.Steep.Add(steep[i + 1]); }
        k.ShownFrom = ground;
        return k.Shown = Show(k, ground);
    }

    /// <summary>Squares with room for a vehicle: known ground, no red square on it or beside it.</summary>
    private static bool[] OpenGround(bool[] walls)
    {
        var open = new bool[walls.Length];
        for (int r = 1; r < CircleN - 1; r++)
            for (int c = 1; c < CircleN - 1; c++)
            {
                bool free = true;
                for (int y = -1; y <= 1 && free; y++)
                    for (int x = -1; x <= 1 && free; x++)
                        free = !walls[(r + y) * CircleN + c + x];
                open[r * CircleN + c] = free;
            }
        return open;
    }

    /// <summary>Where one could drive from here without crossing red, plus two squares round it. Looks only, no route.</summary>
    private static bool[] WayFrom(Circle k, Vector3D ground)
    {
        var way = new bool[CircleN * CircleN];
        if (k.Open == null || k.Open.Length != way.Length)
            return way;
        Vector3 d = (Vector3)(ground - k.Origin);
        int vr = (int)MathF.Round(d.Dot(k.Fwd) / PathRules.Cell) + CircleMid, vc = (int)MathF.Round(d.Dot(k.Right) / PathRules.Cell) + CircleMid;
        var got = new bool[way.Length];
        var queue = new Queue<int>();
        for (int y = -3; y <= 3; y++)
            for (int x = -3; x <= 3; x++)
                if (vr + y > 0 && vr + y < CircleN - 1 && vc + x > 0 && vc + x < CircleN - 1 && k.Open[(vr + y) * CircleN + vc + x])
                { got[(vr + y) * CircleN + vc + x] = true; queue.Enqueue((vr + y) * CircleN + vc + x); }
        while (queue.Count > 0)
        {
            int i = queue.Dequeue();   // never on the border: Open is false there
            for (int y = -2; y <= 2; y++)
                for (int x = -2; x <= 2; x++)
                    way[Math.Clamp(i / CircleN + y, 0, CircleN - 1) * CircleN + Math.Clamp(i % CircleN + x, 0, CircleN - 1)] = true;
            foreach (int n in stackalloc[] { i + 1, i - 1, i + CircleN, i - CircleN })
                if (k.Open[n] && !got[n]) { got[n] = true; queue.Enqueue(n); }
        }
        return way;
    }

    private static readonly HashSet<(int, int)> _endsLogged = new();   // each place once a session

    private static double Sqd(double x) => x * x;

    /// <summary>Hazards on the whole circle (edges from CircleFindStep): the lines by tile; CAUTION like the strip.</summary>
    private static void CircleHazards(Circle k, List<PathRules.Hazard> edges, float wallStepM, Vector3D ground, Vector3 forward, Vector3 skyUp, long now, float climbDeg, float redDeg)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        HazardDraw look = DrawTiles(k, edges, wallStepM, climbDeg, redDeg, ground);
        string rockNote = HazardShape.RockNote;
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
        HazardRock[] rocks = k.Rocks.ToArray();
        _cautionCircle = edges.Select(z => Spot(CirclePoint(k, z.Row, z.Col, k.H[z.Row * CircleN + z.Col]), z.Kind, rocks)).ToArray();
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
                + $"(rim {look.Rim.Length / 2}, mesh {look.Mesh.Length / 2}, rail {look.Rail.Length / 2}, difficult ground {look.Steep.Length / 4} dashes over {climbDeg:F0} deg, red over {redDeg:F0}; {k.Tiles.Count} tiles, {k.Redrawn} drawn since the last line){check}; rocks: {(rockNote.Length > 0 ? rockNote : "none")}");
            k.Redrawn = 0;
        }
    }

    private static int Sq(int a, int b) => a * a + b * b;

    /// <summary>The rocks the circle draws now (a notice calls those Boulders).</summary>
    private static HazardRock[]? CircleRocks()
        => _circleMarkers is { } cm && Environment.TickCount64 - cm.AtMs <= CircleKeepMs ? cm.Draw.Rocks : null;

    /// <summary>Client: all hazard lines (since 2026-12-18 the route's strip draws none of its own: two sets on two grids never lay still).</summary>
    private static void DrawCircleMarkers(Keen.Game2.Client.GameSystems.UI3D.UI3DSessionComponent ui)
    {
        CircleMarkers? cm = _circleMarkers;
        if (cm == null || Environment.TickCount64 - cm.AtMs > CircleKeepMs)
            return;
        DrawHazards(ui, cm.Draw);
        if (cm.Draw.Rim.Length > 0)
            FirstFire("circle-hazard-draw", $"Pathfinder circle hazard rim drawn ({cm.Draw.Rim.Length / 2} segments, mesh {cm.Draw.Mesh.Length / 2}, rail {cm.Draw.Rail.Length / 2}).");
    }
}
