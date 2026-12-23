using System.Numerics;
using Keen.VRage.Core.Model.Data;
using Keen.VRage.Core.Model.Serialization.Binary;
using Keen.VRage.Game.Armor.Data;
using Keen.VRage.Library.Serialization.Binary;
using Keen.VRage.Library.Utils;

namespace SE2Drivetrain.Game;

/// <summary>One block (or tyre) to draw. ToFrame: model space to the scan frame, x = left, y = up, z = forward (metres).</summary>
/// <param name="Model">Its model or armor file; null = draw the box.</param>
/// <param name="Paint">Hue, saturation, value (0..1); null = unpainted.</param>
/// <param name="Box">Its box in the scan frame (min, max), drawn when the shape can't be read.</param>
/// <param name="Turret">'G' / 'M' / 'I' for a turret with drawn art: its base and gun are drawn whole, or the art stays.</param>
internal sealed record PictureItem(ResourceHandle? Model, Matrix4x4 ToFrame, Vector3? Paint, (Vector3 Min, Vector3 Max) Box, bool Tyre = false, char Turret = '\0');

/// <summary>A drawn view: premultiplied RGBA. Left / Top = its corner in scan cells (ScanView columns / rows, may be negative).</summary>
internal sealed record SolidView(int W, int H, byte[] Rgba, double Left, double Top);

/// <summary>Both views of one vehicle, drawn at PxPerMetre pixels per metre.</summary>
internal sealed record SolidPicture(SolidView Rear, SolidView Side, double PxPerMetre, string Summary);

/// <summary>
/// The gauge's solid vehicle picture (look approved by the user 2026-12-23): every block's real shape in its paint, seen
/// straight from behind and from the right; nearer parts lighter, deeper parts darker, a thin dark edge where something
/// sits behind something else. Runs once per scan on a background thread; reads content files only, no entities.
/// The way block models and armor sides are read and placed is based on MIT licensed code: tools\BlockShapes-LICENSE.txt.
/// </summary>
internal sealed class BlockPicture
{
    private const int Ss = 4;            // samples per pixel, each way
    private const float MarginM = 0.5f;  // room round the scanned outline (tyres and antennas reach past it)
    private const float MaxReachM = 6f;  // most room added for a gun reaching past the outline
    private const double MaxSeconds = 20;
    private const byte Body = 0, Glass = 1, Rubber = 2, Bare = 3;   // Bare = never takes the paint

    private readonly record struct Tri(Vector3 A, Vector3 B, Vector3 C, Vector3 N, byte Kind);

    /// <summary>One view being drawn: a depth and a colour per sample.</summary>
    private sealed class Canvas
    {
        public required bool Rear;
        public required ScanView View;
        public float PxPerM, OffX, OffY;   // sample position = OffX + metres x k
        public int W, H;                   // samples
        public double Left, Top;           // cells
        public required float[] Z;
        public required Vector3[] C;       // colour before the depth shade
    }

    private readonly Func<ResourceHandle, (string Name, byte[] Data)?> _read;
    private readonly Dictionary<ResourceHandle, List<Tri>?> _meshes = new();
    private readonly Dictionary<ResourceHandle, ArmorBlockSide?> _sides = new();
    private string? _firstError;

    /// <param name="read">A content file by its handle: its name and bytes, or null when there is none.</param>
    public BlockPicture(Func<ResourceHandle, (string Name, byte[] Data)?> read) => _read = read;

