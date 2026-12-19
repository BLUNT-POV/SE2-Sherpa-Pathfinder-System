using System;
using System.Collections.Generic;
using Keen.VRage.Library.Mathematics;

namespace SE2Drivetrain.Game;

/// <summary>
/// DIFFICULT GROUND for this vehicle, no drop (user 2026-12-15; side slopes 2026-12-17): too steep to cross sideways easily, or steeper than it climbs at a steady pace, so it takes momentum
/// (it may well make it). A dashed amber outline on the ground round each.
/// Visual only: no re-plan, not stored as a hazard (the route already avoids them). Ground that is red already (edges and
/// their walls, rocks under a blanket) and buildings are left out. Pure: heights in, pairs of world points out.
/// </summary>
internal static class SteepSlope
{
    private const int DashMax = 3000, MinSquares = 15, RedNear = 1, WallMin = 12;
    private const float DashM = 4f, GapM = 3f, LoopMinM = 28f, EaseDeg = 5f, MinHighM = 3f;

    public static Vector3D[] Outline(float[] h, int cols, int rows, List<PathRules.Hazard> edges, HazardRock[] rocks, bool[]? covered,
        float climbDeg, float redDeg, Func<float, float, float, Vector3D> point, int absR, int absC, out bool[] walls)
    {
        int n = cols * rows;
        walls = new bool[n];   // unknown ground, red edges and ground too steep for the vehicle
        if (!(climbDeg > 5f))
            return Array.Empty<Vector3D>();
        // 2 = steeper than it climbs steadily (over 4 m, so one bump does not count), 1 = nearly (joins the steep squares next to it).
        var kind = new byte[n];
        float full = Sq(MathF.Tan(climbDeg * MathF.PI / 180f) * 2f * PathRules.Cell), ease = Sq(MathF.Tan((climbDeg - EaseDeg) * MathF.PI / 180f) * 2f * PathRules.Cell);
        for (int r = 1; r < rows - 1; r++)
            for (int c = 1; c < cols - 1; c++)
            {
                int i = r * cols + c;
                float a = h[i + cols] - h[i - cols], b = h[i + 1] - h[i - 1], g = a * a + b * b;   // NaN fails both tests
                if (g > ease && !(covered != null && covered[i]))
                    kind[i] = (byte)(g > full ? 2 : 1);
            }
        Walls(walls);
        foreach (PathRules.Hazard z in edges)
            for (int r = Math.Max(0, z.Row - RedNear); r <= Math.Min(rows - 1, z.Row + RedNear); r++)
                for (int c = Math.Max(0, z.Col - RedNear); c <= Math.Min(cols - 1, z.Col + RedNear); c++)
                    if (kind[r * cols + c] is 1 or 2)
                        kind[r * cols + c] = 3;   // 3 = steep, but red already

        var areas = new List<List<int>>();
        var seen = new bool[n];
        var queue = new Queue<int>();
        for (int s = 0; s < n; s++)
        {
            if (kind[s] != 2 || seen[s])
                continue;
            var cells = new List<int>();
            int steep = 0;
            float low = float.MaxValue, high = float.MinValue;
            seen[s] = true;
            queue.Enqueue(s);
            while (queue.Count > 0)
            {
                int i = queue.Dequeue();
                cells.Add(i);
                if (kind[i] == 2) steep++;
                low = Math.Min(low, h[i]); high = Math.Max(high, h[i]);
                foreach (int k in stackalloc[] { i + 1, i - 1, i + cols, i - cols })   // kind is 0 on the border
                {
                    if (kind[k] is 1 or 2 && !seen[k]) { seen[k] = true; queue.Enqueue(k); }
                }
            }
            // Red beside it does not matter (user 2026-12-18: a whole hillside lost its yellow to a few red patches); see Dash.
            if (steep < MinSquares || high - low < MinHighM)
                continue;
            Vector3D mid = point(cells[cells.Count / 2] / cols, cells[cells.Count / 2] % cols, h[cells[cells.Count / 2]]);
            if (Array.Exists(rocks, k => k.Contains(mid)))
                continue;
            areas.Add(cells);
        }
        var dashes = new List<Vector3D>();
        foreach (List<int> cells in areas)
        {
            if (dashes.Count >= 2 * DashMax)
                break;
            Border(cells);
        }
        return dashes.ToArray();

        // The border of one area, small dents filled, as smoothed loops cut into dashes.
        void Border(List<int> cells)
        {
            var inside = new HashSet<int>(cells);
            for (int pass = 0; pass < 4; pass++)
            {
                var add = new List<int>();
                foreach (int i in inside)
                    foreach (int k in new[] { i + 1, i - 1, i + cols, i - cols })
                        if (k > cols && k < n - cols && !inside.Contains(k)
                            && (inside.Contains(k + 1) ? 1 : 0) + (inside.Contains(k - 1) ? 1 : 0) + (inside.Contains(k + cols) ? 1 : 0) + (inside.Contains(k - cols) ? 1 : 0) >= 3)
                            add.Add(k);
                inside.UnionWith(add);
            }
            // Sides between in and out, each from corner to corner with the area on the same hand. Corner (r, c) = square - half.
            int w = cols + 1;
            var next = new Dictionary<int, List<int>>();
            void Side(int from, int to) { if (!next.TryGetValue(from, out var l)) next[from] = l = new List<int>(2); l.Add(to); }
            foreach (int i in inside)
            {
                int r = i / cols, c = i % cols, k = r * w + c;
                if (!inside.Contains(i - cols)) Side(k, k + 1);
                if (!inside.Contains(i + 1)) Side(k + 1, k + w + 1);
                if (!inside.Contains(i + cols)) Side(k + w + 1, k + w);
                if (!inside.Contains(i - 1)) Side(k + w, k);
            }
            const int outer = -1;
            while (next.Count > 0)
            {
                int start = 0;
                foreach (int k in next.Keys) { start = k; break; }
                var loop = new List<(float R, float C)>();
                double turn = 0;   // which way round: a gap inside the area counts the other way

                int at = start;
                do
                {
                    var l = next[at];
                    int to = l[^1];
                    l.RemoveAt(l.Count - 1);
                    if (l.Count == 0) next.Remove(at);
                    loop.Add(((at / w + to / w) / 2f - 0.5f, (at % w + to % w) / 2f - 0.5f));
                    turn += (double)(at / w) * (to % w) - (double)(to / w) * (at % w);
                    at = to;
                } while (at != start && next.ContainsKey(at));
                if (loop.Count * PathRules.Cell >= (Math.Sign(turn) == outer ? LoopMinM : 3f * LoopMinM))
                    Dash(loop);
            }
        }

        // Rounded, cut at the tile edges, and in each tile a whole number of dashes (TileLine.cs): they stay where they are.
        void Dash(List<(float R, float C)> loop)
        {
            var p = TileLine.Smooth(loop.Select(q => (q.R, q.C, 0f)).ToList(), true, 5, h, cols, rows);
            foreach (var run in TileLine.Runs(TileLine.Finer(p, true, h, cols, rows), absR, absC))
            {
                float len = TileLine.Length(run), per = DashM + GapM;
                int n = len < 0.4f * per ? 0 : Math.Max(1, (int)MathF.Round(len / per));
                for (int k = 0; k < n && dashes.Count < 2 * DashMax; k++)
                {   // each dash in two halves, so it follows the bend and the ground
                    float on = DashM / per * len / n, from = (k + 0.5f) * len / n - on / 2f;
                    var (a, m, b) = (Spot(from), Spot(from + on / 2f), Spot(from + on));
                    if (!Red(from + on / 2f) && a is { } x && m is { } y && b is { } z) { dashes.Add(x); dashes.Add(y); dashes.Add(y); dashes.Add(z); }
                }
                bool Red(float at)
                {   // along a red line or its wall (that side has its warning), or the end of the known ground
                    var q = TileLine.Along(run, at);
                    int r0 = (int)MathF.Round(q.R), c0 = (int)MathF.Round(q.C);
                    for (int r = Math.Max(0, r0 - 1); r <= Math.Min(rows - 1, r0 + 1); r++)
                        for (int c = Math.Max(0, c0 - 1); c <= Math.Min(cols - 1, c0 + 1); c++)
                            if (kind[r * cols + c] == 3 || float.IsNaN(h[r * cols + c])) return true;
                    return r0 < 3 || c0 < 3 || r0 >= rows - 3 || c0 >= cols - 3;   // where the known ground ends is no border
                }
                Vector3D? Spot(float at) { var q = TileLine.Along(run, at); return Ground(q.R, q.C); }
            }
        }

        // Ground too steep for the vehicle counts as red even where no line is drawn (an even cliff face has no edge): never yellow.
        // Patches under 12 squares stay yellow.
        void Walls(bool[] wall)
        {
            float over = Sq(MathF.Tan(redDeg * MathF.PI / 180f) * 2f * PathRules.Cell);
            var tooSteep = new bool[n];
            for (int i = 0; i < n; i++)
                wall[i] = float.IsNaN(h[i]);
            for (int r = 1; r < rows - 1; r++)
                for (int c = 1; c < cols - 1; c++)
                {
                    int i = r * cols + c;
                    float a = h[i + cols] - h[i - cols], b = h[i + 1] - h[i - 1];
                    tooSteep[i] = a * a + b * b > over;
                }
            var patch = new List<int>();
            var done = new bool[n];
            for (int s = 0; s < n; s++)
            {
                if (!tooSteep[s] || done[s])
                    continue;
                patch.Clear();
                patch.Add(s);
                done[s] = true;
                for (int at = 0; at < patch.Count; at++)
                    foreach (int k in stackalloc[] { patch[at] + 1, patch[at] - 1, patch[at] + cols, patch[at] - cols })
                        if (tooSteep[k] && !done[k]) { done[k] = true; patch.Add(k); }
                foreach (int i in patch)
                {
                    wall[i] = true;
                    if (patch.Count >= WallMin && kind[i] != 0) kind[i] = 3;
                }
            }
            foreach (PathRules.Hazard z in edges)
                wall[z.Row * cols + z.Col] = true;
        }

        Vector3D? Ground(float r, float c)
        {
            float u = TileLine.Ground(h, cols, rows, r, c);
            return float.IsNaN(u) ? null : point(r, c, u + 0.4f);
        }
    }

    private static float Sq(float x) => x * x;
}
