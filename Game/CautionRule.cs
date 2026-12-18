using System;
using System.Collections.Generic;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>A hazard edge in the world, for the CAUTION notice.</summary>
internal readonly record struct CautionSpot(Vector3D Pos, string Kind);

/// <summary>
/// When "CAUTION ... ahead" shows (user 2026-12-15). With a route: only for a hazard within 5 m of the line, up to 80 m along it;
/// not driving along the line (over 30 deg away from it, or over 10 m beside it) also straight ahead, as without a route.
/// Without: 5-80 m straight ahead, within 8 m to each side. Parked (parking brake on, or standing still): the notice fades and
/// stays quiet; releasing the brake or pulling away with a hazard still in front warns at once, closer than 5 m too. While
/// driving one hazard is said once (25 m around it, 60 s), only the NEAREST one speaks, and for 10 s after a notice (or until it is passed) only
/// something clearly closer does (one long cliff gave four in 3 s). Pure: no game calls.
/// </summary>
internal sealed class CautionRule
{
    private const double RouteNearM = 5, AheadMaxM = 80, AheadMinM = 5, SideM = 8, SameM = 25;
    private const double OffLineM = 10, LookM = 15, AlongCos = 0.866;   // following the line: within 10 m and 30 deg of it
    private const float StillMs = 0.5f, MovingMs = 0.8f;      // m/s: standing still below, pulling away above
    private const long StillForMs = 1500, CheckEveryMs = 250, SaidForMs = 60000, JustSaidMs = 8000, PauseMs = 10000;

    private bool _brake, _still = true;                // sitting down counts as parked
    private long _slowSinceMs, _checkedMs, _lastMs;
    private Vector3D _lastPos;

    /// <summary>For the log: which check gave the last notice.</summary>
    public string Why { get; private set; } = "";

    public void Reset() { _brake = false; _still = true; _slowSinceMs = _checkedMs = _lastMs = 0; }

    /// <summary>The notice to show now, or null. fade = the vehicle was parked just now: a CAUTION on screen goes.</summary>
    public string? Step(long now, bool brake, float speed, Vector3D at, Vector3 fwd, Vector3 up, IReadOnlyList<Vector3D>? route, int routeFrom,
        IReadOnlyList<CautionSpot> strip, IReadOnlyList<CautionSpot> circle, List<(Vector3D Pos, long Ms)> said, out bool fade)
    {
        bool wasParked = _brake || _still, released = _brake && !brake, pulledAway = false;
        if (speed >= StillMs)
            _slowSinceMs = 0;
        else if (_slowSinceMs == 0)
            _slowSinceMs = now;
        if (!_still && _slowSinceMs != 0 && now - _slowSinceMs >= StillForMs)
            _still = true;
        else if (_still && speed > MovingMs)
        {
            _still = false;
            pulledAway = !brake;
        }
        _brake = brake;
        bool parked = _brake || _still;
        fade = parked && !wasParked;
        bool leaving = released || pulledAway;
        if (!leaving && (parked || now - _checkedMs < CheckEveryMs))
            return null;
        _checkedMs = now;

        said.RemoveAll(a => now - a.Ms > SaidForMs);
        long quiet = leaving ? JustSaidMs : SaidForMs;         // leaving: say it again, unless it was said this very moment
        CautionSpot best = default;
        double bestM = double.MaxValue, nearM = double.MaxValue;   // near: also closer than 5 m
        Vector3D nearPos = default;
        bool onRoute = route != null && routeFrom < route.Count;
        Why = "on the route";
        if (onRoute)
        {
            double along = (route![routeFrom] - at).Length();
            for (int i = routeFrom; i < route.Count && along <= AheadMaxM && bestM == double.MaxValue; i++)
            {
                if (i > routeFrom)
                    along += (route[i] - route[i - 1]).Length();
                OnLine(strip, route[i], along);
                OnLine(circle, route[i], along);
            }
        }
        if (!onRoute || OffLine())
        {
            double lineM = bestM;
            Vector3 side = Vector3.Cross(fwd, up);
            Ahead(strip, side);
            Ahead(circle, side);
            if (bestM < lineM)
                Why = onRoute ? "off the route, straight ahead" : "no route, straight ahead";
        }
        if (bestM == double.MaxValue || Said(best.Pos) || (nearM < bestM && Said(nearPos)))
            return null;   // the nearest one was said already: what lies beyond it waits
        if (!leaving && _lastMs != 0 && now - _lastMs < PauseMs && ((Vector3)(_lastPos - at)).Dot(fwd) > 0 && bestM > (_lastPos - at).Length() - 5)
            return null;
        _lastMs = now;
        _lastPos = best.Pos;
        said.RemoveAll(a => (a.Pos - best.Pos).LengthSquared() < SameM * SameM);
        said.Add((best.Pos, now));
        return $"CAUTION   {best.Kind} Ahead, {bestM:F0} m";

        // Beside the line, or pointing neither along it nor at the stretch just ahead.
        bool OffLine()
        {
            if ((route![routeFrom] - at).LengthSquared() > OffLineM * OffLineM)
                return true;
            int i = routeFrom;
            for (double m = 0; m < LookM && i + 1 < route.Count; i++)
                m += (route[i + 1] - route[i]).Length();
            return i > routeFrom && !Points(route[i] - at) && !Points(route[routeFrom + 1] - route[routeFrom]);
        }
        bool Points(Vector3D way)
        {
            Vector3 w = (Vector3)way;
            w -= up * w.Dot(up);
            return w.LengthSquared() < 1f || w.Dot(fwd) >= AlongCos * w.Length();
        }
        bool Said(Vector3D p)
        {
            foreach (var (pos, ms) in said)
                if (now - ms < quiet && (pos - p).LengthSquared() < SameM * SameM)
                    return true;
            return false;
        }
        void OnLine(IReadOnlyList<CautionSpot> spots, Vector3D p, double along)
        {
            for (int i = 0; i < spots.Count && bestM == double.MaxValue; i++)
                if ((spots[i].Pos - p).LengthSquared() <= RouteNearM * RouteNearM)
                    (best, bestM) = (spots[i], Math.Max(along, (spots[i].Pos - at).Length()));
        }
        void Ahead(IReadOnlyList<CautionSpot> spots, Vector3 side)
        {
            for (int i = 0; i < spots.Count; i++)
            {
                Vector3 rel = (Vector3)(spots[i].Pos - at);
                double m = rel.Dot(fwd);
                if (m <= 0 || m >= AheadMaxM || m >= bestM || Math.Abs(rel.Dot(side)) >= SideM)
                    continue;
                if (leaving || m > AheadMinM)
                    (best, bestM) = (spots[i], m);
                else if (m < nearM)
                    (nearPos, nearM) = (spots[i].Pos, m);
            }
        }
    }
}

