using System.Reflection;
using Keen.Game2.Client.GameSystems.UI3D;
using Keen.Game2.Simulation.Utils;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Pilotable;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.GameSystems.Gravity;
using Keen.VRage.Core.Game.GameSystems.Queries;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.Core.Input;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.Input;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Memory;
using Keen.VRage.Physics;
using Keen.VRage.Physics.Data;
using Keen.VRage.Physics.Queries;
using Keen.VRage.Render.Contracts;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>A point in the scan's vehicle frame, metres: left, up, forward (dial placement on the scanned outline).</summary>
internal sealed record ScanPoint(float L, float U, float F);

/// <summary>What the dial needs for the centre-of-mass dot. Rel = -1..1 between the outermost wheels (side + = left,
/// along + = front); HeightRadii = height above the ground in wheel radii. NaN = not known.</summary>
internal sealed record ComDot(ScanPoint? Scan, float SideRel, float AlongRel, float HeightRadii);

/// <summary>One vehicle's physics, measured on the server step (immutable snapshot for the UI and the 3D dot).</summary>
internal sealed record PhysicsSnap(string Name, Vector3D Com, float MassKg, float Height, VehicleLimits? Limits, float ClimbDeg,
    bool Seated, ComDot Dot, long AtMs);

/// <summary>
/// PHYSICS OVERLAY (Num6, design agreed with the user 2026-12-21): for building and checking vehicles. Shows only, changes nothing.
/// Any grid (also half-built, not set up); the main grid only, subgrids not counted. On foot: a see-through dot at the centre of
/// mass of the vehicle you LOOK AT (kept until you look at another one), and Num9 Specs for it. Seated: the dot in both gauge
/// pictures (RollDial.ShowCom), no 3D dot. Specs gets Weight and Centre of Mass Height.
/// Threads: the client (UI3D postfix) publishes the camera ray; the server step picks the vehicle and measures it.
/// </summary>
internal static partial class WheelControl
{
    private static readonly DigitalInput OverlayKey = PluginKeys.Get("physicsOverlay", "Keyboard::Numpad6");
    private static bool _overlayWasDown;
    internal static volatile bool OverlayOn;

    /// <summary>UI3DSessionComponent._renderContracts (set by Hooks): the camera's transform.</summary>
    public static FieldInfo? Ui3dRenderField;

    private sealed record LookRay(Vector3D From, Vector3 Dir, long AtMs);
    private static volatile LookRay? _lookRay;
    private static volatile PhysicsSnap? _physSnap;

    private const float LookRange = 150f;      // how far the camera ray looks for a vehicle (m)
    private const double KeepWithin = 250.0;   // the looked-at vehicle is dropped past this distance (m)

    /// <summary>A world is loaded (the client session exists): the on-foot panel shows only then.</summary>
    private static bool InWorld() => Sessions.Client != null;

    private static bool _footPanelPosted;

    /// <summary>Client input, every frame (with the other gauge keys).</summary>
    private static void OverlayKeyCheck(InputDeviceManager dm)
    {
        // On foot in a world: bring up the always-on panel once (and again after each world load / leaving a seat).
        bool wantFoot = _seatedVehicle == null && InWorld();
        if (wantFoot && !_footPanelPosted)
            Avalonia.Threading.Dispatcher.UIThread.Post(ApplyGaugeVisibility);
        _footPanelPosted = wantFoot;
        bool down = dm.Keyboard?.GetDigitalState(OverlayKey) ?? false;
        if (down && !_overlayWasDown)
        {
            OverlayOn = !OverlayOn;
            if (!OverlayOn && _seatedVehicle == null)
                _chartOn = false;   // on foot Num9 works only with the overlay on
            Log.Write($"Physics Overlay {(OverlayOn ? "on" : "off")} ({(_seatedVehicle == null ? "on foot" : "seated")}).");
            Avalonia.Threading.Dispatcher.UIThread.Post(ApplyGaugeVisibility);
        }
        _overlayWasDown = down;
    }

    /// <summary>The latest snapshot if it is fresh and belongs to the current situation (seated vehicle / on foot).</summary>
    private static PhysicsSnap? FreshSnap(string? seatedName)
    {
        PhysicsSnap? s = _physSnap;
        if (s == null || Environment.TickCount64 - s.AtMs > 1500)
            return null;
        if (seatedName == null ? s.Seated : !s.Seated || s.Name != seatedName)
            return null;
        return s;
    }

