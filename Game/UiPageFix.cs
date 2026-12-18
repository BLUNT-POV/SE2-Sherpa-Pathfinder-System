using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Game crash fix (2026-12-17, crashes 10:43 and 11:40: UITexturePageWriter "Written past the range reserved by the initial peek").
/// The game stores the curves of its 2D shapes in pages of 32 rows x 4096. A drawing batch starts on any page with ONE free row and
/// cannot move on when it needs more: it writes past the page and the game dies. Minimap + other 2D shapes together passed 4096.
/// Here a batch only starts on a page with MinRows free; otherwise the game takes the next (empty) page, as it already does for a full one.
/// Nothing else changes: the rows a batch does not use are given back by the game.
/// </summary>
internal static class UiPageFix
{
    private const int Row = 4096, MinRows = 12;

    /// <summary>Set when the patched method really held the two row constants this fix replaces.</summary>
    public static volatile bool Applied;

    public static void Install(Harmony harmony)
    {
        try
        {
            var type = Assembly.Load("VRage.Render12").GetType("Keen.VRage.Render12.UIStage.Buffers.UIBuffersManager+TexturePagePool");
            var method = type == null ? null : AccessTools.Method(type, "AllocateLargestFree");
            if (method == null)
                Log.Write("UI page fix: NOT applied, the game method was not found - the minimap stays capped.");
            else
                harmony.Patch(method, transpiler: new HarmonyMethod(typeof(UiPageFix), nameof(Transpiler)));
        }
        catch (Exception e)
        {
            Applied = false;
            Log.Write($"UI page fix: NOT applied ({e.GetBaseException().Message}) - the minimap stays capped.");
        }
    }

    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
    {
        var list = new List<CodeInstruction>(code);
        var hits = list.FindAll(c => c.opcode == OpCodes.Ldc_I4 && c.operand is int and Row);
        if (hits.Count == 2)   // a game update changed the method: leave it alone
        {
            foreach (CodeInstruction c in hits)
                c.operand = MinRows * Row;
            Applied = true;
        }
        Log.Write(Applied ? $"UI page fix: drawing batches start with {MinRows} free rows (game: 1)."
            : $"UI page fix: NOT applied, the game's method changed ({hits.Count} row constants, expected 2) - the minimap stays capped.");
        return list;
    }
}