    public SolidPicture Draw(IReadOnlyList<PictureItem> items, ScanView rear, ScanView side, double pxPerMetre)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var turrets = new List<(PictureItem Item, List<Tri> Mesh)>();
        var real = new HashSet<char>();
        var art = new HashSet<char>();   // kinds with a turret that could not be read: these keep the drawn art
        foreach (PictureItem item in items)
            if (item.Turret != '\0')
            {
                if (TurretMesh(item.Model) is { } whole) { turrets.Add((item, whole)); real.Add(item.Turret); }
                else art.Add(item.Turret);
            }
        real.ExceptWith(art);
        turrets.RemoveAll(t => !real.Contains(t.Item.Turret));
        // A real gun can reach past the scanned outline: make room for it.
        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);
        foreach (var (item, mesh) in turrets)
            foreach (Tri t in mesh)
                foreach (Vector3 corner in new[] { t.A, t.B, t.C })
                {
                    Vector3 p = Vector3.Transform(corner, item.ToFrame);
                    lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p);
                }
        Canvas[] views = { NewCanvas(true, rear, (float)pxPerMetre, lo, hi), NewCanvas(false, side, (float)pxPerMetre, lo, hi) };
        int shapes = 0, boxes = 0;
        long tris = 0;
        void DrawMesh(List<Tri> mesh, Matrix4x4 m, bool tyre, Vector3 paint)
        {
            tris += mesh.Count;
            foreach (Tri t in mesh)
            {
                Vector3 a = Vector3.Transform(t.A, m), b = Vector3.Transform(t.B, m), c = Vector3.Transform(t.C, m), n = Vector3.TransformNormal(t.N, m);
                Vector3 colour = Colour(t.Kind, tyre, paint);
                foreach (Canvas v in views)
                    Fill(v, a, b, c, n, colour);
            }
        }
        Vector3 PaintOf(PictureItem item) => item.Paint is { } p ? Rgb(p) : Unpainted;
        foreach (var (item, mesh) in turrets)
            DrawMesh(mesh, item.ToFrame, false, PaintOf(item));
        foreach (PictureItem item in items)
        {
            if (item.Turret != '\0')
                continue;
            if (clock.Elapsed.TotalSeconds > MaxSeconds)
                throw new TimeoutException($"more than {MaxSeconds:F0} s");
            List<Tri>? mesh = item.Model is { } h ? MeshOf(h) : null;
            Matrix4x4 m = item.ToFrame;
            if (mesh == null) { mesh = BoxMesh(item.Box.Min, item.Box.Max); m = Matrix4x4.Identity; boxes++; }
            else shapes++;
            DrawMesh(mesh, m, item.Tyre, PaintOf(item));
        }
        if (shapes == 0 && turrets.Count == 0)
            throw new InvalidDataException($"no real shapes, {boxes} boxes; first unreadable: {_firstError ?? "no models"}");
        return new SolidPicture(Finish(views[0], real), Finish(views[1], real), pxPerMetre,
            $"{shapes} real shapes, {boxes} boxes, {turrets.Count} real turrets{(art.Count == 0 ? "" : $" (kept the drawing for {string.Join(", ", art)})")}, {tris} triangles, {clock.ElapsedMilliseconds} ms{(_firstError == null ? "" : "; first unreadable: " + _firstError)}");
    }

    // ---- turrets ----

    /// <summary>The gun parts of each turret by its base model, level and facing the way the block was placed. The game hangs
    /// them on the base's "Subpart" point (ConditionalSubPartsDefinition, client only), so model and place are listed here
    /// (content 4.1.1). A turret not listed, or with an unreadable part, keeps its drawn art.</summary>
    private static readonly Dictionary<Guid, (string Model, Vector3 At)[]> Guns = new()
    {
        [new Guid("16ab5016-2086-48a0-946b-5e1f1af051d1")] = new[]
        {
            ("780b91c1-b2ed-4e64-9841-a95db2a8867a", new Vector3(.125f, 2.625f, .125f)),   // swivel
            ("65cd189a-f063-4d60-a512-c32b18d52598", new Vector3(.125f, 2.625f, .125f)),   // gun
            ("db11d664-4120-4dd8-8d36-371b096df5e0", new Vector3(.125f, 2.625f, .125f)),   // barrels
        },
        [new Guid("c42c660f-fadd-4b8d-a459-04aa4b595fd1")] = new[]
        {
            ("c0daef10-ed78-4f5e-8dd7-4a8313ccaeaf", new Vector3(.125f, .125f, .125f)),
            ("29f4df34-367c-4d56-bd70-3a33848fdbe7", new Vector3(.125f, 1f, .125f)),
        },
        [new Guid("50a2ad37-5e73-413f-a136-d9a541fe12a6")] = new[]   // large rocket turret
        {
            ("d0d6d83b-4374-4773-b2ca-a1a1d24a514f", new Vector3(.125f, .125f, .125f)),
            ("e52f624f-089d-4d14-ac86-150d65d0da20", new Vector3(.125f, 2.625f, .125f)),
        },
        [new Guid("8e9698b4-6c32-4202-bab7-29fd3ce3ab8d")] = new[]
        {
            ("f59a316e-0f60-48dd-8976-eaf8032c92ba", new Vector3(.125f, .125f, .125f)),
            ("c60a673d-58c0-4478-b735-606835fe9f33", new Vector3(.125f, .125f, .125f)),
        },
    };

    /// <summary>Base and gun as one shape in the block's model space; null when the turret is unknown or a part can't be read.</summary>
    private List<Tri>? TurretMesh(ResourceHandle? model)
    {
        if (model is not { } h || !Guns.TryGetValue(System.Runtime.CompilerServices.Unsafe.BitCast<ResourceHandle, Guid>(h), out var gun) || MeshOf(h) is not { } foot)
            return null;
        var whole = new List<Tri>(foot);
        foreach (var (part, at) in gun)
        {
            if (MeshOf(new ResourceHandle(new Guid(part))) is not { } mesh)
                return null;
            foreach (Tri t in mesh)
                whole.Add(t with { A = t.A + at, B = t.B + at, C = t.C + at, Kind = t.Kind == Body ? Bare : t.Kind });   // the game paints only the base (user 2026-12-23)
        }
        return whole;
    }

    // ---- shapes ----

    private List<Tri>? MeshOf(ResourceHandle h)
    {
        if (_meshes.TryGetValue(h, out List<Tri>? mesh))
            return mesh;
        string name = "?";
        try
        {
            if (_read(h) is { } file)
            {
                name = file.Name;
                mesh = new List<Tri>();
                if (name.EndsWith(".armblock", StringComparison.OrdinalIgnoreCase))
                    Armor(ArmorBlockModel.Load(new MemoryStream(file.Data), name).Root, mesh);
                else
                    Model(name, file.Data, mesh);
                if (mesh.Count == 0)
                    mesh = null;
            }
            if (mesh == null)
                _firstError ??= $"{name} (no shape in it)";
        }
        catch (Exception ex)
        {
            mesh = null;
            _firstError ??= $"{name} ({ex.GetType().Name}: {ex.Message})";
        }
        return _meshes[h] = mesh;
    }

    /// <summary>A block model file: the second detail level when there is one (plenty at this size); stickers left out.</summary>
    private static void Model(string name, byte[] data, List<Tri> mesh)
    {
        using var archive = new BinaryArchiveReader(new MemoryStream(data), name, leaveStreamOpen: true);
        using var reader = new VRageBinaryModelReader(archive);
        ModelData model = reader.ReadModelData();
        var lod = reader.ReadLOD(model.LODs != null && model.LODs.Length > 1 ? 1 : 0);
        VertexData vertices = lod.ReadVertexData();
        MeshData parts = lod.ReadMeshData();
        if (vertices.Vertices == null || vertices.TriangleIndices == null || parts.Parts == null)
            return;
        Vector3[] at = vertices.Vertices.Select(v => new Vector3(v.X, v.Y, v.Z)).ToArray();
        int start = 0;
        foreach (MeshData.Part part in parts.Parts)
        {
            string material = part.Material.ToString();
            bool Has(string s) => material.Contains(s, StringComparison.OrdinalIgnoreCase);
            byte kind = Has("Glass") || Has("Window") ? Glass : Has("Rubber") ? Rubber : Body;
            if (!Has("Decal"))
                for (int i = start; i + 2 < Math.Min(start + part.IndicesCount, vertices.TriangleIndices.Length); i += 3)
                    Add(mesh, at[vertices.TriangleIndices[i]], at[vertices.TriangleIndices[i + 1]], at[vertices.TriangleIndices[i + 2]], kind);
            start += part.IndicesCount;
        }
    }

    /// <summary>Armor: a tree of nodes, each with side meshes placed by whole-number rotation and half-cell offset.</summary>
    private void Armor(ArmorBlockNode? node, List<Tri> mesh)
    {
        if (node == null)
            return;
        foreach (ArmorBlockNodeSideRef s in node.Sides)
        {
            if (!_sides.TryGetValue(s.SrcSide, out ArmorBlockSide? side))
                _sides[s.SrcSide] = side = _read(s.SrcSide) is { } f ? ArmorBlockSide.Load(new MemoryStream(f.Data), f.Name) : null;
            if (side == null || !side.Nodes.TryGetValue(s.SrcPlace, out ArmorBlockSideNode place) || place.LODs.IsDefaultOrEmpty)
                continue;
            Vector3 fwd = Direction((int)s.Rotation.Forward), up = Direction((int)s.Rotation.Up), right = Vector3.Cross(up, -fwd);
            Vector3 at = new Vector3(s.Offset.X, s.Offset.Y, s.Offset.Z) * 0.125f;
            var m = new Matrix4x4(right.X, right.Y, right.Z, 0, up.X, up.Y, up.Z, 0, -fwd.X, -fwd.Y, -fwd.Z, 0, at.X, at.Y, at.Z, 1);
            ArmorBlockSideMesh lod = place.LODs[0];
            var v = new Vector3[lod.Vertices.Length];
            for (int i = 0; i < v.Length; i++)
            {
                var p = lod.Vertices[i].Position.ToVector4();
                v[i] = Vector3.Transform(new Vector3(p.X, p.Y, p.Z), m);
            }
            for (int i = 0; i + 2 < lod.Indices.Length; i += 3)
                Add(mesh, v[lod.Indices[i]], v[lod.Indices[i + 1]], v[lod.Indices[i + 2]], Body);
        }
        if (!node.Children.IsDefaultOrEmpty)
            foreach (ArmorBlockNode? child in node.Children)
                Armor(child, mesh);
    }

    private static Vector3 Direction(int d) => d switch
    {
        0 => new Vector3(0, 0, -1), 1 => new Vector3(0, 0, 1), 2 => new Vector3(-1, 0, 0),
        3 => new Vector3(1, 0, 0), 4 => new Vector3(0, 1, 0), _ => new Vector3(0, -1, 0),
    };

    private static void Add(List<Tri> mesh, Vector3 a, Vector3 b, Vector3 c, byte kind)
    {
        Vector3 n = Vector3.Cross(b - a, c - a);
        float len = n.Length();
        if (len > 1e-10f)
            mesh.Add(new Tri(a, b, c, n / len, kind));
    }

    private static List<Tri> BoxMesh(Vector3 lo, Vector3 hi)
    {
        var mesh = new List<Tri>(12);
        Vector3 P(int i) => new((i & 1) != 0 ? hi.X : lo.X, (i & 2) != 0 ? hi.Y : lo.Y, (i & 4) != 0 ? hi.Z : lo.Z);
        foreach (var (a, b, c, d) in new[] { (0, 1, 3, 2), (4, 5, 7, 6), (0, 1, 5, 4), (2, 3, 7, 6), (0, 2, 6, 4), (1, 3, 7, 5) })
        {
            Add(mesh, P(a), P(b), P(c), Body);
            Add(mesh, P(a), P(c), P(d), Body);
        }
        return mesh;
    }

    // ---- colours ----

    private static readonly Vector3 Unpainted = new(.62f, .64f, .66f);

    private static Vector3 Colour(byte kind, bool tyre, Vector3 paint) => kind switch
    {
        Glass => new Vector3(.20f, .29f, .36f),
        Rubber when tyre => new Vector3(.30f),
        _ when tyre => new Vector3(.62f),
        Bare => Unpainted * .73f + new Vector3(.21f),
        _ => paint * .73f + new Vector3(.21f),   // dark paint lifted a little: the gauge itself is dark
    };

    private static Vector3 Rgb(Vector3 hsv)
    {
        float s = Math.Clamp(hsv.Y, 0, 1), v = Math.Clamp(hsv.Z, 0, 1), h = (hsv.X % 1 + 1) % 1 * 6, f = h - MathF.Floor(h);
        float p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f));
        return ((int)h % 6) switch { 0 => new(v, t, p), 1 => new(q, v, p), 2 => new(p, v, t), 3 => new(p, q, v), 4 => new(t, p, v), _ => new(v, p, q) };
    }

    // ---- drawing ----

    private static Canvas NewCanvas(bool rear, ScanView view, float pxPerM, Vector3 lo, Vector3 hi)
    {
        double margin = MarginM / ScanOutline.Cell, left = margin, right = margin, top = margin;   // cells
        if (hi.X >= lo.X)
        {   // Room for the guns, at most MaxReachM past the outline.
            double Room(double metres) => Math.Clamp(metres / ScanOutline.Cell + 1, margin, MaxReachM / ScanOutline.Cell);
            left = Room((rear ? hi.X : -lo.Z) - view.CentreCol * ScanOutline.Cell);
            right = Room((rear ? -lo.X : hi.Z) - (view.Cols - view.CentreCol) * ScanOutline.Cell);
            top = Room(hi.Y - view.ZeroRow * ScanOutline.Cell);
        }
        int w = (int)Math.Ceiling((view.Cols + left + right) * ScanOutline.Cell * pxPerM) * Ss, h = (int)Math.Ceiling((view.Rows + top + margin) * ScanOutline.Cell * pxPerM) * Ss;
        var z = new float[w * h];
        Array.Fill(z, float.MaxValue);
        return new Canvas
        {
            Rear = rear, View = view, PxPerM = pxPerM, W = w, H = h, Left = -left, Top = -top, Z = z, C = new Vector3[w * h],
            OffX = (float)((view.CentreCol + left) * ScanOutline.Cell * pxPerM * Ss), OffY = (float)((view.ZeroRow + top) * ScanOutline.Cell * pxPerM * Ss),
        };
    }

    private static readonly Vector3 LightRear = Vector3.Normalize(new Vector3(.45f, .75f, -.6f)), LightSide = Vector3.Normalize(new Vector3(-.6f, .75f, .35f));

    private static void Fill(Canvas v, Vector3 a, Vector3 b, Vector3 c, Vector3 n, Vector3 colour)
    {
        float k = v.PxPerM * Ss;
        // Rear: picture left = vehicle left, depth = forward. Side from the right: picture right = front, depth = left.
        Vector3 P(Vector3 p) => v.Rear ? new(v.OffX - p.X * k, v.OffY - p.Y * k, p.Z) : new(v.OffX + p.Z * k, v.OffY - p.Y * k, p.X);
        a = P(a); b = P(b); c = P(c);
        float area = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
        if (!(Math.Abs(area) > 1e-6f))
            return;
        int x0 = Math.Max(0, (int)MathF.Floor(Math.Min(a.X, Math.Min(b.X, c.X)))), x1 = Math.Min(v.W - 1, (int)MathF.Ceiling(Math.Max(a.X, Math.Max(b.X, c.X))));
        int y0 = Math.Max(0, (int)MathF.Floor(Math.Min(a.Y, Math.Min(b.Y, c.Y)))), y1 = Math.Min(v.H - 1, (int)MathF.Ceiling(Math.Max(a.Y, Math.Max(b.Y, c.Y))));
        if (x0 > x1 || y0 > y1)
            return;
        if ((v.Rear ? n.Z : n.X) > 0)
            n = -n;   // the side we look at
        Vector3 lit = colour * (.5f + .5f * Math.Max(0, Vector3.Dot(n, v.Rear ? LightRear : LightSide)));
        for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                float px = x + .5f, py = y + .5f;
                float u = ((b.X - px) * (c.Y - py) - (c.X - px) * (b.Y - py)) / area, w = ((c.X - px) * (a.Y - py) - (a.X - px) * (c.Y - py)) / area, q = 1 - u - w;
                if (u < 0 || w < 0 || q < 0)
                    continue;
                float z = u * a.Z + w * b.Z + q * c.Z;
                int o = y * v.W + x;
                if (z < v.Z[o]) { v.Z[o] = z; v.C[o] = lit; }
            }
    }

    private static SolidView Finish(Canvas v, HashSet<char> realTurrets)
    {
        float near = float.MaxValue, far = float.MinValue;
        foreach (float z in v.Z)
            if (z < float.MaxValue) { near = Math.Min(near, z); far = Math.Max(far, z); }
        if (far < near)
            throw new InvalidDataException("nothing was drawn");
        var colour = new Vector3[v.Z.Length];
        var on = new bool[v.Z.Length];
        int r = Math.Max(2, (int)(Ss * Math.Min(1.4f, v.PxPerM / 60f)));
        float cellPx = ScanOutline.Cell * v.PxPerM * Ss;
        for (int y = 0; y < v.H; y++)
            for (int x = 0; x < v.W; x++)
            {
                int o = y * v.W + x;
                if (v.Z[o] == float.MaxValue)
                {   // A turret that could not be read keeps its drawn art (it stands in the scanned outline's cells).
                    char cell = v.View.At((int)Math.Floor(y / cellPx + v.Top), (int)Math.Floor(x / cellPx + v.Left));
                    if (cell is 'G' or 'M' or 'I' && !realTurrets.Contains(cell))
                    { on[o] = true; colour[o] = new Vector3(.72f, .73f, .75f); }
                    continue;
                }
                on[o] = true;
                float depth = (v.Z[o] - near) / Math.Max(.01f, far - near);
                bool edge = false;
                for (int j = -r; j <= r && !edge; j += r)
                    for (int i = -r; i <= r; i += r)
                    {
                        int xx = x + i, yy = y + j;
                        if (xx >= 0 && yy >= 0 && xx < v.W && yy < v.H && v.Z[yy * v.W + xx] < v.Z[o] - .3f) { edge = true; break; }
                    }
                colour[o] = Vector3.Clamp(v.C[o] * ((1.08f - .75f * depth) * 1.12f), Vector3.Zero, Vector3.One) * (edge ? .38f : 1f);
            }
        // Samples to pixels, then a dark rim outside the shape.
        int w = v.W / Ss, h = v.H / Ss;
        var cover = new float[w * h];
        var sum = new Vector3[w * h];
        for (int y = 0; y < v.H; y++)
            for (int x = 0; x < v.W; x++)
                if (on[y * v.W + x]) { int o = y / Ss * w + x / Ss; cover[o] += 1f / (Ss * Ss); sum[o] += colour[y * v.W + x] / (Ss * Ss); }
        var rgba = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = y * w + x;
                float most = 0;
                for (int j = Math.Max(0, y - 1); j <= Math.Min(h - 1, y + 1); j++)
                    for (int i = Math.Max(0, x - 1); i <= Math.Min(w - 1, x + 1); i++)
                        most = Math.Max(most, cover[j * w + i]);
                float rim = Math.Max(0, most - cover[o]);
                Vector3 c = Vector3.Clamp((sum[o] + new Vector3(.08f) * rim) * 255f, Vector3.Zero, new Vector3(255));
                rgba[o * 4] = (byte)c.X; rgba[o * 4 + 1] = (byte)c.Y; rgba[o * 4 + 2] = (byte)c.Z;
                rgba[o * 4 + 3] = (byte)Math.Min(255, (cover[o] + rim) * 255);
            }
        return new SolidView(w, h, rgba, v.Left, v.Top);
    }
}
