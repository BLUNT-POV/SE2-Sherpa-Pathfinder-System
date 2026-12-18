using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Keen.Game2.Client.UI.InGame;
using SE2Core;

namespace SE2Drivetrain.Game;

/// <summary>
/// Pathfinder help card (Numpad3, user 2026-12-06: the instructions are long, so a key shows them),
/// and hiding the plugin's HUD while the map / control panel is open (the dial sat on the map).
/// UI thread.
/// </summary>
internal static partial class WheelControl
{
    private static Border? _helpPanel;

    private static readonly (string Head, string Text)[] HelpRows =
    {
        ("Warnings", "Always on. Red edge line + red barrier = hole, sinkhole, cliff or big drop. Trees, rocks, buildings and hills your vehicle can drive are not hazards."),
        ("Set a Route", "Open the map, click one of your own GPS points in the list, answer Yes."),
        ("The Line", "Green = easy.  Orange = harder but drivable.  Thin orange = long-range plan.  Cyan pole = destination."),
        ("Off Route", "More than 50 m off the line, or a hazard ahead: Recalculating... and a new line."),
        ("Stop", "Arrived within 30 m. To stop early, click the same GPS point again and answer Yes."),
        ("Note", "Advice only - it never steers or brakes. It plans around terrain, not trees: you steer between trees. Ground is checked in detail about 50-70 m ahead."),
    };

    private static StackPanel BuildHelp(IBrush text, IBrush dim)
    {
        var list = new StackPanel { Spacing = 4, MaxWidth = 340 };
        list.Children.Add(new TextBlock { Text = "Pathfinder Info", Foreground = dim, FontSize = 9 });
        foreach (var (head, body) in HelpRows)
        {
            list.Children.Add(new TextBlock { Text = head, Foreground = text, FontSize = 10, FontWeight = FontWeight.Bold });
            list.Children.Add(new TextBlock { Text = body, Foreground = text, FontSize = 10, TextWrapping = TextWrapping.Wrap });
        }
        list.Children.Add(new TextBlock
        {
            Text = $"{PluginKeys.Label("pathfinder", "Keyboard::Numpad1")} Pathfinder On / Off   {PluginKeys.Label("pathHelp", "Keyboard::Numpad3")} Hide This Info",
            Foreground = dim, FontSize = 9, Margin = new Thickness(0, 2, 0, 0),
        });
        return list;
    }

    /// <summary>Left edge, centred vertically.</summary>
    private static void PositionHelp(Size screen)
    {
        if (_helpPanel == null || !_helpPanel.IsVisible)
            return;
        _helpPanel.Measure(Size.Infinity);
        Size s = _helpPanel.DesiredSize;
        Canvas.SetLeft(_helpPanel, 40);
        Canvas.SetTop(_helpPanel, Math.Max(0, (screen.Height - s.Height) / 2));
    }

    // Private SessionInGameUISessionComponent._terminalScreenViewModel: non-null while the terminal /
    // control panel / map is open (the map is a tab of the terminal screen). Optional: if a game update
    // renames it, the HUD simply stays visible over the map.
    private static FieldInfo? _terminalField;
    private static bool _terminalTried, _terminalLogged;

    private static bool TerminalOpen()
    {
        if (!_terminalTried)
        {
            _terminalTried = true;
            _terminalField = Bind.Field(typeof(SessionInGameUISessionComponent), "_terminalScreenViewModel", out string? why);
            if (_terminalField == null)
                Log.Write($"HUD: can't tell when the map is open ({why}) - the dial stays visible there.");
        }
        if (_terminalField == null)
            return false;
        try
        {
            var ui = Sessions.Client?.SessionComponents.TryGet<SessionInGameUISessionComponent>();
            if (ui == null)
            {
                if (!_terminalLogged) { _terminalLogged = true; Log.Write("HUD: no in-game UI component found - the dial stays visible on the map."); }
                return false;
            }
            return _terminalField.GetValue(ui) != null;
        }
        catch
        {
            return false;
        }
    }
}
