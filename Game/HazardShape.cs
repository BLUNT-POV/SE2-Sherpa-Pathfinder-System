using Keen.Game2.Client.GameSystems.UI3D;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>A rock under a blanket net: middle and reach (m), with its own lines (a rock is drawn or redrawn whole).</summary>
internal sealed record HazardRock(Vector3D Middle, float Reach)
{
    /// <summary>The red ring: metres from the middle, all round from RowWay towards ColWay.</summary>
    public Vector3D[] Rim { get; init; } = Array.Empty<Vector3D>();
    public Vector3D[] Mesh { get; init; } = Array.Empty<Vector3D>();
    /// <summary>The tiles it lies on, and its own squares counted from the first grid.</summary>
    public HashSet<(int R, int C)> Tiles { get; init; } = new();
    public HashSet<(int R, int C)> Cells { get; init; } = new();
    public float[] Ring { get; init; } = Array.Empty<float>();
    public Vector3 RowWay { get; init; }
    public Vector3 ColWay { get; init; }

    /// <summary>Inside the red ring (seen from above)? Then a notice calls it a Boulder.</summary>
    public bool InRing(Vector3D m)
    {
        if (Ring.Length == 0)
            return false;
        Vector3 d = (Vector3)(m - Middle);
        float y = d.Dot(RowWay), x = d.Dot(ColWay);
        int way = (int)MathF.Round(MathF.Atan2(x, y) / (2f * MathF.PI) * Ring.Length);
        return MathF.Sqrt(y * y + x * x) <= Ring[(way + Ring.Length) % Ring.Length] + 1f;
    }

    public bool Contains(Vector3D p) => (p - Middle).LengthSquared() < Reach * Reach;
}

/// <summary>
/// The world look of hazards (user decisions 2026-12-14, stage 1): a red RIM line with glow joined along each
/// edge, a darker red NET of triangles hung from the rim down the wall,
/// a blanket net over rocks, and white POSTS along the rims. Pairs of world points.
/// Immutable: put together by the server step from the tiles (HazardCircle.cs), drawn by the client.
/// </summary>
internal sealed record HazardDraw(Vector3D[] Rim, Vector3D[] Mesh, Vector3D[] Rail)
{
    public HazardRock[] Rocks { get; init; } = Array.Empty<HazardRock>();
    /// <summary>Per Mesh point: metres below the top edge the curtain hangs from (it fades out on the way down).</summary>
    public float[] MeshDown { get; init; } = Array.Empty<float>();
    /// <summary>Dashes round difficult ground (SteepSlope.cs).</summary>
    public Vector3D[] Steep { get; init; } = Array.Empty<Vector3D>();
}

/// <summary>One build: pairs of world points; Low = per pair, an edge lower on a cliff (shown only from down there). Rocks carry their own.</summary>
internal sealed record HazardBuild(List<Vector3D> Rim, List<bool> RimLow, List<Vector3D> Mesh, List<float> MeshDown, List<Vector3D> Rail, List<bool> RailLow, HazardRock[] Rocks);

internal static class HazardShape
{
    private const int MeshMax = 16000;
    private static readonly (int, int)[] Sides = { (0, 1), (1, 0), (0, -1), (-1, 0) }, Corners = { (1, 1), (1, -1), (-1, 1), (-1, -1) };
    private const float NetStepM = 5f, RailStepM = 4f, RailHighM = 2.5f, FlatM = 1f, LiftM = 0.3f;
    /// <summary>An edge this far under another one is a lower edge (m).</summary>
    public const float LowerM = 10f;
    private const int LowerReach = (int)(60f / PathRules.Cell);

    /// <summary>
    /// FAR BELOW (user 2026-12-18: rings and lines low on a cliff face while parked on top): a spot further down than a 35 deg
    /// line from the vehicle can only be reached by falling, so nothing is shown there. Closer to its level it shows again.
    /// Looks only: the route and the CAUTION notices know every edge. Metres: how far below, how far away over the ground.
    /// </summary>
    public static bool FarBelow(double belowM, double awayM) => belowM >= LowerM && belowM > 0.7 * awayM;

    /// <summary>The last Build's rock checks, for the log (server thread).</summary>
    public static string RockNote = "";
    /// <summary>Where red lines stop within 60 m and why, for the log: square + text (server thread).</summary>
    public static readonly List<(int R, int C, string Text)> EndNotes = new();

