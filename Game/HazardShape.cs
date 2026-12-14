using Keen.Game2.Client.GameSystems.UI3D;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Where a strip's survey lies (its frame and size), so the circle skips what the strip draws already.
/// </summary>
internal sealed record HazardArea(Vector3D Origin, Vector3 Fwd, Vector3 Right, int StartCol, int Rows, int Cols)
{
    public bool Contains(Vector3D p)
    {
        Vector3 d = (Vector3)(p - Origin);
        float r = d.Dot(Fwd) / PathRules.Cell, c = d.Dot(Right) / PathRules.Cell + StartCol;
        return r >= -0.5f && r <= Rows - 0.5f && c >= -0.5f && c <= Cols - 0.5f;
    }
}

/// <summary>
/// The world look of hazards (user decisions 2026-12-14, stage 1): a thick red RIM line with glow joined along each
/// edge, a darker red wire MESH on the ground inside the hole / below the drop (nearest few hazards, banks rim only),
/// and ONE beacon line per hazard only when it is hidden from the vehicle (behind a crest). Pairs of world points.
/// Immutable: built by the server step, drawn by the client.
/// </summary>
internal sealed record HazardDraw(Vector3D[] Rim, Vector3D[] Mesh, Vector3D[] Beacons, Vector3 Up, HazardArea? Area = null)
{
    public static readonly HazardDraw Empty = new(Array.Empty<Vector3D>(), Array.Empty<Vector3D>(), Array.Empty<Vector3D>(), Vector3.Zero);
}

internal static class HazardShape
{
    private const int RimMax = 600, MeshMax = 1500, MeshHazards = 5, MeshReachCells = 15;   // 15 cells = 30 m
    private const float NearM = 60f, EyeM = 2.5f;

