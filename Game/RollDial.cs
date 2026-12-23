using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using System.Runtime.InteropServices;
using APath = Avalonia.Controls.Shapes.Path;

namespace SE2Drivetrain.Game;

/// <summary>
/// The ANTI-ROLL dial (user design session 2026-12-06, mockup in design\dial2.html): one round dial,
/// roll on the top arc (rear view icon), pitch on the bottom arc (side view icon), green / amber / red
/// zones from the vehicle's own limits, a pointer per arc. Two icon sets: a tall expedition truck and
/// a low utility truck, picked by the vehicle's sideways tip limit. Everything is drawn once in a
/// 220 x 220 canvas (scaled by a Viewbox); per update only transforms and colours change.
/// HUD rules (local discoveries): no GeometryGroup (crashes), several figures per StreamGeometry
/// instead, and keep the line segment count low (render assert above ~300 per frame).
/// </summary>
internal sealed class RollDial
{
    public const double Size = 220, C = 110;
    private const double R = 94, Span = 60, Gain = 1.1;
    private const double RearPivotY = C - 25, SidePivotY = C + 37.5;

    /// <summary>The tall icons are used below this build-shape angle (degrees). The shape is fixed per
    /// vehicle by the anti-roll step: measured once, again only after a power off/on (Y).</summary>
    public const float TallBelowDeg = 45f;   // user 2026-12-06: both six-wheelers (39 + 42 deg) are trucks; buggy 49 = low

    private static bool PickTall(string? vehicle, VehicleLimits? l) => l == null || l.Shape < TallBelowDeg;

    private static readonly Color White = Color.FromRgb(244, 244, 244), Ink = Color.FromRgb(20, 20, 20);
    private static readonly IBrush WhiteBrush = new SolidColorBrush(White), InkBrush = new SolidColorBrush(Ink);
    private static readonly IBrush GreenZone = new SolidColorBrush(Color.FromRgb(127, 209, 143));
    private static readonly IBrush AmberZone = new SolidColorBrush(Color.FromRgb(255, 190, 40));
    private static readonly IBrush RedZone = new SolidColorBrush(Color.FromRgb(255, 80, 70));

    public Canvas Root { get; } = new() { Width = Size, Height = Size };
    private readonly APath _green = ZonePath(GreenZone, 5), _amber = ZonePath(AmberZone, 6), _red = ZonePath(RedZone, 6);
    private readonly Canvas _rollPointerHost = FullCanvas(new RelativePoint(0.5, 0.5, RelativeUnit.Relative));
    private readonly Canvas _pitchPointerHost = FullCanvas(new RelativePoint(0.5, 0.5, RelativeUnit.Relative));
    private readonly RotateTransform _rollPointerTurn = new(), _pitchPointerTurn = new();
    private readonly APath _rollPointer, _pitchPointer;
    private readonly IconSet _tall, _low, _scan = new();
    // Scanned outline (Outline.cs): one picture per view, drawn once per scan and turned like the icons.
    // Bitmaps, not vector shapes: hundreds of cells would overflow the HUD renderer (local discoveries).
    private readonly Image _scanRear = new() { Stretch = Stretch.Fill }, _scanSide = new() { Stretch = Stretch.Fill };
    private readonly Image _scanRearRed = new() { Stretch = Stretch.Fill }, _scanSideRed = new() { Stretch = Stretch.Fill };
    private ScanShape? _shapeShown;
    private VehicleLimits? _zonesFor;
    private bool _zonesDrawn;

    /// <summary>One vehicle's pair of icons: rear view (turns with roll) and side view (turns with pitch).</summary>
    private sealed class IconSet
    {
        public readonly Canvas Rear = FullCanvas(new RelativePoint(0.5, RearPivotY / Size, RelativeUnit.Relative));
        public readonly Canvas Side = FullCanvas(new RelativePoint(0.5, SidePivotY / Size, RelativeUnit.Relative));
        public readonly RotateTransform RearTurn = new(), SideTurn = new();
        public readonly ScaleTransform SideFlip = new(1, 1);
        public readonly List<Shape> WhiteParts = new();
        // Physics Overlay (Num6): the centre of mass in each picture, on top, turning with it.
        public readonly Canvas RearDot = ComDotShape(), SideDot = ComDotShape();
        public IconSet()
        {
            Rear.RenderTransform = RearTurn;
            var g = new TransformGroup();
            g.Children.Add(SideFlip);
            g.Children.Add(SideTurn);
            Side.RenderTransform = g;
        }
        public bool Visible { set { Rear.IsVisible = value; Side.IsVisible = value; } }
    }

