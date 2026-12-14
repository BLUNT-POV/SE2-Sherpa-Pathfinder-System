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

Front - Front wheel turning, standard drive.
Rear - Rear wheel turning, forklift style.
All Wheel - Front, mid shift, and rear wheel turning enabling tighter turning radius.
Crab - All wheels turn the same direction for angled drive.
Skid - Skid steering enabling pivot by rotating wheels in opposite direction. Like tank treads.

Vehicles you don't set up drive exactly like the stock game. A vehicle is set up as soon as it is powered on by assigning the [SPS] tag to the control seat that is first occupied. It can be reassigned by clearing the tag and selecting or adding to a different seat. Only one seat can be the driver seat.

**Per-wheel settings** (for now: tags in the wheel's name in the Control Panel; later a settings box):

| Tag | Meaning |
|---|---|
| `[Steer:Off]` | this wheel never steers |
| `[Steer:On]` | steers with the driver (on a rear wheel: turns the same way as the front) |
| `[Steer:Inv]` | steers against the driver (on a rear wheel: tight turns) |
| `[Angle:50]` | steers only 50 % of the normal angle (0-100) |
| `[Drive:Off]` / `[Drive:Inv]` | no drive on this wheel / drive reversed |
| `[Brake:Off]` | this wheel doesn't brake |

No tag = what the stock game does for that wheel. Example: `Wheel RL [Steer:Inv] [Drive:Off]`.

**Steering modes**: put `[SPS]` in the cockpit's name. Numpad5 then cycles that vehicle's
modes: Front -> Rear -> All-wheel -> Crab -> Skid. Every vehicle starts in Front. Skid = tank
steering: wheels stay straight, steering slows (or reverses) one side and speeds up the other;
standing still it spins in place. During a skid turn the motors run up to full rated torque
(the game's traction control would cut it), with a soft start, a turn-rate cap that shrinks at
speed. settings.json: `SkidStrength` (negative if it turns the wrong way), `SkidPower` 0..1, `SkidAcceleration` (driving straight, percent of stock: 100 = stock, 175 = default); driving straight each side also runs like a track (all wheels of a side at one speed); stalled on a hill the motors ramp to full rated torque; optional traction control `SkidTractionControl` (off by default - it made hills impossible on sand; `SkidSlipSpeed` 1 m/s, `SkidSlipRatio` 0.15),
`SkidRampSeconds` (1), `SkidMaxTurnRate` deg/s (30), `SkidFadeSpeed` m/s (15, speed at which the max turn rate is down to a third). Each mode works on any
number of axles: every wheel points at one turning point (Front: a second front row steers less,
like a big truck; All-wheel: by distance from the centre, rear opposite). With modes on, the mode
decides steering; only `[Steer:Off]` and `[Angle:..]` still count. Without `[SPS]`, the wheels'
own tags decide and Numpad5 does nothing.

**Anti-roll** (always on for set-up vehicles): while cornering, the outside wheels' suspension
gets stiffer, measured from the actual cornering force (so it also works in Skid). Suspension
only - no invisible forces; a badly driven vehicle can still roll. Your saved stiffness slider
is never changed; wheels return to it as the corner ends. Not switchable by design. settings.json:
`AntiRollStrength` 0..1 (0.6 = 60 % of the way to fully stiff), `AntiRollStartG` (0.05),
`AntiRollFullG` (0.4), `AntiRollMinSpeed` m/s (3).

## Pathfinder (how to use it)

Pathfinder shows you a safe way to drive and warns about dangerous ground. It only gives advice:
it never steers or brakes for you. It finds terrain hazards, not trees: the route is laid once
around holes, drops, cliffs and slopes your vehicle can't take, and steering between trees and
rocks is left to you. The line only changes for unforeseen terrain or when you leave the route.

**Automatic AWD** (Numpad6): [SPS] vehicles drive on the rear wheels; the front wheels join by
themselves when the rear slips or the vehicle is stuck, and drop out again 3 s later. Numpad6
switches between AUTO and LOCK (all wheels always). The lamp under the dial shows AWD AUTO (rear
drive), AWD (front engaged) or AWD LOCK.

1. Sit in a vehicle set up with `[SPS]` in its cockpit name. Pathfinder is on by default
   (Numpad1 switches it on and off).
2. **Warnings work all the time**, with or without a destination. Holes, sinkholes, cliffs and big
   drops get:
   - a red line along the edge,
   - red barriers with a tall red pole,
   - a "CAUTION ... ahead" notice when one is straight ahead.

   Steep hills your vehicle can drive, trees, rocks and buildings are NOT hazards.
3. **To get a route:**
   - Make a GPS point where you want to go (map: click to add one), or use one you already have.
   - While seated, open the map, find the GPS list and click your point.
   - A PATHFINDER question appears ("Set Pathfinder route to ...?"). Click YES.
   - "PLANNING ROUTE", then "ROUTE SET".
4. **Follow the line:**
   - Green = easy ground. Orange = harder (steeper or rougher, but your vehicle can do it).
   - Thin orange further on = the long-range plan.
   - Cyan pole = your destination.
   The line stays put on the ground; it does not swing around when you steer.
5. **If you leave the line** by more than 50 m, or a hazard blocks it, you see
   "RECALCULATING..." and a new line.
6. **To finish:** "ARRIVED" shows within 30 m of the point. To stop early, click the same GPS point
   on the map again and answer YES to "Stop Pathfinder route?".

Only your own GPS points can be picked (not mission or system markers). Only the ground near you
(about 50-70 m) is surveyed in detail; further on, the plan uses the planet's original shape, so it
can't see a hole dug or a building placed far away until you get close.

### How steep a route may climb (learned per vehicle)

How steep a vehicle can climb depends on its grip and motor power, so Pathfinder learns it from your
driving. You don't need to do a special test drive.

- A vehicle Pathfinder hasn't seen yet is planned for climbs up to **22°**.
- **Stuck on a hill:** hold W on an uphill while the vehicle barely moves or rolls back for about
  2.5 seconds, and that slope (minus 3°) becomes its limit. With a route set you see
  "RECALCULATING... Too steep, max climb N°" and the route is planned again; without one,
  "PATHFINDER Too steep - max climb now N°".
- **Climbing well:** drive up something steeper than the limit at a steady speed (over about 2 m/s),
  and the limit goes up.
- The limit never goes past 90 % of the angle where the vehicle would flip over backwards.
- The long-range (thin orange) plan uses only three quarters of the limit, because its coarse grid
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
- **The first trip may cost one stall** before the limit fits the vehicle. Planned: a starting
  guess worked out from each vehicle's motor power, weight and tyre grip, so the limit fits from the
  first minute.

**Space brake**: hold Space on a set-up vehicle to brake to a stop (wheels with `[Brake:Off]` roll free).
P stays the parking brake.

Tuning in `settings.json` next to the DLL (reloaded while the game runs): SpaceBrake, BrakeStrength,
MiddleAxleFraction, ModesTag.

## Keys

- Numpad5 - next steering mode of the vehicle you are driving (only with [SPS]) - `cycleSteering`
- Numpad6 - AWD AUTO / LOCK: rear drive with the front joining on slip or when stuck, or all wheels always; lamp under the dial - `awd`
- Numpad8 - show/hide the ANTI-ROLL dial (bottom centre, sized to the screen: roll on the top arc with a rear-view icon, pitch on the bottom arc with a side-view icon; green / amber / red zones and the pointers use this vehicle's own tipping limits; a CAUTION / DANGER / CRASH DETECTED word appears above the dial only in trouble (70 % / 90 % of the limit); ROLL and PITCH numbers below; tall and low vehicles get different icons, chosen from the build shape (wheel spread vs centre-of-mass height) when the vehicle is first seen and again only after a power off/on with Y - so after changing a vehicle, power it off and on; key reminders on the right edge; works parked) - `rollGauge`
- Numpad1 - Pathfinder on/off (default on). Hazards (holes, drops, cliffs) get a red rim line, red barriers with a tall pole, and a CAUTION notice when straight ahead. Pick one of your own GPS points on the map while seated in a set-up vehicle and answer YES to get a route line to it: green = easy, orange = harder, thin orange = long-range plan, cyan pole = destination. Advisory only, never steers or brakes - `pathfinder`
- Numpad3 - show/hide the Pathfinder Info card (left edge: how warnings, routes and the line colours work) - `pathHelp`
- Numpad7 - show/hide the vehicle spec card (right edge: the angles at which this vehicle tips sideways and flips nose up/down, where CAUTION starts, wheels, steering mode) - `vehicleSpecs`

To rebind, create `keys.json` next to `SE2Drivetrain.dll`, e.g. `{"cycleSteering": "Keyboard::F6"}`.

## Known limits

- Prototype: single player only unless stated otherwise.
- A new steering mode takes effect with your next steering or throttle input.
- Numpad5 acts on the vehicle that last got driving input.
- Trailers are not supported yet: a trailer is its own grid (subgrid) without a cockpit, so its wheels get no anti-roll, Space brake or wheel settings. Planned: wheels on grids attached to a set-up vehicle (hinge, rotor, connector) count as part of it.
- Built against Space Engineers 2 4.0.0.3169 (Steam). A game update can break it.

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