    /// <summary>
    /// point(row, col, height) = world point on the grid's frame. edges = every hazard edge cell (FindHazards allEdges).
    /// (vehR, vehC) = the vehicle's square (clamped into the grid), eyeH its ground height.
    /// </summary>
    public static HazardDraw Build(float[] h, int cols, int rows, List<PathRules.Hazard> edges,
        Func<float, float, float, Vector3D> point, Vector3 up, int vehR, int vehC, float bigDrop, float wallStepM, HazardArea? area = null)
    {
        if (edges.Count == 0)
            return HazardDraw.Empty with { Up = up, Area = area };
        vehR = Math.Clamp(vehR, 0, rows - 1);
        vehC = Math.Clamp(vehC, 0, cols - 1);
        float eyeH = h[vehR * cols + vehC];
        if (float.IsNaN(eyeH)) eyeH = 0f;
        eyeH += EyeM;

        // One edge per cell (FindHazards stops at the first direction found).
        var at = new Dictionary<int, PathRules.Hazard>(edges.Count);
        foreach (PathRules.Hazard z in edges)
            at.TryAdd(z.Row * cols + z.Col, z);
        bool Edge(int r, int c, out PathRules.Hazard z)
        {
            z = default;
            return r >= 0 && r < rows && c >= 0 && c < cols && at.TryGetValue(r * cols + c, out z);
        }
        Vector3D RimPoint(PathRules.Hazard z) => point(z.Row + z.DirRow * 0.5f, z.Col + z.DirCol * 0.5f, h[z.Row * cols + z.Col] + 0.3f);
        bool Joins(PathRules.Hazard a, PathRules.Hazard b) => a.DirRow * b.DirRow + a.DirCol * b.DirCol >= 0;   // not two sides of a ridge
        bool Same(PathRules.Hazard a, PathRules.Hazard b) => a.DirRow == b.DirRow && a.DirCol == b.DirCol;
        // The rim is the TOP of the wall only (user 2026-12-14: a sloping wall is many edge squares deep and a line on
        // each filled it in red): an edge square whose square behind it (away from the drop) is an edge too is lower
        // on the same wall.
        var top = new Dictionary<int, PathRules.Hazard>();
        foreach (var (key, z) in at)
            if (!(Edge(z.Row - z.DirRow, z.Col - z.DirCol, out PathRules.Hazard b) && Joins(b, z)))
                top[key] = z;
        bool Top(int r, int c, out PathRules.Hazard z)
        {
            z = default;
            return r >= 0 && r < rows && c >= 0 && c < cols && top.TryGetValue(r * cols + c, out z);
        }

        // Groups: edge cells that touch (8 ways) = one hazard.
        var group = new Dictionary<int, int>(at.Count);
        var groups = new List<(List<PathRules.Hazard> Cells, int NearSq, PathRules.Hazard Nearest)>();
        foreach (var (key, start) in at)
        {
            if (group.ContainsKey(key))
                continue;
            int g = groups.Count;
            var cells = new List<PathRules.Hazard>();
            var queue = new Queue<PathRules.Hazard>();
            queue.Enqueue(start);
            group[key] = g;
            int best = int.MaxValue;
            PathRules.Hazard nearest = start;
            while (queue.Count > 0)
            {
                PathRules.Hazard z = queue.Dequeue();
                cells.Add(z);
                int d = (z.Row - vehR) * (z.Row - vehR) + (z.Col - vehC) * (z.Col - vehC);
                if (d < best) { best = d; nearest = z; }
                for (int dr = -1; dr <= 1; dr++)
                    for (int dc = -1; dc <= 1; dc++)
                        if ((dr != 0 || dc != 0) && Edge(z.Row + dr, z.Col + dc, out PathRules.Hazard n) && !group.ContainsKey(n.Row * cols + n.Col))
                        {
                            group[n.Row * cols + n.Col] = g;
                            queue.Enqueue(n);
                        }
            }
            groups.Add((cells, best, nearest));
        }
        var order = Enumerable.Range(0, groups.Count).OrderBy(g => groups[g].NearSq).ToArray();

        // RIM, nearest hazards first: straight runs of cells facing the same way become ONE segment; other links
        // (corners, diagonals with no straight link) one segment each.
        var rim = new List<Vector3D>();
        foreach (int g in order)
        {
            foreach (PathRules.Hazard z in groups[g].Cells)
            {
                if (rim.Count >= 2 * RimMax)
                    break;
                if (!top.ContainsKey(z.Row * cols + z.Col))
                    continue;   // lower on the wall: only the top line is drawn
                bool linked = false;
                foreach (var (dr, dc) in new[] { (0, 1), (1, 0), (0, -1), (-1, 0) })
                    if (Top(z.Row + dr, z.Col + dc, out PathRules.Hazard o) && Joins(z, o)) linked = true;
                foreach (var (dr, dc) in new[] { (0, 1), (1, 0) })
                {
                    if (!Top(z.Row + dr, z.Col + dc, out PathRules.Hazard n) || !Joins(z, n))
                        continue;
                    if (Same(z, n))
                    {
                        if (Top(z.Row - dr, z.Col - dc, out PathRules.Hazard p) && Same(p, z))
                            continue;   // inside a run: the run's first cell draws it
                        PathRules.Hazard last = n;
                        while (Top(last.Row + dr, last.Col + dc, out PathRules.Hazard m) && Same(m, last))
                            last = m;
                        rim.Add(RimPoint(z)); rim.Add(RimPoint(last));
                    }
                    else { rim.Add(RimPoint(z)); rim.Add(RimPoint(n)); }
                }
                foreach (var (dr, dc) in new[] { (1, 1), (1, -1), (-1, 1), (-1, -1) })
                    if (Top(z.Row + dr, z.Col + dc, out PathRules.Hazard n) && Joins(z, n)
                        && !Top(z.Row + dr, z.Col, out _) && !Top(z.Row, z.Col + dc, out _))
                    {
                        linked = true;
                        if (dr > 0) { rim.Add(RimPoint(z)); rim.Add(RimPoint(n)); }   // each diagonal drawn once
                    }
                if (!linked)
                {   // a lone top square: a 2 m stroke along the edge so it still shows
                    float sr = -z.DirCol * 0.5f, sc = z.DirRow * 0.5f;
                    float hz = h[z.Row * cols + z.Col] + 0.3f;
                    rim.Add(point(z.Row + z.DirRow * 0.5f - sr, z.Col + z.DirCol * 0.5f - sc, hz));
                    rim.Add(point(z.Row + z.DirRow * 0.5f + sr, z.Col + z.DirCol * 0.5f + sc, hz));
                }
            }
        }

        // MESH on the WALLS of the nearest few hole / drop hazards (user 2026-12-14: walls only - not the flat ground
        // at the foot of a cliff or a flat pit floor; banks: rim only). A wall square = the ground falls away from it
        // by more than wallStepM to a neighbour; the flood starts at the edge squares and stops at the foot.
        var mesh = new List<Vector3D>();
        var mark = new int[cols * rows];   // group + 1 whose wall holds the cell
        bool Wall(int r, int c, float q)
        {
            foreach (var (dr, dc) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
            {
                int nr = r + dr, nc = c + dc;
                if (nr < 0 || nr >= rows || nc < 0 || nc >= cols)
                    continue;
                float n = h[nr * cols + nc];
                if (!float.IsNaN(n) && q - n > wallStepM)
                    return true;
            }
            return false;
        }
        int meshed = 0;
        foreach (int g in order)
        {
            if (meshed >= MeshHazards || mesh.Count >= 2 * MeshMax)
                break;
            var cells = groups[g].Cells;
            if (cells.All(z => z.Bank))
                continue;
            meshed++;
            int id = g + 1;
            var queue = new Queue<(int R, int C, int SR, int SC, float Top, bool Start)>();
            foreach (PathRules.Hazard z in cells)
                if (!z.Bank)
                    queue.Enqueue((z.Row, z.Col, z.Row, z.Col, h[z.Row * cols + z.Col], true));
            int minR = rows, maxR = -1, minC = cols, maxC = -1;
            while (queue.Count > 0)
            {
                var (r, c, sr, sc, topH, start) = queue.Dequeue();
                if (r < 0 || r >= rows || c < 0 || c >= cols || mark[r * cols + c] != 0)
                    continue;
                if (Math.Abs(r - sr) > MeshReachCells || Math.Abs(c - sc) > MeshReachCells)
                    continue;
                float q = h[r * cols + c];
                // Only DOWN from the edge it started at (user 2026-12-14: the net climbed the hill behind a rim - a rising
                // hillside "falls away" toward the rim too), and only while the ground still falls away (stops at the foot).
                if (float.IsNaN(q) || (!start && (q > topH - 0.3f || at.ContainsKey(r * cols + c) || !Wall(r, c, q))))
                    continue;
                mark[r * cols + c] = id;
                minR = Math.Min(minR, r); maxR = Math.Max(maxR, r); minC = Math.Min(minC, c); maxC = Math.Max(maxC, c);
                queue.Enqueue((r + 1, c, sr, sc, topH, false)); queue.Enqueue((r - 1, c, sr, sc, topH, false));
                queue.Enqueue((r, c + 1, sr, sc, topH, false)); queue.Enqueue((r, c - 1, sr, sc, topH, false));
            }
            if (maxR < 0)
                continue;
            // VERTICES (user 2026-12-14: plot points, then join them): along every 4 m (8 m far) row and column through
            // the wall, a vertex every 4 m / 8 m plus both ends of each stretch (the rim at the top, the foot at the
            // bottom), so a narrow wall still gets lines hanging from its rim. Then straight stretches merge into one line.
            int step = groups[g].NearSq * PathRules.Cell * PathRules.Cell <= NearM * NearM ? 2 : 4;
            var run = new List<int>();
            void Flush(bool alongRow)
            {
                if (run.Count > 1)
                    MergeInto(mesh, run, alongRow);
                run.Clear();
            }
            for (int c = minC - minC % step; c <= maxC && mesh.Count < 2 * MeshMax; c += step)
            {
                for (int r = minR; r <= maxR + 1; r++)
                {
                    bool inside = r <= maxR && c >= 0 && mark[r * cols + c] == id;
                    if (!inside) { if (run.Count == 1) run.Clear(); else if (run.Count > 1 && run[^1] != (r - 1) * cols + c) run.Add((r - 1) * cols + c); Flush(false); continue; }
                    if (run.Count == 0 || r % step == 0) run.Add(r * cols + c);
                }
            }
            for (int r = minR - minR % step; r <= maxR && mesh.Count < 2 * MeshMax; r += step)
            {
                for (int c = minC; c <= maxC + 1; c++)
                {
                    bool inside = c <= maxC && r >= 0 && mark[r * cols + c] == id;
                    if (!inside) { if (run.Count == 1) run.Clear(); else if (run.Count > 1 && run[^1] != r * cols + c - 1) run.Add(r * cols + c - 1); Flush(true); continue; }
                    if (run.Count == 0 || c % step == 0) run.Add(r * cols + c);
                }
            }
            // TRIANGLES (user 2026-12-14): one diagonal across every grid box, so each face is flat and the net bends
            // where the ground bends. Diagonals join grid vertices only and are not merged.
            for (int r = minR - minR % step; r + step <= maxR && mesh.Count < 2 * MeshMax; r += step)
                for (int c = minC - minC % step; c + step <= maxC && mesh.Count < 2 * MeshMax; c += step)
                {
                    int i = r * cols + c, j = (r + step) * cols + c + step;
                    if (mark[i] == id && mark[j] == id)
                    {
                        mesh.Add(point(r, c, h[i] + 0.2f));
                        mesh.Add(point(r + step, c + step, h[j] + 0.2f));
                    }
                }
        }

        // One stretch of vertices (cells in order along a row or a column): greedy merge - a line goes as far as every
        // vertex in between stays within 0.3 m (height) of it.
        void MergeInto(List<Vector3D> into, List<int> v, bool alongRow)
        {
            float Pos(int i) => alongRow ? i % cols : i / cols;
            int a = 0;
            while (a < v.Count - 1 && into.Count < 2 * MeshMax)
            {
                int b = a + 1;
                while (b + 1 < v.Count)
                {
                    int nb = b + 1;
                    float pa = Pos(v[a]), pn = Pos(v[nb]), ha = h[v[a]], hn = h[v[nb]];
                    bool straight = true;
                    for (int k = a + 1; k < nb && straight; k++)
                        straight = MathF.Abs(h[v[k]] - (ha + (hn - ha) * (Pos(v[k]) - pa) / (pn - pa))) <= 0.3f;
                    if (!straight)
                        break;
                    b = nb;
                }
                into.Add(point(v[a] / cols, v[a] % cols, h[v[a]] + 0.2f));
                into.Add(point(v[b] / cols, v[b] % cols, h[v[b]] + 0.2f));
                a = b;
            }
        }

        // BEACON: one per hazard, only when the ground between the vehicle's eye and the rim hides it.
        var beacons = new List<Vector3D>();
        foreach (int g in order)
        {
            PathRules.Hazard z = groups[g].Nearest;
            float aim = h[z.Row * cols + z.Col] + 1f;
            if (Hidden(h, cols, rows, vehR, vehC, eyeH, z.Row, z.Col, aim))
                beacons.Add(point(z.Row, z.Col, aim - 1f));
        }
        return new HazardDraw(rim.ToArray(), mesh.ToArray(), beacons.ToArray(), up, area);
    }

    /// <summary>Straight sight line over the height grid; any ground 0.3 m above it (past the first 2 cells) hides.</summary>
    private static bool Hidden(float[] h, int cols, int rows, int r0, int c0, float h0, int r1, int c1, float h1)
    {
        float dr = r1 - r0, dc = c1 - c0;
        float len = MathF.Sqrt(dr * dr + dc * dc);
        if (len < 4f)
            return false;
        for (float s = 2f; s < len - 1f; s += 0.5f)
        {
            float t = s / len;
            int r = (int)MathF.Round(r0 + dr * t), c = (int)MathF.Round(c0 + dc * t);
            if (r < 0 || r >= rows || c < 0 || c >= cols)
                continue;
            float q = h[r * cols + c];
            if (!float.IsNaN(q) && q > h0 + (h1 - h0) * t + 0.3f)
                return true;
        }
        return false;
    }
}

internal static partial class WheelControl
{
    // ---------------------------------------------------------------- hazard drawing (client)

