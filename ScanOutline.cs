namespace SE2Drivetrain;

/// <summary>
/// One view of a scanned vehicle as cells of 0.1 m: '.' empty, '#' body, 'W' glass, 'O' tyre,
/// 'G' / 'M' / 'I' turret (Gatling / missile / interior, from the drawn art). Row 0 = top. Immutable once published.
/// Rear view: column 0 = the vehicle's left side; CentreCol = where the centreline falls (in columns).
/// Side view: column 0 = the back, front on the right; CentreCol = where the scan frame's forward 0 falls.
/// ZeroRow = the row where the scan frame's height 0 falls (the Physics Overlay places the centre of mass with it).
/// </summary>
internal sealed record ScanView(int Cols, int Rows, char[] Cells, double CentreCol, double ZeroRow = double.NaN)
{
    public char At(int r, int c) => r >= 0 && c >= 0 && r < Rows && c < Cols ? Cells[r * Cols + c] : '.';
}

/// <summary>The scanned outline of one vehicle (published by the scanner, read by the dial).</summary>
internal sealed record ScanShape(string Vehicle, ScanView Rear, ScanView Side, long Id, ScanFrame? Frame = null,
    Game.SolidPicture? Solid = null);

/// <summary>The scan's vehicle frame in GRID-LOCAL space (origin, left / up / forward axes). A point at (left l, up u, forward f):
/// rear column = CentreCol - l / Cell, side column = CentreCol + f / Cell, row = ZeroRow - u / Cell.</summary>
internal sealed record ScanFrame(Keen.VRage.Library.Mathematics.Vector3 OriginL, Keen.VRage.Library.Mathematics.Vector3 LeftL,
    Keen.VRage.Library.Mathematics.Vector3 UpL, Keen.VRage.Library.Mathematics.Vector3 FwdL);

/// <summary>
/// Plain rules that turn raw scan cells into the dial outline: trim, then turrets. The scan only sees a
/// turret's dome collider, so each dome (a run of turret cells) is replaced by the user's art, scaled to
/// fit inside the dome's width at the deck and its height. Side view: pointing forward. Rear view:
/// turned sideways, pointing outward (left turret left, right turret right) - turrets wander anyway, so
/// any direction is as true (user 2026-12-06). A picture, not a live aim.
/// </summary>
internal static class ScanOutline
{
    public const float Cell = 0.1f;
    public const double PxPerUnit = 2;   // bitmap pixels per dial unit (the dial is scaled by a Viewbox)

    /// <summary>Dial units per metre: how large this vehicle is drawn on the gauge.</summary>
    public static double UnitsPerMetre(ScanShape s) => Math.Min(84 / (s.Side.Cols * (double)Cell),
        Math.Min(64 / (s.Rear.Cols * (double)Cell), 50 / (Math.Max(s.Rear.Rows, s.Side.Rows) * (double)Cell)));

    /// <summary>Trim empty rows/columns; centreCol is the centreline column before trimming.</summary>
    public static ScanView Trim(char[,] g, double centreCol, double zeroRow = double.NaN)
    {
        int rows = g.GetLength(0), cols = g.GetLength(1);
        int r0 = rows, r1 = -1, c0 = cols, c1 = -1;
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
                if (g[r, c] != '.') { r0 = Math.Min(r0, r); r1 = Math.Max(r1, r); c0 = Math.Min(c0, c); c1 = Math.Max(c1, c); }
        if (r1 < 0)
            return new ScanView(1, 1, new[] { '.' }, 0);
        int w = c1 - c0 + 1, h = r1 - r0 + 1;
        var cells = new char[w * h];
        for (int r = 0; r < h; r++)
            for (int c = 0; c < w; c++)
                cells[r * w + c] = g[r0 + r, c0 + c];
        return new ScanView(w, h, cells, centreCol - c0, zeroRow - r0);
    }

