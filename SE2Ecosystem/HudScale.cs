namespace SE2Ecosystem;

/// <summary>
/// Ecosystem Compatibility (user 2026-12-21): the HUD size the player picked in GPS HUD Control (100 / 75 / 50 %),
/// shared with the user's other mods. GPS HUD Control publishes it; the other mods read it and listen for changes.
/// Only the size is shared: each mod keeps its own look, colours and settings.
///
/// One source file, built into each mod (each mod gets its own copy of this class). The mods are separate DLLs, so the
/// value lives in the process-wide AppDomain data, which every mod in the game process sees.
/// Without GPS HUD Control loaded nothing is published and Percent is 100.
/// Uses no game code: safe anywhere, any thread.
/// </summary>
internal static class HudScale
{
    private const string PercentKey = "SE2Ecosystem.HudPercent";
    private const string ListenersKey = "SE2Ecosystem.HudPercentChanged";

    /// <summary>The current HUD size in percent (10..100); 100 when nobody published one.</summary>
    public static int Percent =>
        AppDomain.CurrentDomain.GetData(PercentKey) is int p && p >= 10 && p <= 100 ? p : 100;

    /// <summary>Percent as a factor: 1, 0.75, 0.5.</summary>
    public static double Factor => Percent / 100.0;

    /// <summary>GPS HUD Control only: set the size and tell every listener (called on the thread that changed it).</summary>
    public static void Publish(int percent)
    {
        Action<int>? listeners;
        lock (AppDomain.CurrentDomain)
        {
            AppDomain.CurrentDomain.SetData(PercentKey, percent);
            listeners = AppDomain.CurrentDomain.GetData(ListenersKey) as Action<int>;
        }
        if (listeners == null)
            return;
        foreach (Action<int> one in listeners.GetInvocationList())
        {
            try { one(percent); }
            catch { /* one mod's handler must never break the others */ }
        }
    }

    /// <summary>Other mods: called with the new percent whenever it changes. Read Percent once for the start value.</summary>
    public static void Listen(Action<int> changed)
    {
        lock (AppDomain.CurrentDomain)
            AppDomain.CurrentDomain.SetData(ListenersKey,
                (AppDomain.CurrentDomain.GetData(ListenersKey) as Action<int>) + changed);
    }
}
