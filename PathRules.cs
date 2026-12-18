namespace SE2Drivetrain;

/// <summary>What one vehicle can drive (degrees, metres). From its own tip limits, capped by settings.</summary>
internal readonly record struct PathLimits(float ClimbDeg, float DescendDeg, float TiltDeg, float DropM, float Soft)
{
    /// <summary>Near line only (user 2026-12-17): side slopes past TiltDeg up to here are allowed when there is no easier way. 0 = none.</summary>
    public float TiltMaxDeg { get; init; }
    public float TiltWall => Math.Max(TiltDeg, TiltMaxDeg);
}

/// <summary>
/// Pathfinder stage 1 (user 2026-12-06): the route line. A grid of ground heights ahead of the vehicle
/// (2 m cells, row 0 = under the vehicle, NaN = no ground found) is searched for the easiest drivable
/// way forward. Each step is checked against the vehicle's own limits: climb / descent slope, tilt
/// across the direction of travel, and sudden drops. A step past "Soft" x a limit is drivable but
/// marked harder (yellow line). Plain rules, no game types.
/// </summary>
internal static class PathRules
{
    public const float Cell = 2f;

    /// <summary>
    /// The route as cell indices (r * cols + c) from the start, or null when nothing ahead is drivable
    /// (fewer than 3 rows). Reaches the far row if it can, otherwise the farthest reachable row.
    /// prefer = cells of the last route: much cheaper, so the laid line stays put.
    /// SMOOTHEST way (user 2026-12-06: "make sure you are giving me the smoothest path to follow"): the
    /// search remembers the direction it arrived from, so every change of direction costs (a gentle
    /// bend a little, a sharp turn a lot, doubling back is never worth it), and so does every change of
    /// slope (a dip or crest = a bump to drive over). Straight, even lines win over zig-zags.
    /// </summary>
    public static List<int>? Plan(float[] h, int cols, int rows, int startCol, PathLimits lim, ISet<int>? prefer, bool[]? blocked, out bool[] harder,
        float cell = Cell, int goalCol = -1, int goalRow = -1, float[]? nearCost = null, bool follow = false, float hardCost = 0f,
        bool endOnRoute = true)
    {
        // endOnRoute (follow only): the line may END only on a route cell. Right for the near line following the
        // long route (no sideways stubs); WRONG for the long plan, whose "route" is the one-cell straight thread -
        // there it cut the plan at the last thread cell it could reach (review 2026-12-09: runs 16-18, 0.24 km).
        // hardCost (follow only, user 2026-12-07: "give me the smoothest or clearest path at least"): an on-route
        // step that is drivable but HARD (past Soft x a limit, orange) costs this x run extra, so a nearby clearer
        // way wins. Used by the long plan, which is made once - the near line just follows it (no flicker).
        // follow (GPS destination, user 2026-12-07: "the thread should be set unless there is an actual
        // hazard"): prefer cells = the long route (+ the line already laid) and are nearly free - no slope,
        // tilt, bend or bump costs there, so the line never wanders off it to dodge ordinary terrain. It
        // leaves them only where a cell is beyond the vehicle's limits (drop, too steep, tipping, no ground,
        // a building or vehicle), and then off-route cells cost extra so it rejoins quickly.
        const float SideSlopeCost = 12f;   // x run: a long way round on easier ground wins
        const int M = 5;   // moves: ahead, ahead-left, ahead-right, left, right
        ReadOnlySpan<(int Dr, int Dc)> moves = stackalloc (int, int)[] { (1, 0), (1, -1), (1, 1), (0, -1), (0, 1) };
        int n = cols * rows;
        var cost = new float[n * M];
        var from = new int[n * M];
        var slopeIn = new float[n * M];   // signed slope (rise / run) arriving in this state
        var stateHard = new bool[n * M];
        harder = new bool[n];
        Array.Fill(cost, float.PositiveInfinity);
        Array.Fill(from, -1);
        int start = startCol;
        if (float.IsNaN(h[start]))
        {   // Under the vehicle itself: take the nearest cell in row 0 that has ground.
            for (int d = 1; d < cols && float.IsNaN(h[start]); d++)
            {
                if (startCol - d >= 0 && !float.IsNaN(h[startCol - d])) start = startCol - d;
                else if (startCol + d < cols && !float.IsNaN(h[startCol + d])) start = startCol + d;
            }
            if (float.IsNaN(h[start]))
                return null;
        }
        int s0 = start * M;   // arriving "ahead"
        cost[s0] = 0;
        var open = new PriorityQueue<int, float>();
        open.Enqueue(s0, 0);
        int best = s0, bestAny = s0;
        double bestScore = double.PositiveInfinity, bestAnyScore = double.PositiveInfinity;
        while (open.TryDequeue(out int s, out float c))
        {
            if (c > cost[s])
                continue;
            int k = s / M, m = s % M;
            int r = k / cols, col = k % cols;
            // Best end: the farthest row, then the cheapest, then the one ending nearest straight ahead.
            // With a goal column (the GPS destination), ending near it matters much more.
            // With a goal CELL (where the long route leaves the survey) the end is the reachable cell nearest it
            // (6th test: the deepest row won first, so the line ran on straight and then turned hard).
            // Following a route, the line may only END on it (in-game 2026-12-07: when the route ahead was
            // undrivable the line grew a stub sideways - nearer the goal, leading nowhere - then snapped back).
            // A detour that rejoins the route beyond an obstacle still ends on it, so it stays.
            bool canEnd = !follow || !endOnRoute || prefer == null || s == s0 || prefer.Contains(k);
            double score = goalRow >= 0
                ? Math.Sqrt(Sq(r - goalRow) + Sq(col - goalCol)) * 1e4 + c
                : (rows - r) * 1e6 + c + (goalCol >= 0 ? Math.Abs(col - goalCol) * cell * 4.0 : Math.Abs(col - startCol) * cell * 0.5);
            if (score < bestAnyScore) { bestAnyScore = score; bestAny = s; }
            if (canEnd && score < bestScore) { bestScore = score; best = s; }
            for (int nm = 0; nm < M; nm++)
            {
                var (dr, dc) = moves[nm];
                int nr = r + dr, nc = col + dc;
                if (nr >= rows || nc < 1 || nc >= cols - 1)
                    continue;
                int nk = nr * cols + nc;
                float h0 = h[k], h1 = h[nk];
                if (float.IsNaN(h1))
                    continue;   // no ground: a hole (or not loaded)
                if (blocked != null && blocked[nk])
                    continue;   // a tree or boulder standing there
                float run = cell * MathF.Sqrt(dr * dr + dc * dc);
                float rise = h1 - h0;
                if (-rise > lim.DropM)
                    continue;   // sudden drop
                float slope = Deg(MathF.Abs(rise), run);
                float slopeLimit = rise >= 0 ? lim.ClimbDeg : lim.DescendDeg;
                if (slope > slopeLimit)
                    continue;
                // Tilt across the direction of travel: the ground either side of the new cell.
                (int sr1, int sc1, int sr2, int sc2) = dr == 0 ? (nr - 1, nc, nr + 1, nc) : (nr, nc - 1, nr, nc + 1);
                float tilt = 0f;
                if (sr1 >= 0 && sr2 < rows)
                {
                    float a = h[sr1 * cols + sc1], b = h[sr2 * cols + sc2];
                    if (!float.IsNaN(a) && !float.IsNaN(b))
                        tilt = Deg(MathF.Abs(a - b), 2 * cell);
                }
                if (tilt > lim.TiltWall)
                    continue;
                bool hard = slope > slopeLimit * lim.Soft || tilt > lim.TiltDeg * lim.Soft;
                float signed = rise / run, lastResort = tilt > lim.TiltDeg ? run * SideSlopeCost : 0f;
                if (follow && prefer != null && prefer.Contains(nk))
                {
                    // On the route: drivable is all that counts.
                    float onRoute = c + run * (0.3f + (hard ? hardCost : 0f)) + lastResort;
                    int os = nk * M + nm;
                    if (onRoute < cost[os])
                    {
                        cost[os] = onRoute;
                        from[os] = s;
                        slopeIn[os] = signed;
                        stateHard[os] = hard;
                        open.Enqueue(os, onRoute);
                    }
                    continue;
                }
                float step = run * (1f + 3f * Sq(slope / slopeLimit) + 3f * Sq(tilt / lim.TiltDeg)) + lastResort + (dr == 0 ? 1.5f : 0f);
                if (follow)
                    step += run * 2f;   // off the route: only worth it around something undrivable
                if (prefer != null && prefer.Contains(nk))
                    step *= 0.4f;   // keep the line where it was (user 2026-12-06: it kept changing)
                if (nearCost != null)
                    step += nearCost[nk];   // keep clear of trees, not discounted by the preference
                // Smoothness: change of direction (1 - cos of the bend: 45 deg ~1.2, 90 deg 4, back 8) ...
                var (pr, pc) = moves[m];
                float cos = (pr * dr + pc * dc) / (MathF.Sqrt(pr * pr + pc * pc) * MathF.Sqrt(dr * dr + dc * dc));
                step += 4f * (1f - cos);
                // ... and change of slope (crests and dips are bumps).
                if (s != s0)
                    step += 6f * MathF.Abs(signed - slopeIn[s]);
                int ns = nk * M + nm;
                float nc2 = c + step;
                if (nc2 < cost[ns])
                {
                    cost[ns] = nc2;
                    from[ns] = s;
                    slopeIn[ns] = signed;
                    stateHard[ns] = hard;
                    open.Enqueue(ns, nc2);
                }
            }
        }
        // No route cell reachable past the first rows (route behind / beside the vehicle, or cut off):
        // the old best-effort line, not no line at all (review 2026-12-07).
        if (follow && best / M / cols < 3)
            best = bestAny;
        if (best / M / cols < 3)
            return null;
        var path = new List<int>();
        for (int s = best; s >= 0; s = from[s])
        {
            int k = s / M;
            path.Add(k);
            harder[k] = stateHard[s];
        }
        path.Reverse();
        return path;
    }

