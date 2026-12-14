# Sherpa

*Drivetrain overhaul for Space Engineers 2.*

Space Engineers 2 prototype plugin. SE1-style per-wheel control for SE2 rovers: choose which wheels steer, drive and brake, switch steering modes while driving, and brake with Space.

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust the person who gave you this zip, and back up any
save you care about first.

## Try it

1. Unzip anywhere.
2. Double-click `launch.cmd`. It finds Space Engineers 2 through Steam and starts it with the plugin.
   If it can't find Steam, run `.\find-game.ps1 -SteamDir "<folder containing steam.exe>"` once in PowerShell.
3. Load a world, rename a few wheels of a rover (tags below) and drive it.

Prefer starting from Steam? Add this to the game's Launch Options instead:
`-plugins:"C:\full\path\to\SE2Drivetrain.dll"`

## What it does

Sherpa has two parts that switch on and off separately:

- **Sherpa** (Numpad7): driving assists - steering modes, anti-roll, automatic AWD, soft Space brake, hill descent.
- **Pathfinder** (Numpad1): advice only - a route line to your GPS point and warnings about dangerous ground.
  It never steers or brakes for you.

**Setting up a vehicle.** Every vehicle starts stock: Sherpa and Pathfinder OFF. Sit in the driver seat and press
Numpad7: the cockpit gets `[SPS]` added to its name and the vehicle is set up. After that it keeps how you left it.
A vehicle without power reads OFF and drives stock.

**Keeping a vehicle stock.** Don't press Numpad7 in it. To undo a setup, remove `[SPS]` from the cockpit's name in
the Control Panel. Numpad7 in a set-up vehicle switches Sherpa ON / OFF for you (all vehicles), not for one vehicle.
There is no tag yet that blocks setup on one vehicle - planned.

**Per-wheel tags** (advanced, still supported): put a tag in a wheel's name in the Control Panel. A wheel tag also
counts as setting the vehicle up.

| Tag | Meaning |
|---|---|
| `[Steer:Off]` | this wheel never steers |
| `[Steer:On]` | steers with the driver (on a rear wheel: turns the same way as the front) |
| `[Steer:Inv]` | steers against the driver (on a rear wheel: tight turns) |
| `[Angle:50]` | steers only 50 % of the normal angle (0-100) |
| `[Drive:Off]` / `[Drive:Inv]` | no drive on this wheel / drive reversed |
| `[Brake:Off]` | this wheel doesn't brake |

No tag = what the stock game does for that wheel. Example: `Wheel RL [Steer:Inv] [Drive:Off]`.

**Steering modes** (Sherpa ON): Numpad5 cycles Front -> Rear -> All-wheel -> Crab -> Skid. Every vehicle starts
in Front. Skid = tank steering: wheels stay straight, steering slows (or reverses) one side and speeds up the
other; standing still it spins in place. Each mode works on any number of axles: every wheel points at one turning
point. With modes on, the mode decides steering; only `[Steer:Off]` and `[Angle:..]` still count. Skid tuning in
settings.json: `SkidStrength`, `SkidPower`, `SkidAcceleration`, `SkidTractionControl`, `SkidRampSeconds`,
`SkidMaxTurnRate`, `SkidFadeSpeed`.

**Anti-roll** (always on with Sherpa ON): while cornering, the outside wheels' suspension gets stiffer, measured
from the actual cornering force (so it also works in Skid). Suspension only - no invisible forces; a badly driven
vehicle can still roll. Your saved stiffness slider is never changed. settings.json: `AntiRollStrength`,
`AntiRollStartG`, `AntiRollFullG`, `AntiRollMinSpeed`.

**Automatic AWD** (Numpad6): drives on the rear wheels; the front wheels join by themselves when the rear slips or
the vehicle is stuck, and drop out again 3 s later. Numpad6 switches between AUTO and LOCK (all wheels always).

**Space**: with Sherpa ON, hold Space for a soft brake (with hill descent on slopes); in Skid, Space does not brake
(the rolling brake slows you when you let go of the throttle). With Sherpa OFF, Space is the plain stock brake.
P stays the parking brake.

