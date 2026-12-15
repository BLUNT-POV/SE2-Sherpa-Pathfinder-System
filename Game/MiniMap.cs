using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Keen.VRage.Core.Input;
using Keen.VRage.Input;
using Keen.VRage.Library.Mathematics;
using SE2Core;
using Vector3 = Keen.VRage.Library.Mathematics.Vector3;
using Vector3D = Keen.VRage.Library.Mathematics.Vector3D;

namespace SE2Drivetrain.Game;

/// <summary>
/// Route minimap, step 1 (Numpad4; design settled 2026-12-13, PARKED-IDEAS "Mini map overview of the route"):
/// a GPS-style box top-right, heading-up, the vehicle arrow a quarter up from the bottom. Shows the driven ground
/// (grey), the route ahead in the 3D line's difficulty colours (green / orange, thin orange = long plan), the next
/// destination and later GPS stops (cyan) and hazards (red outlines within 200 m, dots further off; dashed amber = difficult climb). Num+ / Num- zoom 250 m - 2 km across the box.
/// Information only. Only with Pathfinder ON; hidden while the map / terminal is open.
/// Step 2 (not here): off-route dashed line + edge marker, merging close stops / hazards at far zoom.
/// </summary>
internal static partial class WheelControl
{
    private static readonly DigitalInput MapKey = PluginKeys.Get("miniMap", "Keyboard::Numpad4");
    private static readonly DigitalInput ZoomInKey = PluginKeys.Get("mapZoomIn", "Keyboard::NumpadAdd");
    private static readonly DigitalInput ZoomOutKey = PluginKeys.Get("mapZoomOut", "Keyboard::NumpadSubtract");
    private static bool _mapWasDown, _zoomInWasDown, _zoomOutWasDown;
    private static volatile bool _mapOn;
    private static readonly double[] MapZooms = { 250, 500, 1000, 2000 };   // metres across the box
    private static volatile int _mapZoom = 1;                                // starts at 500 m, kept

    private const double MapW = 300, MapH = 200;
    private const double MapArrowX = MapW / 2, MapArrowY = MapH * 0.75;      // bottom-middle, a quarter up
    private const double MapTopShare = 0.06;                                 // top of the box, share of screen height

    /// <summary>The seated vehicle on the ground, published by the server step (PathStep, ~20 Hz).</summary>
    private sealed record MiniPose(string Vehicle, Vector3D Ground, Vector3 Fwd, Vector3 Up, long AtMs);
    private static volatile MiniPose? _miniPose;

    // Driven trail: server-thread list, published as an array (every TrailStepM, the last TrailMax points).
    private const double TrailStepM = 10;
    private const int TrailMax = 300;
    private static readonly List<Vector3D> _trail = new();
    private static string? _trailVehicle;
    private static volatile Vector3D[] _trailSnap = Array.Empty<Vector3D>();

    // Known hazards (HazardMemory.cs): copied here when they change, so the screen thread never reads the live list.
    private static int _hazardVer, _hazardSnapVer = -1;
    private static volatile Vector3D[] _hazardSnap = Array.Empty<Vector3D>();

    private static Border? _mapPanel;
    private static Canvas? _mapCanvas;
    private static TextBlock? _mapZoomText;
    private static IBrush? _mapGreen, _mapOrange, _mapGrey, _mapCyan, _mapRed, _mapAmber, _mapWhite, _mapShadow;

    /// <summary>Server step (PathStep): where the vehicle is and which way it faces; grows the driven trail.</summary>
    private static void MiniMapPose(string vehicle, Vector3D ground, Vector3 fwd, Vector3 up, long now)
    {
        _miniPose = new MiniPose(vehicle, ground, fwd, up, now);
        if (_trailVehicle != vehicle)
        {
            _trailVehicle = vehicle;
            _trail.Clear();
        }
        if (_trail.Count == 0 || (_trail[^1] - ground).Length() >= TrailStepM)
        {
            _trail.Add(ground);
            if (_trail.Count > TrailMax)
                _trail.RemoveAt(0);
            _trailSnap = _trail.ToArray();
        }
        if (_hazardVer != _hazardSnapVer)
        {
            _hazardSnapVer = _hazardVer;
            _hazardSnap = _knownHazards.ToArray();
        }
    }

    /// <summary>With the route (ClearPath): the driven trail starts again.</summary>
    private static void ClearMiniTrail()
    {
        _trailVehicle = null;
        _trailSnap = Array.Empty<Vector3D>();
    }

