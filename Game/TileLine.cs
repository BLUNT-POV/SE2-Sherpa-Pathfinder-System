using Keen.VRage.Library.Mathematics;

namespace SE2Drivetrain.Game;

/// <summary>
/// Markers are laid in fixed TILES of ground, 16 x 16 m (user 2026-12-18: lines crawled like marching ants). A line is cut at
/// the tile edges and its dashes / posts / net points are spread evenly inside each tile, so what one tile shows depends on
/// the ground there and not on where the vehicle is or where the line happens to begin. Squares of the circle's grid in, squares out.
/// </summary>
internal static class TileLine
{
    public const int Size = 8;   // squares

    /// <summary>The tile of a spot; absR / absC = how far the grid has moved since the first one, in squares.</summary>
    public static (int R, int C) Of(float r, float c, int absR, int absC)
        => ((int)MathF.Floor((r + absR + 0.5f) / Size), (int)MathF.Floor((c + absC + 0.5f) / Size));

    /// <summary>Ground height between the squares; NaN outside the grid or beside unknown ground.</summary>
    public static float Ground(float[] h, int cols, int rows, float r, float c)
    {
        int r0 = (int)MathF.Floor(r), c0 = (int)MathF.Floor(c);
        if (r0 < 0 || c0 < 0 || r0 + 1 >= rows || c0 + 1 >= cols)
            return float.NaN;
        float y = r - r0, x = c - c0;
        int i = r0 * cols + c0;
        return (h[i] * (1f - x) + h[i + 1] * x) * (1f - y) + (h[i + cols] * (1f - x) + h[i + cols + 1] * x) * y;
    }

    /// <summary>Corners of the 2 m squares rounded off (ends stay put). Heights are evened out too, never below the ground.</summary>
    public static List<(float R, float C, float H)> Smooth(List<(float R, float C, float H)> p, bool closed, int passes, float[] h, int cols, int rows)
    {
        int n = p.Count;
        if (n < 3)
            return p;
        for (int k = 0; k < passes; k++)
        {
            var q = new List<(float R, float C, float H)>(n);
            for (int i = 0; i < n; i++)
            {
                if (!closed && (i == 0 || i == n - 1)) { q.Add(p[i]); continue; }
                var (a, b, c) = (p[(i + n - 1) % n], p[i], p[(i + 1) % n]);
                q.Add(((a.R + 2f * b.R + c.R) / 4f, (a.C + 2f * b.C + c.C) / 4f, (a.H + 2f * b.H + c.H) / 4f));
            }
            p = q;
        }
        for (int i = 0; i < n; i++)
            p[i] = Over(p[i], h, cols, rows);
        return p;
    }

    /// <summary>A point on the curve between every two, so bends read round. A closed line comes back with its first point repeated.</summary>
    public static List<(float R, float C, float H)> Finer(List<(float R, float C, float H)> p, bool closed, float[] h, int cols, int rows)
    {
        int n = p.Count, segs = closed ? n : n - 1;
        var q = new List<(float R, float C, float H)>(2 * n + 1);
        (float R, float C, float H) At(int i) => closed ? p[(i + n) % n] : p[Math.Clamp(i, 0, n - 1)];
        for (int i = 0; i < segs; i++)
        {
            var (a, b, c, d) = (At(i - 1), At(i), At(i + 1), At(i + 2));
            q.Add(b);
            q.Add(Over(((9f * (b.R + c.R) - a.R - d.R) / 16f, (9f * (b.C + c.C) - a.C - d.C) / 16f, (9f * (b.H + c.H) - a.H - d.H) / 16f), h, cols, rows));
        }
        q.Add(closed ? p[0] : p[n - 1]);
        return q;
    }

    private static (float R, float C, float H) Over((float R, float C, float H) p, float[] h, int cols, int rows)
    {
        float g = Ground(h, cols, rows, p.R, p.C);
        return g > p.H ? (p.R, p.C, g) : p;   // NaN fails the test
    }

    /// <summary>The line cut at the tile edges. A closed one (first point repeated at the end) starts at a tile edge.</summary>
    public static List<List<(float R, float C, float H)>> Runs(List<(float R, float C, float H)> p, int absR, int absC)
    {
        var runs = new List<List<(float R, float C, float H)>>();
        if (p.Count < 2)
            return runs;
        if (p[0] == p[^1] && p.Count > 3)
            for (int i = 1; i < p.Count - 1; i++)
                if (Of(p[i].R, p[i].C, absR, absC) != Of(p[i - 1].R, p[i - 1].C, absR, absC))
                {
                    var turned = p.GetRange(i, p.Count - 1 - i);
                    turned.AddRange(p.GetRange(0, i + 1));
                    p = turned;
                    break;
                }
        var run = new List<(float R, float C, float H)> { p[0] };
        for (int i = 1; i < p.Count; i++)
        {
            var (a, b) = (p[i - 1], p[i]);
            if (Of(a.R, a.C, absR, absC) != Of(b.R, b.C, absR, absC))
            {
                var cut = ((a.R + b.R) / 2f, (a.C + b.C) / 2f, (a.H + b.H) / 2f);
                run.Add(cut);
                runs.Add(run);
                run = new List<(float R, float C, float H)> { cut };
            }
            run.Add(b);
        }
        runs.Add(run);
        return runs;
    }

    /// <summary>Length over the ground plan, metres.</summary>
    public static float Length(List<(float R, float C, float H)> p)
    {
        float l = 0f;
        for (int i = 1; i < p.Count; i++)
            l += Far(p[i - 1], p[i]);
        return l;
    }

    /// <summary>The spot this many metres along.</summary>
    public static (float R, float C, float H) Along(List<(float R, float C, float H)> p, float m)
    {
        for (int i = 1; i < p.Count; i++)
        {
            float l = Far(p[i - 1], p[i]);
            if (m <= l && l > 0f)
            {
                float t = m / l;
                var (a, b) = (p[i - 1], p[i]);
                return (a.R + (b.R - a.R) * t, a.C + (b.C - a.C) * t, a.H + (b.H - a.H) * t);
            }
            m -= l;
        }
        return p[^1];
    }

    /// <summary>The same run with the points left out that lie on a straight line between two others (within off metres).</summary>
    public static List<(float R, float C, float H)> Straight(List<(float R, float C, float H)> p, float off)
    {
        var q = new List<(float R, float C, float H)> { p[0] };
        for (int a = 0; a < p.Count - 1;)
        {
            int b = a + 1;
            while (b + 1 < p.Count && On(a, b + 1))
                b++;
            q.Add(p[b]);
            a = b;
        }
        return q;

        bool On(int a, int b)
        {
            Vector3 from = V(p[a]), way = V(p[b]) - from;
            float len2 = way.LengthSquared();
            if (len2 < 0.01f)
                return false;
            for (int k = a + 1; k < b; k++)
            {
                Vector3 d = V(p[k]) - from;
                float t = d.Dot(way) / len2;
                if (t < 0f || t > 1f || (d - way * t).LengthSquared() > off * off)
                    return false;
            }
            return true;
        }
        static Vector3 V((float R, float C, float H) x) => new(x.R * PathRules.Cell, x.H, x.C * PathRules.Cell);
    }

    private static float Far((float R, float C, float H) a, (float R, float C, float H) b)
        => MathF.Sqrt((a.R - b.R) * (a.R - b.R) + (a.C - b.C) * (a.C - b.C)) * PathRules.Cell;
}
