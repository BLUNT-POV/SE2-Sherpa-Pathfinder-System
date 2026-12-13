using System.Reflection;
using Keen.Game2.Client.GameSystems.CameraSystems;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Client.GameSystems.UI3D;
using Keen.VRage.Core;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Edge arrow (user 2026-12-07: "should I be seeing arrows at the side of the screen?" / cockpit view loses the
/// line when it is behind or beside you): when the route ahead is off screen, a green arrow near the screen edge
/// points the way to it. Gone again as soon as the route is in view.
///
/// Drawn with the same world drawing as the route line: two flat triangles a couple of metres in front of the
/// camera, placed where the screen edge is and drawn over everything. The camera comes from the 3D UI's own
/// player field (private _players) - the same chain the game uses there to read the field of view.
/// </summary>
internal static partial class WheelControl
{
    /// <summary>UI3DSessionComponent._players (set by Hooks; null = no arrow).</summary>
    public static FieldInfo? UI3DPlayersField;

    private const float ArrowDistM = 2f;          // how far in front of the camera the arrow is drawn
    private const float ArrowEdge = 0.8f;         // share of the half screen: where the arrow sits
    private const float ArrowSize = 0.11f;        // share of the half screen height
    private const float ArrowAimM = 12f;          // it points at the route this far along from its nearest point
    private const float ArrowLookM = 30f;         // route points this close count for "in view"

    private static readonly ColorSRGB ArrowGreen = new(90, 210, 110, 240), ArrowShadow = new(10, 40, 15, 200), ArrowWhite = new(255, 255, 255, 235);

    /// <summary>Called from PathDrawPostfix with the route that was drawn (client, every frame).</summary>
    private static void DrawEdgeArrow(UI3DSessionComponent ui, PathRoute route)
    {
        if (!Hooks.EdgeArrow.On || UI3DPlayersField == null)
            return;
        Hooks.EdgeArrow.Run(() =>
        {
            if (UI3DPlayersField.GetValue(ui) is not ClientPlayersSessionComponent players
                || players.LocalPlayerController?.CameraSystem?.RenderCameraEntity?.TryGet<CameraComponent>() is not { } cam)
                return;
            WorldTransform camTf = cam.Data.GetWorldTransform();
            Vector3D eye = camTf.Position;
            Vector3 fwd = camTf.Orientation.GetForward(), up = camTf.Orientation.GetUp();
            Vector3 right = Vector3.Normalize(Vector3.Cross(fwd, up));
            float tanY = MathF.Tan(cam.FieldOfView * 0.5f), aspect = cam.AspectRatio > 0.1f ? cam.AspectRatio : 16f / 9f;
            if (!(tanY > 0.01f))
                return;

            // The route the arrow leads to: the near line, else the long route.
            Vector3D[] pts = route.Points.Length > 1 ? route.Points
                : _farRoute is { Points.Length: > 1 } fr && _target is { } t && ReferenceEquals(fr.Target, t) ? fr.Points : Array.Empty<Vector3D>();
            if (pts.Length < 2)
                return;
            NearestPoint(pts, eye, out int near);

            // In view = any route point within ArrowLookM of the nearest one is on screen (inside 90 %).
            bool InView(Vector3D p, out float sx, out float sy, out float z)
            {
                Vector3 d = (Vector3)(p - eye);
                z = d.Dot(fwd);
                float x = d.Dot(right), y = d.Dot(up);
                float zz = Math.Max(0.01f, MathF.Abs(z));
                sx = x / (zz * tanY * aspect);
                sy = y / (zz * tanY);
                return z > 0.5f && MathF.Abs(sx) < 0.9f && MathF.Abs(sy) < 0.9f;
            }
            double walked = 0;
            int aim = near;
            for (int i = near; i < pts.Length; i++)
            {
                if (i > near)
                    walked += (pts[i] - pts[i - 1]).Length();
                if (walked > ArrowLookM)
                    break;
                if (InView(pts[i], out _, out _, out _))
                    return;   // the route is on screen: no arrow
                if (walked <= ArrowAimM)
                    aim = i;
            }

            // Direction on screen towards the aim point; behind you with nothing to the side = straight down.
            InView(pts[aim], out float ax, out float ay, out float az);
            Vector2 dir = new(ax, ay);
            if (dir.LengthSquared() < 1e-6f)
                dir = new Vector2(0f, -1f);
            dir = Vector2.Normalize(dir);
            if (az <= 0f && MathF.Abs(dir.X) < 0.2f)
                dir = new Vector2(0f, -1f);

            // Place it on a box at ArrowEdge of the half screen, in the plane ArrowDistM ahead.
            float halfH = ArrowDistM * tanY, halfW = halfH * aspect;
            float scale = Math.Min(MathF.Abs(dir.X) > 1e-4f ? ArrowEdge * halfW / MathF.Abs(dir.X) : float.MaxValue,
                                   MathF.Abs(dir.Y) > 1e-4f ? ArrowEdge * halfH / MathF.Abs(dir.Y) : float.MaxValue);
            Vector3 along = right * dir.X + up * dir.Y;          // arrow direction in the world
            Vector3 across = right * -dir.Y + up * dir.X;
            Vector3D centre = eye + (Vector3D)(fwd * ArrowDistM + along * scale);
            // Stands out from the GPS arrows (user 2026-12-08): bigger, pulsing, white outline, and a second chevron behind it.
            float pulse = 1f + 0.12f * MathF.Sin(Environment.TickCount64 / 180f);
            float s = ArrowSize * halfH * pulse;
            Triangle(ui, centre, along, across, s * 1.45f, ArrowWhite);
            Triangle(ui, centre, along, across, s * 1.25f, ArrowShadow);
            Triangle(ui, centre, along, across, s, ArrowGreen);
            Vector3D back = centre - (Vector3D)(along * (s * 1.3f));
            Triangle(ui, back, along, across, s * 0.8f, ArrowWhite);
            Triangle(ui, back, along, across, s * 0.6f, ArrowGreen);
            FirstFire("edge-arrow", "Pathfinder edge arrow shown (route off screen).");
        });
    }

    /// <summary>A flat arrow head: tip along "along", both faces, drawn over everything.</summary>
    private static void Triangle(UI3DSessionComponent ui, Vector3D centre, Vector3 along, Vector3 across, float s, ColorSRGB color)
    {
        Vector3D tip = centre + (Vector3D)(along * s);
        Vector3D notch = centre - (Vector3D)(along * (s * 0.35f));
        Vector3D left = centre - (Vector3D)(along * (s * 0.8f)) + (Vector3D)(across * (s * 0.8f));
        Vector3D rightP = centre - (Vector3D)(along * (s * 0.8f)) - (Vector3D)(across * (s * 0.8f));
        // A chevron as one quad (tip, left wing, notch, right wing), both faces.
        ui.DrawQuad(tip, left, notch, rightP, color, UI3DSessionComponent.DepthBehavior.Both);
        ui.DrawQuad(rightP, notch, left, tip, color, UI3DSessionComponent.DepthBehavior.Both);
    }
}
