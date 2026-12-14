# Sherpa / Pathfinder System
Space Engineers 2 prototype plugin.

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

**#Sherpa**
*Drivetrain overhaul for Space Engineers 2.*

Sherpa is the drivetrain half of the plugin. It adds the ability to change steering to the following settings: 

- **Front** - Front wheel turning, standard drive.
- **Rear** - Rear wheel turning, forklift style.
- **All Wheel** - Front, mid shift, and rear wheel turning enabling tighter turning radius.
- **Crab** - All wheels turn the same direction for angled drive.
- **Skid** - Skid steering enabling pivot by rotating wheels in opposite direction. Like tank treads.

[Num5] cycles the modes in this order (Sherpa ON [Num7]); every vehicle starts in Front. Skid tuning is in `settings.json` (`SkidStrength`, `SkidPower`, `SkidAcceleration`, `SkidMaxTurnRate`, `SkidFadeSpeed`, `SkidRampSeconds`, `SkidTractionControl`).

Vehicles you don't set up drive exactly like the stock game. Every vehicle starts stock, with Sherpa [Num7] and Pathfinder [Num1] OFF. A vehicle is set up as soon as Sherpa is switched on with [Num7], by assigning the [SPS] tag to the control seat you are sitting in. It can be reassigned by clearing the tag and switching Sherpa on from a different seat. Only one seat can be the driver seat.

To keep a vehicle stock turn off Sherpa [Num7]

**Anti-roll** (always on for set-up vehicles with Sherpa ON [Num7]): while cornering, the outside wheels' suspension
gets stiffer, measured from the actual cornering force (so it also works in Skid). Suspension
only - no invisible forces; a badly driven vehicle can still roll. Your saved stiffness slider
is never changed; wheels return to it as the corner ends. Not switchable by design. settings.json:
`AntiRollStrength` 0..1 (0.6 = 60 % of the way to fully stiff), `AntiRollStartG` (0.05),
`AntiRollFullG` (0.4), `AntiRollMinSpeed` m/s (3).

**The Gauge (Inclinometer)** ([Num8] show / hide): a roll and pitch dial at the bottom centre of the screen, sized to the screen. Roll is on the top arc with a rear-view icon of the vehicle; pitch is on the bottom arc with a side-view icon. The green / amber / red zones and the pointers use this vehicle's own tipping limits. A CAUTION (70 % of the limit), DANGER (90 %) or CRASH DETECTED word appears above the dial only when the vehicle is in trouble. ROLL and PITCH numbers sit below it. It works parked.

**The icon**: tall vehicles get a tall truck icon, low vehicles a low one, chosen from the build shape (wheel spread against centre-of-mass height) when the vehicle is first seen. After changing a vehicle, power it off and on (Y) to re-measure it.

## Pathfinder (how to use it)

Pathfinder shows you a safe way to drive and warns about dangerous ground. It only gives advice:
it never steers or brakes for you. It finds terrain hazards, not trees: the route is laid once
around holes, drops, cliffs and slopes your vehicle can't take, and steering between trees and
rocks is left to you. The line only changes for unforeseen terrain or when you leave the route.

**Automatic AWD** ([Num6]): [SPS] vehicles drive on the rear wheels; the front wheels join by
themselves when the rear slips or the vehicle is stuck, and drop out again 3 s later. [Num6]
switches between AUTO and LOCK (all wheels always). The lamp under the dial [Num8] shows AWD AUTO (rear
drive), AWD (front engaged) or AWD LOCK.

1. Sit in a set-up vehicle and press [Num1]. A new vehicle starts with Pathfinder OFF
   ([Num1] switches it on and off).
2. **Warnings work all the time**, with or without a destination, ahead of you and in a 200 m circle
   around the vehicle. Holes, sinkholes, cliffs, big drops and steep banks get:
   - a red line along the top edge,
   - a "CAUTION ... ahead" notice when one is straight ahead.

   Steep hills your vehicle can drive, trees, rocks and buildings are NOT hazards.
3. **To get a route:**
   - Make a GPS point where you want to go (map: click to add one), or use one you already have.
   - While seated, open the map, find the GPS list and click your point.
   - A PATHFINDER question appears ("Set Pathfinder route to ...?"). Click YES.
     With a route already set you can choose ADD AS STOP or GO THERE INSTEAD (up to 10 stops).
   - "ROUTE READY" when the route is planned.
4. **Follow the line:**
   - Green = easy ground. Orange = harder (steeper or rougher, but your vehicle can do it).
   - Dashed pale blue further on = the long route, not yet scanned up close.
   - Cyan pole = your destination.
   The line stays put on the ground; it does not swing around when you steer.
5. **If you leave the line** by more than 50 m, or a hazard blocks it, you see
   "RECALCULATING..." and a new line.
6. **Stops:** at a stop a wait banner shows; [Num2] continues to the next stop, [Num0] skips a stop
   or cancels leaving.
7. **To finish:** "ARRIVED" shows within 30 m of the point. To stop early, click the same GPS point
   on the map again and answer YES to "Stop Pathfinder route to ...?".

Only your own GPS points can be picked (not mission or system markers). Only the ground near you
(rays out to about 80 m) is surveyed in detail; further on, the plan uses the planet's original shape, so it
can't see a hole dug or a building placed far away until you get close.