    /// <summary>Replace every scanned turret dome ('G' Gatling, 'M' missile) by its art.</summary>
    public static ScanView PlaceTurrets(ScanView v, bool rear)
    {
        var rows = new List<char[]>();
        for (int r = 0; r < v.Rows; r++)
        {
            var row = new char[v.Cols];
            Array.Copy(v.Cells, r * v.Cols, row, 0, v.Cols);
            rows.Add(row);
        }
        int cols = v.Cols;
        double centre = v.CentreCol;
        var blobs = new List<(char Kind, int A, int B, int R0, int R1, int Sa, int Sb)>();
        foreach (char kind in new[] { 'G', 'M', 'I' })
        {
            bool ColHas(int c) { foreach (char[] row in rows) if (row[c] == kind) return true; return false; }
            for (int c = 0; c < cols; c++)
            {
                if (!ColHas(c) || (c > 0 && ColHas(c - 1)))
                    continue;
                int e = c;
                while (e + 1 < cols && ColHas(e + 1))
                    e++;
                (int A, int B)? Span(int r)
                {
                    int a = -1, b = -1;
                    for (int q = c; q <= e; q++)
                        if (rows[r][q] == kind) { if (a < 0) a = q; b = q; }
                    return a < 0 ? null : (a, b);
                }
                int r0 = 0;
                while (r0 < rows.Count && Span(r0) == null)
                    r0++;
                if (r0 >= rows.Count)
                    continue;
                int r1 = r0;
                // Exposed dome: rows from its top until the deck (anything not empty) meets it.
                while (r1 + 1 < rows.Count && Span(r1 + 1) is { } s
                    && (s.B + 1 >= cols || rows[r1 + 1][s.B + 1] == '.') && (s.A - 1 < 0 || rows[r1 + 1][s.A - 1] == '.'))
                    r1++;
                var sp = Span(r1)!.Value;
                blobs.Add((kind, c, e, r0, r1, sp.A, sp.B));
            }
        }
        if (blobs.Count == 0)
            return v;
        // Clear the scanned domes above the deck, then draw the art.
        foreach (var b in blobs)
            for (int r = 0; r <= b.R1; r++)
                for (int c = b.A; c <= b.B; c++)
                    if (rows[r][c] == b.Kind)
                        rows[r][c] = '.';
        int shift = 0;
        foreach (var b0 in blobs)
        {
            var b = b0;
            b.R0 += shift; b.R1 += shift;
            TurretArt art = b.Kind == 'M' ? TurretArt.Missile : TurretArt.Gatling;
            double baseW = art.BaseRight - art.BaseLeft;
            // Art pixels per cell: fit inside the dome's width at the deck and its height.
            // Interior turret: its real barrels are short, so the WHOLE art (barrel too) fits the dome width.
            double k = Math.Max((b.Kind == 'I' ? art.Width : baseW) / (b.Sb - b.Sa + 1), (double)art.Height / (b.R1 - b.R0 + 1));
            double cx = (b.Sa + b.Sb + 1) / 2.0, acx = (art.BaseLeft + art.BaseRight) / 2;
            bool flip = rear && cx < centre;   // rear view: left turret points left
            int top = b.R1 + 1 - (int)Math.Ceiling(art.Height / k);
            if (top < 0)
            {   // Taller than the scan box: add empty rows on top.
                for (int i = 0; i < -top; i++)
                    rows.Insert(0, Enumerable.Repeat('.', cols).ToArray());
                shift += -top;
                b.R1 += -top;
            }
            int ext = (int)Math.Ceiling(Math.Max(acx, art.Width - acx) / k) + 1;
            if (!rear && cx + ext >= cols)
            {   // Side view: the barrel may reach past the front; widen the picture.
                int add = (int)Math.Ceiling(cx + ext) + 1 - cols;
                for (int r = 0; r < rows.Count; r++)
                {
                    var wider = Enumerable.Repeat('.', cols + add).ToArray();
                    Array.Copy(rows[r], wider, cols);
                    rows[r] = wider;
                }
                cols += add;
            }
            for (int r = 0; r <= b.R1; r++)
                for (int c = Math.Max(0, (int)Math.Floor(cx - ext)); c <= Math.Min(cols - 1, (int)Math.Ceiling(cx + ext)); c++)
                {
                    double d = (c + 0.5 - cx) * k;
                    int x = (int)Math.Floor(flip ? acx - d : acx + d);
                    int y = (int)Math.Floor(art.Height - (b.R1 + 0.5 - r) * k);
                    if (rows[r][c] == '.' && art.On(x, y))
                        rows[r][c] = b.Kind;
                }
        }
        var g = new char[rows.Count, cols];
        for (int r = 0; r < rows.Count; r++)
            for (int c = 0; c < cols; c++)
                g[r, c] = rows[r][c];
        return Trim(g, centre, v.ZeroRow + rows.Count - v.Rows);   // rows added on top move height 0 down
    }
}