    /// <summary>Called from the input handler every frame (with the other gauge keys).</summary>
    private static void MapKeyCheck(InputDeviceManager dm)
    {
        bool down = dm.Keyboard?.GetDigitalState(MapKey) ?? false;
        if (down && !_mapWasDown && _seatedVehicle != null)
        {
            _mapOn = !_mapOn;
            Log.Write($"Minimap {(_mapOn ? "on" : "off")}{(_pathOn ? "" : " (shows when Pathfinder is ON)")}.");
            if (_mapOn && !_pathOn)
                Toast($"Minimap needs Pathfinder ON ({PluginKeys.Label("pathfinder", "Keyboard::Numpad1")})", 3);
            Avalonia.Threading.Dispatcher.UIThread.Post(ApplyGaugeVisibility);
        }
        _mapWasDown = down;
        bool zin = dm.Keyboard?.GetDigitalState(ZoomInKey) ?? false;
        bool zout = dm.Keyboard?.GetDigitalState(ZoomOutKey) ?? false;
        if (_mapOn && _seatedVehicle != null && ((zin && !_zoomInWasDown) || (zout && !_zoomOutWasDown)))
        {
            int z = Math.Clamp(_mapZoom + (zin && !_zoomInWasDown ? -1 : 1), 0, MapZooms.Length - 1);
            if (z != _mapZoom)
            {
                _mapZoom = z;
                Log.Write($"Minimap zoom {ZoomLabel()}.");
            }
        }
        _zoomInWasDown = zin;
        _zoomOutWasDown = zout;
    }

    private static string ZoomLabel()
    {
        double m = MapZooms[_mapZoom];
        return m >= 1000 ? $"{m / 1000:0.#} km" : $"{m:0} m";
    }