### How steep a route may climb (learned per vehicle)

Pathfinder works out how steep a vehicle can climb from its weight, wheel torque and wheel size (the
[Num9] panel shows it: "Pathfinder plans climbs up to ..."). Where it can't, it learns the limit from
your driving. You don't need to do a special test drive.

- A vehicle without a worked-out limit that Pathfinder hasn't seen yet is planned for climbs up to **22°**.
- **Stuck on a hill:** hold W on an uphill while the vehicle barely moves or rolls back for about
  2.5 seconds, and that slope (minus 3°) becomes its limit. With a route set you see
  "RECALCULATING... Too steep, max climb N°" and the route is planned again; without one,
  "PATHFINDER Too steep - max climb now N°".
- **Climbing well:** drive up something steeper than the limit at a steady speed (over about 2 m/s),
  and the limit goes up.
- The limit never goes past 90 % of the angle where the vehicle would flip over backwards.
- The long-range (dashed pale blue) plan uses only three quarters of the limit, because its coarse grid
  can hide short steep bits.

Good to know:
- **Each vehicle has its own limit, kept by its name.** Two vehicles with the same name (new builds
  are all called "Grid") share one limit. Give each vehicle its own name. Renaming a vehicle starts it
  over at 22°. Rebuilding one under the same name keeps the old limit until a good climb raises it.
- **It stays on your PC.** The limits are saved in
  `%APPDATA%\SpaceEngineers2\Drivetrain\climb.json` and kept between game sessions. Nothing is
  shared or uploaded: another player, or a downloaded copy of your vehicle, starts at 22° again.
  Delete the file to reset every vehicle.
- **It doesn't know the ground type or the load.** A stall on loose sand also lowers the limit on
  rock, and a heavy load counts the same as an empty vehicle.
**Space**: with Sherpa ON [Num7], hold Space for a soft brake (with hill descent on slopes).
In Skid, Space does not brake: the rolling brake slows you when you let go of
the throttle. With Sherpa OFF [Num7], Space is the plain stock brake. P stays the parking brake.

Tuning in `settings.json` next to the DLL (reloaded while the game runs): SpaceBrake, BrakeStrength,
MiddleAxleFraction, ModesTag.

## Keys

- [Num7] - Sherpa ON / OFF; in a new vehicle it sets the vehicle up - `sherpaToggle`
- [Num5] - next steering mode of the vehicle you are driving (Sherpa ON) - `cycleSteering`
- [Num6] - AWD AUTO / LOCK: rear drive with the front joining on slip or when stuck, or all wheels always; lamp under the dial - `awd`
- [Num8] - show/hide the ANTI-ROLL dial (bottom centre, sized to the screen: roll on the top arc with a rear-view icon, pitch on the bottom arc with a side-view icon; green / amber / red zones and the pointers use this vehicle's own tipping limits; a CAUTION / DANGER / CRASH DETECTED word appears above the dial only in trouble (70 % / 90 % of the limit); ROLL and PITCH numbers below; tall and low vehicles get different icons, chosen from the build shape (wheel spread vs centre-of-mass height) when the vehicle is first seen and again only after a power off/on with Y - so after changing a vehicle, power it off and on; key panel on the right edge; works parked). While hidden, one "Num8 Key Panel: show" line stays on screen - `rollGauge`
- [Num9] - Specs + metrics panel: LAGOMETER on top (frame, scan and draw time, and whether lag comes from Sherpa or the game), the vehicle's specs (tip angles, CAUTION angles, climb limit), Sherpa metrics - `infoPanel`
- [Num1] - Pathfinder on/off (new vehicles start OFF). Hazards (holes, drops, cliffs, steep banks) get a red line along the top edge and a CAUTION notice when straight ahead. Pick one of your own GPS points on the map while seated in a set-up vehicle and answer YES to get a route line to it: green = easy, orange = harder, dashed pale blue = long route, cyan pole = destination. Advisory only, never steers or brakes - `pathfinder`
- [Num2] - continue to the next stop - `routeContinue`
- [Num0] - skip stop / cancel leaving - `routeSkip`
- [Num3] - show/hide the route info card - `pathHelp`
- [Num4] - minimap on / off; [Num+] / [Num-] zoom (250 m, 500 m, 1 km, 2 km) - `miniMap`, `mapZoomIn`, `mapZoomOut`
- Space - brake (see above) - `spaceBrake`

To rebind, create `keys.json` next to `SE2Drivetrain.dll`, e.g. `{"cycleSteering": "Keyboard::F6"}`.

## Known limits

- Prototype: single player only unless stated otherwise.
- A new steering mode [Num5] takes effect with your next steering or throttle input.
- [Num5] acts on the vehicle that last got driving input.
- Trailers are not supported yet: a trailer is its own grid (subgrid) without a cockpit, so its wheels get no anti-roll, Space brake or wheel settings.
- Pathfinder doesn't check belly clearance: a very wide vehicle can ground out on a crest.
- Crests taken above about 20 m/s can launch the vehicle.
- Runs on Space Engineers 2 4.1.1.97 (Steam). A game update can break it.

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