    /// <summary>
    /// point(row, col, height) = world point on the grid's frame. edges = every hazard edge cell (FindHazards allEdges).
    /// (vehR, vehC) = the vehicle's square (clamped into the grid). (absR, absC) = how far the grid has moved (TileLine.cs).
    /// want = the tiles to draw; grows to take in whole rocks. Lines further than 2 tiles from those are left out.
    /// known = the rocks drawn now.
    /// </summary>
    public static HazardBuild Build(float[] h, int cols, int rows, List<PathRules.Hazard> edges,
        Func<float, float, float, Vector3D> point, Vector3 up, int vehR, int vehC, float wallStepM,
        int absR, int absC, HashSet<(int R, int C)> want, List<HazardRock> known)
    {
        vehR = Math.Clamp(vehR, 0, rows - 1);
        vehC = Math.Clamp(vehC, 0, cols - 1);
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

        // Groups = one hazard each: edge cells up to 6 m apart (user 2026-12-15: a bumpy rock or cliff broke into many
        // "hazards", each with its own strip of net).
        const int Near = 3;
        var cellOf = new int[cols * rows];   // index into list + 1
        var list = new List<PathRules.Hazard>(at.Values);
        for (int i = 0; i < list.Count; i++)
            cellOf[list[i].Row * cols + list[i].Col] = i + 1;
        var grouped = new bool[list.Count];
        var groups = new List<(List<PathRules.Hazard> Cells, float High)>();
        for (int s = 0; s < list.Count; s++)
        {
            if (grouped[s])
                continue;
            var cells = new List<PathRules.Hazard>();
            var queue = new Queue<int>();
            queue.Enqueue(s);
            grouped[s] = true;
            float best = float.MinValue;
            while (queue.Count > 0)
            {
                PathRules.Hazard z = list[queue.Dequeue()];
                cells.Add(z);
                best = Math.Max(best, h[z.Row * cols + z.Col]);
                for (int r = Math.Max(0, z.Row - Near); r <= Math.Min(rows - 1, z.Row + Near); r++)
                    for (int c = Math.Max(0, z.Col - Near); c <= Math.Min(cols - 1, z.Col + Near); c++)
                        if (cellOf[r * cols + c] is int n and > 0 && !grouped[n - 1])
                        {
                            grouped[n - 1] = true;
                            queue.Enqueue(n - 1);
                        }
            }
            groups.Add((cells, best));
        }
        groups.Sort((a, b) => b.High.CompareTo(a.High));   // highest first, wherever the vehicle is (user 2026-12-18: draw once)
        int NearSq(PathRules.Hazard z) => (z.Row - vehR) * (z.Row - vehR) + (z.Col - vehC) * (z.Col - vehC);

        var rim = new List<Vector3D>();
        var rimLow = new List<bool>();
        var mesh = new List<Vector3D>();
        var meshDown = new List<float>();
        var rail = new List<Vector3D>();
        var railLow = new List<bool>();
        var net = new HazardNet(h, cols, rows, wallStepM, point, mesh, 2 * MeshMax, meshDown, absR, absC);
        var rocks = new List<HazardRock>();
        var underBlanket = new HashSet<int>();   // squares of the rocks done
        RockNote = "";
        EndNotes.Clear();

        // Rocks first: a rock is drawn whole, so every tile of one that is touched is drawn anew.
        var open = groups.Where(g => !Rock(g.Cells)).Select(g => g.Cells).ToList();
        for (bool more = true; more;)
        {
            more = false;
            foreach (HazardRock k in rocks.Concat(known))
                if (k.Tiles.Overlaps(want) && !k.Tiles.IsSubsetOf(want))
                {
                    want.UnionWith(k.Tiles);
                    more = true;
                }
        }
        var nearTiles = new HashSet<(int, int)>();
        foreach (var (r, c) in want)
            for (int y = -2; y <= 2; y++)
                for (int x = -2; x <= 2; x++)
                    nearTiles.Add((r + y, c + x));
        bool Close(PathRules.Hazard z) => nearTiles.Contains(TileLine.Of(z.Row, z.Col, absR, absC));

        // LOWER EDGES (user 2026-12-17: "the lower crestmarkers don't really mean anything"): an edge on the face below a higher
        // top edge is marked Low: no red line and no posts while the vehicle is well above it; the curtain just runs on over it.
        // Down at that level it is a real drop again and shown as usual. Looks only: the route knows every edge.
        var tops = top.Values.Where(z => !z.Bank).Select(z => (Z: z, H: h[z.Row * cols + z.Col])).ToList();
        float CrestOver(PathRules.Hazard z)
        {   // height of the highest top edge this one lies under (45 deg or steeper up to it, within 60 m); NaN = none
            float hz = h[z.Row * cols + z.Col], best = float.NaN;
            foreach (var (t, ht) in tops)
            {
                float rise = ht - hz;
                if (rise < LowerM || rise <= best)
                    continue;
                int dr = t.Row - z.Row, dc = t.Col - z.Col, d2 = dr * dr + dc * dc;
                if (d2 > LowerReach * LowerReach || d2 * PathRules.Cell * PathRules.Cell > rise * rise || !Joins(t, z))
                    continue;
                int ahead = dr * z.DirRow + dc * z.DirCol;   // across the drop = another cliff, not the one above
                if (ahead > 0 && 4 * ahead * ahead > d2)
                    continue;
                best = rise;
            }
            return hz + best;
        }
        // RIM: each chain of top squares as one joined, rounded line.
        var hang = new List<(List<PathRules.Hazard> Cells, bool Closed, float High, float[]? Crests)>();
        foreach (List<PathRules.Hazard> groupCells in open)
        {
            if (!groupCells.Any(Close))
                continue;
            var chains = Chains(groupCells, out var links);
            foreach (var (chain, closed) in chains)
                if (!closed)
                {
                    NoteEnd(chain[^1], chain[Math.Max(0, chain.Count - 3)]);
                    NoteEnd(chain[0], chain[Math.Min(chain.Count - 1, 2)]);
                }
            foreach (var (chain, closed) in chains)
            {
                if (!chain.Any(Close))
                    continue;
                float[] over = chain.Select(z => Close(z) ? CrestOver(z) : float.NaN).ToArray();
                // Crumbs of red between two lower stretches go with them.
                for (int i = 0; i < over.Length; i++)
                {
                    int j = i;
                    while (j < over.Length && float.IsNaN(over[j])) j++;
                    if (j > i && j - i < 4 && (i > 0 || j < over.Length))
                        Array.Fill(over, i > 0 ? over[i - 1] : over[j], i, j - i);
                    i = j;
                }
                for (int i = 0; i < chain.Count;)
                {
                    bool lower = !float.IsNaN(over[i]);
                    int j = i;
                    while (j < chain.Count && !float.IsNaN(over[j]) == lower) j++;
                    bool whole = j - i == chain.Count;
                    List<PathRules.Hazard> part = whole ? chain : chain.GetRange(i, j - i);
                    HangNear(part, closed && whole, lower ? over[i..j] : null);
                    RimLine(part, closed && whole, links, lower);
                    i = j;
                }
            }
        }

        // Why a red line stops (log): the ground one and two squares further along it.
        void NoteEnd(PathRules.Hazard z, PathRules.Hazard before)
        {
            if (NearSq(z) > 30 * 30 || EndNotes.Count >= 40 || !Close(z))
                return;
            float dr = z.Row - before.Row, dc = z.Col - before.Col, l = MathF.Sqrt(dr * dr + dc * dc);
            if (l < 0.5f) { dr = -z.DirCol; dc = z.DirRow; l = 1f; }
            string note = "";
            for (int k = 1; k <= 2; k++)
            {
                int r = z.Row + (int)MathF.Round(k * dr / l), c = z.Col + (int)MathF.Round(k * dc / l);
                if (r < 2 || c < 2 || r >= rows - 2 || c >= cols - 2)
                    return;
                float q = h[r * cols + c], one = 0f, two = 0f, behind = 0f;
                foreach (var (y, x) in Sides)
                {
                    float f1 = q - h[(r + y) * cols + c + x], f2 = q - h[(r + 2 * y) * cols + c + 2 * x];
                    if (f2 > two) { two = f2; one = f1; behind = h[(r - y) * cols + c - x] - q; }
                }
                string what = !Edge(r, c, out PathRules.Hazard e) ? "not an edge" : !Top(r, c, out _) ? "edge, but lower on the same wall" : Joins(z, e) ? "edge of another line" : "edge facing the other way";
                note += $"; {2 * k} m on: {what}, falls {one:F1} m in 2 m, {two:F1} m in 4 m ({MathF.Atan(two / (2f * PathRules.Cell)) * 180f / MathF.PI:F0} deg), ground behind {behind:+0.0;-0.0} m";
            }
            EndNotes.Add((z.Row + absR, z.Col + absC, $"red line ends {MathF.Sqrt(NearSq(z)) * PathRules.Cell:F0} m away ({z.Kind}){note}"));
        }

        // NET on the walls, hung from every rim (HazardNet.cs), steep banks too (user 2026-12-18: a certain crash as well).
        // Top edges first, then the lower ones that carry a curtain on; highest first.
        foreach (var (chain, closed, _, crests) in hang.Where(k => k.Crests == null).OrderByDescending(k => k.High)
            .Concat(hang.Where(k => k.Crests != null).OrderByDescending(k => k.High)))
        {
            if (mesh.Count >= 2 * MeshMax)
                break;
            net.Hang(chain, closed, NetStepM, crests);
        }

        // Only the stretches near the tiles wanted: a long cliff is not worked out from end to end each time.
        void HangNear(List<PathRules.Hazard> part, bool closed, float[]? crests)
        {
            int n = part.Count, start = 0;
            if (closed)
            {
                start = part.FindIndex(z => !Close(z));
                if (start < 0)
                {
                    hang.Add((part, true, part.Max(z => h[z.Row * cols + z.Col]), crests));
                    return;
                }
            }
            for (int i = 0; i < n;)
            {
                int j = i;
                while (j < n && Close(part[(start + j) % n])) j++;
                if (j > i)
                {
                    var at = Enumerable.Range(start + i, j - i).Select(k => k % n).ToList();
                    var cells = at.Select(k => part[k]).ToList();
                    hang.Add((cells, false, cells.Max(z => h[z.Row * cols + z.Col]), crests == null ? null : at.Select(k => crests[k]).ToArray()));
                }
                i = j + 1;
            }
        }

        // ROCKS (user 2026-12-15): a lump standing on its own, up to 60 m across and steep nearly all round, is ONE shape: the
        // net lies over it like a blanket and one red line goes round its foot (its broken top edges are not drawn).
        // RockNote = why each lump was or was not taken (log).
        // Looks 10 m past the steep edges first, then further: a rock can be steep on one side only.
        bool Rock(List<PathRules.Hazard> cells)
        {
            if (cells.Count(z => underBlanket.Contains(z.Row * cols + z.Col)) * 2 > cells.Count)
                return true;   // another edge of a rock already covered
            string why = "";
            foreach (int margin in new[] { 5, 9, 14 })
            {
                if (RockIn(cells, margin, out why))
                    return true;
                if (!why.StartsWith("runs on"))
                    break;
            }
            if (cells.Count >= 8 && RockNote.Length < 300)
                RockNote += $"{MathF.Sqrt(cells.Min(NearSq)) * PathRules.Cell:F0} m: {why}; ";
            return false;
        }
        bool RockIn(List<PathRules.Hazard> cells, int Edge0, out string why)
        {
            // A rock that had its blanket keeps it on looser terms, so it does not flip back and forth between two scans.
            bool wasRock = known != null && cells.Count(z => known.Any(k => k.Contains(RimPoint(z)))) * 2 > cells.Count;
            why = "";
            int Most = wasRock ? 34 : 30;   // 60 m (user's boulder 12-15: 46 x 36 m)
            int r0 = cells.Min(z => z.Row), r1 = cells.Max(z => z.Row), c0 = cells.Min(z => z.Col), c1 = cells.Max(z => z.Col);
            if (r1 - r0 > Most || c1 - c0 > Most)
                { why = $"too big {(r1 - r0) * 2}x{(c1 - c0) * 2} m"; return false; }
            r0 -= Edge0; r1 += Edge0; c0 -= Edge0; c1 += Edge0;
            if (r0 < 0 || c0 < 0 || r1 >= rows || c1 >= cols)
                { why = "at the edge of the scan"; return false; }
            // The ground it stands on: a level fitted through the border of that window; what sticks out of it (the next rock,
            // a ledge) is left out of the second and third fit.
            float mr = (r0 + r1) / 2f, mc = (c0 + c1) / 2f;
            double slopeR = 0, slopeC = 0, mid = 0;
            float Above(int r, int c) => (float)(h[r * cols + c] - (mid + slopeR * (r - mr) + slopeC * (c - mc)));
            for (int fit = 0; fit < 3; fit++)
            {
                double n = 0, sr = 0, sc = 0, sh = 0, srr = 0, scc = 0, src = 0, srh = 0, sch = 0;
                for (int r = r0; r <= r1; r++)
                    for (int c = c0; c <= c1; c += r == r0 || r == r1 ? 1 : c1 - c0)
                    {
                        float q = h[r * cols + c];
                        if (float.IsNaN(q) || (fit > 0 && MathF.Abs(Above(r, c)) > 1.5f))
                            continue;
                        double y = r - mr, x = c - mc;
                        n++; sr += y; sc += x; sh += q; srr += y * y; scc += x * x; src += x * y; srh += y * q; sch += x * q;
                    }
                if (n < 20)
                {
                    if (fit == 0) { why = "no ground round it"; return false; }
                    break;
                }
                double vrr = srr - sr * sr / n, vcc = scc - sc * sc / n, vrc = src - sr * sc / n, vrh = srh - sr * sh / n, vch = sch - sc * sh / n;
                double det = vrr * vcc - vrc * vrc;
                if (det < 1e-3)
                    break;
                slopeR = (vrh * vcc - vch * vrc) / det;
                slopeC = (vch * vrr - vrh * vrc) / det;
                mid = (sh - slopeR * sr - slopeC * sc) / n;
            }
            // A bulge on a cliff face is no boulder: the ground it stands on is itself steeper than 45 deg (user 2026-12-18).
            if (slopeR * slopeR + slopeC * slopeC > PathRules.Cell * PathRules.Cell)
                { why = "on a cliff face"; return false; }
            int w = c1 - c0 + 1, hi = r1 - r0 + 1;
            PathRules.Hazard seed = cells.MaxBy(z => Above(z.Row, z.Col));
            float high = Above(seed.Row, seed.Col);
            if (!(high > 2f))
                { why = "not above the ground round it"; return false; }
            // The lump = everything joined to its highest edge that stands above the ground. Waves in the ground count too at
            // 1 m, so when it runs on out of the window the cut goes up (to 45 % of its height) until the lump stands alone.
            bool[] part = Array.Empty<bool>();
            int size = 0, round = 0, steep = 0;
            double cr = 0, cc = 0;
            bool alone = false;
            for (float cut = 1f; !alone && (cut == 1f || cut <= 0.45f * high); cut += 0.5f)
            {
                part = new bool[w * hi];
                size = round = steep = 0;
                cr = cc = 0;
                alone = true;
                var queue = new Queue<(int R, int C)>();
                queue.Enqueue((seed.Row, seed.Col));
                part[(seed.Row - r0) * w + seed.Col - c0] = true;
                while (queue.Count > 0)
                {
                    var (r, c) = queue.Dequeue();
                    if (r == vehR && c == vehC)
                        { why = "the vehicle stands on it"; return false; }   // its edges matter then
                    if (r == r0 || r == r1 || c == c0 || c == c1)
                    {
                        alone = false;
                        break;
                    }
                    size++; cr += r; cc += c;
                    foreach (var (dr, dc) in Sides)
                    {
                        int nr = r + dr, nc = c + dc, i = (nr - r0) * w + nc - c0;
                        float q = h[nr * cols + nc];
                        if (part[i] || float.IsNaN(q))
                            continue;
                        if (Above(nr, nc) > cut) { part[i] = true; queue.Enqueue((nr, nc)); continue; }
                        round++;   // its foot on this side: a wall within the last 4 m?
                        int br = r - dr, bc = c - dc;
                        if (h[r * cols + c] - q > wallStepM || h[br * cols + bc] - h[r * cols + c] > wallStepM)
                            steep++;
                    }
                }
            }
            if (!alone)
                { why = "runs on (a hillside)"; return false; }
            // Peel off the ground that came along (user 2026-12-15: ring tighter): from the outside in, every low square that is
            // flat towards all its neighbours is ground, not rock.
            for (bool more = true; more;)
            {
                more = false;
                for (int i = 0; i < part.Length; i++)
                {
                    int r = r0 + i / w, c = c0 + i % w;
                    if (!part[i] || Above(r, c) > 0.35f * high)
                        continue;
                    bool open = false, steepHere = false;
                    foreach (var (dr, dc) in Sides)
                    {
                        if (!part[i + dr * w + dc]) open = true;   // the lump never touches the window's border
                        steepHere |= MathF.Abs(h[(r + dr) * cols + c + dc] - h[r * cols + c]) > FlatM;
                    }
                    if (open && !steepHere)
                    {
                        part[i] = false;
                        more = true;
                        size--; cr -= r; cc -= c;
                    }
                }
            }
            if (size < 6)
                { why = "only ground"; return false; }
            int own = cells.Count(z => part[(z.Row - r0) * w + z.Col - c0]);
            int tall = 0, wide = 0, t0 = int.MaxValue, w0 = int.MaxValue;
            for (int i = 0; i < part.Length; i++)
                if (part[i]) { tall = Math.Max(tall, i / w); t0 = Math.Min(t0, i / w); wide = Math.Max(wide, i % w); w0 = Math.Min(w0, i % w); }
            if (tall - t0 > Most + 2 || wide - w0 > Most + 2)
                { why = $"too big {(tall - t0) * 2}x{(wide - w0) * 2} m"; return false; }
            if (size < 6 || steep < (wasRock ? 0.3f : 0.4f) * round || own < (wasRock ? 0.3f : 0.5f) * cells.Count)
                { why = $"{size} squares, steep {100 * steep / Math.Max(1, round)} % round, {100 * own / cells.Count} % of its edges"; return false; }
            cr /= size; cc /= size;
            for (int i = 0; i < part.Length; i++)
                if (part[i])
                    for (int y = -1; y <= 1; y++)
                        for (int x = -1; x <= 1; x++)
                            underBlanket.Add((r0 + i / w + y) * cols + c0 + i % w + x);
            // How far it reaches each way, smoothed: the general shape, not every notch.
            float far = 0f;
            const int Ways = 36;
            var reach = new float[Ways];
            for (int r = r0; r <= r1; r++)
                for (int c = c0; c <= c1; c++)
                    if (part[(r - r0) * w + c - c0])
                    {
                        float y = (float)(r - cr), x = (float)(c - cc), d = MathF.Sqrt(y * y + x * x);
                        int way = (int)MathF.Round(MathF.Atan2(x, y) / (2f * MathF.PI) * Ways);
                        for (int k = -1; k <= 1; k++)
                        {
                            int i = ((way + k) % Ways + Ways) % Ways;
                            reach[i] = Math.Max(reach[i], d + 1.35f);   // the outer side of its last square + 1.5 m (user 2026-12-15)
                        }
                        far = Math.Max(far, d + 1f);
                    }
            var even = new float[Ways];
            for (int i = 0; i < Ways; i++)
            {
                float a = reach[(i + Ways - 1) % Ways], b = reach[i], c = reach[(i + 1) % Ways];
                even[i] = Math.Max(b == 0f ? (a + c) / 2f : (a + 2f * b + c) / 4f, 1.5f);
            }
            int near = cells.Min(NearSq), rim0 = rim.Count, mesh0 = mesh.Count;
            net.Drape((float)cr, (float)cc, even, NetStepM, rim);
            float midH = h[(int)Math.Round(cr) * cols + (int)Math.Round(cc)];
            Vector3D middle = point((float)cr, (float)cc, midH);
            var own1 = new HashSet<(int, int)>();
            var tiles = new HashSet<(int, int)>();
            for (int i = 0; i < part.Length; i++)
                if (part[i])
                {
                    int r = r0 + i / w, c = c0 + i % w;
                    own1.Add((r + absR, c + absC));
                    for (int y = -2; y <= 2; y += 2)   // its red ring lies a little outside
                        for (int x = -2; x <= 2; x += 2)
                            tiles.Add(TileLine.Of(r + y, c + x, absR, absC));
                }
            rocks.Add(new HazardRock(middle, (far + 2f) * PathRules.Cell + 6f)
            {
                Ring = Array.ConvertAll(even, e => e * PathRules.Cell),
                RowWay = Vector3.Normalize((Vector3)(point((float)cr + 1f, (float)cc, midH) - middle)),
                ColWay = Vector3.Normalize((Vector3)(point((float)cr, (float)cc + 1f, midH) - middle)),
                Rim = rim.GetRange(rim0, rim.Count - rim0).ToArray(),
                Mesh = mesh.GetRange(mesh0, mesh.Count - mesh0).ToArray(),
                Cells = own1, Tiles = tiles,
            });
            rim.RemoveRange(rim0, rim.Count - rim0);
            mesh.RemoveRange(mesh0, mesh.Count - mesh0);
            meshDown.RemoveRange(mesh0, meshDown.Count - mesh0);
            if (RockNote.Length < 300) RockNote += $"{MathF.Sqrt(near) * PathRules.Cell:F0} m: BLANKET {size} squares, steep {100 * steep / Math.Max(1, round)} %; ";
            return true;
        }

        void RimLine(List<PathRules.Hazard> chain, bool closed, Dictionary<int, List<PathRules.Hazard>> links, bool low)
        {
            if (chain.Count == 1)
            {   // a lone top square: a 2 m stroke along the edge so it still shows
                PathRules.Hazard z = chain[0];
                float sr = -z.DirCol * 0.5f, sc = z.DirRow * 0.5f, hz = h[z.Row * cols + z.Col] + LiftM;
                rim.Add(point(z.Row + z.DirRow * 0.5f - sr, z.Col + z.DirCol * 0.5f - sc, hz));
                rim.Add(point(z.Row + z.DirRow * 0.5f + sr, z.Col + z.DirCol * 0.5f + sc, hz));
                rimLow.Add(low);
                return;
            }
            // At an end that touches another rim (a branch), the line runs on to it.
            var line = new List<PathRules.Hazard>(chain);
            if (!closed)
            {
                if (Touch(chain[0], chain) is { } a) line.Insert(0, a);
                if (Touch(chain[^1], chain) is { } b) line.Add(b);
            }
            foreach (var run in TileLine.Runs(TileLine.Finer(Curve(h, cols, rows, line, closed), closed, h, cols, rows), absR, absC))
            {
                var p = TileLine.Straight(run, 0.1f);
                for (int i = 1; i < p.Count; i++)
                {
                    rim.Add(point(p[i - 1].R, p[i - 1].C, p[i - 1].H + LiftM));
                    rim.Add(point(p[i].R, p[i].C, p[i].H + LiftM));
                    rimLow.Add(low);
                }
                // WHITE POSTS (user 2026-12-15, on / off since 12-18) along the whole rim. Drawn like any solid thing: ground in
                // front hides them.
                float len = TileLine.Length(run);
                int posts = chain.Count < 3 || len < 0.5f * RailStepM ? 0 : Math.Max(1, (int)MathF.Round(len / RailStepM));
                for (int i = 0; i < posts; i++)
                {
                    var (r, c, hp) = TileLine.Along(run, (i + 0.5f) * len / posts);
                    Vector3D foot = point(r, c, hp + LiftM);
                    rail.Add(foot); rail.Add(foot + (Vector3D)(up * RailHighM));
                    railLow.Add(low);
                }
            }

            PathRules.Hazard? Touch(PathRules.Hazard end, List<PathRules.Hazard> own)
            {
                if (links.TryGetValue(end.Row * cols + end.Col, out var to))
                    foreach (PathRules.Hazard n in to)
                        if (links.ContainsKey(n.Row * cols + n.Col) && !own.Contains(n))
                            return n;
                return null;
            }
        }

        // The rim squares of one hazard in order along the edge. A loop = a hole's rim.
        List<(List<PathRules.Hazard> Cells, bool Closed)> Chains(List<PathRules.Hazard> cells, out Dictionary<int, List<PathRules.Hazard>> links)
        {
            var to = links = new Dictionary<int, List<PathRules.Hazard>>();
            var tops = cells.Where(z => top.ContainsKey(z.Row * cols + z.Col)).ToList();
            foreach (PathRules.Hazard z in tops)
            {
                var next = to[z.Row * cols + z.Col] = new List<PathRules.Hazard>();
                foreach (var (dr, dc) in Sides)
                    if (Top(z.Row + dr, z.Col + dc, out PathRules.Hazard n) && Joins(z, n)) next.Add(n);
                foreach (var (dr, dc) in Corners)
                    if (Top(z.Row + dr, z.Col + dc, out PathRules.Hazard n) && Joins(z, n)
                        && !Top(z.Row + dr, z.Col, out _) && !Top(z.Row, z.Col + dc, out _)) next.Add(n);
            }
            var chainOf = new Dictionary<int, int>();
            var chains = new List<(List<PathRules.Hazard> Cells, bool Closed)>();
            foreach (PathRules.Hazard start in tops.OrderBy(z => to[z.Row * cols + z.Col].Count == 2 ? 1 : 0))   // ends first, loops last
            {
                if (!chainOf.TryAdd(start.Row * cols + start.Col, chains.Count))
                    continue;
                var chain = new List<PathRules.Hazard> { start };
                for (bool more = true; more;)
                {
                    more = false;
                    PathRules.Hazard here = chain[^1];
                    // Straight on before round a corner, level before down a spur: a side branch must not cut the rim in two.
                    int pr = chain.Count > 1 ? here.Row - chain[^2].Row : 0, pc = chain.Count > 1 ? here.Col - chain[^2].Col : 0;
                    float hh = h[here.Row * cols + here.Col];
                    foreach (PathRules.Hazard n in to[here.Row * cols + here.Col]
                        .OrderByDescending(n => (n.Row - here.Row) * pr + (n.Col - here.Col) * pc - MathF.Abs(h[n.Row * cols + n.Col] - hh)))
                        if (chainOf.TryAdd(n.Row * cols + n.Col, chains.Count))
                        {
                            chain.Add(n);
                            more = true;
                            break;
                        }
                }
                chains.Add((chain, chain.Count >= 4 && to[start.Row * cols + start.Col].Contains(chain[^1])));
            }

            // STRAY pieces (user 2026-12-15): a rim lower on the SAME wall as a longer one above it. Walk straight up the slope
            // from it: wall all the way to the other rim = a stray, not drawn. A ledge wide enough to stand on (4 m) between
            // them = a second cliff, kept.
            var keep = new List<(List<PathRules.Hazard> Cells, bool Closed)>();
            for (int i = 0; i < chains.Count; i++)
            {
                var chain = chains[i].Cells;
                int below = chain.Count(z => UnderLonger(z, i));
                if (below * 2 > chain.Count)
                    foreach (PathRules.Hazard z in chain)
                        to.Remove(z.Row * cols + z.Col);
                else
                    keep.Add(chains[i]);
            }
            bool UnderLonger(PathRules.Hazard z, int own)
            {
                int r = z.Row, c = z.Col, flat = 0;
                for (int step = 0; step < 24; step++)
                {
                    float q = h[r * cols + c], bestRise = 0f;
                    int br = r, bc = c;
                    for (int dr = -1; dr <= 1; dr++)
                        for (int dc = -1; dc <= 1; dc++)
                        {
                            int nr = r + dr, nc = c + dc;
                            if ((dr == 0 && dc == 0) || nr < 0 || nr >= rows || nc < 0 || nc >= cols || float.IsNaN(h[nr * cols + nc]))
                                continue;
                            float rise = (h[nr * cols + nc] - q) / (dr != 0 && dc != 0 ? 1.414f : 1f);
                            if (rise > bestRise) { bestRise = rise; br = nr; bc = nc; }
                        }
                    if (bestRise <= 0f)
                        return false;
                    flat = bestRise < 0.5f * wallStepM ? flat + 1 : 0;
                    if (flat >= 2)
                        return false;
                    r = br; c = bc;
                    if (chainOf.TryGetValue(r * cols + c, out int other) && other != own && chains[other].Cells.Count > chains[own].Cells.Count)
                        return true;
                }
                return false;
            }

            // Bumpy ground breaks the rim into pieces: the nearest two ends within 12 m that face the same way are joined, when
            // the ground falls away all along the gap too (a way down between two cliffs stays open).
            while (true)
            {
                int ba = -1, bb = -1, how = 0, bd = int.MaxValue;
                for (int a = 0; a < keep.Count; a++)
                    for (int b = a + 1; b < keep.Count; b++)
                    {
                        if (keep[a].Closed || keep[b].Closed)
                            continue;
                        List<PathRules.Hazard> p = keep[a].Cells, q = keep[b].Cells;
                        for (int k = 0; k < 4; k++)
                        {
                            PathRules.Hazard x = k < 2 ? p[^1] : p[0], y = k % 2 == 0 ? q[0] : q[^1];
                            int d = Gap(x, y);
                            if (d < bd && Onward(p, k < 2, y) && Onward(q, k % 2 == 1, x) && Bridge(x, y)) { ba = a; bb = b; how = k; bd = d; }
                        }
                    }
                if (ba < 0)
                    break;
                List<PathRules.Hazard> one = keep[ba].Cells, two = keep[bb].Cells;
                if (how >= 2) one.Reverse();
                if (how % 2 == 1) two.Reverse();
                one.AddRange(two);
                keep.RemoveAt(bb);
            }
            for (int a = 0; a < keep.Count; a++)
            {
                List<PathRules.Hazard> p = keep[a].Cells;
                if (!keep[a].Closed && p.Count >= 8 && Onward(p, true, p[0]) && Onward(p, false, p[^1]) && Bridge(p[0], p[^1]))
                    keep[a] = (p, true);   // a ring with a small break
            }
            return keep;
        }
        // The join carries on the way the rim was going at that end (no doubling back across itself).
        bool Onward(List<PathRules.Hazard> v, bool atLast, PathRules.Hazard to)
        {
            if (v.Count < 2)
                return true;
            PathRules.Hazard end = atLast ? v[^1] : v[0], before = atLast ? v[Math.Max(0, v.Count - 3)] : v[Math.Min(v.Count - 1, 2)];
            return (end.Row - before.Row) * (to.Row - end.Row) + (end.Col - before.Col) * (to.Col - end.Col) >= 0;
        }
        int Gap(PathRules.Hazard x, PathRules.Hazard y) => (x.Row - y.Row) * (x.Row - y.Row) + (x.Col - y.Col) * (x.Col - y.Col);
        bool Bridge(PathRules.Hazard x, PathRules.Hazard y)
        {
            int d = Gap(x, y);
            if (d > 36 || !Joins(x, y) || MathF.Abs(h[x.Row * cols + x.Col] - h[y.Row * cols + y.Col]) > 5f)
                return false;
            float dr = x.DirRow + y.DirRow, dc = x.DirCol + y.DirCol, l = MathF.Sqrt(dr * dr + dc * dc);
            int n = (int)MathF.Ceiling(MathF.Sqrt(d));
            for (int k = 1; k < n; k++)
            {
                float t = (float)k / n, r = x.Row + (y.Row - x.Row) * t, c = x.Col + (y.Col - x.Col) * t;
                int r0 = (int)MathF.Round(r), c0 = (int)MathF.Round(c), r1 = (int)MathF.Round(r + 2f * dr / l), c1 = (int)MathF.Round(c + 2f * dc / l);
                if (r1 < 0 || r1 >= rows || c1 < 0 || c1 >= cols || !(h[r0 * cols + c0] - h[r1 * cols + c1] > 1.5f * wallStepM))
                    return false;
            }
            return true;
        }

        return new HazardBuild(rim, rimLow, mesh, meshDown, rail, railLow, rocks.ToArray());
    }