    // ------------------------------------------------------------------ client: camera ray and the 3D dot

    // The centre-of-mass symbol on foot is a flat screen picture (user 2026-12-21: the 3D quads came out grey with slice
    // lines, then invisible). Each frame the camera postfix projects the CoM; the UI thread places the symbol.
    private const double ComRadius = 0.1;        // 20 cm across on the vehicle
    private const double ComMinPx = 24, ComMaxPx = 64;   // diameter limits at 1080 lines (scaled to the screen height)

    /// <summary>CoM on screen: X, Y = offset from the screen centre and R = the 20 cm radius, all in half-screen-heights
    /// (multiply by height / 2 for pixels; Y down). Null = not on screen.</summary>
    private sealed record ComScreen(double X, double Y, double R, long AtMs);
    private static volatile ComScreen? _comScreen;
    private static int _comPostPending;
    private static bool _fovLogged;

    /// <summary>Harmony postfix on UI3DSessionComponent.UpdateTransform (client): camera ray for the pick, the dot on foot.</summary>
    public static void PhysicsDrawPostfix(UI3DSessionComponent __instance)
    {
        if (!OverlayOn)
            return;
        try
        {
            if (Ui3dRenderField?.GetValue(__instance) is not RenderContracts rc)
                return;
            WorldTransform cam = rc.GetSettings().CameraTransform;
            Vector3 fwd = Vector3.Transform(Vector3.Forward, cam.Orientation);
            Vector3 camUp = Vector3.Transform(Vector3.Up, cam.Orientation);
            _lookRay = new LookRay(cam.Position, fwd, Environment.TickCount64);
            ComScreen? cs = null;
            if (_seatedVehicle == null && FreshSnap(null) is { } s)   // seated: the dot is in the gauge pictures only
            {
                // Project the CoM: vertical field of view (radians; a value over pi is taken as degrees).
                double fov = rc.GetSettings().CameraFov;
                if (fov > Math.PI)
                    fov *= Math.PI / 180;
                if (!_fovLogged)
                {
                    _fovLogged = true;
                    Log.Write($"Physics Overlay: camera field of view {rc.GetSettings().CameraFov:0.###} (used as {fov * 180 / Math.PI:0.#} deg vertical).");
                }
                Vector3 right = Vector3.Cross(fwd, camUp);
                Vector3 d = (Vector3)(s.Com - cam.Position);
                double z = Vector3.Dot(d, fwd);
                double tan = Math.Tan(fov / 2);
                if (z > 0.2 && tan > 0)
                {
                    double k = 1 / (z * tan);
                    cs = new ComScreen(Vector3.Dot(d, right) * k, -Vector3.Dot(d, camUp) * k, ComRadius * k, Environment.TickCount64);
                    FirstFire("overlay-draw", $"Physics Overlay: centre of mass symbol placed on screen for '{s.Name}'.");
                }
            }
            _comScreen = cs;
            if (Interlocked.Exchange(ref _comPostPending, 1) == 0)
                Avalonia.Threading.Dispatcher.UIThread.Post(UpdateComSymbol);
        }
        catch (Exception ex)
        {
            FirstFire("overlay-draw-fail", $"Physics Overlay draw failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static Avalonia.Controls.Canvas? _comSymbol;

    /// <summary>UI thread: place (or hide) the flat CoM symbol. From the camera postfix each frame and the 100 ms gauge timer.</summary>
    private static void UpdateComSymbol()
    {
        Interlocked.Exchange(ref _comPostPending, 0);
        if (_comSymbol?.Parent is not Avalonia.Visual parent)
            return;
        ComScreen? cs = _comScreen;
        Avalonia.Size screen = parent.Bounds.Size;
        bool show = OverlayOn && _seatedVehicle == null && cs != null && Environment.TickCount64 - cs.AtMs < 500
            && !TerminalOpen() && screen.Height > 0 && GameHudShown();
        if (show)
        {
            double half = screen.Height / 2, line = screen.Height / 1080;
            double px = Math.Clamp(2 * cs!.R * half, ComMinPx * line, ComMaxPx * line)
                * SE2Ecosystem.HudScale.Factor;   // Ecosystem (user 2026-12-21): follows GPS HUD Control's HUD size
            double x = screen.Width / 2 + cs.X * half, y = half + cs.Y * half;
            show = x > -px && x < screen.Width + px && y > -px && y < screen.Height + px;
            if (show)
            {
                double s = px / _comSymbol.Width;
                _comSymbol.RenderTransform = new Avalonia.Media.ScaleTransform(s, s);
                Avalonia.Controls.Canvas.SetLeft(_comSymbol, x - _comSymbol.Width / 2);
                Avalonia.Controls.Canvas.SetTop(_comSymbol, y - _comSymbol.Height / 2);
            }
        }
        _comSymbol.IsVisible = show;
    }

    // ------------------------------------------------------------------ server: pick and measure

    private static CubeGridComponent? _footGrid, _seatGrid;
    private static object? _seatGridFor;
    private static long _overlayStepMs, _seatGridRetryMs;
    private static string? _overlayLogged;

    /// <summary>Server step (~20 Hz from the anti-roll tick; measures at 10 Hz). Seated: the seated vehicle (Specs rows even
    /// without the overlay). On foot: the vehicle you look at, only with the overlay on.</summary>
    private static void StepPhysicsOverlay(Scene server, long now)
    {
        bool seated = _seatedVehicle != null;
        if (!OverlayOn && !(seated && _chartOn))
        {
            _physSnap = null;
            _footGrid = null;
            return;
        }
        if (now - _overlayStepMs < 100)
            return;
        _overlayStepMs = now;
        CubeGridComponent? grid = seated ? SeatedServerGrid(now) : LookedAtGrid(server, now);
        PhysicsSnap? snap = grid == null ? null : Measure(server, grid, seated, now);
        _physSnap = snap;
        string? key = snap == null ? null : snap.Name + (seated ? " (seated)" : " (looked at)");
        if (key != _overlayLogged && snap != null)
            Log.Write($"Physics Overlay: '{snap.Name}' {(seated ? "seated" : "looked at")}: {snap.MassKg:F0} kg, centre of mass {snap.Height:F2} m above the ground"
                + (snap.Limits is { } l ? $", tip limits L {l.Left:F0} / R {l.Right:F0} / up {l.NoseUp:F0} / down {l.NoseDown:F0} deg" : ", no tip limits (needs wheels both ways)") + ".");
        _overlayLogged = key;
    }

    /// <summary>The server copy of the grid you sit in (any vehicle, set up or not): nearest grid of that name to where you sat down.</summary>
    private static CubeGridComponent? SeatedServerGrid(long now)
    {
        SeatPose? pose = _seatPose;
        Vehicle? sv = _seatedVehicle;
        if (pose == null || sv == null)
            return null;
        if (ReferenceEquals(_seatGridFor, pose) && _seatGrid is { } known && Alive(known.Data))
            return known;
        if (ReferenceEquals(_seatGridFor, pose) && now < _seatGridRetryMs)
            return null;
        _seatGridFor = pose;
        _seatGrid = null;
        _seatGridRetryMs = now + 1000;
        var session = Sessions.Server;
        if (session == null)
            return null;
        double bestDist = 50.0 * 50.0;
        foreach (var e in session.GetEntitiesOfType<CubeGridComponent>())
        {
            CubeGridComponent? g = e.TryGet<CubeGridComponent>();
            if (g == null || !Alive(g.Data) || (g.DisplayName.ToString() ?? "") != sv.Name)
                continue;
            double d = (g.Data.GetWorldTransform().Position - pose.Pos).LengthSquared();
            if (d < bestDist)
            {
                bestDist = d;
                _seatGrid = g;
            }
        }
        return _seatGrid;
    }

    /// <summary>On foot: the grid the camera looks at (server physics ray), kept until you look at another grid.</summary>
    private static CubeGridComponent? LookedAtGrid(Scene server, long now)
    {
        LookRay? ray = _lookRay;
        if (ray != null && now - ray.AtMs < 1000 && Sessions.Server?.Get<IPhysics>() is { } physics)
        {
            using Buffer<SweepQueryHit> hits = default;
            var args = new RayCastArgs { Position = ray.From, Direction = ray.Dir * LookRange };
            physics.CastRay(hits, in args, CollisionPreset.Default);
            double best = double.MaxValue;
            CubeGridComponent? hitGrid = null;
            foreach (SweepQueryHit hit in hits.Data)
            {
                if (hit.Fraction >= best)
                    continue;
                CubeGridComponent? g = null;
                try { g = Entity.TryGetFromDataEntity((Scene: server, Entity: hit.Body))?.TryGet<CubeGridComponent>(); } catch { }
                if (g == null)
                    continue;   // terrain, your own character, tyres: not a pick
                best = hit.Fraction;
                hitGrid = g;
            }
            if (hitGrid != null)
                _footGrid = MainGridOf(hitGrid);
        }
        if (_footGrid is { } fg && (!Alive(fg.Data) || (ray != null && (fg.Data.GetWorldTransform().Position - ray.From).LengthSquared() > KeepWithin * KeepWithin)))
            _footGrid = null;
        return _footGrid;
    }

    /// <summary>A turret or other subgrid looked at: the biggest grid of its ship (most blocks).</summary>
    private static CubeGridComponent MainGridOf(CubeGridComponent grid)
    {
        CubeGridComponent best = grid;
        try
        {
            int most = grid.CubeBlockStorage.CubeBlockCount;
            foreach (Entity e in grid.GetAllGridsInShip())
                if (e.TryGet<CubeGridComponent>() is { } g && Alive(g.Data) && g.CubeBlockStorage.CubeBlockCount > most)
                {
                    most = g.CubeBlockStorage.CubeBlockCount;
                    best = g;
                }
        }
        catch { }
        return best;
    }

    /// <summary>Weight, centre of mass, its height above the ground, tip limits from the wheels (as the gauge works them out).</summary>
    private static PhysicsSnap? Measure(Scene server, CubeGridComponent grid, bool seated, long now)
    {
        if (!Alive(grid.Data) || !grid.Data.TryGet<RigidBodyMassProperties>(out RigidBodyMassProperties mass))
            return null;
        var t = grid.Data.GetWorldTransform();
        Vector3D com = t.Position + (Vector3D)Vector3.Transform(mass.CenterOfMass, t.Orientation);
        string name = grid.DisplayName.ToString() ?? "?";
        var (upL, fwdL) = VehicleAxes(grid, seated);
        Vector3 up = Vector3.Transform(upL, t.Orientation), fwd = Vector3.Transform(fwdL, t.Orientation);
        Vector3 left = Vector3.Cross(up, fwd);

        // The vehicle's own wheels (main grid only), as the anti-roll step collects them.
        var wheels = new List<(WheelCornerModuleComponent Wheel, Vector3D Pos)>();
        Vector3D hubSum = Vector3D.Zero;
        float radiusSum = 0f;
        grid.VisitAllBlocksWithComponent<WheelCornerModuleComponent>(w =>
        {
            if (w.WheelEntity is { } hub && Alive(w.Data) && Alive(hub.Data))
            {
                wheels.Add((w, w.Data.GetWorldTransform().Position));
                hubSum += hub.Data.GetWorldTransform().Position;
                radiusSum += w.WheelRadius;
            }
        }, includeSubgrids: false);

        VehicleLimits? limits = null;
        float height = float.NaN, sideRel = float.NaN, alongRel = float.NaN, heightRadii = float.NaN;
        if (wheels.Count >= 2)
        {
            Vector3D hubCentre = hubSum / wheels.Count;
            float radius = radiusSum / wheels.Count;
            try { limits = TipLimits(grid, wheels, hubCentre, radius, up, fwd, left, name); }
            catch (Exception e) { FirstFire("overlay-limits", $"Physics Overlay: tip limits not worked out ({e.GetType().Name})."); }
            float minSide = float.MaxValue, maxSide = float.MinValue, minAlong = float.MaxValue, maxAlong = float.MinValue;
            foreach (var (wheel, _) in wheels)
            {
                Vector3 p = (Vector3)(wheel.WheelEntity!.Data.GetWorldTransform().Position - hubCentre);
                minSide = Math.Min(minSide, p.Dot(left));
                maxSide = Math.Max(maxSide, p.Dot(left));
                minAlong = Math.Min(minAlong, p.Dot(fwd));
                maxAlong = Math.Max(maxAlong, p.Dot(fwd));
            }
            Vector3 c = (Vector3)(com - hubCentre);
            height = c.Dot(up) + radius;
            if (maxSide - minSide >= 0.2f)
                sideRel = (c.Dot(left) - (minSide + maxSide) / 2) / ((maxSide - minSide) / 2);
            if (maxAlong - minAlong >= 0.2f)
                alongRel = (c.Dot(fwd) - (minAlong + maxAlong) / 2) / ((maxAlong - minAlong) / 2);
            if (radius > 0.05f)
                heightRadii = height / radius;
        }
        if (float.IsNaN(height))
            height = GroundBelow(server, grid, com);   // no wheels (half-built, a base): straight down to the ground

        ScanPoint? scan = null;
        if (seated && ScanShapes.TryGetValue(name, out ScanShape? shape) && shape.Frame is { } fr)
        {
            Vector3 d = CubeGridCoords.WorldToLocal(com, t) - fr.OriginL;
            static float Along(Vector3 d, Vector3 axis) => axis.Dot(axis) > 1e-6f ? d.Dot(axis) / axis.Dot(axis) : float.NaN;
            scan = new ScanPoint(Along(d, fr.LeftL), Along(d, fr.UpL), Along(d, fr.FwdL));
        }
        float climb = _baseClimbDeg.TryGetValue(name, out float cd) ? cd : float.NaN;
        return new PhysicsSnap(name, com, mass.Mass, height, limits, climb, seated, new ComDot(scan, sideRel, alongRel, heightRadii), now);
    }

    private static readonly Dictionary<CubeGridComponent, (int Blocks, Vector3 Up, Vector3 Fwd)> _seatAxes = new();

    /// <summary>Which way is up and forward in grid space: seated = your seat; a vehicle driven before = as the gauge has it;
    /// else its first seat or cockpit (re-read when blocks change); none = the grid's own axes.</summary>
    private static (Vector3 Up, Vector3 Fwd) VehicleAxes(CubeGridComponent grid, bool seated)
    {
        if (seated && _seatPose is { } pose)
            return (pose.Up, pose.Forward);
        if (_vehicles.TryGetValue(grid, out Vehicle? v) && v.Driven)
            return (v.UpLocal, v.ForwardLocal);
        int blocks = grid.CubeBlockStorage.CubeBlockCount;
        if (_seatAxes.TryGetValue(grid, out var known) && known.Blocks == blocks)
            return (known.Up, known.Fwd);
        Vector3 upL = Vector3.Up, fwdL = Vector3.Forward;
        bool found = false;
        try
        {
            Quaternion inv = Quaternion.Conjugate(grid.Data.GetWorldTransform().Orientation);
            grid.VisitAllBlocksWithComponent<SeatComponent>(s =>
            {
                if (found)
                    return;
                Quaternion q = inv * s.Data.GetWorldTransform().Orientation;
                upL = Vector3.Transform(Vector3.Up, q);
                fwdL = Vector3.Transform(Vector3.Forward, q);
                found = true;
            }, includeSubgrids: false);
        }
        catch (Exception e) { FirstFire("overlay-seat", $"Physics Overlay: seat direction not read ({e.GetType().Name}); grid axes used."); }
        if (_seatAxes.Count > 50)
            _seatAxes.Clear();
        _seatAxes[grid] = (blocks, upL, fwdL);
        return (upL, fwdL);
    }

    /// <summary>Height of the centre of mass above whatever is below it (along gravity), the vehicle itself skipped. NaN = no gravity / nothing within 50 m.</summary>
    private static float GroundBelow(Scene server, CubeGridComponent grid, Vector3D com)
    {
        if (!grid.Data.TryGet<GravityEffectData>(out GravityEffectData gravity) || Sessions.Server?.Get<IPhysics>() is not { } physics)
            return float.NaN;
        Vector3 down = (Vector3)gravity.GravitySum;
        float g = down.Length();
        if (g < 0.1f)
            return float.NaN;
        down /= g;
        const float reach = 50f;
        var ship = new HashSet<Entity>(grid.GetAllGridsInShip());
        using Buffer<SweepQueryHit> hits = default;
        var args = new RayCastArgs { Position = com, Direction = down * reach };
        physics.CastRay(hits, in args, CollisionPreset.Default);
        double best = double.MaxValue;
        foreach (SweepQueryHit hit in hits.Data)
        {
            if (hit.Fraction >= best)
                continue;
            Entity? e = Entity.TryGetFromDataEntity((Scene: server, Entity: hit.Body));
            if (e != null && ship.Contains(e))
                continue;
            best = hit.Fraction;
        }
        return best == double.MaxValue ? float.NaN : (float)(best * reach);
    }
}