    public RollDial()
    {
        Root.Children.Add(new Ellipse { Width = 216, Height = 216, Fill = new SolidColorBrush(Color.FromArgb(184, 10, 10, 10)) });
        Canvas.SetLeft(Root.Children[^1], 2); Canvas.SetTop(Root.Children[^1], 2);
        Root.Children.Add(new Line
        {
            StartPoint = new Point(C - 80, C - 9), EndPoint = new Point(C + 80, C - 9),
            Stroke = new SolidColorBrush(Color.FromRgb(154, 154, 154)), StrokeThickness = 1,
            StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 4, 4 },
        });
        Root.Children.Add(_green); Root.Children.Add(_amber); Root.Children.Add(_red);
        Root.Children.Add(Ticks());
        _tall = BuildTall();
        _low = BuildLow();
        foreach (IconSet s in new[] { _tall, _low })
        {
            Root.Children.Add(s.Rear);
            Root.Children.Add(s.Side);
        }
        _low.Visible = false;
        _scan.Rear.Children.Add(_scanRear); _scan.Rear.Children.Add(_scanRearRed);
        _scan.Side.Children.Add(_scanSide); _scan.Side.Children.Add(_scanSideRed);
        Root.Children.Add(_scan.Rear);
        Root.Children.Add(_scan.Side);
        _scan.Visible = false;
        foreach (IconSet s in new[] { _tall, _low, _scan })
        {   // added last: drawn over the pictures
            s.Rear.Children.Add(s.RearDot);
            s.Side.Children.Add(s.SideDot);
        }
        // Pointers: a triangle just inside each arc, turned around the dial centre.
        _rollPointer = Shape(null, 1, InkBrush, c => Poly(c, true, (C - 7, C - 85), (C + 7, C - 85), (C, C - 97)));
        _pitchPointer = Shape(null, 1, InkBrush, c => Poly(c, true, (C + 7, C + 85), (C - 7, C + 85), (C, C + 97)));
        _rollPointerHost.RenderTransform = _rollPointerTurn;
        _pitchPointerHost.RenderTransform = _pitchPointerTurn;
        _rollPointerHost.Children.Add(_rollPointer);
        _pitchPointerHost.Children.Add(_pitchPointer);
        Root.Children.Add(_rollPointerHost);
        Root.Children.Add(_pitchPointerHost);
    }

    /// <summary>
    /// Show a reading. Roll + = leaning right, pitch + = nose up (degrees; NaN = no gravity). Pointer
    /// brushes come from the threat colours; rolledOver tints both icons red and turns the side view
    /// wheels-up.
    /// </summary>
    public void Show(string? vehicle, float roll, float pitch, VehicleLimits? limits, IBrush? rollPointer, IBrush? pitchPointer, bool rolledOver, IBrush? overBrush)
    {
        bool tall = PickTall(vehicle, limits);
        ScanShape? shape = vehicle != null ? WheelControl.SeatedScan() : null;
        if (shape != null && !ReferenceEquals(shape, _shapeShown))
            ShowScan(shape);
        bool scanned = shape != null;
        _tall.Visible = !scanned && tall;
        _low.Visible = !scanned && !tall;
        _scan.Visible = scanned;
        IconSet set = scanned ? _scan : tall ? _tall : _low;
        _setShown = set;
        // Crashed: only the upside-down rear view (it hangs into the side view otherwise; user 2026-12-06).
        set.Side.IsVisible = !rolledOver;
        _scanRear.IsVisible = _scanSide.IsVisible = !rolledOver;
        _scanRearRed.IsVisible = _scanSideRed.IsVisible = rolledOver;
        bool has = !float.IsNaN(roll) && !float.IsNaN(pitch);
        set.RearTurn.Angle = has ? roll : 0;
        set.SideTurn.Angle = has ? -pitch : 0;
        set.SideFlip.ScaleY = rolledOver ? -1 : 1;
        IBrush fill = rolledOver && overBrush != null ? overBrush : WhiteBrush;
        foreach (Shape s in _tall.WhiteParts.Concat(_low.WhiteParts))
            if (!ReferenceEquals(s.Fill, fill))
                s.Fill = fill;
        _rollPointerTurn.Angle = has ? DialAngle(roll) : 0;
        _pitchPointerTurn.Angle = has ? -DialAngle(pitch) : 0;
        _rollPointer.Fill = rollPointer;
        _pitchPointer.Fill = pitchPointer;
        _rollPointerHost.IsVisible = _pitchPointerHost.IsVisible = has;
        if (!_zonesDrawn || LimitsMoved(limits, _zonesFor))
            DrawZones(limits);
    }

    // ---- Physics Overlay: centre-of-mass dot ----

    private IconSet? _setShown;
    private double _scanScale;
    private const double DotR = 5.5;   // the quarters' radius; rim and halo outside it

    /// <summary>The centre-of-mass symbol (user 2026-12-21), as in the world: black / white quarters, dark rim, faint white halo.</summary>
    internal static Canvas ComDotShape() =>
        new() { Width = 2 * DotR, Height = 2 * DotR, IsVisible = false, Children = { new ComSymbol { Width = 2 * DotR, Height = 2 * DotR } } };

    /// <summary>The CoM symbol drawn as ONE image around one centre (user 2026-12-21: the quarters sat off-centre in the ring
    /// when they were separate shapes): a white glow fading to nothing at its outer edge, a dark rim, black / white quarters.
    /// Its box is the quarters' circle; the rim and glow draw outside it.</summary>
    private sealed class ComSymbol : Control
    {
        private static readonly IBrush Glow = new RadialGradientBrush
        {
            GradientStops =
            {
                new GradientStop(Color.FromArgb(140, 255, 255, 255), 0.75),
                new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0),
            },
        };

        public override void Render(DrawingContext ctx)
        {
            double r = Math.Min(Bounds.Width, Bounds.Height) / 2;
            var c = new Point(Bounds.Width / 2, Bounds.Height / 2);
            ctx.DrawEllipse(Glow, null, c, r * 1.6, r * 1.6);
            ctx.DrawEllipse(InkBrush, null, c, r * 1.13, r * 1.13);
            for (int q = 0; q < 4; q++)   // quarter 0 = top-right, clockwise
            {
                double a0 = q * Math.PI / 2, a1 = a0 + Math.PI / 2;
                var g = new StreamGeometry();
                using (StreamGeometryContext s = g.Open())
                {
                    s.BeginFigure(c, true);
                    s.LineTo(new Point(c.X + Math.Sin(a0) * r, c.Y - Math.Cos(a0) * r));
                    s.ArcTo(new Point(c.X + Math.Sin(a1) * r, c.Y - Math.Cos(a1) * r), new Size(r, r), 0, false, SweepDirection.Clockwise);
                    s.EndFigure(true);
                }
                ctx.DrawGeometry(q % 2 == 0 ? WhiteBrush : InkBrush, null, g);
            }
        }
    }

    /// <summary>
    /// Place the centre-of-mass dot in both pictures (null = hide). Called after Show. On the scanned outline it sits
    /// where the scan says (metres x the picture's scale); on the fixed icons it is placed from the wheels: between the
    /// tyres by the vehicle's own track / wheelbase, its height in wheel radii above the icon's ground line.
    /// </summary>
    public void ShowCom(ComDot? d)
    {
        foreach (IconSet s in new[] { _tall, _low, _scan })
            s.RearDot.IsVisible = s.SideDot.IsVisible = false;
        IconSet? set = _setShown;
        if (d == null || set == null)
            return;
        Point? rear = null, side = null;
        if (ReferenceEquals(set, _scan))
        {
            ScanShape? sh = _shapeShown;
            double s = _scanScale, cell = ScanOutline.Cell;
            if (sh != null && s > 0 && d.Scan is { } p && !double.IsNaN(sh.Rear.ZeroRow) && !double.IsNaN(sh.Side.ZeroRow))
            {   // the same placement as ShowScan: rear centreline on the dial centre, side picture centred on its pivot
                rear = new Point(C - p.L * s, C - 21 - sh.Rear.Rows * cell * s + (sh.Rear.ZeroRow - p.U / cell) * cell * s);
                side = new Point(C - sh.Side.Cols * cell * s / 2 + (sh.Side.CentreCol + p.F / cell) * cell * s,
                    SidePivotY - sh.Side.Rows * cell * s / 2 + (sh.Side.ZeroRow - p.U / cell) * cell * s);
            }
        }
        else
        {   // icon numbers from BuildTall / BuildLow: tyre centres, ground line, wheel radius, scale and offset
            bool tall = ReferenceEquals(set, _tall);
            var (halfTrack, rearGround, rearR, rs) = tall ? (18.6, 3.4, 6.9, 1.05) : (17.6, 6.5, 6.75, 1.4);
            var (mid, halfBase, sideGround, sideR, ss, dx, dy) = tall ? (0.0, 20.7, 6.9, 6.9, 1.431, 2.45, 11.35) : (3.5, 25.7, 5.4, 6.8, 1.4, -0.25, 8.3);
            if (!float.IsNaN(d.HeightRadii))
            {
                if (!float.IsNaN(d.SideRel))
                    rear = new Point(C + rs * (-d.SideRel * halfTrack), RearPivotY + rs * (rearGround - d.HeightRadii * rearR));
                if (!float.IsNaN(d.AlongRel))
                    side = new Point(C + ss * (mid + d.AlongRel * halfBase + dx), SidePivotY + ss * (sideGround - d.HeightRadii * sideR + dy));
            }
        }
        Put(set.RearDot, rear);
        Put(set.SideDot, side);

        static void Put(Canvas dot, Point? at)
        {
            if (at is not { } p || double.IsNaN(p.X) || double.IsNaN(p.Y))
                return;
            Canvas.SetLeft(dot, Math.Clamp(p.X, 8, Size - 8) - DotR);
            Canvas.SetTop(dot, Math.Clamp(p.Y, 8, Size - 8) - DotR);
            dot.IsVisible = true;
        }
    }

    // ---- scanned outline ----

    private const double PxPerUnit = ScanOutline.PxPerUnit;
    private const int Pad = 2;            // empty pixels round the picture, room for the dark rim

    /// <summary>UI thread: draw a newly published scan into fresh bitmaps (a bitmap's texture is read once).</summary>
    private void ShowScan(ScanShape shape)
    {
        _shapeShown = shape;
        double cell = ScanOutline.Cell;
        double s = ScanOutline.UnitsPerMetre(shape);
        _scanScale = s;
        if (shape.Solid is { } solid)
        {   // the same places as the outline below: both use the scan's cells
            PlaceSolid(_scanRear, _scanRearRed, solid.Rear, C - shape.Rear.CentreCol * cell * s, C - 21 - shape.Rear.Rows * cell * s, cell * s);
            PlaceSolid(_scanSide, _scanSideRed, solid.Side, C - shape.Side.Cols * cell * s / 2, SidePivotY - shape.Side.Rows * cell * s / 2, cell * s);
            return;
        }
        // Rear: bottom 21 units above the dial centre, centreline on the dial centre.
        Place(_scanRear, _scanRearRed, shape.Rear, s, C - shape.Rear.CentreCol * cell * s, C - 21 - shape.Rear.Rows * cell * s);
        // Side: centred on its pivot.
        Place(_scanSide, _scanSideRed, shape.Side, s, C - shape.Side.Cols * cell * s / 2, SidePivotY - shape.Side.Rows * cell * s / 2);
    }

    /// <summary>The solid picture as drawn, and a red version of it for a crash.</summary>
    private static void PlaceSolid(Image normal, Image red, SolidView v, double left, double top, double cellUnits)
    {
        var tinted = new byte[v.Rgba.Length];
        for (int i = 0; i < tinted.Length; i += 4)
        {
            double light = Math.Min((0.3 * v.Rgba[i] + 0.59 * v.Rgba[i + 1] + 0.11 * v.Rgba[i + 2]) / 255 * 1.6, v.Rgba[i + 3] / 255.0);
            tinted[i] = (byte)(255 * light); tinted[i + 1] = (byte)(80 * light); tinted[i + 2] = (byte)(70 * light); tinted[i + 3] = v.Rgba[i + 3];
        }
        foreach (var (img, bytes) in new[] { (normal, v.Rgba), (red, tinted) })
        {
            img.Source = Bitmap(bytes, v.W, v.H);
            img.Width = v.W / PxPerUnit;
            img.Height = v.H / PxPerUnit;
            Canvas.SetLeft(img, left + v.Left * cellUnits);
            Canvas.SetTop(img, top + v.Top * cellUnits);
        }
    }

    private static void Place(Image white, Image red, ScanView v, double s, double left, double top)
    {
        foreach (var (img, body) in new[] { (white, White), (red, Color.FromRgb(255, 80, 70)) })
        {
            img.Source = Render(v, s, body, out int w, out int h);
            img.Width = w / PxPerUnit;
            img.Height = h / PxPerUnit;
            Canvas.SetLeft(img, left - Pad / PxPerUnit);
            Canvas.SetTop(img, top - Pad / PxPerUnit);
        }
    }

    /// <summary>Cells to pixels: 3 x 3 samples per pixel (soft edges), then a dark rim outside the shape.</summary>
    private static WriteableBitmap Render(ScanView v, double s, Color body, out int w, out int h)
    {
        double cellPx = ScanOutline.Cell * s * PxPerUnit;
        w = (int)Math.Ceiling(v.Cols * cellPx) + 2 * Pad;
        h = (int)Math.Ceiling(v.Rows * cellPx) + 2 * Pad;
        var rgba = new float[w * h * 4];   // premultiplied
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                float r = 0, g = 0, b = 0, a = 0;
                for (int sy = 0; sy < 3; sy++)
                    for (int sx = 0; sx < 3; sx++)
                    {
                        int c = (int)Math.Floor((x - Pad + (sx + 0.5) / 3) / cellPx), rr = (int)Math.Floor((y - Pad + (sy + 0.5) / 3) / cellPx);
                        Color col;
                        switch (v.At(rr, c))
                        {
                            case '.': continue;
                            case 'W': col = Color.FromRgb(38, 50, 59); break;
                            case 'O': col = Color.FromRgb(60, 60, 60); break;
                            default: col = body; break;
                        }
                        r += col.R; g += col.G; b += col.B; a += 255;
                    }
                int i = (y * w + x) * 4;
                rgba[i] = r / 9; rgba[i + 1] = g / 9; rgba[i + 2] = b / 9; rgba[i + 3] = a / 9;
            }
        // Dark rim: pixels outside the shape that touch it.
        var bytes = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                float a = rgba[i + 3];
                float near = 0;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int xx = x + dx, yy = y + dy;
                        if (xx >= 0 && yy >= 0 && xx < w && yy < h)
                            near = Math.Max(near, rgba[((yy * w + xx) * 4) + 3]);
                    }
                float rim = Math.Max(0, near - a);   // coverage the rim adds here
                float ra = Math.Min(255, a + rim);
                bytes[i] = (byte)Math.Min(255, (rgba[i] * a / 255) + Ink.R * rim / 255);
                bytes[i + 1] = (byte)Math.Min(255, (rgba[i + 1] * a / 255) + Ink.G * rim / 255);
                bytes[i + 2] = (byte)Math.Min(255, (rgba[i + 2] * a / 255) + Ink.B * rim / 255);
                bytes[i + 3] = (byte)ra;
            }
        return Bitmap(bytes, w, h);
    }

    private static WriteableBitmap Bitmap(byte[] bytes, int w, int h)
    {
        var bmp = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormats.Rgba8888, AlphaFormat.Premul);
        using (ILockedFramebuffer fb = bmp.Lock())
            Marshal.Copy(bytes, 0, fb.Address, bytes.Length);   // tightly packed (the reported stride is wrong)
        return bmp;
    }

    /// <summary>Redraw zones only when a limit moved by more than half a degree (limits come from a live CoM).</summary>
    private static bool LimitsMoved(VehicleLimits? a, VehicleLimits? b) =>
        (a == null) != (b == null) || (a != null && b != null && (Math.Abs(a.Left - b.Left) > 0.5f || Math.Abs(a.Right - b.Right) > 0.5f
            || Math.Abs(a.NoseUp - b.NoseUp) > 0.5f || Math.Abs(a.NoseDown - b.NoseDown) > 0.5f));

    private static double DialAngle(double deg) => Math.Clamp(deg, -Span, Span) * Gain;

    /// <summary>Green to 70 %, amber to 90 %, red beyond, of each direction's own limit.</summary>
    private void DrawZones(VehicleLimits? l)
    {
        _zonesFor = l;
        _zonesDrawn = true;
        _green.IsVisible = _amber.IsVisible = _red.IsVisible = l != null;
        if (l == null)
            return;
        var dirs = new (double Limit, int Side, bool Bottom)[]
        {
            (l.Right, 1, false), (l.Left, -1, false), (l.NoseUp, 1, true), (l.NoseDown, -1, true),
        };
        _green.Data = Geo(c => { foreach (var d in dirs) Arc(c, 0, d.Side * Math.Min(Span, d.Limit * 0.7), d.Bottom); });
        _amber.Data = Geo(c => { foreach (var d in dirs) Arc(c, d.Side * Math.Min(Span, d.Limit * 0.7), d.Side * Math.Min(Span, d.Limit * 0.9), d.Bottom); });
        _red.Data = Geo(c => { foreach (var d in dirs) Arc(c, d.Side * Math.Min(Span, d.Limit * 0.9), d.Side * Span, d.Bottom); });
    }

    private static Point OnArc(double deg, double r, bool bottom)
    {
        double a = DialAngle(deg) * Math.PI / 180;
        return bottom ? new Point(C + r * Math.Sin(a), C + r * Math.Cos(a)) : new Point(C + r * Math.Sin(a), C - r * Math.Cos(a));
    }

    private static void Arc(StreamGeometryContext c, double fromDeg, double toDeg, bool bottom)
    {
        if (Math.Abs(toDeg - fromDeg) < 0.2)
            return;
        int n = Math.Max(2, (int)Math.Ceiling(Math.Abs(toDeg - fromDeg) * Gain / 8));
        c.BeginFigure(OnArc(fromDeg, R, bottom), false);
        for (int i = 1; i <= n; i++)
            c.LineTo(OnArc(fromDeg + (toDeg - fromDeg) * i / n, R, bottom));
        c.EndFigure(false);
    }

    private static APath Ticks()
    {
        var p = new APath { Stroke = new SolidColorBrush(Color.FromRgb(207, 207, 207)), StrokeThickness = 1.3 };
        p.Data = Geo(c =>
        {
            foreach (bool bottom in new[] { false, true })
                for (int d = -60; d <= 60; d += 10)
                {
                    c.BeginFigure(OnArc(d, R + 5, bottom), false);
                    c.LineTo(OnArc(d, R + (d % 30 == 0 ? 12 : 9), bottom));
                    c.EndFigure(false);
                }
        });
        return p;
    }

    private static APath ZonePath(IBrush b, double w) => new() { Stroke = b, StrokeThickness = w };

    private static Canvas FullCanvas(RelativePoint origin) => new() { Width = Size, Height = Size, RenderTransformOrigin = origin };

    // ---- drawing helpers (icon units mapped to dial points by a Map function) ----

    private delegate Point Map(double x, double y);

    private static StreamGeometry Geo(Action<StreamGeometryContext> draw)
    {
        var g = new StreamGeometry();
        using (StreamGeometryContext c = g.Open())
            draw(c);
        return g;
    }

    private static void Poly(StreamGeometryContext c, bool closed, params (double X, double Y)[] pts)
    {
        c.BeginFigure(new Point(pts[0].X, pts[0].Y), closed);
        for (int i = 1; i < pts.Length; i++)
            c.LineTo(new Point(pts[i].X, pts[i].Y));
        c.EndFigure(closed);
    }

    private static APath Shape(IBrush? fill, double stroke, IBrush? strokeBrush, Action<StreamGeometryContext> draw) =>
        new() { Fill = fill, Stroke = strokeBrush, StrokeThickness = stroke, Data = Geo(draw) };

    /// <summary>A closed outline in icon units; arcs ("A", cx, cy, r, fromRad, toRad) become short lines.</summary>
    private static void Outline(StreamGeometryContext c, Map m, params object[] items)
    {
        bool started = false;
        void To(double x, double y)
        {
            if (!started) { c.BeginFigure(m(x, y), true); started = true; }
            else c.LineTo(m(x, y));
        }
        for (int i = 0; i < items.Length;)
        {
            if (items[i] is string)
            {
                double cx = D(items[i + 1]), cy = D(items[i + 2]), r = D(items[i + 3]);
                double a0 = D(items[i + 4]), a1 = D(items[i + 5]);
                const int n = 6;
                for (int k = 1; k <= n; k++)
                {
                    double a = a0 + (a1 - a0) * k / n;
                    To(cx + r * Math.Cos(a), cy + r * Math.Sin(a));
                }
                i += 6;
            }
            else
            {
                To(D(items[i]), D(items[i + 1]));
                i += 2;
            }
        }
        c.EndFigure(true);
    }

    // Literals like 0 arrive boxed as int: convert instead of unboxing.
    private static double D(object o) => Convert.ToDouble(o, System.Globalization.CultureInfo.InvariantCulture);

    private static Map Scaled(double pivotY, double s, double dx, double dy) =>
        (x, y) => new Point(C + s * (x + dx), pivotY + s * (y + dy));

    private static APath Filled(IconSet set, Map m, double s, Action<StreamGeometryContext, Map> draw)
    {
        var p = Shape(WhiteBrush, 0.8 * s, InkBrush, c => draw(c, m));
        set.WhiteParts.Add(p);
        return p;
    }

    private static APath Dark(Map m, Action<StreamGeometryContext, Map> draw) => Shape(InkBrush, 0, null, c => draw(c, m));

    private static APath Lines(Map m, double width, Action<StreamGeometryContext, Map> draw) => Shape(null, width, InkBrush, c => draw(c, m));

    private static void Seg(StreamGeometryContext c, Map m, double x1, double y1, double x2, double y2)
    {
        c.BeginFigure(m(x1, y1), false);
        c.LineTo(m(x2, y2));
        c.EndFigure(false);
    }

    private static void Rect(StreamGeometryContext c, Map m, double x, double y, double w, double h) =>
        Outline(c, m, x, y, x + w, y, x + w, y + h, x, y + h);

    /// <summary>A side-view wheel: white tyre, tread blocks round the edge, rim ring, dark hub.</summary>
    private static void Wheel(IconSet set, Canvas host, Map m, double s, double x, double y, double r)
    {
        Point ctr = m(x, y);
        Ellipse Circle(double rr, IBrush? fill, double stroke)
        {
            var e = new Ellipse { Width = 2 * rr * s, Height = 2 * rr * s, Fill = fill, Stroke = InkBrush, StrokeThickness = stroke * s };
            Canvas.SetLeft(e, ctr.X - rr * s);
            Canvas.SetTop(e, ctr.Y - rr * s);
            host.Children.Add(e);
            return e;
        }
        set.WhiteParts.Add(Circle(r, WhiteBrush, 0.8));
        host.Children.Add(Lines(m, 0.6 * s, (c, mm) =>
        {
            for (int i = 0; i < 16; i++)
            {
                double a = i * Math.PI / 8;
                Seg(c, mm, x + Math.Cos(a) * r * 0.8, y + Math.Sin(a) * r * 0.8, x + Math.Cos(a) * r, y + Math.Sin(a) * r);
            }
        }));
        Circle(r * 0.6, null, 0.6);
        Circle(r * 0.23, InkBrush, 0);
    }

    /// <summary>A rear-view tyre: white rounded block with an X tread.</summary>
    private static void RearTyre(IconSet set, Canvas host, Map m, double s, double x, double y, double w, double h, double rx, double inset, double step, int count)
    {
        Point tl = m(x, y);
        var t = new Rectangle { Width = w * s, Height = h * s, RadiusX = rx * s, RadiusY = rx * s, Fill = WhiteBrush, Stroke = InkBrush, StrokeThickness = 0.8 * s };
        Canvas.SetLeft(t, tl.X);
        Canvas.SetTop(t, tl.Y);
        host.Children.Add(t);
        set.WhiteParts.Add(t);
        double a = x + inset, b = x + w - inset, y0 = y + (h - step * count) / 2;
        host.Children.Add(Lines(m, 0.55 * s, (c, mm) =>
        {
            for (int i = 0; i < count; i++)
            {
                double yy = y0 + i * step;
                Seg(c, mm, a, yy, b, yy + step);
                Seg(c, mm, b, yy, a, yy + step);
            }
        }));
    }

    // ---- the tall expedition truck (design\tall_side_vector.js / tall_rear_vector.js) ----

    private static IconSet BuildTall()
    {
        var set = new IconSet();
        const double ss = 1.431;
        Map side = Scaled(SidePivotY, ss, 2.45, 11.35);
        Canvas sc = set.Side;
        sc.Children.Add(Filled(set, side, ss, (c, m) => Outline(c, m,
            -32.0, -29.6, 0.4, -29.6, 3.0, -27.0, 3.0, -10.2, -32.9, -10.2, -37.7, -13.2, -35.5, -26.1)));
        sc.Children.Add(Filled(set, side, ss, (c, m) => Outline(c, m,
            3.9, -23.4, 16.8, -23.4, 20.1, -14.9, 28.8, -12.2, 30.0, -3.9, 28.1, -3.9,
            "A", 20.7, 0.0, 8.4, -0.4845, -2.963,
            -12.4, -1.5,
            "A", -20.7, 0.0, 8.4, -0.1789, -2.657,
            -28.6, -3.3, -29.5, -3.3, -29.5, -6.4, -31.5, -6.4, -31.5, -9.3, 3.9, -9.3)));
        sc.Children.Add(Dark(side, (c, m) =>
        {
            Outline(c, m, 7.4, -21.3, 15.3, -21.3, 17.4, -14.3, 7.4, -14.3);
            Outline(c, m, 20.9, -13.2, 24.6, -12.3, 24.6, -9.9, 21.5, -9.9);
        }));
        sc.Children.Add(Filled(set, side, ss, (c, m) => Rect(c, m, 29.8, -6.6, 3.0, 3.6)));
        Wheel(set, sc, side, ss, -20.7, 0, 6.9);
        Wheel(set, sc, side, ss, 20.7, 0, 6.9);

        const double rs = 1.05;
        Map rear = Scaled(RearPivotY, rs, 0, 0);
        Canvas rc = set.Rear;
        RearTyre(set, rc, rear, rs, -22.4, -10.4, 7.6, 13.8, 2.2, 1.4, 2.6, 4);
        RearTyre(set, rc, rear, rs, 14.8, -10.4, 7.6, 13.8, 2.2, 1.4, 2.6, 4);
        rc.Children.Add(Dark(rear, (c, m) =>
        {
            Rect(c, m, -15, -4.6, 30, 2.2);                                   // axle
            Outline(c, m, -4.6, -3.3, -3.3, -5.9, 0, -6.3, 3.3, -5.9, 4.6, -3.3, 3.3, -0.7, 0, -0.3, -3.3, -0.7);   // differential
            Rect(c, m, -12.6, -11.1, 2.6, 7);                                 // spring posts
            Rect(c, m, 10.0, -11.1, 2.6, 7);
        }));
        rc.Children.Add(Filled(set, rear, rs, (c, m) => Outline(c, m,
            -22.2, -12.9, 22.2, -12.9, 22.2, -8.8, 13.8, -6.9, -13.8, -6.9, -22.2, -8.8)));
        rc.Children.Add(Dark(rear, (c, m) =>
        {
            Rect(c, m, -20.2, -12, 7, 2.7);                                   // tail lights
            Rect(c, m, 13.5, -12, 7, 2.7);
            Outline(c, m, -0.6, -11.6, 0.6, -11.6, 0.6, -8.6, 0, -8.0, -0.6, -8.6);   // hitch hook
        }));
        rc.Children.Add(Lines(rear, 0.55 * rs, (c, m) =>
        {
            Seg(c, m, -11, -12.9, -11, -7.1);
            Seg(c, m, 10.9, -12.9, 10.9, -7.1);
            Rect(c, m, -1.9, -12.4, 3.6, 2.8);
        }));
        rc.Children.Add(Filled(set, rear, rs, (c, m) => Outline(c, m,
            -22.2, -43.3, -19.2, -46.3, 19.2, -46.3, 22.2, -43.3, 22.2, -13.6, -22.2, -13.6)));
        rc.Children.Add(Lines(rear, 0.55 * rs, (c, m) => Seg(c, m, -22.2, -18.8, 22.2, -18.8)));
        return set;
    }

    // ---- the low utility truck (design\low_utility_vector.js) ----

    private static IconSet BuildLow()
    {
        var set = new IconSet();
        const double ss = 1.4;
        Map side = Scaled(SidePivotY, ss, -0.25, 8.3);
        Canvas sc = set.Side;
        sc.Children.Add(Filled(set, side, ss, (c, m) => Outline(c, m,
            -36.0, -16.0, -13.0, -22.0, 17.5, -22.0, 19.5, -15.0, 35.5, -12.5, 36.5, -5.0,
            "A", 29.2, -1.4, 8.2, -0.458, -3.129,
            -14.0, -1.5,
            "A", -22.2, -1.4, 8.2, -0.0122, -2.688,
            -36.0, -5.0)));
        sc.Children.Add(Dark(side, (c, m) =>
        {
            Rect(c, m, -7, -20.3, 8.8, 5.8);
            Rect(c, m, 7, -20.3, 8, 5.8);
            Outline(c, m, -11, -20.3, -13, -20.3, -23.6, -17.5, -23.6, -14.5, -11, -14.5);
        }));
        sc.Children.Add(Lines(side, 0.8 * ss, (c, m) => Seg(c, m, 18.2, -21.2, 19.6, -15.6)));
        Wheel(set, sc, side, ss, 29.2, -1.4, 6.8);
        Wheel(set, sc, side, ss, -22.2, -1.4, 6.8);

        const double rs = 1.4;
        Map rear = Scaled(RearPivotY, rs, 0, 0);
        Canvas rc = set.Rear;
        RearTyre(set, rc, rear, rs, -20.3, -7, 5.4, 13.5, 1.8, 1.0, 2.5, 4);
        RearTyre(set, rc, rear, rs, 14.9, -7, 5.4, 13.5, 1.8, 1.0, 2.5, 4);
        rc.Children.Add(Filled(set, rear, rs, (c, m) => Outline(c, m,
            -19.5, -2, -19.5, -20, -17.5, -22, 17.5, -22, 19.5, -20, 19.5, -2)));
        rc.Children.Add(Dark(rear, (c, m) =>
        {
            Rect(c, m, -13.5, -19.5, 27, 6);
            Rect(c, m, -17.3, -10, 3.5, 3);
            Rect(c, m, 13.8, -10, 3.5, 3);
        }));
        rc.Children.Add(Lines(rear, 0.8 * rs, (c, m) => Seg(c, m, -19.5, -4, 19.5, -4)));
        return set;
    }
}