internal static partial class WheelControl
{
    /// <summary>A hazard under a rock's net is called Boulder (user 2026-12-15), not Steep bank / Drop.</summary>
    private static CautionSpot Spot(Vector3D pos, string kind, HazardRock[]? rocks)
    {
        if (rocks != null)
            foreach (HazardRock k in rocks)
                if (k.InRing(pos))
                    return new CautionSpot(pos, "Boulder");
        return new CautionSpot(pos, kind);
    }

    private static readonly CautionRule _caution = new();
    private static string? _cautionVehicle;
    private static CautionSpot[] _cautionStrip = Array.Empty<CautionSpot>(), _cautionCircle = Array.Empty<CautionSpot>();   // server thread
    private static long _cautionStripMs;

    /// <summary>Server step, every PathStep (~20 Hz).</summary>
    private static void CautionStep(string vehicle, bool brake, float speed, Vector3D ground, Vector3 forward, Vector3 skyUp, long now)
    {
        if (_cautionVehicle != vehicle)
        {
            _cautionVehicle = vehicle;
            _caution.Reset();
        }
        Vector3 fwd = forward - skyUp * forward.Dot(skyUp);
        if (fwd.LengthSquared() < 0.01f)
            return;
        if (now - _cautionStripMs > 3000)
            _cautionStrip = Array.Empty<CautionSpot>();
        Vector3D[]? line = null;
        int from = 0;
        if (_target != null && _route is { Points.Length: > 1 } route && now - route.AtMs < 3000)
        {
            line = route.Points;
            NearestPoint(line, ground, out from);
        }
        string? text = _caution.Step(now, brake, speed, ground, Vector3.Normalize(fwd), skyUp, line, from, _cautionStrip, _cautionCircle, _announced, out bool fade);
        if (fade)
            FadeCaution();
        if (text == null)
            return;
        Log.Write($"Pathfinder: {text} ({_caution.Why}, {speed:F1} m/s).");
        Toast(text, 4);
    }
}
