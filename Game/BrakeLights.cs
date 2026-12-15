using System;
using System.Collections.Generic;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Lcd;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.MechanicalBlocks.Wheels;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.Shared.Visuals.Lights;
using Keen.VRage.Core;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.Library.Mathematics;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Automatic brake lights (user 2026-12-15): LCDs and / or lights in a block group tagged [Brake] (or [Brakes], [Brake Lights] ...) turn red while any
/// wheeled vehicle brakes, with or without [SPS]. LCD: background black / red (its text stays). Light: off / red at full brightness.
/// Braking = the brake level the game really has on the wheels (S, Space, Skid rolling brake, anything Sherpa writes), so the
/// lights cannot disagree with the brakes; plus the parking brake (P). In a Skid throttle turn only the inside wheels brake
/// to steer: that does not count. Server step, ~20 Hz; groups looked up once a second.
/// </summary>
internal static partial class WheelControl
{
    // [Brake], [Brakes], [Brake Lights], [Brakelights] ... any case (user 2026-12-15). The bracket is needed: "Brake parts" is no tag.
    public const string BrakeTag = "[Brake";
    private const float BrakeLitAt = 0.01f;       // below the soft brake's seed (0.02): red as soon as Space goes down
    private const long LampHoldMs = 200;         // anti-lock lets go for moments: no flicker

    private static readonly ColorSRGB LampRed = new(255, 0, 0), LampBlack = new(0, 0, 0);
    private static readonly ColorLinear LampRedLight = new(1f, 0f, 0f);

    private sealed class BrakeLamps
    {
        // Each block with the look it had before it joined the group (given back when it leaves).
        public readonly Dictionary<LcdMultiPanelComponent, ColorSRGB[]> Lcds = new();
        public readonly Dictionary<LightComponent, (ColorLinear Color, float Brightness)> Lights = new();
        public long ScanMs, WriteMs, BrakedMs, RetryMs;
        public bool? Lit;
        public string Name = "";
        public readonly List<WheelCornerModuleComponent> Wheels = new();
    }

    private static readonly Dictionary<CubeGridComponent, BrakeLamps> _brakeLamps = new();

    private const long GridLookMs = 3000;        // how often the world is searched for new [Brake] groups
    private static long _brakeGridLookMs;

    private static void ClearBrakeLights()
    {
        _brakeLamps.Clear();
        _brakeGridLookMs = 0;
    }

    /// <summary>
    /// Server step, ~20 Hz: every grid with wheels and a [Brake] group, set up for Sherpa or not (user 2026-12-15: "any wheeled
    /// vehicle"; the group is the choice). Only reads the wheels: a stock vehicle drives exactly as before.
    /// </summary>
    private static void StepBrakeLights(Scene server, long now)
    {
        if (now - _brakeGridLookMs >= GridLookMs && Sessions.Server is { } session)
        {
            _brakeGridLookMs = now;
            foreach (var e in session.GetEntitiesOfType<CubeGridComponent>())
            {
                CubeGridComponent? grid = e.TryGet<CubeGridComponent>();
                if (grid == null || !Alive(grid.Data) || !ReferenceEquals(grid.Entity?.Scene, server))
                    continue;
                bool tagged = BrakeGroups(grid).Count > 0;
                if (tagged)
                    _brakeLamps.TryAdd(grid, new BrakeLamps());
                else if (_brakeLamps.TryGetValue(grid, out BrakeLamps? old) && old.Lcds.Count == 0 && old.Lights.Count == 0)
                    _brakeLamps.Remove(grid);   // group gone and its blocks given back
            }
        }
        if (_brakeLamps.Count == 0)
            return;
        foreach (var (grid, lamps) in new List<KeyValuePair<CubeGridComponent, BrakeLamps>>(_brakeLamps))
        {
            if (!Alive(grid.Data) || !ReferenceEquals(grid.Entity?.Scene, server))
            {
                _brakeLamps.Remove(grid);
                continue;
            }
            if (now < lamps.RetryMs)
                continue;
            try { BrakeLightStep(grid, lamps, now); }
            catch (Exception e)
            {   // a block or wheel destroyed in between: look at this vehicle again in 3 s (its old colours stay remembered)
                lamps.RetryMs = now + GridLookMs;
                lamps.ScanMs = 0;
                Exception b = e.GetBaseException();
                FirstFire("brakelights", $"Brake lights skipped one vehicle: {b.GetType().Name}: {b.Message}");
            }
        }
    }

