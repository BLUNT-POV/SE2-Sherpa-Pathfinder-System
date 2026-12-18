namespace SE2Drivetrain.Game;

/// <summary>
/// Automatic AWD was REMOVED (user 2026-12-17). It drove the rear wheels only and brought the front in on slip; a climb test
/// (same hill, standstill, full throttle) showed it ~3x slower to full speed than stock, while AWD Lock matched stock.
/// All wheels now drive as in the stock game. The climb help and traction control (WheelControl.cs) stay.
/// </summary>
internal static partial class WheelControl
{
    /// <summary>
    /// Same layout as the game's private struct WheelCornerModuleComponent.ThrottleControl (one float, checked in Hooks).
    /// Prefixes take it BY REF (pitch control, Skid motor) so they can change the throttle the motor step reads.
    /// </summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public struct ThrottleShim { public float ThrottleNormalized; }
}