    private static readonly ColorSRGB MeshRed = new(150, 20, 15, 170);

    /// <summary>Rim (glow + core; terrain hides it), mesh (thin, dark red), beacons (10 m, seen through terrain).</summary>
    private static void DrawHazards(UI3DSessionComponent ui, HazardDraw d, HazardArea? skip)
    {
        for (int i = 0; i + 1 < d.Rim.Length; i += 2)
        {
            if (skip != null && skip.Contains((d.Rim[i] + d.Rim[i + 1]) * 0.5))
                continue;
            Line(ui, d.Rim[i], RimGlow, d.Rim[i + 1], 10f);
            Line(ui, d.Rim[i], RimRed, d.Rim[i + 1], 4f);
            _drawRim += 2;
        }
        for (int i = 0; i + 1 < d.Mesh.Length; i += 2)
        {
            if (skip != null && skip.Contains((d.Mesh[i] + d.Mesh[i + 1]) * 0.5))
                continue;
            Line(ui, d.Mesh[i], MeshRed, d.Mesh[i + 1], 2f);
            _drawMesh++;
        }
        Vector3D up = (Vector3D)d.Up;
        foreach (Vector3D b in d.Beacons)
        {
            if (skip != null && skip.Contains(b))
                continue;
            Line(ui, b, RimRed, b + up * 10.0, 3f, UI3DSessionComponent.DepthBehavior.Both);
            _drawBeacons++;
        }
    }