    /// <summary>The rim through these squares (one point each), rounded: the 2 m squares must not show as steps (user 2026-12-18).</summary>
    public static List<(float R, float C, float H)> Curve(float[] h, int cols, int rows, List<PathRules.Hazard> chain, bool closed)
        => TileLine.Smooth(chain.Select(z => (z.Row + z.DirRow * 0.5f, z.Col + z.DirCol * 0.5f, h[z.Row * cols + z.Col])).ToList(), closed, 4, h, cols, rows);
}

internal static partial class WheelControl
{
    // ---------------------------------------------------------------- hazard drawing (client)

    private const float MeshAlpha = 85f;   // at the top edge (user 2026-12-17: less red; was 170)
    // Widths on screen (user 2026-12-18: finer; were rim 4 in a glow of 10, net 2, posts 6, amber 5).
    private const float RimW = 2.5f, RimGlowW = 6f, MeshW = 1.3f, PostW = 3.5f, SteepW = 3f;
    /// <summary>The curtain fades out on the way down.</summary>
    private static ColorSRGB MeshRed(float down) => new((byte)150, (byte)20, (byte)15, (byte)(MeshAlpha * Math.Clamp(1f - down / HazardNet.CurtainM, 0f, 1f)));
    private static readonly ColorSRGB PostWhite = new(255, 255, 255), SteepAmber = new(255, 170, 0);

