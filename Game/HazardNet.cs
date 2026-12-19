using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// The hazard net (user 2026-12-14 / 12-15): hung from the rim instead of laid on a square grid. Row 0 = points along
/// the rim, 5 m apart. Each row below is every point moved that far down the slope, so the rows
/// keep the curve of the edge. The points sit at fixed places (TileLine.cs), so the net does not move with the vehicle. Two rows are joined by zig-zag lines into triangles. Outer bend: the points spread and new
/// ones are put in between (fans); inner bend: points that crowd become one. Only goes DOWN, stops at the foot of the
/// wall or 30 m out. Positions are in grid squares (row, column).
/// </summary>
internal sealed class HazardNet(float[] h, int cols, int rows, float wallStepM, Func<float, float, float, Vector3D> point,
    List<Vector3D> lines, int maxPoints, List<float> down, int absR, int absC)
{
    private const float ReachCells = 30f / PathRules.Cell, SubCells = 0.25f, LiftM = 0.3f, ClearM = 0.12f, MinStepM = 1.2f;
    private const int MaxRows = 40;
    /// <summary>The curtain (user 2026-12-17): at most this far below the top edge, fading out on the way (down = metres below it, per point).</summary>
    public const float CurtainM = 100f;

    private struct Node
    {
        public int Id;
        public float R, C, H;          // where it is
        public float Dr, Dc;           // the way down
        public float Gone;             // squares from the rim, across the ground
        public float Crest;            // height of the top edge it hangs from
        public bool Live;              // the row below continues from here
        public bool Next;              // joined to the next point of its row
        public int From, To;           // the point(s) of the row above it came from; -1 = put in between
    }

    private readonly HashSet<(int, int)> _drawn = new();
    private readonly int[] _owner = new int[cols * rows];   // which rim's net reached this square first
    private readonly bool[] _covered = new bool[cols * rows];   // squares under or beside a net column
    private readonly Dictionary<int, float> _down = new();      // point -> metres below the top edge
    private int _ids, _rim;
    private bool _rock;

    /// <summary>crests = for an edge lower on a cliff: the height of the top edge above each square (it carries that curtain on).</summary>
    public void Hang(List<PathRules.Hazard> chain, bool closed, float stepM, float[]? crests = null)
    {
        // A short piece of rim lower on a wall that already has its net (bumpy walls have them) hangs no second one.
        if (chain.Count(z => _covered[z.Row * cols + z.Col]) * 2 > chain.Count)
            return;
        _rim++;
        Node[] up = RimRow(chain, closed, stepM);
        for (int i = 0; i < up.Length; i++)
        {
            up[i].Crest = up[i].H;
            if (crests == null)
                continue;
            int at = 0;
            float best = float.MaxValue;
            for (int k = 0; k < chain.Count; k++)
            {
                float d = Sq(chain[k].Row - up[i].R) + Sq(chain[k].Col - up[i].C);
                if (d < best) { best = d; at = k; }
            }
            if (crests[at] - up[i].H < 0.8f * CurtainM)   // else the curtain from up there has ended: this edge hangs its own
                up[i].Crest = Math.Max(up[i].H, crests[at]);
        }
        _segs.Clear();
        for (int row = 1; row <= MaxRows && lines.Count + _segs.Count < maxPoints; row++)
        {
            bool ring = up.Length >= 3 && up.All(n => n.Next);
            if (!ring)
                up = OpenAtGap(up);
            Node[] low = Below(up, ring, stepM);
            if (low.Length == 0)
                break;
            Draw(up, low, ring, stepM);
            up = low;
        }
        LongLines();
    }

    /// <summary>
    /// A blanket over a rock (user 2026-12-15): rings from its foot up to its middle, joined into triangles. Every point lies on
    /// the highest ground within 2 m, so it rests on the bumps and spans the dents, and the whole shape is blown up a little (10 %, at most ~1 m) from its
    /// foot (user 2026-12-15) so no bump pokes through. The foot ring goes to rim as the red line.
    /// reach = squares from the middle to the foot, per direction (evenly round).
    /// </summary>
    public void Drape(float r, float c, float[] reach, float stepM, List<Vector3D> rim)
    {
        float round = 0f, mean = reach.Average();
        for (int i = 0; i < reach.Length; i++)
            round += 2f * MathF.PI * reach[i] / reach.Length * PathRules.Cell;
        float Blow = 1f + Math.Min(0.1f, 1f / (reach.Average() * PathRules.Cell));   // at most ~1 m outward (user: do not over-inflate)
        for (int i = 0; i < reach.Length; i++)
            reach[i] *= Blow;
        // The foot's level: a plane through its ring, so the blow-up also holds on a slope.
        double f0 = 0, fr = 0, fc = 0, rr = 0, cc = 0;
        int got = 0;
        for (int i = 0; i < reach.Length; i++)
        {
            var (pr, pc) = At((float)i / reach.Length, 1f);
            float q = HeightAt(pr, pc);
            if (float.IsNaN(q))
                return;
            got++; f0 += q; fr += (pr - r) * q; fc += (pc - c) * q; rr += (pr - r) * (pr - r); cc += (pc - c) * (pc - c);
        }
        f0 /= got;
        int rings = Math.Max(2, (int)MathF.Round(mean * PathRules.Cell / stepM)), n0 = Math.Max(8, (int)MathF.Round(round / stepM));
        _segs.Clear();
        List<Node>? outer = null;
        for (int k = 0; k <= rings; k++)
        {
            float part = 1f - (float)k / rings;
            int n = k == rings ? 1 : Math.Max(5, (int)MathF.Round(n0 * part));
            var ring = new List<Node>();
            for (int i = 0; i < n; i++)
            {
                var (pr, pc) = At((float)i / n, part);
                float q = HeightAt(pr, pc);
                if (k > 0)
                {   // the rock at the same place before the blow-up, then lifted
                    float foot = (float)(f0 + fr / rr * (pr - r) + fc / cc * (pc - c));
                    q = Math.Max(Top(pr, pc), foot + (Top(r + (pr - r) / Blow, c + (pc - c) / Blow) - foot) * Blow) + 0.3f;
                }
                if (float.IsNaN(q))
                    return;
                ring.Add(new Node { Id = _ids++, R = pr, C = pc, H = q });
            }
            ring.Add(ring[0]);
            if (outer != null)
            {
                _rock = true;   // a blanket has its own lift
                Strip(outer, ring, 4f * stepM);
                _rock = false;
            }
            outer = ring;
        }
        _rock = true;   // a blanket does not fade, and is one piece
        LongLines();
        _rock = false;
        // The foot line: a point every ~2 m, on the ground.
        int m = Math.Max(16, (int)(round / 2f));
        Vector3D? last = null;
        for (int i = 0; i <= m; i++)
        {
            var (pr, pc) = At((float)(i % m) / m, 1f);
            float q = HeightAt(pr, pc);
            Vector3D p = point(pr, pc, q + 0.3f);
            if (last is { } a) { rim.Add(a); rim.Add(p); }
            last = p;
        }

        (float R, float C) At(float turn, float part)
        {
            float x = turn * reach.Length;
            int i = (int)x % reach.Length;
            float t = x - (int)x, d = (reach[i] * (1f - t) + reach[(i + 1) % reach.Length] * t) * part, way = turn * 2f * MathF.PI;
            return (r + d * MathF.Cos(way), c + d * MathF.Sin(way));
        }
        float Top(float pr, float pc)
        {
            float best = HeightAt(pr, pc);
            for (int y = -1; y <= 1; y++)
                for (int x = -1; x <= 1; x++)
                    best = Math.Max(best, HeightAt(pr + y, pc + x));   // NaN stays NaN
            return best;
        }
    }

    private readonly List<(Vector3D A, Vector3D B, int Ia, int Ib, (int, int) Tile)> _segs = new();   // this rim's net before joining

    /// <summary>
    /// Pieces that run straight on into each other become one long line (user 2026-12-15: fewer lines to draw): every point
    /// passed stays within 0.15 m of it, so the shape does not change.
    /// </summary>
    private void LongLines()
    {
        const double Off = 0.15, SameWay = 0.99;
        var at = new Dictionary<int, List<int>>();
        for (int i = 0; i < _segs.Count; i++)
        {
            foreach (int id in new[] { _segs[i].Ia, _segs[i].Ib })
                (at.TryGetValue(id, out var l) ? l : at[id] = new List<int>()).Add(i);
        }
        var used = new bool[_segs.Count];
        var passed = new List<Vector3D>();
        for (int i = 0; i < _segs.Count && lines.Count < maxPoints; i++)
        {
            if (used[i])
                continue;
            used[i] = true;
            var (a, b, ia, ib, tile) = _segs[i];
            passed.Clear();
            for (int side = 0; side < 2; side++)
            {
                for (bool more = true; more;)
                {
                    more = false;
                    Vector3D way = b - a;
                    double len = way.Length();
                    foreach (int k in at[ib])
                    {
                        if (used[k] || (!_rock && _segs[k].Tile != tile))   // a line stays inside its tile
                            continue;
                        bool fromA = _segs[k].Ia == ib;
                        Vector3D end = fromA ? _segs[k].B : _segs[k].A, on = end - b;
                        if (on.Dot(way) < SameWay * len * on.Length())
                            continue;
                        Vector3D all = end - a;
                        double allLen = all.Length();
                        bool near = DistTo(b) <= Off;
                        for (int p = 0; p < passed.Count && near; p++)
                            near = DistTo(passed[p]) <= Off;
                        if (!near)
                            continue;
                        double DistTo(Vector3D v) => Vector3D.Cross(v - a, all).Length() / allLen;
                        used[k] = true;
                        passed.Add(b);
                        b = end;
                        ib = fromA ? _segs[k].Ib : _segs[k].Ia;
                        more = true;
                        break;
                    }
                }
                (a, b, ia, ib) = (b, a, ib, ia);   // then the other way
            }
            lines.Add(a);
            lines.Add(b);
            down.Add(_rock ? 0f : _down.GetValueOrDefault(ia));
            down.Add(_rock ? 0f : _down.GetValueOrDefault(ib));
        }
    }

    // ------------------------------------------------------------------ rows

    private Node[] RimRow(List<PathRules.Hazard> chain, bool closed, float stepM)
    {
        var pts = new List<(float R, float C, float H, float Dr, float Dc)>();
        if (chain.Count == 1)
        {   // a lone square: the 2 m stroke of the rim line
            PathRules.Hazard z = chain[0];
            float hz = h[z.Row * cols + z.Col];
            foreach (float s in new[] { -0.5f, 0.5f })
                pts.Add((z.Row + z.DirRow * 0.5f - z.DirCol * s, z.Col + z.DirCol * 0.5f + z.DirRow * s, hz, z.DirRow, z.DirCol));
        }
        else
        {
            var curve = HazardShape.Curve(h, cols, rows, chain, closed);   // the same line as the red rim
            for (int i = 0; i < chain.Count; i++)
            {
                PathRules.Hazard z = chain[i];
                float dr = 0f, dc = 0f;   // the way down averaged along the rim: one square's direction only knows 4 ways
                for (int k = -3; k <= 3; k++)
                {
                    int j = i + k;
                    if (closed) j = (j + chain.Count) % chain.Count;
                    else if (j < 0 || j >= chain.Count) continue;
                    float w = 4f - Math.Abs(k);
                    dr += chain[j].DirRow * w; dc += chain[j].DirCol * w;
                }
                float l = MathF.Sqrt(dr * dr + dc * dc);
                if (l < 0.01f) { dr = z.DirRow; dc = z.DirCol; l = 1f; }
                pts.Add((curve[i].R, curve[i].C, curve[i].H, dr / l, dc / l));
            }
        }
        (int, int) TileAt(int i) => TileLine.Of(pts[i].R, pts[i].C, absR, absC);
        if (closed)
        {   // a ring starts at the edge of a tile
            for (int i = 1; i < pts.Count; i++)
                if (TileAt(i) != TileAt(i - 1))
                {
                    pts = pts.Skip(i).Concat(pts.Take(i)).ToList();
                    break;
                }
            pts.Add(pts[0]);
        }
        float total = 0f;
        var along = new float[pts.Count];
        for (int i = 1; i < pts.Count; i++)
            along[i] = total += MathF.Sqrt(Sq(pts[i].R - pts[i - 1].R) + Sq(pts[i].C - pts[i - 1].C)) * PathRules.Cell;
        // Spread evenly inside each tile the rim crosses; an open rim has one at each end too.
        var places = new List<float>();
        float begun = 0f;
        for (int i = 1; i <= pts.Count; i++)
        {
            if (i < pts.Count && TileAt(i) == TileAt(i - 1))
                continue;
            float end = i < pts.Count ? (along[i - 1] + along[i]) / 2f : total, len = end - begun;
            int n = len < 0.4f * stepM ? 0 : Math.Max(1, (int)MathF.Round(len / stepM));
            for (int k = 0; k < n; k++)
                places.Add(begun + (k + 0.5f) * len / n);
            begun = end;
        }
        if (!closed)
        {
            places.RemoveAll(x => x < 0.4f * stepM || x > total - 0.4f * stepM);
            places.Insert(0, 0f);
            places.Add(total);
        }
        else if (places.Count < 3)
            places = new List<float> { 0f, total / 3f, total * 2f / 3f };
        var row = new Node[places.Count];
        for (int i = 0, s = 1; i < row.Length; i++)
        {
            float at = places[i];
            while (s < pts.Count - 1 && along[s] < at) s++;
            var a = pts[s - 1]; var b = pts[s];
            float t = along[s] > along[s - 1] ? Math.Clamp((at - along[s - 1]) / (along[s] - along[s - 1]), 0f, 1f) : 0f;
            var near = t < 0.5f ? a : b;
            row[i] = new Node
            {
                Id = _ids++, R = a.R + (b.R - a.R) * t, C = a.C + (b.C - a.C) * t, H = a.H + (b.H - a.H) * t,
                Dr = near.Dr, Dc = near.Dc, Live = true, Next = closed || i < row.Length - 1,
            };
        }
        return row;
    }

    /// <summary>A row that is not a full ring starts right after a gap, so no joined stretch wraps round its end.</summary>
    private static Node[] OpenAtGap(Node[] row)
    {
        int gap = Array.FindIndex(row, n => !n.Next);
        if (gap < 0)
            row[gap = row.Length - 1].Next = false;
        return gap == row.Length - 1 ? row : row[(gap + 1)..].Concat(row[..(gap + 1)]).ToArray();
    }

    private Node[] Below(Node[] up, bool ring, float stepM)
    {
        int n = up.Length;
        // The way down at each point, evened out with its neighbours so the columns don't wander into each other.
        var dir = new (float R, float C)[n];
        for (int i = 0; i < n; i++)
            dir[i] = WayDown(up[i].R, up[i].C, up[i].Dr, up[i].Dc);
        var low = new List<Node>(n + 4);
        for (int i = 0; i < n; i++)
        {
            if (!up[i].Live)
                continue;
            float dr = dir[i].R * 2f, dc = dir[i].C * 2f;
            int p = i > 0 ? i - 1 : ring ? n - 1 : -1, q = i < n - 1 ? i + 1 : ring ? 0 : -1;
            if (p >= 0 && up[p].Next) { dr += dir[p].R; dc += dir[p].C; }
            if (q >= 0 && up[i].Next) { dr += dir[q].R; dc += dir[q].C; }
            float l = MathF.Sqrt(dr * dr + dc * dc);
            if (l < 0.01f)
                continue;
            if (March(up[i], dr / l, dc / l, stepM) is not { } d)
                continue;
            d.From = d.To = i;
            d.Next = false;
            if (low.Count > 0)
            {
                Node last = low[^1];
                if (last.To == i - 1 && up[i - 1].Next) { last.Next = true; low[^1] = last; }
            }
            low.Add(d);
        }
        if (ring && low.Count >= 2 && low[^1].To == n - 1 && low[0].From == 0)
        {
            Node last = low[^1]; last.Next = true; low[^1] = last;
        }

        // Inner bend: neighbours closer than 0.4 of a step, or already past each other, become one point.
        float close = 0.4f * stepM / PathRules.Cell, wide = 1.8f * stepM / PathRules.Cell;
        for (int i = 0; i < low.Count && low.Count > 1; i++)
        {
            int j = (i + 1) % low.Count;
            Node a = low[i], b = low[j];
            if (!a.Next)
                continue;
            float gr = b.R - a.R, gc = b.C - a.C;
            Node ua = up[a.To], ub = up[b.From];
            if (gr * gr + gc * gc >= close * close && gr * (ub.R - ua.R) + gc * (ub.C - ua.C) > 0f)
                continue;
            float r = (a.R + b.R) / 2f, c = (a.C + b.C) / 2f, q = HeightAt(r, c);
            if (float.IsNaN(q)) { r = a.R; c = a.C; q = a.H; }
            a.R = r; a.C = c; a.H = q;
            a.Dr += b.Dr; a.Dc += b.Dc;
            float l = MathF.Sqrt(a.Dr * a.Dr + a.Dc * a.Dc);
            a.Live = (a.Live || b.Live) && l > 0.3f;   // opposite sides of a hole met: the bottom
            if (l > 0.01f) { a.Dr /= l; a.Dc /= l; }
            a.Gone = Math.Min(a.Gone, b.Gone);
            a.Crest = Math.Max(a.Crest, b.Crest);
            a.To = b.To;
            a.Next = b.Next && low.Count > 2;
            if (j == 0)
            {   // the ring closed on its first point: that one stays in front
                low[0] = a;
                low.RemoveAt(i);
                break;
            }
            low[i] = a;
            low.RemoveAt(j);
            i--;
        }
        // Outer bend: a new column starts between two that spread too far (the fan).
        for (int i = 0; i < low.Count; i++)
        {
            int j = (i + 1) % low.Count;
            Node a = low[i], b = low[j];
            if (!a.Next || j == i || !a.Live || !b.Live || Sq(b.R - a.R) + Sq(b.C - a.C) <= wide * wide)
                continue;
            float r = (a.R + b.R) / 2f, c = (a.C + b.C) / 2f, q = HeightAt(r, c);
            float dr = a.Dr + b.Dr, dc = a.Dc + b.Dc, l = MathF.Sqrt(dr * dr + dc * dc);
            if (float.IsNaN(q) || l < 0.3f || q > Math.Max(up[a.To].H, up[b.From].H))
                continue;
            low.Insert(i + 1, new Node { R = r, C = c, H = q, Dr = dr / l, Dc = dc / l, Gone = (a.Gone + b.Gone) / 2f, Crest = (a.Crest + b.Crest) / 2f, Live = true, Next = true, From = -1, To = -1 });
            i++;
        }
        for (int i = 0; i < low.Count; i++)
        {
            Node a = low[i]; a.Id = _ids++; low[i] = a;
        }
        return low.ToArray();
    }

    /// <summary>From a point one step (measured along the ground) down; shorter when the foot comes first; null = it is the foot.</summary>
    private Node? March(Node n, float dr, float dc, float stepM)
    {
        float r = n.R, c = n.C, at = n.H, walked = 0f, gone = n.Gone;
        bool live = true;
        while (walked < stepM)
        {
            float nr = r + dr * SubCells, nc = c + dc * SubCells, q = HeightAt(nr, nc);
            int cell = (int)MathF.Round(nr) * cols + (int)MathF.Round(nc);
            if (float.IsNaN(q) || gone + SubCells > ReachCells || n.Crest - at >= CurtainM || (_owner[cell] != 0 && _owner[cell] != _rim)
                // The foot (a ledge under 4 m is stepped over): the ground ahead no longer falls like a wall. The first
                // two squares below the rim are let through - the edge may be rounded, and the rim line is (TileLine.cs).
                || (gone >= 2f && !Falls(r, c, at, dr, dc)))
            {
                live = false;
                break;
            }
            float part = MathF.Sqrt(Sq(SubCells * PathRules.Cell) + Sq(q - at)), t = Math.Min(1f, (stepM - walked) / part);
            r += (nr - r) * t; c += (nc - c) * t; at += (q - at) * t;
            gone += SubCells * t;
            walked += part * t;
            _owner[cell] = _rim;
            int side = stepM > 4f ? 2 : 1, cr = (int)MathF.Round(r), cc = (int)MathF.Round(c);
            for (int y = Math.Max(0, cr - side); y <= Math.Min(rows - 1, cr + side); y++)
                for (int x = Math.Max(0, cc - side); x <= Math.Min(cols - 1, cc + side); x++)
                    _covered[y * cols + x] = true;
            if (t < 1f)
                break;
        }
        if (walked < MinStepM || at > n.H - 0.1f)
            return null;
        return new Node { R = r, C = c, H = at, Dr = dr, Dc = dc, Gone = gone, Crest = n.Crest, Live = live };
    }

    private bool Falls(float r, float c, float at, float dr, float dc)
    {
        float one = HeightAt(r + dr, c + dc), two = HeightAt(r + 2f * dr, c + 2f * dc);
        return at - one > wallStepM || at - two > 2f * wallStepM;
    }

    /// <summary>Down the slope here, leaning on the way it was going (a bumpy wall would turn it at every step).</summary>
    private (float R, float C) WayDown(float r, float c, float dr, float dc)
    {
        const float D = 1.5f;
        float gr = HeightAt(r - D, c) - HeightAt(r + D, c), gc = HeightAt(r, c - D) - HeightAt(r, c + D);
        if (float.IsNaN(gr)) gr = 0f;
        if (float.IsNaN(gc)) gc = 0f;
        float l = MathF.Sqrt(gr * gr + gc * gc);
        if (l < 0.1f || (gr * dr + gc * dc) / l < -0.2f)   // flat, or down is back where it came from
            return (dr, dc);
        dr += gr / l; dc += gc / l;
        l = MathF.Sqrt(dr * dr + dc * dc);
        return (dr / l, dc / l);
    }

    private float HeightAt(float r, float c)
    {
        int r0 = (int)MathF.Floor(r), c0 = (int)MathF.Floor(c);
        if (r0 < 0 || c0 < 0 || r0 + 1 >= rows || c0 + 1 >= cols)
            return float.NaN;
        float fr = r - r0, fc = c - c0;
        int i = r0 * cols + c0;
        return (h[i] * (1f - fc) + h[i + 1] * fc) * (1f - fr) + (h[i + cols] * (1f - fc) + h[i + cols + 1] * fc) * fr;
    }

    // ------------------------------------------------------------------ lines

    private void Draw(Node[] up, Node[] low, bool ring, float stepM)
    {
        int n = up.Length, m = low.Length;
        if (ring && low.All(a => a.Next) && m >= 3)
        {   // a full ring: both rows once round, back to where they started
            int first = Array.FindIndex(low, a => a.From >= 0);
            if (first < 0)
                return;
            var u = Enumerable.Range(0, n + 1).Select(i => up[(low[first].From + i) % n]).ToList();
            Strip(u, Enumerable.Range(0, m + 1).Select(i => low[(first + i) % m]).ToList(), stepM);
            return;
        }
        int start = 0;
        if (ring)
        {   // the ring broke in this row: begin after a gap
            int gap = Array.FindIndex(low, a => !a.Next);
            start = gap < 0 ? 0 : (gap + 1) % m;
        }
        for (int k = 0; k < m;)
        {
            var run = new List<Node> { low[(start + k++) % m] };
            while (k < m && run[^1].Next)
                run.Add(low[(start + k++) % m]);
            // The stretch of the row above it, plus the neighbour on each side whose column ended there.
            int from = run[0].From, to = run[^1].To;
            if (from < 0 || to < 0)
                continue;
            int count = ring ? (to - from + n) % n : to - from;
            if (ring || from > 0)
            {
                int p = (from - 1 + n) % n;
                if (up[p].Next && !up[p].Live && count + 1 < n) { from = p; count++; }
            }
            if (up[to].Next && (ring || to + 1 < n) && !up[(to + 1) % n].Live && count + 1 < n)
                count++;
            Strip(Enumerable.Range(0, count + 1).Select(i => up[(from + i) % n]).ToList(), run, stepM);
        }
    }

    /// <summary>The band between two rows as triangles: step along the row whose next cross line is the shorter one.</summary>
    private void Strip(List<Node> u, List<Node> l, float stepM)
    {
        float max = 2.5f * stepM;
        int i = 0, j = 0;
        Line(u[0], l[0], max);
        while (i < u.Count - 1 || j < l.Count - 1)
        {
            if (j == l.Count - 1 || (i < u.Count - 1 && DistSq(u[i + 1], l[j]) <= DistSq(u[i], l[j + 1])))
                i++;
            else
            {
                j++;
                Line(l[j - 1], l[j], max);
            }
            Line(u[i], l[j], max);
        }
    }

    private void Line(Node a, Node b, float max)
    {
        if (a.Id == b.Id || lines.Count + _segs.Count >= maxPoints || DistSq(a, b) > max * max || !_drawn.Add((Math.Min(a.Id, b.Id), Math.Max(a.Id, b.Id))))
            return;
        _down[a.Id] = Math.Max(0f, a.Crest - a.H);
        _down[b.Id] = Math.Max(0f, b.Crest - b.H);
        a.H += LiftM * Steepness(a.R, a.C);
        b.H += LiftM * Steepness(b.R, b.C);
        Over(a, b, 0);
    }

    /// <summary>
    /// Ground bulging up through a line would hide it (the game draws the ground over it): the line is bent over the worst bulge,
    /// then each half the same way (user 2026-12-18: parts of the net went into the rock). H = height of the line here.
    /// </summary>
    private void Over(Node a, Node b, int depth)
    {
        if (depth < 3)
        {
            float worst = 0f, at = 0f, up = 0f;
            for (int k = 1; k < 8; k++)
            {
                float t = k / 8f, r = a.R + (b.R - a.R) * t, c = a.C + (b.C - a.C) * t, s = _rock ? 1f : Steepness(r, c);
                float bulge = (HeightAt(r, c) - (a.H + (b.H - a.H) * t)) / s + ClearM;   // NaN is never worse
                if (bulge > worst) { worst = bulge; at = t; up = HeightAt(r, c) + LiftM * s; }
            }
            if (worst > 0f)
            {
                var mid = new Node { Id = _ids++, R = a.R + (b.R - a.R) * at, C = a.C + (b.C - a.C) * at, H = up };
                _down[mid.Id] = _down[a.Id] + (_down[b.Id] - _down[a.Id]) * at;
                Over(a, mid, depth + 1);
                Over(mid, b, depth + 1);
                return;
            }
        }
        _segs.Add((point(a.R, a.C, a.H), point(b.R, b.C, b.H), a.Id, b.Id, TileLine.Of((a.R + b.R) / 2f, (a.C + b.C) / 2f, absR, absC)));
    }

    /// <summary>How much higher a line must be lifted to stand as far off sloping ground as off level ground (at most 4 times).</summary>
    private float Steepness(float r, float c)
    {
        if (_rock)
            return 1f;
        float gr = HeightAt(r - 1f, c) - HeightAt(r + 1f, c), gc = HeightAt(r, c - 1f) - HeightAt(r, c + 1f);
        float s = MathF.Sqrt(1f + (gr * gr + gc * gc) / Sq(2f * PathRules.Cell));
        return float.IsNaN(s) ? 1f : Math.Min(4f, s);
    }

    private static float DistSq(Node a, Node b) => Sq((a.R - b.R) * PathRules.Cell) + Sq((a.C - b.C) * PathRules.Cell) + Sq(a.H - b.H);

    private static float Sq(float x) => x * x;
}