    /// <summary>
    /// The LONG route (user 2026-12-09): the easiest-terrain way from start to goal in ANY direction - a way
    /// round a cliff may start by doubling back - but efficient: every metre costs, and slope / tilt make a
    /// metre dearer, so it goes through or round hills by the cheapest sensible way, not across the planet.
    /// 8 moves, A* to the goal cell. Steps beyond the limits are walls; past Soft x a limit (orange) cost
    /// hardCost x run extra. If the goal can't be reached: the path to the reachable cell nearest the goal,
    /// reached = false. minRow: never goes back behind that row. Cell indices r * cols + c.
    /// </summary>
    public static List<int>? PlanArea(float[] h, int cols, int rows, int start, int goal, PathLimits lim, bool[]? blocked,
        out bool[] harder, out bool reached, float cell, float hardCost, float[]? nearCost = null, int minRow = 0)
    {
        int n = cols * rows;
        harder = new bool[n];
        reached = false;
        if (start < 0 || start >= n || goal < 0 || goal >= n || float.IsNaN(h[start]))
            return null;
        ReadOnlySpan<(int Dr, int Dc)> moves = stackalloc (int, int)[] { (1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1) };
        var cost = new float[n];
        var from = new int[n];
        var hardIn = new bool[n];
        var done = new bool[n];
        Array.Fill(cost, float.PositiveInfinity);
        Array.Fill(from, -1);
        int gr = goal / cols, gc = goal % cols;
        float Heur(int k) => cell * MathF.Sqrt(Sq(k / cols - gr) + Sq(k % cols - gc));
        cost[start] = 0;
        var open = new PriorityQueue<int, float>();
        open.Enqueue(start, Heur(start));
        int best = start;
        float bestLeft = Heur(start);
        while (open.TryDequeue(out int k, out _))
        {
            if (done[k])
                continue;
            done[k] = true;
            float left = Heur(k);
            if (left < bestLeft) { bestLeft = left; best = k; }
            if (k == goal) { reached = true; best = k; break; }
            int r = k / cols, col = k % cols;
            float c = cost[k];
            foreach (var (dr, dc) in moves)
            {
                int nr = r + dr, nc = col + dc;
                if (nr < minRow || nr >= rows || nc < 0 || nc >= cols)
                    continue;
                int nk = nr * cols + nc;
                if (done[nk])
                    continue;
                float h1 = h[nk];
                if (float.IsNaN(h1) || (blocked != null && blocked[nk]))
                    continue;
                float run = cell * MathF.Sqrt(dr * dr + dc * dc);
                float rise = h1 - h[k];
                if (-rise > lim.DropM)
                    continue;
                float slope = Deg(MathF.Abs(rise), run);
                float slopeLimit = rise >= 0 ? lim.ClimbDeg : lim.DescendDeg;
                if (slope > slopeLimit)
                    continue;
                // Tilt: the ground either side of the new cell, across the direction of travel.
                int ar = nr - dc, ac = nc + dr, br = nr + dc, bc = nc - dr;
                float tilt = 0f;
                if (ar >= 0 && ar < rows && ac >= 0 && ac < cols && br >= 0 && br < rows && bc >= 0 && bc < cols)
                {
                    float a = h[ar * cols + ac], b = h[br * cols + bc];
                    if (!float.IsNaN(a) && !float.IsNaN(b))
                        tilt = Deg(MathF.Abs(a - b), 2 * run);
                }
                if (tilt > lim.TiltDeg)
                    continue;
                bool hard = slope > slopeLimit * lim.Soft || tilt > lim.TiltDeg * lim.Soft;
                float step = run * (1f + 3f * Sq(slope / slopeLimit) + 3f * Sq(tilt / lim.TiltDeg) + (hard ? hardCost : 0f));
                if (nearCost != null)
                    step += nearCost[nk];
                float nc2 = c + step;
                if (nc2 < cost[nk])
                {
                    cost[nk] = nc2;
                    from[nk] = k;
                    hardIn[nk] = hard;
                    open.Enqueue(nk, nc2 + Heur(nk));
                }
            }
        }
        if (best == start)
            return null;
        var path = new List<int>();
        for (int k = best; k >= 0; k = from[k])
        {
            path.Add(k);
            harder[k] = hardIn[k];
        }
        path.Reverse();
        return path;
    }