    /// <summary>UI thread, from BuildGauge.</summary>
    private static Border BuildMiniMap(IBrush plate, IBrush dim)
    {
        _mapGreen = new SolidColorBrush(Color.FromRgb(90, 210, 110));
        _mapOrange = new SolidColorBrush(Color.FromRgb(255, 140, 0));
        _mapGrey = new SolidColorBrush(Color.FromRgb(140, 140, 140));
        _mapCyan = new SolidColorBrush(Color.FromRgb(80, 220, 255));
        _mapRed = new SolidColorBrush(Color.FromRgb(230, 30, 25));
        _mapAmber = new SolidColorBrush(Color.FromRgb(255, 170, 0));
        _mapWhite = new SolidColorBrush(Color.FromRgb(255, 255, 255));
        _mapShadow = new SolidColorBrush(Color.FromArgb(220, 10, 10, 10));
        _mapCanvas = new Canvas { Width = MapW, Height = MapH, ClipToBounds = true };
        _mapZoomText = new TextBlock { Foreground = dim, FontSize = 10 };
        var host = new Panel();
        host.Children.Add(_mapCanvas);
        host.Children.Add(new Border
        {
            Child = _mapZoomText, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 4, 2),
        });
        return new Border
        {
            Child = host, Background = plate, CornerRadius = new CornerRadius(4), Padding = new Thickness(3),
            BorderBrush = dim, BorderThickness = new Thickness(1), Opacity = 0.92, IsHitTestVisible = false, IsVisible = false,
        };
    }

    /// <summary>UI thread, 10 times a second: show / hide and redraw.</summary>
    private static void UpdateMiniMap()
    {
        if (_mapPanel == null || _mapCanvas == null)
            return;
        MiniPose? pose = _miniPose;
        bool show = _mapOn && _pathOn && _tagWasOn != false && _seatedVehicle is { } sv
            && pose != null && pose.Vehicle == sv.Name && Environment.TickCount64 - pose.AtMs < 2000;
        _mapPanel.IsVisible = show;
        if (!show)
            return;
        _mapZoomText!.Text = ZoomLabel();
        DrawMiniMap(pose!);
        FirstFire("minimap-draw", "Minimap drawn.");
    }

    private static void DrawMiniMap(MiniPose pose)
    {
        var c = _mapCanvas!;
        c.Children.Clear();
        double scale = MapW / MapZooms[_mapZoom];   // px per metre
        Vector3 fwd = pose.Fwd, up = pose.Up;
        Vector3 right = Vector3.Normalize(Vector3.Cross(fwd, up));
        Point P(Vector3D w)
        {
            Vector3 d = (Vector3)(w - pose.Ground);
            return new Point(MapArrowX + d.Dot(right) * scale, MapArrowY - d.Dot(fwd) * scale);
        }
        bool Near(Point p) => p.X > -MapW && p.X < 2 * MapW && p.Y > -MapH && p.Y < 2 * MapH;

        void Line(IList<Point> pts, IBrush brush, double width)
        {
            if (pts.Count > 1)
                c.Children.Add(new Polyline { Points = pts, Stroke = brush, StrokeThickness = width, StrokeJoin = PenLineJoin.Round, StrokeLineCap = PenLineCap.Round });
        }
        // Long or many-point lines: only the stretch near the box, split where it leaves it.
        void Path(Vector3D[] world, int from, IBrush brush, double width)
        {
            var run = new List<Point>();
            for (int i = from; i < world.Length; i++)
            {
                Point p = P(world[i]);
                if (Near(p))
                    run.Add(p);
                else
                {
                    Line(run, brush, width);
                    run = new List<Point>();
                }
            }
            Line(run, brush, width);
        }
        // Pairs of world points = separate strokes of one shape.
        void Pairs(Vector3D[] world, IBrush brush, double width)
        {
            var shape = new StreamGeometry();
            bool any = false;
            using (StreamGeometryContext g = shape.Open())
                for (int i = 0; i + 1 < world.Length; i += 2)
                {
                    Point a = P(world[i]), b = P(world[i + 1]);
                    if (!Near(a) || !Near(b))
                        continue;
                    g.BeginFigure(a, false);
                    g.LineTo(b);
                    g.EndFigure(false);
                    any = true;
                }
            if (any)
                c.Children.Add(new Avalonia.Controls.Shapes.Path { Data = shape, Stroke = brush, StrokeThickness = width, StrokeLineCap = PenLineCap.Round });
        }
        void Dot(Vector3D w, double r, IBrush fill)
        {
            Point p = P(w);
            if (p.X < -r || p.X > MapW + r || p.Y < -r || p.Y > MapH + r)
                return;
            var e = new Ellipse { Width = 2 * r, Height = 2 * r, Fill = fill, Stroke = _mapShadow, StrokeThickness = 1 };
            Canvas.SetLeft(e, p.X - r);
            Canvas.SetTop(e, p.Y - r);
            c.Children.Add(e);
        }

        // 1. Ground already driven: grey.
        Path(_trailSnap, 0, _mapGrey!, 3);

        // Hazards within 200 m as OUTLINES (user 2026-12-15): the world's own lines from the circle scan - red = edges and the
        // foot of rocks, dashed amber = difficult climbs. Under the route. Each colour is one shape, so it stays cheap.
        CircleMarkers? cm = _circleMarkers;
        bool circle = cm != null && Environment.TickCount64 - cm.AtMs <= 5000;
        if (circle)
        {
            Pairs(cm!.Draw.Steep, _mapAmber!, 1.5);
            Pairs(cm.Draw.Rim, _mapRed!, 2);
        }

        // 2. Long route ahead (thin orange), from the point nearest the vehicle on.
        PathTarget? target = _target;
        if (target != null && _farRoute is { } fr && ReferenceEquals(fr.Target, target) && fr.Points.Length > 1)
        {
            NearestPoint(fr.Points, pose.Ground, out int near);
            Path(fr.Points, near, _mapOrange!, 1.5);
        }

        // 3. Near route: green = easy, orange = harder (same as the 3D line), from the vehicle on.
        if (_route is { } route && route.Points.Length > 1 && Environment.TickCount64 - route.AtMs < 2000)
        {
            NearestPoint(route.Points, pose.Ground, out int near);
            var run = new List<Point> { P(route.Points[near]) };
            bool hard = near + 1 < route.Hard.Length && route.Hard[near + 1];
            for (int i = near + 1; i < route.Points.Length; i++)
            {
                if (route.Hard[i] != hard)
                {
                    Line(run, hard ? _mapOrange! : _mapGreen!, 4);
                    run = new List<Point> { run[^1] };
                    hard = route.Hard[i];
                }
                run.Add(P(route.Points[i]));
            }
            Line(run, hard ? _mapOrange! : _mapGreen!, 4);
        }

        // 4. Hazards passed earlier, outside the circle (red dots), later GPS stops (small cyan), next destination (cyan).
        foreach (Vector3D h in _hazardSnap)
            if (!circle || (h - pose.Ground).LengthSquared() > (CircleR - 10.0) * (CircleR - 10.0))
                Dot(h, 3, _mapRed!);
        foreach (PathTarget stop in _nextStops)
            Dot(stop.Position, 4, _mapCyan!);
        if (target != null)
            Dot(target.Position, 6, _mapCyan!);

        // 5. The vehicle: a white arrow pointing up (heading-up map).
        var arrow = new Polygon
        {
            Points = new List<Point> { new(MapArrowX, MapArrowY - 9), new(MapArrowX + 6, MapArrowY + 6), new(MapArrowX, MapArrowY + 2), new(MapArrowX - 6, MapArrowY + 6) },
            Fill = _mapWhite, Stroke = _mapShadow, StrokeThickness = 1.5,
        };
        c.Children.Add(arrow);
    }

    /// <summary>Top-right corner, below the screen top.</summary>
    private static void PositionMiniMap(Size screen)
    {
        if (_mapPanel == null || !_mapPanel.IsVisible)
            return;
        _mapPanel.Measure(Size.Infinity);
        Size s = _mapPanel.DesiredSize;
        Canvas.SetLeft(_mapPanel, Math.Max(0, screen.Width - s.Width - KeysRightMargin));
        Canvas.SetTop(_mapPanel, screen.Height * MapTopShare);
    }
}