    private static void BrakeLightStep(CubeGridComponent grid, BrakeLamps lamps, long now)
    {
        if (now - lamps.ScanMs >= 1000)
        {
            lamps.ScanMs = now;
            lamps.Name = grid.DisplayName.ToString() ?? "vehicle";
            lamps.Wheels.Clear();
            grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
            {
                foreach (var c in b.Entity.Components)
                    if (c is WheelCornerModuleComponent w)
                        lamps.Wheels.Add(w);
            }, includeSubgrids: false);
            if (lamps.Wheels.Count > 0 || lamps.Lcds.Count > 0 || lamps.Lights.Count > 0)
                FindBrakeLamps(grid, lamps);
        }
        if (lamps.Wheels.Count == 0 || lamps.Lcds.Count == 0 && lamps.Lights.Count == 0)
            return;   // no wheels (a base, a ship): its [Brake] group is left alone
        bool skidTurning = _vehicles.TryGetValue(grid, out Vehicle? v) && v.SkidTurning;
        bool park = grid.HasActiveParkingBrake;
        int braking = 0;
        float most = 0f;
        if (!park && EnsureBrakeAccessors())
            foreach (WheelCornerModuleComponent wheel in lamps.Wheels)
            {
                if (!Alive(wheel.Data))
                    continue;
                float level = ReadBrake(wheel);
                if (level < BrakeLitAt)
                    continue;
                braking++;
                most = Math.Max(most, level);
            }
        if (park || (skidTurning ? braking * 2 > lamps.Wheels.Count : braking > 0))
            lamps.BrakedMs = now;
        bool lit = lamps.BrakedMs != 0 && now - lamps.BrakedMs < LampHoldMs;
        bool changed = lamps.Lit != lit;
        if (!changed && now - lamps.WriteMs < 1000)   // once a second again: blocks added, colours changed by hand
            return;
        lamps.Lit = lit;
        lamps.WriteMs = now;
        foreach (LcdMultiPanelComponent lcd in lamps.Lcds.Keys)
            for (int i = 0; lcd.Entity?.Scene != null && i < lcd.SurfaceCount; i++)   // a block destroyed since the last look is skipped
            {
                ColorSRGB want = lit ? LampRed : LampBlack;
                if (lcd.GetSurfaceState(i).Content != LcdPanelContent.TextAndImage)
                    lcd.SetSurfaceContent(i, LcdPanelContent.TextAndImage);   // without content the LCD shows no background colour
                if (lcd.GetSurfaceState(i).BackgroundColor != want)
                    lcd.SetSurfaceBackgroundColor(i, want);
            }
        foreach (LightComponent light in lamps.Lights.Keys)
        {
            if (light.Entity?.Scene == null)
                continue;
            float max = light.Definition?.MaxLightBrightness ?? 0f;
            light.LightColor = LampRedLight;
            light.LightBrightness = lit ? (max > 0f ? max : 1f) : 0f;
        }
        if (changed)
            Log.Write($"Brake lights '{lamps.Name}': {(lit ? park ? "RED (parking brake)" : $"RED ({braking} of {lamps.Wheels.Count} wheels braking, up to {most:P0})" : "off")}.");
    }

    private static bool IsBrakeGroup(string? name)
    {
        int at = name?.IndexOf(BrakeTag, StringComparison.OrdinalIgnoreCase) ?? -1;
        return at >= 0 && name!.IndexOf(']', at) > 0;
    }

    private static List<GridGroup> BrakeGroups(CubeGridComponent grid)
    {
        var found = new List<GridGroup>();
        if (grid.Entity.TryGet<CubeGridGroupsComponent>() is not { } groups)
            return found;
        var open = new Stack<GridGroup>();
        foreach (GridGroup g in groups.RootGroups)
            open.Push(g);
        while (open.Count > 0)
        {
            GridGroup g = open.Pop();
            foreach (GridGroup sub in g.SubGroups)
                open.Push(sub);
            if (IsBrakeGroup(g.DisplayName))
                found.Add(g);
        }
        return found;
    }

    private static void FindBrakeLamps(CubeGridComponent grid, BrakeLamps lamps)
    {
        var lcds = new HashSet<LcdMultiPanelComponent>();
        var lights = new HashSet<LightComponent>();
        foreach (GridGroup g in BrakeGroups(grid))
            foreach (Entity member in g.Blocks)
            {
                if (member == null)
                    continue;
                foreach (Component c in member.Components)
                    if (c is LcdMultiPanelComponent lcd) lcds.Add(lcd);
                    else if (c is LightComponent light) lights.Add(light);
            }
        bool changed = false;
        foreach (LcdMultiPanelComponent lcd in lcds)
            if (!lamps.Lcds.ContainsKey(lcd))
            {
                var was = new ColorSRGB[lcd.SurfaceCount];
                for (int i = 0; i < was.Length; i++)
                    was[i] = lcd.GetSurfaceState(i).BackgroundColor;
                lamps.Lcds[lcd] = was;
                changed = true;
            }
        foreach (LightComponent light in lights)
            if (lamps.Lights.TryAdd(light, (light.LightColor, light.LightBrightness)))
                changed = true;
        // Out of the group: its old look back (a removed block is only forgotten).
        foreach (var (lcd, was) in new List<KeyValuePair<LcdMultiPanelComponent, ColorSRGB[]>>(lamps.Lcds))
            if (!lcds.Contains(lcd))
            {
                lamps.Lcds.Remove(lcd);
                changed = true;
                if (lcd.Entity?.Scene != null)
                    for (int i = 0; i < was.Length && i < lcd.SurfaceCount; i++)
                        lcd.SetSurfaceBackgroundColor(i, was[i]);
            }
        foreach (var (light, was) in new List<KeyValuePair<LightComponent, (ColorLinear Color, float Brightness)>>(lamps.Lights))
            if (!lights.Contains(light))
            {
                lamps.Lights.Remove(light);
                changed = true;
                if (light.Entity?.Scene != null)
                    (light.LightColor, light.LightBrightness) = was;
            }
        if (!changed)
            return;
        lamps.WriteMs = 0;   // new blocks get the present colour in this step
        Log.Write($"Brake lights '{lamps.Name}': {lamps.Lcds.Count} LCD(s), {lamps.Lights.Count} light(s) in [Brake] groups.");
    }

    /// <summary>The brake level the game has on this wheel now (0..1).</summary>
    private static float ReadBrake(WheelCornerModuleComponent wheel)
        => _getBrake!.Invoke(wheel.Data, null) is { } control && BrakingField!.GetValue(control) is float level ? level : 0f;
}