    // ---------------------------------------------------------------- load numbers (user 2026-12-14: LAG)

    private static int _drawLines, _drawRim, _drawMesh, _drawBeacons;
    private static double _scanStepMaxWin;          // server: slowest Pathfinder step (strip or circle) this window
    private static double _drawMsSum, _drawMsMax, _drawLinesSum;
    private static int _drawFrames, _drawLinesMax;
    private static long _loadWinMs, _loadLogMs;
    private static double _logScanMax, _logDrawMax;
    private static int _logLinesMax;
    private static volatile string _loadLine = "";
    private static long _loadLineMs;

    private static void Line(UI3DSessionComponent ui, Vector3D a, ColorSRGB col, Vector3D b, float w)
    { ui.DrawLine(a, col, b, col, w); _drawLines++; }

    private static void Line(UI3DSessionComponent ui, Vector3D a, ColorSRGB col, Vector3D b, float w, UI3DSessionComponent.DepthBehavior depth)
    { ui.DrawLine(a, col, b, col, w, depth); _drawLines++; }

    /// <summary>Server: one Pathfinder step's time (strip survey or circle scan / search).</summary>
    private static void NoteScanStep(double ms)
    {
        if (ms > _scanStepMaxWin) _scanStepMaxWin = ms;
        LagScan(ms);
    }

