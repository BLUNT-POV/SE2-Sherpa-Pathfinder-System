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
    private const int DashMax = 700, MinSquares = 15, RedNear = 1;
    private const float DashM = 4f, GapM = 3f, LoopMinM = 28f, EaseDeg = 5f, MinHighM = 3f;

    public static Vector3D[] Outline(float[] h, int cols, int rows, List<PathRules.Hazard> edges, HazardRock[] rocks, bool[]? covered,
        float climbDeg, Func<float, float, float, Vector3D> point, int vehR, int vehC)
    {
        if (!(climbDeg > 5f))
            return Array.Empty<Vector3D>();
        int n = cols * rows;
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
        foreach (PathRules.Hazard z in edges)
            for (int r = Math.Max(0, z.Row - RedNear); r <= Math.Min(rows - 1, z.Row + RedNear); r++)
                for (int c = Math.Max(0, z.Col - RedNear); c <= Math.Min(cols - 1, z.Col + RedNear); c++)
                    if (kind[r * cols + c] is 1 or 2)
                        kind[r * cols + c] = 3;   // 3 = steep, but red already

        var areas = new List<(List<int> Cells, int NearSq)>();
        var seen = new bool[n];
        var queue = new Queue<int>();
        for (int s = 0; s < n; s++)
        {
            if (kind[s] != 2 || seen[s])
                continue;
            var cells = new List<int>();
            int steep = 0, border = 0, red = 0, best = int.MaxValue;
            float low = float.MaxValue, high = float.MinValue;
            seen[s] = true;
            queue.Enqueue(s);
            while (queue.Count > 0)
            {
                int i = queue.Dequeue(), r = i / cols, c = i % cols;
                cells.Add(i);
                if (kind[i] == 2) steep++;
                low = Math.Min(low, h[i]); high = Math.Max(high, h[i]);
                best = Math.Min(best, (r - vehR) * (r - vehR) + (c - vehC) * (c - vehC));
                foreach (int k in stackalloc[] { i + 1, i - 1, i + cols, i - cols })   // kind is 0 on the border
                {
                    if (kind[k] is 0 or 3) { border++; if (kind[k] == 3) red++; }
                    else if (!seen[k]) { seen[k] = true; queue.Enqueue(k); }
                }
            }
            // The lower part of a wall that has its red line and net is not a second warning.
            if (steep < MinSquares || high - low < MinHighM || red > 0.25f * border)
                continue;
            // Mostly far below the vehicle: nothing to warn about from up here (HazardShape.FarBelow).
            float vehH = h[Math.Clamp(vehR, 0, rows - 1) * cols + Math.Clamp(vehC, 0, cols - 1)];
            if (cells.Count(i => HazardShape.FarBelow(vehH, h[i], i / cols - vehR, i % cols - vehC)) * 2 > cells.Count)
                continue;
            Vector3D mid = point(cells[cells.Count / 2] / cols, cells[cells.Count / 2] % cols, h[cells[cells.Count / 2]]);
            if (Array.Exists(rocks, k => k.Contains(mid)))
                continue;
            areas.Add((cells, best));
        }
        areas.Sort((a, b) => a.NearSq.CompareTo(b.NearSq));
        var dashes = new List<Vector3D>();
        foreach (var (cells, _) in areas)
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
                    Dash(Smooth(Smooth(loop)));
            }
        }

        static List<(float R, float C)> Smooth(List<(float R, float C)> p)
        {
            var q = new List<(float, float)>(p.Count);
            for (int i = 0; i < p.Count; i++)
            {
                var (a, b, c) = (p[(i + p.Count - 1) % p.Count], p[i], p[(i + 1) % p.Count]);
                q.Add(((a.R + 2f * b.R + c.R) / 4f, (a.C + 2f * b.C + c.C) / 4f));
            }
            return q;
        }

        void Dash(List<(float R, float C)> p)
        {
            bool on = true;
            float left = DashM;
            Vector3D? from = Ground(p[0].R, p[0].C);
            for (int i = 0; i < p.Count && dashes.Count < 2 * DashMax; i++)
            {
                var (r, c) = p[i];
                var (tr, tc) = p[(i + 1) % p.Count];
                float len = MathF.Sqrt(Sq(tr - r) + Sq(tc - c)) * PathRules.Cell, done = 0f;
                while (len - done >= left)
                {
                    done += left;
                    Vector3D? here = Ground(r + (tr - r) * done / len, c + (tc - c) * done / len);
                    if (on && from is { } a && here is { } b) { dashes.Add(a); dashes.Add(b); }
                    from = here;
                    on = !on;
                    left = on ? DashM : GapM;
                }
                left -= len - done;
            }
        }

        Vector3D? Ground(float r, float c)
        {
            int r0 = Math.Clamp((int)MathF.Floor(r), 0, rows - 2), c0 = Math.Clamp((int)MathF.Floor(c), 0, cols - 2), i = r0 * cols + c0;
            float y = r - r0, x = c - c0;
            float u = (h[i] * (1f - x) + h[i + 1] * x) * (1f - y) + (h[i + cols] * (1f - x) + h[i + cols + 1] * x) * y;
            return float.IsNaN(u) ? null : point(r, c, u + 0.4f);
        }
    }

    private static float Sq(float x) => x * x;
}
