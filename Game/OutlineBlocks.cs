using System.Numerics;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Armors;
using Keen.Game2.Simulation.WorldObjects.CubeBlocks.Models;
using Keen.Game2.Simulation.WorldObjects.CubeGrids;
using Keen.VRage.Core.Game.Components;
using Keen.VRage.Core.Game.Data;
using Keen.VRage.DCS.Accessors;
using Keen.VRage.DCS.Components;
using Keen.VRage.Game.Components.Models;
using Keen.VRage.Library.Filesystem;
using Keen.VRage.Library.Filesystem.ContentCache;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Memory;
using Keen.VRage.Library.Utils;
using SE2Core;
using KVector3 = Keen.VRage.Library.Mathematics.Vector3;
using NVector3 = System.Numerics.Vector3;

namespace SE2Drivetrain.Game;

/// <summary>The solid gauge picture's game side: copies each block's model, place and paint when a scan starts (server
/// thread), then draws in the background when the scan is done. Any failure leaves the scanned outline on the gauge.</summary>
internal static partial class WheelControl
{
    private const int MaxPictureBlocks = 20000;

    private static List<PictureItem> CollectBlocks(CubeGridComponent grid, IEnumerable<Entity> tyres, Vector3D origin, KVector3 up, KVector3 forward, KVector3 left)
    {
        var items = new List<PictureItem>();
        NVector3 Frame(KVector3 d) => new(d.Dot(left), d.Dot(up), d.Dot(forward));
        Matrix4x4 ToFrame(Entity e)
        {
            var t = e.Data.GetWorldTransform();
            NVector3 x = Frame(KVector3.Transform(new KVector3(1, 0, 0), t.Orientation)), y = Frame(KVector3.Transform(new KVector3(0, 1, 0), t.Orientation)),
                z = Frame(KVector3.Transform(new KVector3(0, 0, 1), t.Orientation)), p = Frame((KVector3)(t.Position - origin));
            return new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, p.X, p.Y, p.Z, 1);
        }
        grid.VisitAllBlocksWithComponent<CubeBlockComponent>(b =>
        {
            if (items.Count >= MaxPictureBlocks)
                return;
            char turret = TypeChar(b.Definition.DebugNameShort) is var kind and ('G' or 'M' or 'I') ? kind : '\0';
            ResourceHandle? model = null;
            if (b.Entity.TryGet<ArmorBlockComponent>() is { } armor)
                model = armor.Definition.Model;
            else if (b.Entity.TryGet<BlockModelComponent>() is { } shape)
                model = shape.Model;
            NVector3? paint = b.Color is { } c ? new NVector3(c.Values.X, c.Values.Y, c.Values.Z) : null;
            NVector3 p0 = Frame((KVector3)(b.Grid.GetWorldTransform(b.AABB.Min).Position - origin)), p1 = Frame((KVector3)(b.Grid.GetWorldTransform(b.AABB.Max).Position - origin));
            var half = new NVector3(0.125f);
            items.Add(new PictureItem(model, ToFrame(b.Entity), paint, (NVector3.Min(p0, p1) - half, NVector3.Max(p0, p1) + half), Turret: turret));
        }, includeSubgrids: true);
        foreach (Entity tyre in tyres)
        {
            Matrix4x4 m = ToFrame(tyre);
            var r = new NVector3(0.2f, 0.6f, 0.6f);
            items.Add(new PictureItem(tyre.TryGet<ModelComponent>()?.Model, m, null, (m.Translation - r, m.Translation + r), Tyre: true));
        }
        return items;
    }

    /// <summary>Draws the solid picture on a background thread and adds it to the published outline.</summary>
    private static void DrawSolid(CubeGridComponent grid, ScanShape shape, List<PictureItem> items)
    {
        if (items.Count == 0 || items.Count >= MaxPictureBlocks)
        {
            Log.Write($"Picture '{shape.Vehicle}' skipped: {items.Count} blocks read; the outline stays.");
            return;
        }
        new Thread(() =>
        {
            BumpAllocator? memory = null;
            try
            {
                // The game's model readers need this per-thread memory; on a thread of our own nobody else sets it up.
                memory = BumpAllocator.Instance;
                if (!memory.Initialized)
                    memory.Initialize();
                ContentCache cache = Singleton<FileSystem>.Instance.ContentCache;
                var painter = new BlockPicture(h =>
                {
                    if (!cache.TryTranslateResourceHandle(h, out FileHandle file))
                        return null;
                    using Stream s = file.OpenRead();
                    using var copy = new MemoryStream();
                    s.CopyTo(copy);
                    return (file.Path.ToString(), copy.ToArray());
                });
                SolidPicture picture = painter.Draw(items, shape.Rear, shape.Side, ScanOutline.UnitsPerMetre(shape) * ScanOutline.PxPerUnit);
                // Only onto the scan it was made from: a newer scan draws its own.
                bool shown = ScanShapes.TryUpdate(grid, shape with { Solid = picture }, shape);
                Log.Write($"Picture '{shape.Vehicle}' {(shown ? "ready" : "dropped, a newer scan exists")}: {picture.Summary}.");
            }
            catch (Exception ex)
            {
                Log.Write($"Picture '{shape.Vehicle}' failed, the outline stays: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                try { memory?.Dispose(); }
                catch (Exception ex) { Log.Write($"Picture: memory release failed: {ex.Message}"); }
            }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Sherpa vehicle picture" }.Start();
    }
}