    /// <summary>Client, end of each drawn frame: averages per second for the Num9 line, a LOAD log line every 5 s.</summary>
    private static void NoteDraw(double ms, int lines)
    {
        _drawMsSum += ms; _drawLinesSum += lines; _drawFrames++;
        LagDraw(ms, lines, Environment.TickCount64);
        if (ms > _drawMsMax) _drawMsMax = ms;
        if (lines > _drawLinesMax) _drawLinesMax = lines;
        long now = Environment.TickCount64;
        if (now - _loadWinMs < 1000)
            return;
        double scan = _scanStepMaxWin;
        _scanStepMaxWin = 0;
        double avgMs = _drawMsSum / _drawFrames;
        int avgLines = (int)(_drawLinesSum / _drawFrames);
        _loadLine = $"Pathfinder load: scan {scan:F1} ms, draw {avgMs:F2} ms, {avgLines} lines";
        _loadLineMs = now;
        if (scan > _logScanMax) _logScanMax = scan;
        if (_drawMsMax > _logDrawMax) _logDrawMax = _drawMsMax;
        if (_drawLinesMax > _logLinesMax) _logLinesMax = _drawLinesMax;
        if (now - _loadLogMs >= 5000)
        {
            Log.Write($"Pathfinder LOAD: scan step max {_logScanMax:F1} ms; draw {avgMs:F2} ms avg / {_logDrawMax:F2} ms max per frame; "
                + $"lines {avgLines} avg / {_logLinesMax} max (last frame: rim {_drawRim}, mesh {_drawMesh}, beacons {_drawBeacons}); {_drawFrames} frames/s; {LagLogText()}.");
            _loadLogMs = now;
            _logScanMax = _logDrawMax = 0;
            _logLinesMax = 0;
        }
        _loadWinMs = now;
        _drawMsSum = _drawLinesSum = _drawMsMax = 0;
        _drawFrames = _drawLinesMax = 0;
    }

    /// <summary>For the Num9 panel (UI thread).</summary>
    private static string LoadLine()
        => Environment.TickCount64 - _loadLineMs > 2000 ? "Pathfinder load: not drawing" : _loadLine;
}