    /// <summary>
    /// Diagnostics (in-game 2026-12-07: the line stopped short / hooked before crests): why can't the line go
    /// on from cell k? Checks the step to each preferred (route) cell one row further, with Plan's own rules,
    /// and names the first limit it breaks. Null when a step on is allowed (the line ended for another reason).
    /// </summary>
    public static string? WhyStops(float[] h, int cols, int rows, int k, PathLimits lim, ISet<int>? prefer, bool[]? blocked, float cell = Cell)
    {
        int r = k / cols, col = k % cols;
        string? why = null;
        bool edge = false;
        if (r + 1 >= rows)
            return "end of the survey";
        for (int dc = -1; dc <= 1; dc++)
        {
            int nr = r + 1, nc = col + dc;
            if (nc < 1 || nc >= cols - 1)
            {
                edge = true;
                continue;
            }
            int nk = nr * cols + nc;
            if (prefer != null && !prefer.Contains(nk))
                continue;
            float run = cell * MathF.Sqrt(1 + dc * dc), rise = h[nk] - h[k];
            string at = $"{nr * cell:F0} m";
            if (float.IsNaN(h[nk])) { why ??= $"no ground at {at}"; continue; }
            if (blocked != null && blocked[nk]) { why ??= $"building/vehicle at {at}"; continue; }
            if (-rise > lim.DropM) { why ??= $"drop {-rise:F1} m at {at} (limit {lim.DropM:F1})"; continue; }
            float slope = Deg(MathF.Abs(rise), run), slopeLimit = rise >= 0 ? lim.ClimbDeg : lim.DescendDeg;
            if (slope > slopeLimit) { why ??= $"{(rise >= 0 ? "climb" : "descent")} {slope:F0} deg at {at} (limit {slopeLimit:F0})"; continue; }
            (int sr1, int sc1, int sr2, int sc2) = (nr, nc - 1, nr, nc + 1);
            float a = h[sr1 * cols + sc1], b = h[sr2 * cols + sc2];
            float tilt = !float.IsNaN(a) && !float.IsNaN(b) ? Deg(MathF.Abs(a - b), 2 * cell) : 0f;
            if (tilt > lim.TiltWall) { why ??= $"tilt {tilt:F0} deg at {at} (limit {lim.TiltWall:F0})"; continue; }
            return null;
        }
        return why ?? (edge ? "edge of the survey" : "route leaves the strip");
    }

