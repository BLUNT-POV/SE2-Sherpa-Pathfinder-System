using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Capability metrics (user 2026-12-09: "Sherpa off couldn't even climb the hill I was on ... I would not have been able
/// to navigate the descent as well"; "I am convinced the wheel modes do more for the vehicle"). What Sherpa lets you
/// DO, per steering mode ("Stock" = Sherpa OFF):
/// - Climbs made: an uphill stretch (>= 10 deg sustained over >= 10 m) is an attempt; made at the top, stalled when
///   stuck 2 s or rolling back with throttle held. By steepness band. Records: steepest climb made and steepest
///   controlled descent (slope held over ~10 m), saved between sessions.
/// - Incidents per 10 km (recorder: spin-outs, flips, crashes), downhill control (share of downhill driving without
///   a slide over 20 deg or tipping past CAUTION), stuck time per km, traction (share of throttle time with the
///   wheels slipping under 10 %).
/// Server step for the seated vehicle; the panel reads a snapshot.
/// </summary>
internal static partial class WheelControl
{
    private static readonly string[] ClimbBandNames = { "10-15", "15-20", "20-25", "25+" };
    private const float ClimbStartDeg = 10f, ClimbEndDeg = 6f, ClimbMinM = 10f, CapDownhillDeg = 8f;

    private sealed class CapStats
    {
        public double DistM, DownS, DownOkS, StuckS, ThrottleS, GripS;
        public int Incidents;
        public readonly int[] Tries = new int[4], Made = new int[4];
    }
    private static readonly Dictionary<string, CapStats> _cap = new();   // lock _cap
    private static long _capAtMs;

    // Climb / descent in progress (seated vehicle only).
    private static bool _climbing;
    private static float _climbM, _climbSmooth, _climbPeak, _descSmooth, _descRunM;
    private static long _climbStallSince;
    private static string _climbMode = "";

    // Records, per vehicle + mode: steepest climb made / controlled descent (degrees). Saved.
    private sealed class CapRecord { public float Climb { get; set; } public float Descent { get; set; } }
    private static Dictionary<string, CapRecord>? _records;
    private static string RecordFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpaceEngineers2", "Drivetrain", "records.json");

    private static string CapMode(Vehicle v) => v.ModesOn && !SherpaOff ? ModeOf(v).ToString() : "Stock";

    private static CapStats StatsFor(string mode)
    {
        if (!_cap.TryGetValue(mode, out CapStats? s))
            _cap[mode] = s = new CapStats();
        return s;
    }

    /// <summary>Recorder: an incident was logged for this vehicle.</summary>
    private static void CountIncident(Vehicle v)
    {
        lock (_cap)
            StatsFor(CapMode(v)).Incidents++;
    }

    /// <summary>Server step, seated vehicle (after the gauge).</summary>
    private static void RecordCapability(Vehicle v, float speed, float fwdSpeed, float pitch, float tipShare,
        List<(WheelCornerModuleComponent Wheel, Vector3D Pos)> wheels, long now)
    {
        double dt = _capAtMs == 0 ? 0 : Math.Clamp((now - _capAtMs) / 1000.0, 0, 0.5);
        _capAtMs = now;
        if (dt <= 0 || float.IsNaN(pitch))
            return;
        string mode = CapMode(v);
        float travel = fwdSpeed < 0f ? -1f : 1f;
        float uphill = pitch * travel;                       // + = climbing the way it moves
        float step = (float)(speed * dt);
        float throttle = _driveInput.TryGetValue(v.Name, out var di) ? di.Forward : 0f;
        bool pushing = Math.Abs(throttle) > 0.5f;
        float slipDeg = _slipDeg.TryGetValue(v.Name, out float sd) ? sd : 0f;
        bool inControl = slipDeg < 20f && !(tipShare > CautionAt);

        lock (_cap)
        {
            CapStats s = StatsFor(mode);
            s.DistM += step;
            // Downhill control.
            if (speed > 1f && -uphill >= CapDownhillDeg)
            {
                s.DownS += dt;
                if (inControl)
                    s.DownOkS += dt;
            }
            // Stuck: throttle held, going nowhere.
            if (pushing && speed < 0.5f)
                s.StuckS += dt;
            // Traction: throttle held and moving - wheels slipping less than 10 %.
            if (pushing && speed > 1f && wheels.Count > 0)
            {
                float ground = Math.Abs(fwdSpeed), worst = 0f;
                foreach (var (w, _) in wheels)
                    worst = Math.Max(worst, (Math.Abs(w.CurrentSpinSpeed) * w.WheelRadius - ground) / Math.Max(ground, 2f));
                s.ThrottleS += dt;
                if (worst < 0.10f)
                    s.GripS += dt;
            }
        }

        // Climbs: slope smoothed over ~10 m of ground (a one-off bump doesn't count).
        float a = Math.Clamp(step / ClimbMinM, 0f, 1f);
        _climbSmooth += (uphill - _climbSmooth) * a;
        if (!_climbing)
        {
            if (_climbSmooth >= ClimbStartDeg && speed > 0.5f)
            {
                _climbing = true;
                _climbM = 0f;
                _climbPeak = _climbSmooth;
                _climbMode = mode;
                _climbStallSince = 0;
            }
        }
        else
        {
            _climbM += step;
            _climbPeak = Math.Max(_climbPeak, _climbSmooth);
            bool stalled = pushing && (speed < 0.5f || fwdSpeed * Math.Sign(throttle) < -0.5f);
            if (stalled)
            {
                if (_climbStallSince == 0)
                    _climbStallSince = now;
            }
            else
                _climbStallSince = 0;
            if (_climbStallSince != 0 && now - _climbStallSince > 2000)
                EndClimb(v, made: false);
            else if (_climbSmooth < ClimbEndDeg)
                EndClimb(v, made: _climbM >= ClimbMinM);
        }

        // Steepest controlled descent: downhill slope over ~10 m while in control the whole way.
        _descSmooth += (-uphill - _descSmooth) * a;
        if (inControl && speed > 1f && _descSmooth >= CapDownhillDeg)
        {
            _descRunM += step;
            if (_descRunM >= ClimbMinM)
                TryRecord(v, mode, descent: _descSmooth);
        }
        else
            _descRunM = 0f;
    }

    private static void EndClimb(Vehicle v, bool made)
    {
        _climbing = false;
        if (_climbM < ClimbMinM && made)
            return;
        int band = _climbPeak < 15f ? 0 : _climbPeak < 20f ? 1 : _climbPeak < 25f ? 2 : 3;
        lock (_cap)
        {
            CapStats s = StatsFor(_climbMode);
            s.Tries[band]++;
            if (made)
                s.Made[band]++;
        }
        Log.Write($"Climb {(made ? "MADE" : "STALLED")} ({_climbMode}): {_climbPeak:F0} deg over {_climbM:F0} m.");
        if (made && _climbMode != "Stock")
            CountClimbHelped();   // metrics: a climb made with Sherpa ON
        if (made)
            TryRecord(v, _climbMode, climb: _climbPeak);
    }

    private static void TryRecord(Vehicle v, string mode, float climb = 0f, float descent = 0f)
    {
        try
        {
            LoadRecords();
            string key = $"{v.Name}|{mode}";
            if (!_records.TryGetValue(key, out CapRecord? r))
                _records[key] = r = new CapRecord();
            string? what = null;
            if (climb > r.Climb + 0.5f)
            {
                r.Climb = climb;
                what = $"New Record: {climb:F0}° Climb ({mode})";
            }
            if (descent > r.Descent + 0.5f)
            {
                // Descents creep up a little at a time: flash only when it beats the old record by 2 deg (and is 15+).
                if (descent >= 15f && descent >= r.Descent + 2f)
                    what ??= $"New Record: {descent:F0}° Controlled Descent ({mode})";
                r.Descent = descent;
            }
            if (climb > 0f || descent > 0f)
            {
                if (what != null)
                {
                    Log.Write($"Capability: {what} - '{v.Name}'.");
                    Toast(what, 3);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(RecordFile)!);
                if (what != null || climb > 0f)
                    File.WriteAllText(RecordFile, JsonSerializer.Serialize(_records, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
        catch (Exception e)
        {
            FirstFire("cap-records", $"Capability records not saved ({e.GetType().Name}: {e.Message}).");
        }
    }

    private static void LoadRecords()
    {
        if (_records != null)
            return;
        try
        {
            // Fresh stats from the stock-suspension build (user 2026-12-12): the old records mixed in the suspension
            // changes. Archived once (kept, not deleted); later loads find the archive and leave records.json alone.
            string archive = Path.Combine(Path.GetDirectoryName(RecordFile)!, "records-before-2026-12-12.json");
            if (File.Exists(RecordFile) && !File.Exists(archive))
            {
                File.Move(RecordFile, archive);
                Log.Write($"Capability records archived to {Path.GetFileName(archive)} - fresh stats from here.");
            }
            _records = File.Exists(RecordFile)
                ? JsonSerializer.Deserialize<Dictionary<string, CapRecord>>(File.ReadAllText(RecordFile)) ?? new()
                : new();
        }
        catch
        {
            _records = new();
        }
    }

    private static (float Climb, float Descent) RecordOf(string vehicle, string mode)
    {
        LoadRecords();
        return _records!.TryGetValue($"{vehicle}|{mode}", out CapRecord? r) ? (r.Climb, r.Descent) : (0f, 0f);
    }

    // ---------------------------------------------------------------- summaries (panel, log, headline)

    private sealed record CapRow(string Mode, int Tries, int Made, string Steepest, double IncPer10Km, double DownOkPct,
        double StuckSPerKm, double GripPct, double DistKm);

    private static List<CapRow> CapRows()
    {
        var rows = new List<CapRow>();
        string vehicle = _seatedVehicle?.Name ?? "";
        lock (_cap)
            foreach (var (mode, s) in _cap.OrderBy(k => k.Key))
            {
                if (s.DistM < 50 || mode == "Stock")   // user 2026-12-12: listing without a Stock row
                    continue;
                (float rc, float rd) = RecordOf(vehicle, mode);
                double km = s.DistM / 1000.0;
                rows.Add(new CapRow(mode, s.Tries.Sum(), s.Made.Sum(),
                    rc > 0 || rd > 0 ? $"{(rc > 0 ? $"{rc:F0}°" : "-")} / {(rd > 0 ? $"{rd:F0}°" : "-")}" : "-",
                    km >= 1 ? s.Incidents / km * 10 : double.NaN,
                    s.DownS >= 15 ? 100 * s.DownOkS / s.DownS : double.NaN,
                    km >= 0.5 ? s.StuckS / km : double.NaN,
                    s.ThrottleS >= 15 ? 100 * s.GripS / s.ThrottleS : double.NaN,
                    km));
            }
        return rows;
    }

    private static string CapKey()
    {
        var sb = new System.Text.StringBuilder();
        foreach (CapRow r in CapRows())
            sb.Append($"{r.Mode}:{r.Made}/{r.Tries},{r.Steepest},{Fmt(r.IncPer10Km, "0.0")},{Fmt(r.DownOkPct, "0")},{Fmt(r.StuckSPerKm, "0")},{Fmt(r.GripPct, "0")};");
        return sb.ToString();
    }

    private static string CapLog() =>
        string.Join("; ", CapRows().Select(r => $"{r.Mode} {r.DistKm:F1} km: climbs {r.Made}/{r.Tries}, steepest climb/descent {r.Steepest}, "
            + $"incidents {Fmt(r.IncPer10Km, "0.0")}/10 km, downhill in control {Fmt(r.DownOkPct, "0")} %, stuck {Fmt(r.StuckSPerKm, "0")} s/km, grip {Fmt(r.GripPct, "0")} %"));

    /// <summary>UI thread: the per-mode table for the metrics panel.</summary>
    private static Control BuildCapTable()
    {
        // User 2026-12-18: two-line headings, no explanation under the table, every number right-aligned under its heading.
        IBrush text = _keyText ?? Brushes.White;
        var col = new StackPanel { Margin = new Avalonia.Thickness(0, 8, 0, 0) };
        col.Children.Add(new TextBlock { Text = "What It Lets You Do, by Steering Mode", Foreground = text, FontSize = 11, FontWeight = FontWeight.Bold, Margin = new Avalonia.Thickness(0, 0, 0, 2) });
        Grid Row(string[] cells, IBrush first, IBrush rest, double size, FontWeight weight)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("70,61,61,61,61,61,61"), Margin = new Avalonia.Thickness(0, 1.5), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
            for (int i = 0; i < cells.Length; i++)
            {
                var t = new TextBlock
                {
                    Text = cells[i], Foreground = i == 0 ? first : rest, FontSize = size, FontWeight = weight,
                    TextAlignment = i == 0 ? TextAlignment.Left : TextAlignment.Right, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom,
                };
                Grid.SetColumn(t, i);
                row.Children.Add(t);
            }
            return row;
        }
        StackPanel heads = Underlined(Row(new[] { "Mode", "Climbs\nmade / tried", "Steepest\nup / down", "Incidents\nper 10 km", "Downhill\nin control", "Stuck sec\nper km", "Wheel\ngrip" }, text, text, 9, FontWeight.Bold), 0, 2);
        heads.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        col.Children.Add(heads);
        List<CapRow> rows = CapRows();
        if (rows.Count == 0)
            col.Children.Add(new TextBlock { Text = "Learning - drive at least 50 m in a mode.", Foreground = _keyLabel, FontSize = 10 });
        foreach (CapRow r in rows)
            col.Children.Add(Row(new[]
            {
                r.Mode, r.Tries > 0 ? $"{r.Made} / {r.Tries}" : "-", r.Steepest, Fmt(r.IncPer10Km, "0.0"),
                double.IsNaN(r.DownOkPct) ? "-" : $"{r.DownOkPct:0}%", Fmt(r.StuckSPerKm, "0"),
                double.IsNaN(r.GripPct) ? "-" : $"{r.GripPct:0}%",
            }, text, ChartOnBrush, 10, FontWeight.Normal));
        return col;
    }
}