## Pathfinder (how to use it)

1. Sit in a set-up vehicle and press Numpad1 (a new vehicle starts with Pathfinder OFF).
2. **Hazard warnings work all the time**, with or without a destination - ahead of you and in a 200 m circle
   around the vehicle. Holes, sinkholes, cliffs, big drops and steep banks get:
   - a red line along the top edge,
   - a dark red net down the walls of the nearest hazards (shows the shape),
   - a thin red beacon line when the hazard is hidden from you (behind a crest),
   - a "CAUTION ... ahead" notice when one is straight ahead.

   Hills your vehicle can drive, trees, rocks and buildings are NOT hazards.
3. **To get a route:** make or pick one of your own GPS points, open the map while seated, click the point in the
   GPS list and answer YES. You can also add it as a later stop (up to 10).
4. **Follow the line:** green = easy, orange = harder but drivable, dashed pale blue = the long route not yet
   scanned, cyan pole = destination. The line stays put on the ground.
5. **Off the line** or blocked by a hazard: "RECALCULATING..." and a new line.
6. **Stops:** at a stop a wait banner shows; Numpad2 continues to the next stop, Numpad0 skips a stop / cancels
   leaving. "ARRIVED" shows at the destination.

Only your own GPS points can be picked. The ground near you is scanned in detail (rays out to 80 m in the circle);
further out the plan uses the planet's height map, so a hole dug or a building placed far away shows only when
you get close.

### How steep a route may climb

Pathfinder works out the climb limit from the vehicle itself; if it can't, it learns it from your driving (a
stall on a hill lowers it, a good steady climb raises it), starting at 22°. Learned limits are kept per vehicle
name in `%APPDATA%\SpaceEngineers2\Drivetrain\climb.json` (delete it to reset). Vehicles with the same name
(new builds are all called "Grid") share one limit - give each vehicle its own name.

## Keys

- Numpad7 - Sherpa ON / OFF; in a new vehicle it sets the vehicle up - `sherpaToggle`
- Numpad1 - Pathfinder on / off - `pathfinder`
- Numpad5 - next steering mode - `cycleSteering`
- Numpad6 - AWD AUTO / LOCK - `awd`
- Space - brake (see above) - `spaceBrake`
- Numpad8 - Key Panel and dial: hide / show (when hidden, one "Numpad8 Key Panel: show" line stays) - `rollGauge`
- Numpad9 - Specs + metrics panel: LAGOMETER on top (shows lag and whether Sherpa or the game causes it), vehicle
  specs, Sherpa metrics - `infoPanel`
- Numpad4 - minimap on / off; Numpad+ / Numpad- zoom (250 m to 2 km) - `miniMap`, `mapZoomIn`, `mapZoomOut`
- Numpad2 - continue to the next stop - `routeContinue`
- Numpad0 - skip stop / cancel leaving - `routeSkip`
- Numpad3 - route info on / off - `pathHelp`

To rebind, create `keys.json` next to `SE2Drivetrain.dll`, e.g. `{"cycleSteering": "Keyboard::F6"}`.

Tuning in `settings.json` next to the DLL (reloaded while the game runs): `SpaceBrake`, `BrakeStrength`,
`MiddleAxleFraction`, `ModesTag` (the setup tag, default `[SPS]`).

## Known limits

- Prototype: single player only unless stated otherwise.
- A new steering mode takes effect with your next steering or throttle input.
- Trailers are not supported yet: a trailer is its own grid without a cockpit, so its wheels get no Sherpa.
- Pathfinder doesn't check belly clearance: a very wide vehicle can ground out on a crest.
- Crests taken above about 20 m/s can launch the vehicle.
- Tested on Space Engineers 2 4.1.1.97 (Steam). A game update can break it.

## Credits

The anti-roll idea (a later stage) comes from the "Adaptive Suspension" workshop blueprint by
OneHP / ARVEX MINING (Steam Workshop 3799284924). Our version is our own design.

## Logs

- Plugin: `%APPDATA%\SpaceEngineers2\Drivetrain\`
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`.

## Build from source

`run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game.
`package.ps1` makes the shareable zip in `dist\`.