    /// <summary>
    /// Hazards are traps (user 2026-12-09): cells at a cliff edge or wall (a step to a neighbour beyond the
    /// climb / descent limit) and remembered hazards cost a lot, and cells near them fade from weight to 0
    /// over reach cells, so the long route keeps well clear of edges instead of running along them.
    /// </summary>
    public static float[] TrapMargin(float[] h, int cols, int rows, PathLimits lim, bool[]? blocked, float cell, int reach, float weight)
    {
        var trap = new bool[h.Length];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                int k = r * cols + c;
                if (blocked != null && blocked[k]) { trap[k] = true; continue; }
                float h0 = h[k];
                if (float.IsNaN(h0)) { trap[k] = true; continue; }
                for (int dr = -1; dr <= 1 && !trap[k]; dr++)
                    for (int dc = -1; dc <= 1; dc++)
                    {
                        int rr = r + dr, cc = c + dc;
                        if ((dr == 0 && dc == 0) || rr < 0 || rr >= rows || cc < 0 || cc >= cols)
                            continue;
                        float h1 = h[rr * cols + cc];
                        if (float.IsNaN(h1))
                            continue;
                        float rise = h1 - h0, slope = Deg(MathF.Abs(rise), cell * MathF.Sqrt(dr * dr + dc * dc));
                        if (slope > (rise >= 0 ? lim.ClimbDeg : lim.DescendDeg)) { trap[k] = true; break; }
                    }
            }
        float[] cost = ClearanceCost(trap, cols, rows, reach, weight);
        for (int k = 0; k < cost.Length; k++)
            if (trap[k])
                cost[k] = 1.5f * weight;
        return cost;
    }

    /// <summary>
    /// Extra cost for cells close to a blocked one (user 2026-12-06: the line ran close past trees, then
    /// bent suddenly near them, "learning to ignore it"): weight at 1 cell from an obstacle, fading to 0
    /// at reach + 1 cells, so the line keeps a margin wherever there is room.
    /// </summary>
    public static float[] ClearanceCost(bool[] blocked, int cols, int rows, int reach, float weight)
    {
        var cost = new float[blocked.Length];
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                if (blocked[r * cols + c])
                    continue;
                int best = reach + 1;
                for (int dr = -reach; dr <= reach && best > 1; dr++)
                    for (int dc = -reach; dc <= reach; dc++)
                    {
                        int rr = r + dr, cc = c + dc;
                        if (rr < 0 || rr >= rows || cc < 0 || cc >= cols || !blocked[rr * cols + cc])
                            continue;
                        int d = Math.Max(Math.Abs(dr), Math.Abs(dc));
                        if (d < best) best = d;
                    }
                if (best <= reach)
                    cost[r * cols + c] = weight * (reach + 1 - best) / reach;
            }
        return cost;
    }

    /// <summary>A true hazard (user 2026-12-06: holes, cliffs, big drops only - never rocks or rough ground).</summary>
    public readonly record struct Hazard(int Row, int Col, int DirRow, int DirCol, bool Hole, bool Bank = false)
    {
        /// <summary>Short name for notices: Hole / Drop / Steep bank.</summary>
        public string Kind => Bank ? "Steep Bank" : Hole ? "Hole" : "Drop";
    }

    /// <summary>
    /// Hazard EDGES: a cell with ground whose neighbour (ahead / sideways) is a big drop (more than
    /// bigDropM lower) or has no ground while ground IS found beyond it (a hole). No ground with nothing
    /// beyond = the edge of the loaded area (~40-70 m in the first test), NOT a hazard. Hole = the ground
    /// comes back up beyond the low spot; else a drop / cliff. Nearby edges are merged: one marker per
    /// hazard, nearest first, at most max.
    /// </summary>
    /// Steep BANK (user 2026-12-06, 8th test: a dug trench/ridge was "a definite roll and no warning"):
    /// ground falling at least bankDeg (the vehicle's sideways tipping angle) over 2 cells and at least
    /// BankMinM in height - driving along or across it at an angle rolls the vehicle. 0 = off.
    public const float BankMinM = 1.2f;

    /// covered = cells with a building, vehicle, tree or rock standing on them (null = none known). The rays see
    /// the ground UNDER a grid, often dug or flattened lower (10th test: a building's base was flagged as a cliff),
    /// so an edge whose low side is covered is not a hazard - you would hit the obstacle first.
    public static List<Hazard> FindHazards(float[] h, int cols, int rows, float bigDropM, float descendDeg, int max, List<Hazard>? allEdges = null, int maxHoleRow = 15, float bankDeg = 0f, bool[]? covered = null,
        int rowFrom = 0, int rowTo = -1)   // a band of rows only (the 200 m circle spreads its search over steps)
    {
        var found = new List<Hazard>();
        ReadOnlySpan<(int Dr, int Dc)> dirs = stackalloc (int, int)[] { (1, 0), (0, -1), (0, 1), (-1, 0) };
        int rowEnd = rowTo < 0 ? rows : Math.Min(rowTo, rows);
        for (int r = Math.Max(0, rowFrom); r < rowEnd; r++)
            for (int c = 0; c < cols; c++)
            {
                float h0 = h[r * cols + c];
                if (float.IsNaN(h0))
                    continue;
                foreach (var (dr, dc) in dirs)
                {
                    int nr = r + dr, nc = c + dc;
                    if (nr < 0 || nr >= rows || nc < 0 || nc >= cols)
                        continue;
                    float h1 = h[nr * cols + nc];
                    if (covered != null && (covered[nr * cols + nc]
                        || (nr + dr >= 0 && nr + dr < rows && nc + dc >= 0 && nc + dc < cols && covered[(nr + dr) * cols + nc + dc])))
                        continue;   // a building / tree stands where the ground drops away
                    // The edge must be GROUND, not the top of a tree or boulder: level with the cell behind it.
                    int br = r - dr, bc = c - dc;
                    if (br >= 0 && br < rows && bc >= 0 && bc < cols)
                    {
                        float hb = h[br * cols + bc];
                        if (float.IsNaN(hb) || Math.Abs(h0 - hb) > bigDropM / 2)
                            continue;
                    }
                    bool hole;
                    if (float.IsNaN(h1))
                    {
                        // One missing ray can be a loading seam: a hole is at least 2 cells (4 m) across.
                        int fr = nr + dr, fc = nc + dc;
                        if (fr < 0 || fr >= rows || fc < 0 || fc >= cols || !float.IsNaN(h[fr * cols + fc]))
                            continue;
                        if (!GroundBeyond(h, cols, rows, nr, nc, dr, dc, out _))
                            continue;   // unloaded edge, not a hole
                        if (nr > maxHoleRow)
                            continue;   // far out a gap is usually ground not loaded yet (4th test: false holes ~55 m ahead)
                        hole = true;
                    }
                    else if (h0 - h1 > Cell * MathF.Tan(0.6f * descendDeg * MathF.PI / 180f))
                    {
                        // Going down here and it KEEPS going down steeply: a cliff, or the wall of a sinkhole.
                        // Judged on the AVERAGE wall slope (3rd test: a sinkhole with a rounded rim got no
                        // warning because its first step was not steep enough).
                        float low = h1;
                        int lr = nr, lc = nc;
                        for (int i = 1; i <= 4; i++)
                        {
                            int qr = nr + dr * i, qc = nc + dc * i;
                            if (qr < 0 || qr >= rows || qc < 0 || qc >= cols)
                                break;
                            float q = h[qr * cols + qc];
                            if (!float.IsNaN(q) && q < low) { low = q; lr = qr; lc = qc; }
                        }
                        if (h0 - low <= bigDropM)
                        {
                            if (IsBank(h, cols, rows, r, c, dr, dc, bankDeg))
                            {
                                found.Add(new Hazard(r, c, dr, dc, false, true));
                                break;
                            }
                            continue;
                        }
                        // ...and steep on AVERAGE down to the bottom, not one steep step on a drivable hill.
                        float dist = Cell * (MathF.Abs(lr - r) + MathF.Abs(lc - c));
                        if (Deg(h0 - low, dist) < descendDeg)
                        {
                            if (IsBank(h, cols, rows, r, c, dr, dc, bankDeg))
                            {
                                found.Add(new Hazard(r, c, dr, dc, false, true));
                                break;
                            }
                            continue;
                        }
                        hole = GroundBeyond(h, cols, rows, lr, lc, dr, dc, out float beyond) && beyond > low + bigDropM / 2;
                    }
                    else if (IsBank(h, cols, rows, r, c, dr, dc, bankDeg))
                    {
                        found.Add(new Hazard(r, c, dr, dc, false, true));
                        break;
                    }
                    else
                        continue;
                    found.Add(new Hazard(r, c, dr, dc, hole));
                    break;
                }
            }
        allEdges?.AddRange(found);   // every edge cell: the red rim line (user 2026-12-06)
        // Nearest first; merge edges within 5 cells of a kept one.
        found.Sort((a, b) => (a.Row * a.Row + Sq0(a.Col - cols / 2)).CompareTo(b.Row * b.Row + Sq0(b.Col - cols / 2)));
        var kept = new List<Hazard>();
        foreach (Hazard z in found)
        {
            if (kept.Any(k => Math.Abs(k.Row - z.Row) <= 5 && Math.Abs(k.Col - z.Col) <= 5))
                continue;
            kept.Add(z);
            if (kept.Count >= max)
                break;
        }
        return kept;
    }

    /// <summary>Does the ground fall from (r, c) at least bankDeg over the next 2 cells, by at least BankMinM?</summary>
    private static bool IsBank(float[] h, int cols, int rows, int r, int c, int dr, int dc, float bankDeg)
    {
        if (bankDeg <= 1f)
            return false;
        int qr = r + 2 * dr, qc = c + 2 * dc;
        if (qr < 0 || qr >= rows || qc < 0 || qc >= cols)
            return false;
        float h0 = h[r * cols + c], h1 = h[(r + dr) * cols + c + dc], h2 = h[qr * cols + qc];
        if (float.IsNaN(h0) || float.IsNaN(h1) || float.IsNaN(h2))
            return false;
        // The ground keeps going down past the step (a real bank, not one spike)...
        if (h2 > h1 + 0.3f || h1 >= h0)
            return false;
        // ...and is steep enough: over one cell (a short trench wall) or over two (a longer bank).
        float fall1 = h0 - h1, fall2 = h0 - h2;
        return (fall1 >= BankMinM && Deg(fall1, Cell) >= bankDeg)
            || (fall2 >= BankMinM && Deg(fall2, 2 * Cell) >= bankDeg);
    }

    /// <summary>First ground found 1..8 cells past (r, c) in the direction (dr, dc).</summary>
    private static bool GroundBeyond(float[] h, int cols, int rows, int r, int c, int dr, int dc, out float height)
    {
        for (int i = 1; i <= 8; i++)
        {
            int br = r + dr * i, bc = c + dc * i;
            if (br < 0 || br >= rows || bc < 0 || bc >= cols)
                break;
            float v = h[br * cols + bc];
            if (!float.IsNaN(v)) { height = v; return true; }
        }
        height = float.NaN;
        return false;
    }

    private static int Sq0(int x) => x * x;

    private static float Deg(float rise, float run) => MathF.Atan(rise / run) * 180f / MathF.PI;
    private static float Sq(float x) => x * x;
}