    /// <summary>Rim (glow + core), net (thin, dark red), posts, amber dashes. Terrain hides all of it.</summary>
    private static void DrawHazards(UI3DSessionComponent ui, HazardDraw d)
    {
        for (int i = 0; i + 1 < d.Rim.Length; i += 2)
        {
            Line(ui, d.Rim[i], RimGlow, d.Rim[i + 1], RimGlowW);
            Line(ui, d.Rim[i], RimRed, d.Rim[i + 1], RimW);
            _drawRim += 2;
        }
        for (int i = 0; i + 1 < d.Mesh.Length; i += 2)
        {
            ui.DrawLine(d.Mesh[i], MeshRed(d.MeshDown[i]), d.Mesh[i + 1], MeshRed(d.MeshDown[i + 1]), MeshW);
            _drawLines++;
            _drawMesh++;
        }
        if (WheelRules.Settings.GuardPosts)
            for (int i = 0; i + 1 < d.Rail.Length; i += 2)
            {
                Line(ui, d.Rail[i], PostWhite, d.Rail[i + 1], PostW);   // posts only (user 2026-12-15)
                _drawRail++;
            }
        for (int i = 0; i + 1 < d.Steep.Length; i += 2)   // amber: difficult ground
            Line(ui, d.Steep[i], SteepAmber, d.Steep[i + 1], SteepW);
    }

    // ---------------------------------------------------------------- load numbers (user 2026-12-14: LAG)

    private static int _drawLines, _drawRim, _drawMesh, _drawRail;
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
                + $"lines {avgLines} avg / {_logLinesMax} max (last frame: rim {_drawRim}, mesh {_drawMesh}, rail {_drawRail}); {_drawFrames} frames/s; {LagLogText()}.");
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
